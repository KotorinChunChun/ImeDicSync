using System.IO;
using System.Text.Json;

namespace ImeSync;

internal sealed record CloudJoinChannel(string Name, bool JoinedHere);
internal sealed record CloudJoinChoices(string Destination, IReadOnlyList<CloudJoinChannel> Channels,
    IReadOnlyList<ImeDictionary> Dictionaries);
internal sealed record CloudJoinRequest(string Channel, ImeKind Ime, DictionaryId? Existing, string? NewName,
    bool IncludeExisting);
internal sealed record CloudJoinPreview(string Channel, string Dictionary, int Send, int Receive, int AlreadyShared,
    int RetainedLocally, IReadOnlyList<string> Messages, string Fingerprint);
internal sealed record CloudJoinResult(DictionaryId Dictionary, int Sent, int Received, bool Pending,
    IReadOnlyList<string> Messages);

internal sealed partial class CloudSyncService
{
    private const string JoinCatalog = "catalog";
    private readonly Dictionary<(string Connection, string Channel), long> joinCatalogTimes = [];

    // Catalog records contain only a sync name. Operations and their IDs stay in the existing channel.
    private sealed record JoinCatalogEntry(string Name);

    internal sealed record JoinPlan(string Connection, ICloudStore Transport, CloudLane Lane, string? LocalSnapshot,
        CloudJoinPreview Preview);

