using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ImeSync;

internal sealed partial class CloudSyncService
{
    private int pollIntervalMs = 60_000;

    internal void SetPollInterval(int seconds)
    {
        int value = checked(seconds * 1000);
        if (pollIntervalMs == value) return;
        pollIntervalMs = value;
        nextPoll = 0;
    }
    private static readonly JsonSerializerOptions StateOptions = new() { RespectRequiredConstructorParameters = true };
    private readonly string path;
    private readonly Func<CloudConnection, string?, ICloudStore> openStore;
    private readonly Func<string, string?> readCredential;
    private readonly Action<string, string> writeCredential;
    private readonly Func<long, CancellationToken, Task<string>> getGitHubAppToken;
    private readonly Func<string, byte[]?> readCipherKey;
    private readonly Action<string, byte[]> writeCipherKey;
    private long nextPoll;
    private IReadOnlyList<string> lastMessages = [];

    public CloudSyncService(string directory, Func<CloudConnection, string?, ICloudStore>? openStore = null,
        Func<string, string?>? readCredential = null, Action<string, string>? writeCredential = null,
        Func<long, CancellationToken, Task<string>>? getGitHubAppToken = null,
        Func<string, byte[]?>? readCipherKey = null, Action<string, byte[]>? writeCipherKey = null)
    {
        path = Path.Combine(directory, "cloud-sync.json");
        this.openStore = openStore ?? CloudStoreFactory.Create;
        this.readCredential = readCredential ?? CloudCredentialStore.Read;
        this.writeCredential = writeCredential ?? CloudCredentialStore.Write;
        this.getGitHubAppToken = getGitHubAppToken ?? ((id, cancellation) => new GitHubAppAuthentication().GetAccessTokenAsync(id, cancellation));
        this.readCipherKey = readCipherKey ?? CloudCredentialStore.ReadCipherKey;
        this.writeCipherKey = writeCipherKey ?? CloudCredentialStore.WriteCipherKey;
    }

    public CloudSettingsView State(IReadOnlyList<ImeDictionary> dictionaries)
    {
        var profile = Read();
        var active = profile.Active;
        var conflicts = new List<CloudConflict>();
        var messages = lastMessages.ToList();
        foreach (var lane in (active?.Lanes ?? []).Where(lane => lane.Enabled))
        {
            var dictionary = dictionaries.SingleOrDefault(item =>
                item.Id == lane.Binding.Dictionary && item.Identity == lane.Identity);
            if (dictionary is { ExcludedEntryCount: > 0 })
            {
                messages.Add($"{lane.Binding.Name}　{IncompleteDictionaryMessage(dictionary)}");
            }
            try
            {
                foreach (var (wordId, heads) in CloudReplica.Heads(lane))
                {
                    if (heads.Select(operation => operation.Word).Distinct().Skip(1).Any())
                    {
                        conflicts.Add(new CloudConflict(lane.Binding.Name, wordId,
                            heads.Select(head => new CloudChoice(head.Id, head.Word)).ToArray()));
                    }
                }
            }
            catch (InvalidDataException error)
            {
                messages.Add($"{lane.Binding.Name}　{error.Message}");
            }
            if (lane.Outbox.Count > 0)
            {
                messages.Add($"{lane.Binding.Name}　送信待ち {lane.Outbox.Sum(batch => batch.Operations.Length)}件");
            }
            if (lane.Applying.Count > 0)
            {
                messages.Add($"{lane.Binding.Name}　辞書に反映待ち {lane.Applying.Count}件");
            }
        }
        return new CloudSettingsView(active?.Connection, profile.Endpoints.Select(item => item.Connection).ToArray(),
            active?.Lanes.Where(lane => lane.Enabled).Select(lane => lane.Binding).ToArray() ?? [],
            dictionaries, conflicts, messages.Distinct().ToArray())
        {
            Paused = profile.Endpoints.FirstOrDefault(item => item.Connection.Id == profile.PausedId)?.Connection
        };
    }

