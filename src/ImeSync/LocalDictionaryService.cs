using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace ImeSync;

internal sealed partial class LocalDictionaryService : IDisposable
{
    private readonly Dictionary<ImeKind, IDictionaryProvider> providers;
    private readonly SyncProfileStore store;
    private readonly CloudSyncService cloud;
    private readonly Func<bool> needsGoogleReload;
    private readonly Action reloadGoogle;
    private readonly Action? openGoogleTool;
    private readonly Action? openMicrosoftTool;
    private readonly string operationMutex;
    private readonly BlockingCollection<Action> work = new();
    private readonly Thread worker;

    public LocalDictionaryService(string stateDirectory, IDictionaryProvider microsoft, IDictionaryProvider google,
        Func<bool> needsGoogleReload, Action reloadGoogle, Action? openGoogleTool = null,
        CloudSyncService? cloudSync = null, Action? openMicrosoftTool = null)
    {
        providers = new[] { microsoft, google }.ToDictionary(provider => provider.Kind);
        store = new SyncProfileStore(stateDirectory);
        recovery = new SettingsRecoveryStore(stateDirectory);
        backups = new DictionaryBackupStore(stateDirectory);
        preferences = new UserPreferencesStore(stateDirectory);
        cloud = cloudSync ?? new CloudSyncService(stateDirectory);
        this.needsGoogleReload = needsGoogleReload;
        this.reloadGoogle = reloadGoogle;
        this.openGoogleTool = openGoogleTool;
        this.openMicrosoftTool = openMicrosoftTool;
        var normalizedDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stateDirectory)).ToUpperInvariant();
        operationMutex = @"Local\ImeSync.Operations." +
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedDirectory)));
        worker = new Thread(ProcessWork) { Name = "ImeDicSync IME", IsBackground = true };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
    }

    public Task<LocalDictionaryState> RefreshAsync() => Run(() =>
    {
        var view = ReadDictionaries();
        var profile = store.Read();
        if (profile.Pending is not null || profile.DictionaryOperation is not null)
        {
            view.Messages.Add("同期の途中です。「今すぐ同期」で再試行できます。");
        }
        if (needsGoogleReload())
        {
            view.Messages.Add("Google日本語入力の変換への反映を待っています。");
        }
        return ToState(view, profile);
    });

    public Task<LocalDictionaryState> SyncAsync() => Run(() => SyncWithCloud(force: true));

    public Task<LocalDictionaryState> SyncLocalAsync() => Run(() => Synchronize(store.Read()));

    public Task<LocalDictionaryState> AutoSyncAsync() => Run(() => SyncWithCloud(force: false));

    public Task<CloudSettingsView> GetCloudStateAsync() => Run(CloudState);

    public Task<CloudEncryptionStatus> GetCloudEncryptionAsync() => Run(cloud.EncryptionStatus);

    public Task<CloudEncryptionStatus> EnableCloudEncryptionAsync(string passphrase) => Run(() =>
    {
        cloud.EnableEncryption(passphrase);
        return cloud.EncryptionStatus();
    });

    public Task<CloudEncryptionStatus> UnlockCloudEncryptionAsync(string passphrase) => Run(() =>
    {
        cloud.UnlockEncryption(passphrase);
        return cloud.EncryptionStatus();
    });

    public Task<WordSyncStatus> GetWordSyncStatusAsync(DictionaryId id, DictionaryWord word) => Run(() =>
    {
        var profile = store.Read();
        var native = DictionaryWordFormat.ForWrite(id.Ime, word);
        var status = cloud.WordStatus(id, native, ToState(ReadDictionaries(), profile), profile);
        try
        {
            var aliases = preferences.Read().DeviceAliases;
            status = status with { Stages = status.Stages.Select(stage => stage.DeviceId is { } device
                ? stage with { DeviceAlias = aliases.GetValueOrDefault(device) } : stage).ToArray() };
        }
        catch (Exception error) when (error is System.IO.IOException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            status = status with { Messages = [.. status.Messages, "PCの表示名を読み込めませんでした。"] };
        }
        if (id.Ime != ImeKind.Microsoft || providers[ImeKind.Microsoft] is not MicrosoftDictionaryProvider microsoft)
        {
            return status;
        }
        // Only the Microsoft side has a separate conversion dictionary that the app writes for candidates.
        try
        {
            var stage = new WordSyncStage(null, "candidate", null, ImeKind.Microsoft,
                "candidate-" + microsoft.CandidateRegistration(native), DateTimeOffset.UtcNow);
            return status with
            {
                Stages = [.. status.Stages, stage],
                Messages = [.. status.Messages, "変換候補に出るかどうかと順位はIMEの学習で変わります。実際の候補は変換して確認してください。"]
            };
        }
        catch (Exception error) when (error is IOException or InvalidDataException or System.Runtime.InteropServices.COMException)
        {
            return status with { Messages = [.. status.Messages, $"変換候補用の登録状態を確認できませんでした。{error.Message}"] };
        }
    });

    public Task<CloudSettingsView> SaveCloudConnectionAsync(CloudBackend kind, string location, string branch, string? token) =>
        Run(() =>
        {
            cloud.SaveConnection(kind, location, branch, token, ReadDictionaries().Dictionaries);
            return CloudState();
        });

    public Task<CloudSettingsView> ConnectGitHubAppAsync(GitHubRepositoryChoice repository, long accountId) => Run(() =>
    {
        cloud.SaveGitHubAppConnection(repository, accountId, ReadDictionaries().Dictionaries);
        return CloudState();
    });

    public Task<CloudSettingsView> ActivateCloudConnectionAsync(string? id) => Run(() =>
    {
        cloud.Activate(id, ReadDictionaries().Dictionaries);
        return CloudState();
    });

    public Task<CloudSettingsView> PauseCloudAsync() => Run(() =>
    {
        cloud.Pause(ReadDictionaries().Dictionaries);
        return CloudState();
    });

    public Task<CloudResumePreview> PreviewResumeCloudAsync() => Run(() => cloud.PreviewResume(ReadDictionaries().Dictionaries));

    public Task<CloudSettingsView> ResumeCloudAsync(bool includeChanges, string? fingerprint = null) => Run(() =>
    {
        cloud.Resume(ReadDictionaries().Dictionaries, includeChanges, fingerprint);
        return CloudState();
    });

    public Task<CloudSettingsView> SetCloudBindingAsync(DictionaryId dictionary, string? name, bool includeExisting) => Run(() =>
    {
        var model = ReadDictionaries().Dictionaries.SingleOrDefault(item => item.Id == dictionary);
        cloud.Bind(dictionary, model, name, includeExisting,
            changing => SaveDictionaryBackups(DictionaryBackupReason.SharingChanged, [changing]));
        return CloudState();
    });

    public Task<CloudSettingsView> ResolveCloudConflictAsync(string channel, Guid wordId, Guid operation) => Run(() =>
    {
        cloud.Resolve(channel, wordId, operation);
        SyncWithCloud(force: true);
        return CloudState();
    });

    private CloudSettingsView CloudState()
    {
        var view = ReadDictionaries();
        var settings = cloud.State(view.Dictionaries);
        return settings with { Messages = [.. settings.Messages, .. view.Messages] };
    }

    private LocalDictionaryState SyncWithCloud(bool force)
    {
        var first = Synchronize(store.Read());
        var interrupted = store.Read().Pending?.Updates.Select(update => update.Id).ToHashSet() ?? [];
        bool applied = false;
        LocalDictionaryState? finalRead = null;
        IReadOnlyList<string> messages;
        try
        {
            messages = cloud.Synchronize(first.Dictionaries.Where(dictionary => !interrupted.Contains(dictionary.Id)).ToArray(),
                id => providers[id.Ime].Read().SingleOrDefault(dictionary => dictionary.Id == id)
                    ?? throw new InvalidOperationException("反映先の辞書を読み込めません。"),
                (id, changes, identity) =>
                {
                    applied = true;
                    providers[id.Ime].Apply(id, changes, identity);
                }, force, (transport, endpoint, cancellation) =>
                {
                    var profile = store.Read();
                    finalRead = applied ? Synchronize(profile) : ToState(ReadDictionaries(), profile);
                    cloud.PublishWordReceipts(transport, endpoint, finalRead, store.Read(), cancellation);
                });
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            messages = [$"PC間同期　{error.Message}"];
        }
        var state = finalRead ?? (applied ? Synchronize(store.Read()) : first);
        var checkpointMessage = CheckpointSettings();
        if (checkpointMessage is not null) messages = [.. messages, checkpointMessage];
        return state with { Messages = first.Messages.Concat(state.Messages).Concat(messages).Distinct().ToArray() };
    }

    /// <summary>Null when the Google provider is not the product one (isolated checks).</summary>
    public Task<GoogleToolState?> GetGoogleToolStateAsync() =>
        Run(() => (providers[ImeKind.Google] as GoogleDictionaryProvider)?.GetToolState());

    public Task<GoogleToolState> ApproveGoogleVersionAsync(string version) => Run(() =>
        (providers[ImeKind.Google] as GoogleDictionaryProvider ??
            throw new InvalidOperationException("Google日本語入力の辞書を利用できません。")).ApproveInstalledVersion(version));

    public Task OpenGoogleToolAsync() => Run(() =>
    {
        openGoogleTool?.Invoke();
        return true;
    });

    public Task OpenMicrosoftToolAsync() => Run(() =>
    {
        var open = openMicrosoftTool ?? throw new InvalidOperationException("Microsoft IMEの辞書ツールを利用できません。");
        open();
        return true;
    });

    public Task<IReadOnlyList<PartOfSpeech>> GetPartsOfSpeechAsync(ImeKind ime) =>
        Run(() => providers[ime].GetPartsOfSpeech());

    public Task<LocalDictionaryState> EditAsync(DictionaryId id, WordChange change, string? expectedIdentity = null) => Run(() =>
    {
        if (change.After is { } after)
        {
            change = change with { After = DictionaryWordFormat.ForWrite(id.Ime, after) };
        }
        var profile = store.Read();
        EnsureWordEditAllowed(profile, id);
        var view = ReadDictionaries();
        var model = RequireModel(view, id);
        RequireCompleteDictionary(model);
        if (expectedIdentity is not null && model.Identity != expectedIdentity)
        {
            throw new InvalidOperationException("ユーザー辞書が切り替わりました。辞書を再読み込みしてください。");
        }
        SaveDictionaryBackups(DictionaryBackupReason.WordEdit, [model]);
        return ApplyWordEdits(profile, view, model, [change], explicitUserEdit: true);
    });

    private static void EnsureWordEditAllowed(SyncProfile profile, DictionaryId id)
    {
        if (profile.DictionaryOperation is not null)
        {
            throw new InvalidOperationException("辞書の作成または削除が途中です。先に同期を再実行してください。");
        }
        if (profile.Pending?.Updates.Any(update => update.Id == id) == true)
        {
            throw new InvalidOperationException("この辞書には反映待ちの変更があります。「今すぐ同期」で再試行してください。");
        }
    }

    private LocalDictionaryState ApplyWordEdits(SyncProfile profile, DictionaryView view, ImeDictionary model,
        IReadOnlyList<WordChange> changes, bool explicitUserEdit = false)
    {
        var id = model.Id;
        var words = model.Words.ToList();
        foreach (var change in changes)
        {
            ValidateChange(id, change);
            if (!ModelChange(words, change))
            {
                throw new InvalidOperationException("対象語が変更されています。辞書を再読み込みしてください。");
            }
        }
        var withHint = profile;
        foreach (var change in changes)
        {
            cloud.NoteEdit(model, change);
            withHint = RecordEditHint(withHint, model, change);
        }
        var explicitDeletes = explicitUserEdit && id.Ime == ImeKind.Microsoft
            ? changes.Where(change => change is { Before: not null, After: null })
                .Select(change => (id, WordKey.Of(change.Before!))).ToHashSet()
            : null;
        if (profile.Pending is not null || IsUnavailableForLocalSync(id, view, profile.Links))
        {
            if (!ReferenceEquals(withHint, profile))
            {
                store.Write(withHint);
            }
            providers[id.Ime].Apply(id, changes, model.Identity);
            return Synchronize(withHint);
        }

        profile = withHint;
        view.Dictionaries[view.Dictionaries.IndexOf(model)] = model with { Words = words };
        var plan = new LocalSyncPlan(profile, view.Dictionaries, explicitMicrosoftDeletions: explicitDeletes);
        foreach (var change in changes)
        {
            NoteMirroredEdit(profile, view, id, change, plan.Batch);
        }
        var direct = new DictionaryUpdate(id, model.Identity, changes);
        var pending = plan.Batch with { Updates = [direct, .. plan.Batch.Updates] };
        profile = profile with { Pending = pending };
        store.Write(profile);
        return Synchronize(profile);
    }

    public Task<LocalDictionaryState> ResolveLocalConflictAsync(string id, ImeKind keep) => Run(() =>
    {
        if (!Enum.IsDefined(keep))
        {
            throw new ArgumentException("残す側のIMEを指定してください。", nameof(keep));
        }
        var profile = ReadSettledProfile();
        var view = ReadDictionaries();
        var conflict = new LocalSyncPlan(profile, view.Dictionaries).Conflicts.SingleOrDefault(item => item.Id == id)
            ?? throw new InvalidOperationException("競合の内容が変わりました。最新の一覧を確認してください。");
        var link = profile.Links.Single(item => item.Link == conflict.Link);
        bool keepGoogle = keep == ImeKind.Google;
        var source = RequireModel(view, keepGoogle ? link.Link.Google : link.Link.Microsoft);
        var target = RequireModel(view, keepGoogle ? link.Link.Microsoft : link.Link.Google);
        var selected = keepGoogle ? conflict.Google : conflict.Microsoft;
        var current = keepGoogle ? conflict.Microsoft : conflict.Google;
        DictionaryWord? desired = null;
        if (selected is not null)
        {
            if (!LocalSyncPlan.TryConvert(selected, target.Id.Ime, out var projected))
            {
                throw new InvalidOperationException("選んだ語は相手のIMEに登録できません。よみ・品詞・属性を確認してください。");
            }
            desired = keepGoogle
                ? LocalSyncPlan.PreserveReadingWhenUnchanged(projected, selected, conflict.Original.Google, conflict.Original.Microsoft)
                : LocalSyncPlan.PreserveReadingWhenUnchanged(projected, selected, conflict.Original.Microsoft, conflict.Original.Google);
        }

        bool anotherOwner = keepGoogle && profile.Links.Any(other => other.Link != link.Link &&
            other.Link.Microsoft == link.Link.Microsoft && other.MicrosoftIdentity == link.MicrosoftIdentity &&
            other.Pairs.Any(pair => WordKey.Of(pair.Microsoft) == WordKey.Of(conflict.Original.Microsoft)));
        if (anotherOwner && current != desired)
        {
            if (current is not null && desired is not null && WordKey.Of(current) == WordKey.Of(desired))
            {
                throw new InvalidOperationException("同じMicrosoft語を使う別の同期辞書があるため、この内容に上書きできません。");
            }
            current = null;
        }

        var delta = PlanLocalDecision(target, current, desired);
        var pairs = link.Pairs.Where(pair => pair != conflict.Original).ToList();
        if (selected is not null && desired is not null)
        {
            pairs.Add(keepGoogle ? new WordPair(selected, desired) : new WordPair(desired, selected));
        }
        return CommitLocalDecision(profile, link with { Pairs = pairs }, source, target, delta);
    });

    public Task<LocalDictionaryState> RouteLocalWordAsync(string id, DictionaryId google) => Run(() =>
    {
        var profile = ReadSettledProfile();
        var view = ReadDictionaries();
        var item = new LocalSyncPlan(profile, view.Dictionaries).UnassignedWords.SingleOrDefault(word => word.Id == id)
            ?? throw new InvalidOperationException("保留中の語が変わりました。最新の一覧を確認してください。");
        if (!item.GoogleDestinations.Contains(google))
        {
            throw new ArgumentException("読み取り可能な同期先のGoogle辞書を選んでください。", nameof(google));
        }
        if (!LocalSyncPlan.TryConvert(item.Word, ImeKind.Google, out var desired))
        {
            throw new InvalidOperationException("この語はGoogle日本語入力に登録できません。品詞・属性を確認してください。");
        }

        var link = profile.Links.Single(entry => entry.Link == new DictionaryLink(google, item.Microsoft));
        var source = RequireModel(view, item.Microsoft);
        var target = RequireModel(view, google);
        var delta = PlanLocalDecision(target, null, desired);
        return CommitLocalDecision(profile, link with { Pairs = [.. link.Pairs, new WordPair(desired, item.Word)] },
            source, target, delta);
    });

    public Task<LocalDictionaryState> SetDefaultLocalDestinationAsync(DictionaryId microsoft, DictionaryId? google) => Run(() =>
    {
        var profile = ReadSettledProfile();
        if (microsoft.Ime != ImeKind.Microsoft || (google is not null &&
            !profile.Links.Any(item => item.Link == new DictionaryLink(google, microsoft))))
        {
            throw new ArgumentException("Microsoft辞書の同期先から、既定のGoogle辞書を選んでください。");
        }

        var defaults = profile.DefaultGoogleDestinations.Where(item => item.Microsoft != microsoft).ToList();
        if (google is not null)
        {
            defaults.Add(new LocalDestination(microsoft, google));
        }
        profile = profile with { DefaultGoogleDestinations = defaults };
        store.Write(profile);
        return Synchronize(profile);
    });

    private static WordChange? PlanLocalDecision(ImeDictionary target, DictionaryWord? current, DictionaryWord? desired)
    {
        if (desired is not null)
        {
            var key = WordKey.Of(desired);
            var matches = target.Words.Where(word => WordKey.Of(word) == key && word != current).ToArray();
            if (matches.Length > 0)
            {
                if (matches.Length != 1 || matches[0] != desired)
                {
                    throw new InvalidOperationException("相手の辞書に同じよみ・表記・品詞で内容が異なる語があります。");
                }
                return current is null ? null : new WordChange(current, null);
            }
        }
        return current == desired ? null : new WordChange(current, desired);
    }

    private LocalDictionaryState CommitLocalDecision(SyncProfile profile, LinkState replacement,
        ImeDictionary source, ImeDictionary target, WordChange? delta)
    {
        var guards = new List<LocalDecisionGuard> { Guard(source) };
        if (delta is null)
        {
            guards.Add(Guard(target));
        }
        var pending = new PendingSync(delta is null ? [] : [new DictionaryUpdate(target.Id, target.Identity, [delta])],
            profile.Links.Select(link => link.Link == replacement.Link ? replacement : link).ToArray(), profile.Retained)
        {
            DecisionGuards = guards
        };
        profile = profile with { Pending = pending };
        store.Write(profile);
        return Synchronize(profile);
    }

    private static LocalDecisionGuard Guard(ImeDictionary model) =>
        new(model.Id, model.Identity, LocalSyncPlan.DecisionId(model.Words
            .OrderBy(word => word.Reading, StringComparer.Ordinal)
            .ThenBy(word => word.Surface, StringComparer.Ordinal)
            .ThenBy(word => word.PartOfSpeech)
            .ThenBy(word => word.Comment, StringComparer.Ordinal)
            .ThenBy(word => word.Variant, StringComparer.Ordinal)));

    private static SyncProfile RecordEditHint(SyncProfile profile, ImeDictionary model, WordChange change)
    {
        if (change.Before is not { } before)
        {
            return profile;
        }
        var oldKey = WordKey.Of(before);
        var hints = profile.EditHints.ToList();
        var existing = hints.SingleOrDefault(hint => hint.Id == model.Id && hint.Identity == model.Identity &&
            (WordKey.Of(hint.Original) == oldKey || WordKey.Of(hint.After) == oldKey));
        if (existing is not null)
        {
            hints.Remove(existing);
        }
        if (change.After is { } after && (existing is not null || profile.Links.Any(link =>
            link.Link.Google == model.Id && link.GoogleIdentity == model.Identity &&
                link.Pairs.Any(pair => WordKey.Of(pair.Google) == oldKey) ||
            link.Link.Microsoft == model.Id && link.MicrosoftIdentity == model.Identity &&
                link.Pairs.Any(pair => WordKey.Of(pair.Microsoft) == oldKey))))
        {
            var original = existing?.Original ?? before;
            if (WordKey.Of(original) != WordKey.Of(after))
            {
                hints.Add(new LocalEditHint(model.Id, model.Identity, original, after));
            }
        }
        return hints.SequenceEqual(profile.EditHints) ? profile : profile with { EditHints = hints };
    }

    private static SyncProfile PruneLocalDecisions(SyncProfile profile)
    {
        var links = profile.Links.Select(item => new LocalDestination(item.Link.Microsoft, item.Link.Google)).ToHashSet();
        var defaults = profile.DefaultGoogleDestinations.Where(links.Contains).ToArray();
        if (profile.EditHints.Count == 0 && defaults.Length == profile.DefaultGoogleDestinations.Count)
        {
            return profile;
        }
        var paired = profile.Links.SelectMany(link => link.Pairs.SelectMany(pair => new[]
        {
            (link.Link.Google, link.GoogleIdentity, WordKey.Of(pair.Google)),
            (link.Link.Microsoft, link.MicrosoftIdentity, WordKey.Of(pair.Microsoft))
        })).ToHashSet();
        var hints = profile.EditHints.Where(hint => paired.Contains((hint.Id, hint.Identity, WordKey.Of(hint.Original)))).ToArray();
        return defaults.Length == profile.DefaultGoogleDestinations.Count && hints.Length == profile.EditHints.Count ? profile :
            profile with { DefaultGoogleDestinations = defaults, EditHints = hints };
    }

    private void NoteMirroredEdit(SyncProfile profile, DictionaryView view, DictionaryId source, WordChange original,
        PendingSync localPlan)
    {
        if (original is not { Before: { } before, After: { } after } || WordKey.Of(before) == WordKey.Of(after))
        {
            return;
        }
        var canonical = CloudReplica.ToCloud(after, source.Ime) with
        {
            Reading = DictionaryWordFormat.ForWrite(ImeKind.Microsoft, after).Reading
        };
        foreach (var link in profile.Links.Where(item => item.Link.Google == source || item.Link.Microsoft == source))
        {
            bool fromGoogle = link.Link.Google == source;
            var pair = link.Pairs.SingleOrDefault(item => (fromGoogle ? item.Google : item.Microsoft) == before);
            var targetId = fromGoogle ? link.Link.Microsoft : link.Link.Google;
            var target = view.Dictionaries.SingleOrDefault(dictionary => dictionary.Id == targetId);
            if (pair is null || target is null)
            {
                continue;
            }
            var previous = fromGoogle ? pair.Microsoft : pair.Google;
            var edits = localPlan.Updates.Where(update => update.Id == targetId).SelectMany(update => update.Changes).ToArray();
            var replacement = edits.FirstOrDefault(item => item.Before == previous && item.After is not null);
            if (replacement is null && edits.Any(item => item.Before == previous && item.After is null))
            {
                replacement = edits.FirstOrDefault(item => item.Before is null && item.After is { } word &&
                    (CloudReplica.ToCloud(word, targetId.Ime) with
                    {
                        Reading = DictionaryWordFormat.ForWrite(ImeKind.Microsoft, word).Reading
                    }) == canonical);
            }
            if (replacement?.After is { } next)
            {
                cloud.NoteEdit(target, new WordChange(previous, next));
            }
        }
    }


    public Task<LinkPreview> PreviewLinkAsync(DictionaryId google, DictionaryId microsoft, bool includeExisting = true) =>
        Run(() => PreviewSelection(new(google, microsoft, null, null, includeExisting)));

    public Task<LocalDictionaryState> SetLinkAsync(DictionaryId google, DictionaryId? microsoft, bool includeExisting = true) => Run(() =>
    {
        if (microsoft is not null)
        {
            return SaveSelection(new(google, microsoft, null, null, includeExisting));
        }
        shareConfirmation = null;
        var profile = ReadSettledProfile();
        var view = ReadDictionaries();
        var updated = ChangeLink(profile, view, google, null, false);
        SaveUnlinkBackups(profile, view, google);
        store.Write(updated);
        return Synchronize(updated);
    });


    private static SyncProfile ChangeLink(SyncProfile profile, DictionaryView view, DictionaryId google,
        DictionaryId? microsoft, bool includeExisting)
    {
        if (google.Ime != ImeKind.Google || microsoft?.Ime == ImeKind.Google)
        {
            throw new ArgumentException("Google日本語入力とMicrosoft IMEの辞書を指定してください。");
        }

        var links = profile.Links.Where(item => item.Link.Google != google).ToList();
        var retained = profile.Retained.ToList();
        var prior = profile.Links.SingleOrDefault(item => item.Link.Google == google);
        if (prior is not null)
        {
            retained.AddRange(prior.Pairs.Select(pair =>
                new RetainedWord(prior.Link, prior.MicrosoftIdentity, WordKey.Of(pair.Microsoft))));
        }
        if (microsoft is not null)
        {
            var link = new DictionaryLink(google, microsoft);
            var googleModel = RequireModel(view, google);
            RequireCompleteDictionary(googleModel);
            var microsoftModel = RequireModel(view, microsoft);
            if (includeExisting)
            {
                retained.RemoveAll(item => item.PreviousLink == link && item.MicrosoftIdentity == microsoftModel.Identity);
            }
            links.Add(new LinkState(link, googleModel.Identity, microsoftModel.Identity, [],
                includeExisting ? [] : googleModel.Words.Select(WordKey.Of).Distinct().ToArray(),
                includeExisting ? [] : microsoftModel.Words.Select(WordKey.Of).Distinct().ToArray()));
        }
        return profile with { Links = links, Retained = retained.Distinct().ToArray(), Pending = null };
    }

    private static ImeDictionary RequireModel(DictionaryView view, DictionaryId id)
        => view.Dictionaries.SingleOrDefault(dictionary => dictionary.Id == id)
            ?? throw new InvalidOperationException("指定の辞書を読み込めません。辞書を再読み込みしてください。");

    private static void RequireCompleteDictionary(ImeDictionary dictionary)
    {
        if (dictionary.ExcludedEntryCount > 0)
            throw new InvalidOperationException("よみまたは表記が空の登録項目があるため、この辞書は変更できません。");
    }

    private static bool IsUnavailableForLocalSync(DictionaryId id, DictionaryView view, IEnumerable<LinkState> links)
    {
        bool CanRead(DictionaryId dictionary, string? identity = null) => view.Dictionaries.Any(model =>
            model.Id == dictionary && model.ExcludedEntryCount == 0 && (identity is null || model.Identity == identity));

        return !CanRead(id) || links.Any(link => (link.Link.Google == id || link.Link.Microsoft == id) &&
            (!CanRead(link.Link.Google, link.GoogleIdentity) || !CanRead(link.Link.Microsoft, link.MicrosoftIdentity)));
    }

    private SyncProfile ReadSettledProfile()
    {
        var profile = store.Read();
        if (profile.Pending is not null || profile.DictionaryOperation is not null)
        {
            throw new InvalidOperationException("同期の途中です。先に「今すぐ同期」で反映してください。");
        }
        return profile;
    }

    private readonly Dictionary<DictionaryId, DateTimeOffset> localSyncConfirmed = new();

    private LocalDictionaryState Synchronize(SyncProfile profile)
    {
        if (profile.DictionaryOperation is not null)
        {
            try
            {
                profile = ApplyDictionaryOperation(profile);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                var current = ReadDictionaries();
                // A verified stale operation may already have been cancelled in the journal.
                var saved = store.Read();
                current.Messages.Add(saved.DictionaryOperation is null ? error.Message : $"辞書の作成・削除を保留　{error.Message}");
                return ToState(current, saved);
            }
        }
        var view = ReadDictionaries();
        var messages = new List<string>(view.Messages);
        RecordObservation(view, messages);
        var observedView = view;
        if (profile.Pending is not null || profile.Links.Count > 0 || profile.Retained.Count > 0)
        {
            try
            {
                if (profile.Pending is not null)
                {
                    var links = profile.Links.Concat(profile.Pending.NextLinks);
                    if (profile.Pending.Updates.Any(update => IsUnavailableForLocalSync(update.Id, view, links)))
                        throw new InvalidOperationException("同期辞書の読み取り結果を確認できないため、反映待ちの変更を保留しました。");

                    var pending = NormalizePendingWrites(profile.Pending);
                    if (!ReferenceEquals(pending, profile.Pending))
                    {
                        profile = profile with { Pending = pending };
                        store.Write(profile);
                    }
                    var guardModels = pending.DecisionGuards.Select(guard => RequireModel(view, guard.Id)).ToArray();
                    if (guardModels.Any(model => model.ExcludedEntryCount > 0))
                    {
                        throw new InvalidOperationException("保留中の語がある辞書を読み直してから、選択内容を反映します。");
                    }
                    bool sourceChanged = !pending.DecisionGuards.SequenceEqual(guardModels.Select(Guard));
                    if (pending.ReplanOnRetry || IsStale(pending, view) || sourceChanged)
                    {
                        if ((pending.ReplanOnRetry || sourceChanged) && WasPendingApplied(pending, view))
                        {
                            // The destination can already contain the saved change even though
                            // its provider reported a read-back failure. Replan from that version.
                            profile = profile with { Links = pending.NextLinks, Retained = pending.NextRetained };
                        }
                        profile = profile with { Pending = null };
                        store.Write(profile);
                        messages.Add("反映待ちの変更を現在の辞書で再計算しました。");
                    }
                    else
                    {
                        profile = ApplyPending(profile, pending, view);
                        view = ReadDictionaries();
                    }
                }
                var plan = new LocalSyncPlan(profile, view.Dictionaries);
                messages.AddRange(plan.Messages);
                if (plan.Batch.Updates.Count > 0 || HasChanged(profile, plan.Batch))
                {
                    var pending = plan.Batch with { ReplanOnRetry = true };
                    if (plan.Batch.Updates.Count > 0)
                    {
                        profile = profile with { Pending = pending };
                        store.Write(profile);
                    }
                    profile = ApplyPending(profile, pending, view);
                    view = ReadDictionaries();
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                messages.Add($"同期保留　{error.Message}");
                view = ReadDictionaries();
            }
        }
        if (providers[ImeKind.Microsoft] is IDictionaryProjectionProvider projection)
        {
            try
            {
                if (!projection.SynchronizeDictionaryProjection(profile.Links, view.Dictionaries, profile.PreservedCandidates))
                {
                    messages.Add("同期中の追加辞書を確認できないため、Microsoft IMEの変換候補の削除・置き換えを保留しました。");
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                messages.Add($"Microsoft IMEの変換への反映待ち　{error.Message}");
            }
        }
        ProcessGoogleReload(messages);
        if (profile.Pending is null)
        {
            var pruned = PruneLocalDecisions(profile);
            if (!ReferenceEquals(profile, pruned))
            {
                store.Write(pruned);
                profile = pruned;
            }
        }
        if (!ReferenceEquals(observedView, view)) RecordObservation(view, messages);
        view.Messages.AddRange(messages);
        var snapshot = ToState(view, profile);
        if (snapshot.Messages.Count > 0) return snapshot;
        var now = DateTimeOffset.UtcNow;
        foreach (var (id, progress) in snapshot.LocalProgress)
            if (progress.Status == "差分なし") localSyncConfirmed[id] = now;
        return snapshot with { LocalProgress = snapshot.LocalProgress.ToDictionary(entry => entry.Key,
            entry => entry.Value with { CheckedAt = localSyncConfirmed.TryGetValue(entry.Key, out var at) ? at : null }) };
    }

    private SyncProfile ApplyPending(SyncProfile profile, PendingSync pending, DictionaryView view)
    {
        foreach (var update in pending.Updates)
        {
            var model = RequireModel(view, update.Id);
            if (model.Identity != update.Identity)
            {
                throw new InvalidOperationException("同期の途中でユーザー辞書が切り替わりました。");
            }
        }
        foreach (var update in pending.Updates)
        {
            providers[update.Id.Ime].Apply(update.Id, update.Changes, update.Identity);
        }
        profile = profile with { Links = pending.NextLinks, Retained = pending.NextRetained, Pending = null };
        store.Write(profile);
        return profile;
    }

    private static PendingSync NormalizePendingWrites(PendingSync pending)
    {
        // A v0.2611.3 batch may have persisted the requested reading as its expected saved value.
        // Update the affected Microsoft outputs and the matching pair values before replaying it.
        var replacements = new Dictionary<(DictionaryId Id, DictionaryWord Word), DictionaryWord>();
        var updates = new List<DictionaryUpdate>(pending.Updates.Count);
        foreach (var update in pending.Updates)
        {
            if (update.Id.Ime != ImeKind.Microsoft)
            {
                updates.Add(update);
                continue;
            }
            var changes = new List<WordChange>(update.Changes.Count);
            foreach (var change in update.Changes)
            {
                var before = change.Before is { } prior
                    ? replacements.GetValueOrDefault((update.Id, prior), prior) : null;
                var after = change.After is { } next ? DictionaryWordFormat.ForWrite(update.Id.Ime, next) : null;
                if (change.After is { } original && after is not null && after != original)
                {
                    replacements[(update.Id, original)] = after;
                }
                changes.Add(new WordChange(before, after));
            }
            updates.Add(update with { Changes = changes });
        }
        if (replacements.Count == 0)
        {
            return pending;
        }
        var links = pending.NextLinks.Select(link => link with
        {
            Pairs = link.Pairs.Select(pair => pair with
            {
                Microsoft = replacements.GetValueOrDefault((link.Link.Microsoft, pair.Microsoft), pair.Microsoft)
            }).ToArray()
        }).ToArray();
        return pending with { Updates = updates, NextLinks = links };
    }

    private static bool WasPendingApplied(PendingSync pending, DictionaryView view) =>
        pending.Updates.Count > 0 && pending.Updates.All(update =>
        {
            var model = RequireModel(view, update.Id);
            if (model.Identity != update.Identity)
            {
                return false;
            }

            var words = model.Words.ToLookup(WordKey.Of);
            return update.Changes.All(change =>
                (change.After is null || words[WordKey.Of(change.After)].SequenceEqual([change.After])) &&
                (change.Before is null || !words.Contains(WordKey.Of(change.Before)) ||
                    (change.After is not null && WordKey.Of(change.Before) == WordKey.Of(change.After))));
        });

    private static bool IsStale(PendingSync pending, DictionaryView view)
    {
        foreach (var group in pending.Updates.GroupBy(update => update.Id))
        {
            var model = RequireModel(view, group.Key);
            if (group.Any(update => update.Identity != model.Identity))
            {
                return true;
            }
            var words = model.Words.ToList();
            if (group.SelectMany(update => update.Changes).Any(change => !ModelChange(words, change)))
            {
                return true;
            }
        }
        return false;
    }

    private static bool ModelChange(List<DictionaryWord> words, WordChange change)
    {
        var before = change.Before;
        var after = change.After;
        var key = WordKey.Of((before ?? after)!);
        int beforeIndex = before is null ? -1 : words.IndexOf(before);
        if (after is not null && words.Contains(after) && (beforeIndex < 0 || after == before))
        {
            return true;
        }
        if (beforeIndex < 0)
        {
            if (words.Any(word => WordKey.Of(word) == key))
            {
                return false;
            }
            if (after is null)
            {
                return true;
            }
            if (before is not null)
            {
                return false;
            }
            words.Add(after);
            return true;
        }
        if (after is null)
        {
            words.RemoveAt(beforeIndex);
        }
        else
        {
            words[beforeIndex] = after;
        }
        return true;
    }

    private static bool HasChanged(SyncProfile current, PendingSync plan)
    {
        if (current.Links.Count != plan.NextLinks.Count || !current.Retained.SequenceEqual(plan.NextRetained))
        {
            return true;
        }
        return current.Links.Zip(plan.NextLinks).Any(pair =>
            pair.First.Link != pair.Second.Link ||
            !pair.First.Pairs.SequenceEqual(pair.Second.Pairs) ||
            !pair.First.HeldGoogle.SequenceEqual(pair.Second.HeldGoogle) ||
            !pair.First.HeldMicrosoft.SequenceEqual(pair.Second.HeldMicrosoft));
    }

    private DictionaryView ReadDictionaries(byte[]? recoveryCatalog = null)
    {
        var view = new DictionaryView([], []);
        foreach (var provider in providers.Values)
        {
            string ime = provider.Kind == ImeKind.Google ? "Google日本語入力" : "Microsoft IME";
            try
            {
                if (provider is IDictionarySnapshotProvider snapshotProvider)
                {
                    var snapshot = recoveryCatalog is not null && provider is MicrosoftDictionaryProvider microsoft
                        ? microsoft.ReadSnapshotWithCatalog(recoveryCatalog) : snapshotProvider.ReadSnapshot();
                    view.Dictionaries.AddRange(snapshot.Dictionaries);
                    view.ReadFailures.AddRange(snapshot.Failures);
                    view.Messages.AddRange(snapshot.Failures.Select(failure => $"{ime}　「{failure.Name}」を読み取れません。{failure.Reason}"));
                }
                else
                {
                    view.Dictionaries.AddRange(provider.Read());
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                view.Messages.Add($"{ime}　{error.Message}");
            }
        }
        return view with { ReadCompletedAt = DateTimeOffset.UtcNow };
    }

    private LocalDictionaryState ToState(DictionaryView view, SyncProfile profile)
    {
        var available = view.Dictionaries.Where(dictionary => dictionary.ExcludedEntryCount == 0)
            .Select(dictionary => (dictionary.Id, dictionary.Identity)).ToHashSet();
        var locallyShared = profile.Links.Where(item => available.Contains((item.Link.Google, item.GoogleIdentity)) &&
                available.Contains((item.Link.Microsoft, item.MicrosoftIdentity)))
            .SelectMany(item => new[] { item.Link.Google, item.Link.Microsoft }).ToHashSet();

        IReadOnlySet<DictionaryId> cloudShared = new HashSet<DictionaryId>();
        IReadOnlyDictionary<DictionaryId, DictionarySyncProgress> cloudProgress = new Dictionary<DictionaryId, DictionarySyncProgress>();
        try
        {
            cloudShared = cloud.ActiveBindings(view.Dictionaries);
            cloudProgress = cloud.Progress(view.Dictionaries);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            view.Messages.Add($"PC間同期の状態を確認できませんでした　{error.Message}");
        }
        LocalSyncPlan? decisions = null;
        if (profile.Links.Count > 0)
        {
            try
            {
                decisions = new LocalSyncPlan(profile, view.Dictionaries);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                view.Messages.Add($"PC内同期の保留を確認できませんでした　{error.Message}");
            }
        }
        var localProgress = profile.Links.SelectMany(item => new[] { item.Link.Google, item.Link.Microsoft }).Distinct()
            .ToDictionary(id => id, id =>
            {
                var links = profile.Links.Where(link => link.Link.Google == id || link.Link.Microsoft == id).ToArray();
                bool blocked = links.Any(link => !available.Contains((link.Link.Google, link.GoogleIdentity)) ||
                                                !available.Contains((link.Link.Microsoft, link.MicrosoftIdentity)));
                var targets = links.SelectMany(link => new[] { link.Link.Google, link.Link.Microsoft }).ToHashSet();
                int pending = (profile.Pending?.Updates ?? []).Where(update => targets.Contains(update.Id)).Sum(update => update.Changes.Count);
                int conflicts = decisions?.Conflicts.Count(item => links.Any(link => link.Link == item.Link)) ?? 0;
                int routing = decisions?.UnassignedWords.Count(item => targets.Contains(item.Microsoft)) ?? 0;
                bool changes = decisions?.Batch.Updates.Any(update => targets.Contains(update.Id)) == true;
                string status = blocked ? "辞書の確認待ち" : conflicts > 0 ? "競合" : routing > 0 ? "送付先待ち" :
                    pending > 0 || changes ? "反映待ち" : decisions is null || view.Messages.Count > 0 ? "要確認" : "差分なし";
                return new DictionarySyncProgress(status, localSyncConfirmed.TryGetValue(id, out var at) ? at : null, pending, conflicts, routing);
            });
        var warnings = view.Dictionaries.Where(dictionary => dictionary.ExcludedEntryCount > 0)
            .Select(dictionary => $"Google日本語入力　「{dictionary.Name}」は、よみまたは表記が空の項目{dictionary.ExcludedEntryCount}件を保存したまま、編集と同期を保留しています。");
        return new LocalDictionaryState(view.Dictionaries, profile.Links.Select(item => item.Link).ToArray(),
            view.Messages.Concat(warnings).Distinct().ToArray())
        {
            LocalSharedDictionaries = locallyShared,
            LocalProgress = localProgress,
            CloudProgress = cloudProgress,
            CloudSharedDictionaries = cloudShared,
            LocalConflicts = decisions?.Conflicts ?? [],
            UnassignedWords = decisions?.UnassignedWords ?? [],
            DefaultGoogleDestinations = profile.DefaultGoogleDestinations.Where(destination =>
                profile.Links.Any(link => link.Link == new DictionaryLink(destination.Google, destination.Microsoft))).ToArray()
        };
    }

    private static void ValidateChange(DictionaryId id, WordChange change)
    {
        if (change.After is not { } word)
        {
            if (change.Before is null)
            {
                throw new ArgumentException("変更する単語を指定してください。");
            }
            return;
        }
        int limit = id.Ime == ImeKind.Microsoft ? 60 : 100;
        if (string.IsNullOrWhiteSpace(word.Reading) || string.IsNullOrWhiteSpace(word.Surface) ||
            word.Reading.Length > limit || word.Surface.Length > limit ||
            word.Reading.Any(char.IsControl) || word.Surface.Any(char.IsControl) || word.Comment.Any(char.IsControl))
        {
            throw new ArgumentException($"よみと単語は1～{limit}文字で入力し、制御文字を取り除いてください。");
        }
        int commentLimit = id.Ime == ImeKind.Microsoft ? 32 : 100;
        if (word.Comment.Length > commentLimit)
        {
            throw new ArgumentException($"コメントは{commentLimit}文字以内で入力してください。");
        }
    }

    private Task<T> Run<T>(Func<T> action, bool repairing = false, bool diagnosticsOnly = false)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        work.Add(() =>
        {
            try
            {
                using var mutex = new Mutex(false, operationMutex);
                if (!WaitForOperation(mutex))
                {
                    throw new TimeoutException("ほかのImeDicSyncの操作が進行中です。完了後に再試行してください。");
                }
                T value;
                try
                {
                    try
                    {
                        if (!diagnosticsOnly && recovery.FinishInterruptedRepair()) cloud.ClearCachedStatus();
                    }
                    catch (Exception error) when (repairing && SettingsRecoveryStore.IsUnreadable(error))
                    {
                        // A damaged repair marker must not lock the user out of a new repair.
                    }
                    value = action();
                }
                finally
                {
                    mutex.ReleaseMutex();
                }
                result.SetResult(value);
            }
            catch (Exception error)
            {
                result.SetException(error);
            }
        });
        return result.Task;
    }

    private static bool WaitForOperation(Mutex mutex)
    {
        try
        {
            return mutex.WaitOne(TimeSpan.FromSeconds(45));
        }
        catch (AbandonedMutexException)
        {
            return true;
        }
    }

    private void ProcessWork()
    {
        foreach (var action in work.GetConsumingEnumerable())
        {
            action();
        }
        work.Dispose();
    }

    public void Dispose()
    {
        work.CompleteAdding();
        worker.Join(TimeSpan.FromSeconds(20));
    }

    private sealed record DictionaryView(List<ImeDictionary> Dictionaries, List<string> Messages)
    {
        public DateTimeOffset ReadStartedAt { get; } = DateTimeOffset.UtcNow;
        public DateTimeOffset ReadCompletedAt { get; init; }
        public List<DictionaryReadFailure> ReadFailures { get; } = [];
    }
}