    private async Task PublishJoinCatalogAsync(ICloudStore transport, CloudLane lane, CancellationToken ct)
    {
        if (transport is not ICloudMetadataStore metadata)
        {
            return;
        }
        var key = (Read().ActiveId!, Channel(lane.Binding.Name));
        long now = Environment.TickCount64;
        if (joinCatalogTimes.TryGetValue(key, out long last) && now - last < TimeSpan.FromMinutes(15).TotalMilliseconds)
        {
            return;
        }
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new JoinCatalogEntry(lane.Binding.Name), StateOptions);
        await metadata.WriteMetadataAsync(JoinCatalog, key.Item2, bytes, ct).ConfigureAwait(false);
        joinCatalogTimes[key] = now;
    }

    public CloudJoinChoices JoinChoices(IReadOnlyList<ImeDictionary> dictionaries)
    {
        var endpoint = RequireJoinEndpoint();
        var destinations = ReadJoinNetwork(async ct =>
        {
            var (transport, _) = await OpenStoreAsync(endpoint.Connection, CloudFormatUse.Read, ct).ConfigureAwait(false);
            return await ReadJoinCatalogAsync(transport, ct).ConfigureAwait(false);
        });
        var enabled = endpoint.Lanes.Where(lane => lane.Enabled).ToArray();
        var channels = destinations.Select(item => new CloudJoinChannel(item.Value.Name,
            enabled.Any(lane => Channel(lane.Binding.Name) == item.Key)))
            .OrderBy(item => item.Name, StringComparer.CurrentCulture).ToArray();
        var available = dictionaries.Where(item => item.ExcludedEntryCount == 0 &&
            enabled.All(lane => lane.Binding.Dictionary != item.Id)).ToArray();
        return new CloudJoinChoices(endpoint.Connection.Location, channels, available);
    }

    public JoinPlan PlanJoin(CloudJoinRequest request, ImeDictionary? local)
    {
        var endpoint = RequireJoinEndpoint();
        string channel = Channel(request.Channel);
        EnsureJoinAvailable(endpoint, channel, local?.Id, local?.Identity);
        var remote = ReadJoinNetwork(async ct =>
        {
            var (transport, _) = await OpenStoreAsync(endpoint.Connection, CloudFormatUse.Read, ct).ConfigureAwait(false);
            var catalog = await ReadJoinCatalogAsync(transport, ct).ConfigureAwait(false);
            if (!catalog.TryGetValue(channel, out var entry))
            {
                throw new InvalidOperationException("同期先に指定した辞書がありません。一覧を再取得してください。");
            }
            var batches = await transport.PullAsync(channel, new HashSet<Guid>(), ct).ConfigureAwait(false);
            return (Transport: transport, Entry: entry, Batches: batches);
        });

        var dictionary = local ?? new ImeDictionary(new DictionaryId(request.Ime, ""), request.NewName!, []);
        var lane = new CloudLane(new CloudBinding(dictionary.Id, remote.Entry.Name), dictionary.Identity,
            remote.Batches, [], [], [], [], []);
        var heads = CloudReplica.Heads(lane);
        lane = SeedJoinLane(lane, dictionary, heads, request.IncludeExisting);

        var messages = new List<string>();
        int conflicts = heads.Values.Count(versions => versions.Select(version => version.Word).Distinct().Skip(1).Any());
        if (conflicts > 0)
        {
            messages.Add($"同期先の競合 {conflicts}件。参加後に「競合」タブで確認できます。");
        }
        int matched = lane.Seen.Count;
        int retained = dictionary.Words.Count(word => lane.Held.Contains(WordKey.Of(word)));
        lane = CloudReplica.Observe(lane, dictionary);
        lane = CloudReplica.StageRemote(lane, dictionary, CloudReplica.Heads(lane), messages);

        // Keep the confirmed remote revision and the exact local dictionary separate from random operation IDs.
        string? localSnapshot = local is null ? null : JoinSnapshot(local);
        var remoteHeads = heads.Values.SelectMany(operations => operations).OrderBy(operation => operation.Id);
        string remoteSnapshot = Hash(JsonSerializer.Serialize(remoteHeads, StateOptions));
        string fingerprint = Hash(JsonSerializer.Serialize(new
        {
            endpoint.Connection.Id, Channel = channel, request.Ime, request.NewName, request.IncludeExisting,
            Local = localSnapshot, Remote = remoteSnapshot
        }, StateOptions));
        var preview = new CloudJoinPreview(remote.Entry.Name, dictionary.Name,
            lane.Outbox.Sum(batch => batch.Operations.Length), lane.Applying.Count, matched, retained,
            messages.ToArray(), fingerprint);
        return new JoinPlan(endpoint.Connection.Id, remote.Transport, lane, localSnapshot, preview);
    }

    public CloudJoinResult CommitJoin(JoinPlan plan, ImeDictionary dictionary,
        Func<DictionaryId, ImeDictionary> reread, Action<DictionaryId, IReadOnlyList<WordChange>, string> apply)
    {
        var profile = Read();
        var endpoint = profile.Active;
        if (endpoint?.Connection.Id != plan.Connection)
        {
            throw new InvalidOperationException("PC間同期の接続先が変更されました。反映件数を確認し直してください。");
        }
        string channel = Channel(plan.Lane.Binding.Name);
        EnsureJoinAvailable(endpoint, channel, dictionary.Id, dictionary.Identity);
        var current = reread(dictionary.Id);
        if (current.ExcludedEntryCount != 0 || current.Identity != dictionary.Identity ||
            (plan.LocalSnapshot is { } expected ? JoinSnapshot(current) != expected : current.Words.Count != 0))
        {
            throw new InvalidOperationException("辞書の内容が変更されました。反映件数を確認し直してください。");
        }

        var lane = plan.Lane with { Binding = plan.Lane.Binding with { Dictionary = dictionary.Id }, Identity = dictionary.Identity };
        // A previously detached binding can be enrolled again with a fresh, confirmed baseline.
        var remaining = endpoint.Lanes.Where(item => item.Binding.Dictionary != dictionary.Id ||
            item.Identity != dictionary.Identity || Channel(item.Binding.Name) != channel);
        profile = ReplaceEndpoint(profile, endpoint with { Lanes = [.. remaining, lane] });
        ResetStatus();

        int sent = 0;
        int received = 0;
        var messages = plan.Preview.Messages.ToList();
        bool pending = false;
        try
        {
            var additions = lane.Applying;
            if (additions.Count > 0)
            {
                lane = ApplyRemote(lane, current, apply);
                current = reread(dictionary.Id);
                RequireCompleteSnapshot(lane, current, "反映後に対象辞書が切り替わりました。");
                var verified = current.Words.ToHashSet();
                received = additions.Count(item => item.Change.After is { } word && verified.Contains(word));
                if (received != additions.Count)
                {
                    throw new InvalidOperationException("受信した単語の一部を確認できませんでした。次の同期で再確認します。");
                }
                Save(lane);
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            foreach (var batch in lane.Outbox)
            {
                plan.Transport.PushAsync(channel, batch, timeout.Token).GetAwaiter().GetResult();
                lane = lane with
                {
                    Inbox = [.. lane.Inbox, batch],
                    Outbox = lane.Outbox.Where(item => item.Id != batch.Id).ToArray()
                };
                Save(lane);
                sent += batch.Operations.Length;
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            pending = true;
            messages.Add(DisplayError(error));
        }
        return new CloudJoinResult(dictionary.Id, sent, received, pending, messages.ToArray());

        void Save(CloudLane updated) => profile = ReplaceLane(profile, profile.Active!, updated);
    }

    private static CloudLane SeedJoinLane(CloudLane lane, ImeDictionary dictionary,
        IReadOnlyDictionary<Guid, IReadOnlyList<CloudOperation>> heads, bool includeExisting)
    {
        var byNativeKey = new Dictionary<WordKey, HashSet<Guid>>();
        foreach (var (id, versions) in heads)
        {
            foreach (var version in versions)
            {
                if (version.Word is { } word && CloudReplica.TryToNative(word, dictionary.Id.Ime, out var native))
                {
                    var key = WordKey.Of(native!);
                    if (!byNativeKey.TryGetValue(key, out var ids))
                    {
                        byNativeKey.Add(key, ids = []);
                    }
                    ids.Add(id);
                }
            }
        }

        var historicalKeys = new HashSet<WordKey>();
        if (includeExisting)
        {
            foreach (var operation in lane.Inbox.SelectMany(batch => batch.Operations))
            {
                if (operation.Word is { } word && CloudReplica.TryToNative(word, dictionary.Id.Ime, out var oldNative))
                {
                    historicalKeys.Add(WordKey.Of(oldNative!));
                }
            }
        }

        var seen = new List<CloudSeen>();
        var held = new List<WordKey>();
        foreach (var group in dictionary.Words.GroupBy(WordKey.Of))
        {
            var key = group.Key;
            if (group.Distinct().Take(2).Count() != 1)
            {
                held.Add(key);
                continue;
            }
            var local = group.First();
            if (byNativeKey.TryGetValue(key, out var matches))
            {
                if (matches.Count == 1)
                {
                    var id = matches.Single();
                    var versions = heads[id];
                    var values = versions.Select(version => version.Word).Distinct().ToArray();
                    if (values is [{ } word] && CloudReplica.TryToNative(word, dictionary.Id.Ime, out var native) &&
                        local == native)
                    {
                        seen.Add(new CloudSeen(id, local, versions.Select(version => version.Id).ToArray()));
                        continue;
                    }
                }
                held.Add(key);
            }
            else if (!includeExisting || historicalKeys.Contains(key) ||
                heads.ContainsKey(CloudMerge.InitialWordId(CloudReplica.ToCloud(local, dictionary.Id.Ime))))
            {
                // An old local copy must not resurrect a deletion or diverge from a remotely renamed word.
                held.Add(key);
            }
        }
        return lane with { Seen = seen, Held = held };
    }

    private CloudEndpoint RequireJoinEndpoint() =>
        Read().Active ?? throw new InvalidOperationException("先にPC間同期の接続先を選んでください。");

    private static void EnsureJoinAvailable(CloudEndpoint endpoint, string channel, DictionaryId? local, string? identity)
    {
        if (endpoint.Lanes.Any(lane => lane.Enabled && Channel(lane.Binding.Name) == channel))
        {
            throw new InvalidOperationException("この同期辞書には既に参加しています。");
        }
        if (local is not null && endpoint.Lanes.Any(lane => lane.Enabled && lane.Binding.Dictionary == local))
        {
            throw new InvalidOperationException("選んだ辞書はこの接続先で同期中です。別の辞書を選んでください。");
        }
        if (local is not null && endpoint.Lanes.Any(lane => !lane.Enabled && lane.Binding.Dictionary == local &&
            lane.Identity == identity && Channel(lane.Binding.Name) == channel &&
            (lane.Outbox.Count > 0 || lane.Applying.Count > 0 || lane.Edits.Count > 0)))
        {
            throw new InvalidOperationException("以前の同期に未反映の変更があります。同期する辞書タブで既存の設定を再開してください。");
        }
    }

    private static string JoinSnapshot(ImeDictionary dictionary) => Hash(JsonSerializer.Serialize(new
    {
        dictionary.Id, dictionary.Name, dictionary.Identity, dictionary.ExcludedEntryCount,
        Words = dictionary.Words.OrderBy(word => word.Reading, StringComparer.Ordinal)
            .ThenBy(word => word.Surface, StringComparer.Ordinal).ThenBy(word => word.PartOfSpeech)
            .ThenBy(word => word.Comment, StringComparer.Ordinal).ThenBy(word => word.Variant, StringComparer.Ordinal)
    }, StateOptions));

    private static T ReadJoinNetwork<T>(Func<CancellationToken, Task<T>> read)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        try
        {
            return read(timeout.Token).GetAwaiter().GetResult();
        }
        catch (Exception error) when (error is System.Net.Http.HttpRequestException or OperationCanceledException)
        {
            throw new IOException(DisplayError(error), error);
        }
    }

    private static async Task<Dictionary<string, JoinCatalogEntry>> ReadJoinCatalogAsync(ICloudStore transport,
        CancellationToken ct)
    {
        if (transport is not ICloudMetadataStore metadata)
        {
            throw new InvalidOperationException("現在の接続先では同期辞書の一覧を読み込めません。");
        }
        var files = await metadata.ReadMetadataAsync(JoinCatalog, ct).ConfigureAwait(false);
        var result = new Dictionary<string, JoinCatalogEntry>(StringComparer.Ordinal);
        foreach (var (key, bytes) in files)
        {
            try
            {
                var entry = JsonSerializer.Deserialize<JoinCatalogEntry>(bytes, StateOptions);
                if (entry?.Name is { Length: >= 1 and <= 80 } name && !name.Any(char.IsControl) && Channel(name) == key)
                {
                    result[key] = entry;
                }
            }
            catch (JsonException)
            {
                // An unrelated damaged catalog record must not hide other joinable dictionaries.
            }
        }
        return result;
    }
}