    internal IReadOnlyDictionary<DictionaryId, DictionarySyncProgress> Progress(IReadOnlyList<ImeDictionary> dictionaries)
    {
        return (Read().Active?.Lanes ?? []).Where(lane => lane.Enabled).ToDictionary(lane => lane.Binding.Dictionary, lane =>
        {
            var current = dictionaries.FirstOrDefault(item => item.Id == lane.Binding.Dictionary);
            int pending = lane.Outbox.Sum(batch => batch.Operations.Length) + lane.Applying.Count;
            int conflicts = CloudReplica.Heads(lane).Values.Count(heads => heads.Select(head => head.Word).Distinct().Skip(1).Any());
            bool held = !CanUseSnapshot(lane, current) || lane.NeedsRebase ||
                lastMessages.Any(message => message.StartsWith(lane.Binding.Name + "　", StringComparison.Ordinal));
            return new DictionarySyncProgress(held ? "保留・要確認" : conflicts > 0 ? "競合" :
                pending > 0 ? "反映待ち" : lane.LastSuccessfulSyncUtc is null ? "確認待ち" : "同期先を確認",
                lane.LastSuccessfulSyncUtc, pending, conflicts, Channel: lane.Binding.Name);
        });
    }

    public IReadOnlySet<DictionaryId> ActiveBindings(IReadOnlyList<ImeDictionary> dictionaries)
    {
        var available = dictionaries.Where(dictionary => dictionary.ExcludedEntryCount == 0)
            .Select(dictionary => (dictionary.Id, dictionary.Identity)).ToHashSet();
        return (Read().Active?.Lanes ?? []).Where(lane => lane.Enabled &&
                available.Contains((lane.Binding.Dictionary, lane.Identity)))
            .Select(lane => lane.Binding.Dictionary).ToHashSet();
    }

    public void SaveConnection(CloudBackend backend, string location, string branch, string? secret,
        IReadOnlyList<ImeDictionary> dictionaries) =>
        SaveConnection(MakeConnection(backend, location, branch), secret, dictionaries);

    public void SaveGitHubAppConnection(GitHubRepositoryChoice repository, long accountId, IReadOnlyList<ImeDictionary> dictionaries)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(accountId);
        var connection = MakeConnection(CloudBackend.GitHub, repository.Location, repository.DefaultBranch);
        SaveConnection(connection with { GitHubAppAccountId = accountId }, null, dictionaries);
    }

    private void SaveConnection(CloudConnection connection, string? secret, IReadOnlyList<ImeDictionary> dictionaries)
    {
        var profile = Read();
        var known = profile.Endpoints.SingleOrDefault(item => item.Connection.Id == connection.Id);
        string? manualToken = connection.Backend == CloudBackend.GitHub && !string.IsNullOrWhiteSpace(secret) ? secret.Trim() : null;
        if (manualToken is null && connection.GitHubAppAccountId is null && known?.Connection.GitHubAppAccountId is long previousAccount)
        {
            connection = connection with { GitHubAppAccountId = previousAccount };
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        RunNetwork(() => OpenStoreAsync(connection, CloudFormatUse.Inspect, timeout.Token, manualToken));
        if (manualToken is not null)
        {
            writeCredential(connection.Id, manualToken);
        }

        var updated = profile with
        {
            Endpoints = known is null
                ? [.. profile.Endpoints, new CloudEndpoint(connection, [])]
                : profile.Endpoints.Select(item => item.Connection.Id == connection.Id
                    ? item with { Connection = connection } : item).ToArray()
        };
        SetActive(updated, connection.Id, dictionaries);
        ResetStatus();
    }

    public void Activate(string? id, IReadOnlyList<ImeDictionary> dictionaries)
    {
        var profile = Read();
        if (id is not null && !profile.Endpoints.Any(item => item.Connection.Id == id))
        {
            throw new InvalidOperationException("指定の接続先が見つかりません。");
        }
        SetActive(profile, id, dictionaries);
        ResetStatus();
    }

    private void SetActive(CloudProfile profile, string? id, IReadOnlyList<ImeDictionary> dictionaries)
    {
        var endpoints = profile.Endpoints;
        if (id != profile.ActiveId)
        {
            var available = dictionaries.ToDictionary(dictionary => dictionary.Id);
            endpoints = endpoints.Select(endpoint =>
            {
                if (endpoint.Connection.Id == profile.ActiveId)
                {
                    return endpoint with { Lanes = endpoint.Lanes.Select(lane =>
                        CaptureLocalEdits(lane, available.GetValueOrDefault(lane.Binding.Dictionary))).ToArray() };
                }
                if (endpoint.Connection.Id != id)
                {
                    return endpoint;
                }
                return endpoint with { Lanes = endpoint.Lanes.Select(lane => !lane.Enabled ? lane :
                    available.TryGetValue(lane.Binding.Dictionary, out var dictionary) && CanUseSnapshot(lane, dictionary)
                    ? CloudReplica.ResumeWithoutUploadingInactiveChanges(lane, dictionary)
                    : lane with { NeedsRebase = true }).ToArray() };
            }).ToArray();
        }
        Persist(new CloudProfile(id, endpoints.Select(endpoint => endpoint with
        {
            Lanes = endpoint.Lanes.Select(lane => lane.PausedWords is null ? lane : lane with { PausedWords = null }).ToArray()
        }).ToArray()));
    }

    public void Bind(DictionaryId dictionary, ImeDictionary? model, string? name, bool includeExisting,
        Action<ImeDictionary>? beforeSwitch = null)
    {
        var profile = Read();
        var endpoint = profile.Active ?? throw new InvalidOperationException("先にPC間同期の接続先を選んでください。");
        var original = endpoint.Lanes.SingleOrDefault(lane => lane.Enabled && lane.Binding.Dictionary == dictionary);
        var lanes = endpoint.Lanes.Select(lane => lane.Binding.Dictionary == dictionary
            ? CaptureLocalEdits(lane, model) with { Enabled = false } : lane).ToList();
        if (name is not null)
        {
            if (model is null || model.Id != dictionary)
            {
                throw new InvalidOperationException("対象の辞書を読み込めません。");
            }
            if (model.ExcludedEntryCount > 0)
            {
                throw new InvalidOperationException(IncompleteDictionaryMessage(model));
            }
            name = name.Trim().Normalize();
            if (name.Length is < 1 or > 80 || name.Any(char.IsControl))
            {
                throw new ArgumentException("同期名を1～80文字で入力してください。");
            }
            string channel = Channel(name);
            if (lanes.Any(lane => lane.Enabled && Channel(lane.Binding.Name) == channel))
            {
                throw new InvalidOperationException("この接続先では、同じ同期名を別の辞書に使っています。");
            }
            if (original is not null && original.Identity == model.Identity && Channel(original.Binding.Name) == channel)
            {
                return;
            }
            var previous = lanes.SingleOrDefault(lane => lane.Binding.Dictionary == dictionary &&
                lane.Identity == model.Identity && Channel(lane.Binding.Name) == channel);
            if (previous is null)
            {
                lanes.Add(new CloudLane(new CloudBinding(dictionary, name), model.Identity,
                    [], [], [], includeExisting ? [] : model.Words.Select(WordKey.Of).Distinct().ToArray(), [], []));
            }
            else
            {
                var enabled = previous with { Enabled = true };
                lanes[lanes.IndexOf(previous)] = includeExisting ? enabled
                    : CloudReplica.ResumeWithoutUploadingInactiveChanges(enabled, model);
            }
        }
        if (original is not null && name is not null && model is not null && original.Identity == model.Identity)
        {
            beforeSwitch?.Invoke(model);
        }
        ReplaceEndpoint(profile, endpoint with { Lanes = lanes });
        ResetStatus();
    }

    public void NoteEdit(ImeDictionary dictionary, WordChange change)
    {
        if (dictionary.ExcludedEntryCount > 0 || change is not { Before: { } before, After: { } after } ||
            WordKey.Of(before) == WordKey.Of(after))
        {
            return;
        }
        var profile = Read();
        var endpoint = profile.Active;
        var lane = endpoint?.Lanes.SingleOrDefault(item => item.Enabled && item.Binding.Dictionary == dictionary.Id &&
            item.Identity == dictionary.Identity);
        if (endpoint is null || lane is null)
        {
            return;
        }
        var former = lane.Edits.SingleOrDefault(intent => intent.After == before);
        var edits = lane.Edits.Where(intent => intent != former && intent.Before != before).ToList();
        edits.Add(new CloudIntent(former?.Before ?? before, after));
        ReplaceLane(profile, endpoint, lane with { Edits = edits });
    }

    internal void RemoveLocalDictionaryBindings(IReadOnlySet<DictionaryId> dictionaries)
    {
        var profile = Read();
        if (!profile.Endpoints.Any(endpoint => endpoint.Lanes.Any(lane => dictionaries.Contains(lane.Binding.Dictionary))))
        {
            return;
        }
        var endpoints = profile.Endpoints.Select(endpoint => endpoint with
        {
            Lanes = endpoint.Lanes.Where(lane => !dictionaries.Contains(lane.Binding.Dictionary)).ToArray()
        }).ToArray();
        Persist(profile with { Endpoints = endpoints });
        ResetStatus();
    }

    public void Resolve(string name, Guid wordId, Guid selected)
    {
        var profile = Read();
        var endpoint = profile.Active ?? throw new InvalidOperationException("接続先を選び直してください。");
        var lane = endpoint.Lanes.SingleOrDefault(item => item.Enabled && Channel(item.Binding.Name) == Channel(name))
            ?? throw new InvalidOperationException("対象の辞書が変わりました。");
        var heads = CloudReplica.Heads(lane).GetValueOrDefault(wordId);
        var choice = heads?.SingleOrDefault(operation => operation.Id == selected);
        if (choice is null || heads!.Select(operation => operation.Word).Distinct().Count() < 2)
        {
            throw new InvalidOperationException("競合の内容が変わりました。候補を確認し直してください。");
        }
        var resolved = new CloudOperation(Guid.NewGuid(), wordId, heads!.Select(operation => operation.Id).ToArray(), choice.Word);
        ReplaceLane(profile, endpoint, CloudReplica.Append(lane, [resolved]));
        nextPoll = 0;
    }

    public IReadOnlyList<string> Synchronize(IReadOnlyList<ImeDictionary> dictionaries, Func<DictionaryId, ImeDictionary> reread,
        Action<DictionaryId, IReadOnlyList<WordChange>, string> apply, bool force,
        Action<ICloudStore, CloudEndpoint, CancellationToken>? afterSync = null)
    {
        if (!force && Environment.TickCount64 < nextPoll)
        {
            return lastMessages;
        }
        nextPoll = Environment.TickCount64 + pollIntervalMs;
        var profile = Read();
        var endpoint = profile.Active;
        if (endpoint is null || !endpoint.Lanes.Any(lane => lane.Enabled))
        {
            lastMessages = [];
            return lastMessages;
        }
        var messages = new List<string>();
        var catalogLanes = new List<CloudLane>();
        ICloudStore? transport = null;
        Exception? transportError = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        try
        {
            var (opened, format) = OpenStoreAsync(endpoint.Connection, CloudFormatUse.Write, timeout.Token)
                .GetAwaiter().GetResult();
            if (format?.IsEncrypted == true && opened is ICloudFormatStore formatted &&
                formatted.HasDataAsync(CloudPayloadCodec.PlainLayout, timeout.Token).GetAwaiter().GetResult())
            {
                messages.Add(PlainDataInEncryptedDestination);
            }
            transport = opened;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            transportError = error;
        }
        foreach (var configured in endpoint.Lanes.Where(lane => lane.Enabled))
        {
            var lane = configured;
            var dictionary = dictionaries.SingleOrDefault(item => item.Id == lane.Binding.Dictionary);
            if (dictionary is null || dictionary.Identity != lane.Identity)
            {
                messages.Add($"{lane.Binding.Name}　対象辞書を読み込めないためPC間同期を保留");
                continue;
            }
            if (dictionary.ExcludedEntryCount > 0)
            {
                messages.Add($"{lane.Binding.Name}　{IncompleteDictionaryMessage(dictionary)}");
                continue;
            }
            try
            {
                SyncLane(lane, dictionary, reread, apply, transport, transportError, timeout.Token, messages,
                    updated =>
                    {
                        lane = updated;
                        profile = ReplaceLane(profile, profile.Active!, updated);
                    });
                lane = lane with { LastCheckedAtUtc = DateTimeOffset.UtcNow, LastSuccessfulSyncUtc = DateTimeOffset.UtcNow };
                profile = ReplaceLane(profile, profile.Active!, lane);
                catalogLanes.Add(lane);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                messages.Add($"{lane.Binding.Name}　{DisplayError(error)}");
            }
        }
        if (transport is not null && afterSync is not null)
        {
            using var receiptsTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            try
            {
                afterSync(transport, profile.Active!, receiptsTimeout.Token);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                messages.Add($"単語の同期状況　{DisplayError(error)}");
            }
        }
        if (transport is not null && catalogLanes.Count > 0)
        {
            using var catalogTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            foreach (var lane in catalogLanes)
            {
                try
                {
                    PublishJoinCatalogAsync(transport, lane, catalogTimeout.Token).GetAwaiter().GetResult();
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    messages.Add($"{lane.Binding.Name}　参加用の辞書一覧を更新できませんでした。{DisplayError(error)}");
                }
            }
        }
        lastMessages = messages;
        return messages;
    }

    private static void SyncLane(CloudLane lane, ImeDictionary current, Func<DictionaryId, ImeDictionary> reread,
        Action<DictionaryId, IReadOnlyList<WordChange>, string> apply, ICloudStore? transport, Exception? unavailable,
        CancellationToken cancellation, ICollection<string> messages, Action<CloudLane> save)
    {
        if (lane.NeedsRebase)
        {
            lane = CloudReplica.ResumeWithoutUploadingInactiveChanges(lane, current);
            save(lane);
        }
        if (lane.Applying.Count > 0)
        {
            lane = ApplyRemote(lane, current, apply);
            save(lane);
            current = reread(current.Id);
            RequireCompleteSnapshot(lane, current, "反映中に対象辞書が切り替わりました。");
        }

        var observed = CloudReplica.Observe(lane, current);
        if (!observed.Seen.SequenceEqual(lane.Seen) || !observed.Held.SequenceEqual(lane.Held) ||
            !observed.Edits.SequenceEqual(lane.Edits) || observed.Outbox.Count != lane.Outbox.Count)
        {
            save(observed);
        }
        lane = observed;
        if (transport is null)
        {
            throw unavailable ?? new IOException("接続先を開けません。");
        }

        string channel = Channel(lane.Binding.Name);
        var known = lane.Inbox.Concat(lane.Outbox).Select(batch => batch.Id).ToHashSet();
        var received = transport.PullAsync(channel, known, cancellation).GetAwaiter().GetResult();
        if (received.Count > 0)
        {
            if (received.Any(batch => batch.Id == Guid.Empty || batch.Operations is not { Length: > 0 } ||
                !known.Add(batch.Id)))
            {
                throw new InvalidDataException("受信ファイルの識別子または内容が不正です。");
            }
            lane = lane with { Inbox = [.. lane.Inbox, .. received], LastCheckedAtUtc = DateTimeOffset.UtcNow };
            save(lane);
        }

        var heads = CloudReplica.Heads(lane);
        if (lane.RecoveryWordIds.Count > 0)
        {
            lane = AdoptConfirmedRecoveryWords(lane, current, heads);
            save(lane);
        }
        int conflicts = heads.Values.Count(versions => versions.Select(version => version.Word).Distinct().Skip(1).Any());
        if (conflicts > 0)
        {
            messages.Add($"{lane.Binding.Name}　同時編集の競合 {conflicts}件。PC間同期の「競合」から選んでください。");
        }
        if (lane.Outbox.Count > 0)
        {
            RequireCompleteSnapshot(lane, reread(current.Id), "送信前に対象辞書が切り替わりました。");
        }
        // Persist each confirmed upload. A lost response retries the same immutable file.
        foreach (var batch in lane.Outbox)
        {
            transport.PushAsync(channel, batch, cancellation).GetAwaiter().GetResult();
            lane = lane with
            {
                Inbox = [.. lane.Inbox, batch],
                Outbox = lane.Outbox.Where(item => item.Id != batch.Id).ToArray(),
                LastCheckedAtUtc = DateTimeOffset.UtcNow
            };
            save(lane);
        }

        var planned = CloudReplica.StageRemote(lane, current, heads, messages);
        if (!SameSeen(planned.Seen, lane.Seen) || planned.Applying.Count > 0)
        {
            save(planned);
        }
        if (planned.Applying.Count > 0)
        {
            save(ApplyRemote(planned, reread(current.Id), apply));
        }
    }

    private static CloudLane CaptureLocalEdits(CloudLane lane, ImeDictionary? dictionary) =>
        lane.Enabled && !lane.NeedsRebase && lane.Applying.Count == 0 &&
        CanUseSnapshot(lane, dictionary)
        ? CloudReplica.Observe(lane, dictionary) : lane;

    private static CloudLane ApplyRemote(CloudLane lane, ImeDictionary current,
        Action<DictionaryId, IReadOnlyList<WordChange>, string> apply)
    {
        RequireCompleteSnapshot(lane, current, "反映先の辞書が切り替わりました。");
        var seen = lane.Seen.ToDictionary(item => item.WordId);
        var actual = current.Words.GroupBy(WordKey.Of).ToDictionary(group => group.Key, group => group.ToArray());
        var remaining = new List<WordChange>();
        foreach (var item in lane.Applying)
        {
            var before = item.Change.Before;
            var after = item.Change.After is { } word ? DictionaryWordFormat.ForWrite(current.Id.Ime, word) : null;
            var next = item.NextSeen with { Native = after };
            var condition = before is null ? [] : actual.GetValueOrDefault(WordKey.Of(before)) ?? [];
            var target = after is null ? [] : actual.GetValueOrDefault(WordKey.Of(after)) ?? [];
            bool sameKey = before is not null && after is not null && WordKey.Of(before) == WordKey.Of(after);
            if (after is null && condition.Length == 0 ||
                after is not null && target.Length == 1 && target[0] == after && (sameKey || condition.Length == 0))
            {
                seen[next.WordId] = next;
                continue;
            }
            bool canApply = before is null ? target.Length == 0 :
                condition.Length == 1 && condition[0] == before && (sameKey || target.Length == 0);
            if (canApply)
            {
                remaining.Add(item.Change with { After = after });
                seen[next.WordId] = next;
            }
        }
        if (remaining.Count > 0)
        {
            apply(current.Id, remaining, current.Identity);
        }
        return lane with { Applying = [], Seen = seen.Values.ToArray() };
    }

    private static bool CanUseSnapshot(CloudLane lane, [NotNullWhen(true)] ImeDictionary? dictionary) =>
        dictionary is { ExcludedEntryCount: 0 } && dictionary.Id == lane.Binding.Dictionary && dictionary.Identity == lane.Identity;

    private static void RequireCompleteSnapshot(CloudLane lane, ImeDictionary dictionary, string identityError)
    {
        if (dictionary.Id != lane.Binding.Dictionary || dictionary.Identity != lane.Identity)
        {
            throw new InvalidOperationException(identityError);
        }
        if (dictionary.ExcludedEntryCount > 0)
        {
            throw new InvalidOperationException(IncompleteDictionaryMessage(dictionary));
        }
    }

    private static string IncompleteDictionaryMessage(ImeDictionary dictionary) =>
        $"読み取れない項目が{dictionary.ExcludedEntryCount}件あるためPC間同期を保留します。Google辞書ツールで該当項目を確認してください。";

    private static bool SameSeen(IReadOnlyList<CloudSeen> first, IReadOnlyList<CloudSeen> second) =>
        first.Count == second.Count && first.Zip(second).All(pair => pair.First.WordId == pair.Second.WordId &&
            pair.First.Native == pair.Second.Native && pair.First.Parents.SequenceEqual(pair.Second.Parents));

    private static CloudConnection MakeConnection(CloudBackend backend, string location, string branch)
    {
        location = location.Trim();
        if (backend == CloudBackend.GitHub)
        {
            location = GitHubLocation.NormalizeRepository(location);
            branch = GitHubLocation.NormalizeBranch(branch);
        }
        else if (backend is CloudBackend.OneDrive or CloudBackend.GoogleDrive)
        {
            if (!Path.IsPathFullyQualified(location) || !Directory.Exists(location))
            {
                throw new ArgumentException("同期クライアントで使っている既存のフォルダーを指定してください。");
            }
            location = Path.TrimEndingDirectorySeparator(Path.GetFullPath(location));
            branch = "";
        }
        else
        {
            throw new ArgumentException("同期サービスを選んでください。");
        }
        var id = Hash($"{backend}\n{location.ToUpperInvariant()}\n{branch}");
        return new CloudConnection(id, backend, location, branch);
    }

    private CloudProfile ReplaceLane(CloudProfile profile, CloudEndpoint endpoint, CloudLane lane) =>
        ReplaceEndpoint(profile, endpoint with { Lanes = endpoint.Lanes.Select(item =>
            item.Binding.Dictionary == lane.Binding.Dictionary && item.Identity == lane.Identity &&
                Channel(item.Binding.Name) == Channel(lane.Binding.Name) ? lane : item).ToArray() });

    private CloudProfile ReplaceEndpoint(CloudProfile profile, CloudEndpoint endpoint) =>
        Persist(profile with { Endpoints = profile.Endpoints.Select(item =>
            item.Connection.Id == endpoint.Connection.Id ? endpoint : item).ToArray() });

    private CloudProfile Read()
    {
        if (!File.Exists(path))
        {
            return CloudProfile.Empty;
        }
        using var stream = File.OpenRead(path);
        return JsonSerializer.Deserialize<CloudProfile>(stream, StateOptions)
            ?? throw new InvalidDataException("PC間同期の設定を読み込めません。");
    }

    private CloudProfile Persist(CloudProfile profile)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        AtomicFile.Write(path, stream => JsonSerializer.Serialize(stream, profile, StateOptions));
        return profile;
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    private static string Channel(string name) => Hash(name.Trim().Normalize().ToUpperInvariant());

    private void ResetStatus()
    {
        nextPoll = 0;
        lastMessages = [];
    }

    private async Task<string?> GetTokenAsync(CloudConnection connection, CancellationToken cancellation)
    {
        if (connection.Backend != CloudBackend.GitHub)
        {
            return null;
        }
        return connection.GitHubAppAccountId is long accountId
            ? await getGitHubAppToken(accountId, cancellation).ConfigureAwait(false)
            : readCredential(connection.Id);
    }

    private static void RunNetwork(Func<Task> operation)
    {
        try
        {
            operation().GetAwaiter().GetResult();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            throw new IOException(DisplayError(error), error);
        }
    }

    private static string DisplayError(Exception error) => error switch
    {
        OperationCanceledException => "PC間同期の通信がタイムアウトしました。",
        HttpRequestException => "PC間同期の通信に失敗しました。接続先とネットワークを確認してください。",
        _ => error.Message
    };
}
