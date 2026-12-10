using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace ImeSync;

internal sealed record SettingsBackupInfo(string Id, DateTimeOffset CreatedAt, int LinkCount, int ConnectionCount, int BindingCount, bool Automatic);
internal sealed record SettingsRepairResult(string ArchiveDirectory, string? BackupId);
internal sealed record RecoveryLink(DictionaryLink Link, string GoogleIdentity, string MicrosoftIdentity,
    IReadOnlyList<WordPair> Pairs, IReadOnlyList<WordKey> HeldMicrosoft);
internal sealed record RecoveryLane(CloudBinding Binding, string Identity, IReadOnlyList<Guid> ConfirmedWordIds);
internal sealed record RecoveryEndpoint(CloudConnection Connection, IReadOnlyList<RecoveryLane> Lanes);
internal sealed record RecoverySettings(IReadOnlyList<RecoveryLink> Links, IReadOnlyList<LocalDestination> Defaults,
    IReadOnlyList<ManagedDictionary> Managed, string? ActiveConnection, IReadOnlyList<RecoveryEndpoint> Endpoints,
    IReadOnlyList<RetainedWord> Retained, byte[]? MicrosoftCatalog);
internal sealed record SettingsGeneration(int Version, DateTimeOffset CreatedAt, bool Automatic, RecoverySettings Settings);

internal sealed partial class LocalDictionaryService
{
    private readonly SettingsRecoveryStore recovery;
    private long nextSettingsCheckpoint;
    private string? checkpointDigest;

    public Task<IReadOnlyList<SettingsBackupInfo>> ListSettingsBackupsAsync() => Run(recovery.List, repairing: true);
    public Task<SettingsBackupInfo> BackupSettingsAsync() => Run(() => recovery.Save(CaptureSettings(store.Read()), false));
    public Task<string> GetSettingsRepairConfirmationAsync(string? backupId) => Run(() => recovery.Confirmation(backupId), repairing: true);
    public Task<SettingsRepairResult> ResetSettingsAsync(string expectedConfirmation) =>
        Run(() => RepairSettings(null, expectedConfirmation), repairing: true);
    public Task<SettingsRepairResult> RestoreSettingsAsync(string backupId, string expectedConfirmation) =>
        Run(() => RepairSettings(backupId ?? throw new ArgumentNullException(nameof(backupId)), expectedConfirmation), repairing: true);

    private RecoverySettings CaptureSettings(SyncProfile profile)
    {
        var saved = cloud.ReadSettingsForRecovery();
        return new(profile.Links.Select(link => new RecoveryLink(link.Link, link.GoogleIdentity,
            link.MicrosoftIdentity, link.Pairs, link.HeldMicrosoft)).ToArray(), profile.DefaultGoogleDestinations,
            profile.ManagedDictionaries, saved.ActiveConnection, saved.Endpoints, profile.Retained,
            (providers[ImeKind.Microsoft] as MicrosoftDictionaryProvider)?.CaptureCatalog());
    }

    private string? CheckpointSettings()
    {
        if (Environment.TickCount64 < nextSettingsCheckpoint) return null;
        nextSettingsCheckpoint = Environment.TickCount64 + 60_000;
        try
        {
            var settings = CaptureSettings(store.Read());
            if (settings.Links.Count + settings.Managed.Count + settings.Endpoints.Count == 0) return null;
            string digest = Hash(JsonSerializer.SerializeToUtf8Bytes(settings));
            if (digest == checkpointDigest) return null;
            if (!recovery.HasAutomatic(digest)) recovery.Save(settings, true);
            checkpointDigest = digest;
            return null;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return $"同期設定を自動退避できませんでした。{error.Message}";
        }
    }

    private SettingsRepairResult RepairSettings(string? id, string expectedConfirmation)
    {
        if (!string.Equals(recovery.Confirmation(id), expectedConfirmation, StringComparison.Ordinal))
            throw new InvalidOperationException("管理状態が変わりました。自己修復の対象を確認し直してください。");
        var generation = id is null ? null : recovery.Load(id);
        SyncProfile? original;
        try { original = store.Read(); }
        catch (Exception error) when (SettingsRecoveryStore.IsUnreadable(error)) { original = null; }
        RecoverySettings? previous = null;
        if (original is not null)
        {
            try { previous = CaptureSettings(original); }
            catch (Exception error) when (SettingsRecoveryStore.IsUnreadable(error)) { }
        }
        // A failure to persist a readable backup must stop the repair.
        var saved = previous is null ? null : recovery.Save(previous, false);
        var microsoftProvider = providers[ImeKind.Microsoft] as MicrosoftDictionaryProvider;
        var knownManaged = (original?.ManagedDictionaries ?? []).Concat(generation?.Settings.Managed ?? [])
            .Where(item => item.Id.Ime == ImeKind.Microsoft).DistinctBy(item => item.Id).ToDictionary(item => item.Id.Value);
        byte[]? repairedCatalog = microsoftProvider?.PlanCatalogRepair(generation?.Settings.MicrosoftCatalog, knownManaged);
        var local = SyncProfile.Empty with
        {
            ManagedDictionaries = (original?.ManagedDictionaries ?? []).Concat(microsoftProvider?.ManagedOwnership(repairedCatalog) ?? [])
                .DistinctBy(member => member.Id).ToArray(),
            PreservedCandidates = microsoftProvider?.CandidatesToPreserve(repairedCatalog) ?? []
        };
        var remote = CloudProfile.Empty;
        if (generation is not null)
        {
            var settings = generation.Settings;
            var view = ReadDictionaries(repairedCatalog);
            ImeDictionary Verified(DictionaryId dictionary, string identity)
            {
                var model = view.Dictionaries.SingleOrDefault(item => item.Id == dictionary);
                if (model is null || model.Identity != identity || model.ExcludedEntryCount != 0)
                    throw new InvalidOperationException("復元先の辞書を同じ実体として読み戻せません。両IMEの対象辞書を確認してください。");
                return model;
            }
            var links = settings.Links.Select(item =>
            {
                var google = Verified(item.Link.Google, item.GoogleIdentity);
                var microsoft = Verified(item.Link.Microsoft, item.MicrosoftIdentity);
                var g = google.Words.ToHashSet();
                var m = microsoft.Words.ToHashSet();
                var pairs = item.Pairs.Where(pair => g.Contains(pair.Google) && m.Contains(pair.Microsoft)).ToArray();
                return new LinkState(item.Link, google.Identity, microsoft.Identity, pairs,
                    g.Except(pairs.Select(pair => pair.Google)).Select(WordKey.Of).Distinct().ToArray(),
                    m.Except(pairs.Select(pair => pair.Microsoft)).Select(WordKey.Of).Distinct().ToArray());
            }).ToArray();
            var assigned = links.SelectMany(link => link.Pairs.Select(pair => (link.Link.Microsoft, WordKey.Of(pair.Microsoft))))
                .ToHashSet();
            links = links.Zip(settings.Links).Select(pair => pair.First with
            {
                HeldMicrosoft = pair.First.HeldMicrosoft.Where(key => !assigned.Contains((pair.First.Link.Microsoft, key)) ||
                    pair.Second.HeldMicrosoft.Contains(key)).ToArray()
            }).ToArray();
            var restoredExternal = MicrosoftDictionaryProvider.SharedExternalWords(links, view.Dictionaries).Words.ToHashSet();
            local = local with
            {
                Links = links,
                PreservedCandidates = local.PreservedCandidates.Where(item => !restoredExternal.Contains(item.Word)).ToArray(),
                Retained = settings.Retained.Where(item => view.Dictionaries.Any(model => model.Id == item.PreviousLink.Microsoft &&
                    model.Identity == item.MicrosoftIdentity && model.Words.Any(word => WordKey.Of(word) == item.Key))).ToArray(),
                DefaultGoogleDestinations = settings.Defaults.Where(destination =>
                    links.Any(link => link.Link == new DictionaryLink(destination.Google, destination.Microsoft))).ToArray(),
                ManagedDictionaries = settings.Managed.Concat(local.ManagedDictionaries)
                    .Where(member => view.Dictionaries.Any(item => item.Id == member.Id)).DistinctBy(member => member.Id).ToArray()
            };
            remote = new CloudProfile(settings.ActiveConnection, settings.Endpoints.Select(endpoint =>
                new CloudEndpoint(endpoint.Connection, endpoint.Lanes.Select(lane =>
                {
                    var model = Verified(lane.Binding.Dictionary, lane.Identity);
                    return new CloudLane(lane.Binding, lane.Identity, [], [], [],
                        model.Words.Select(WordKey.Of).Distinct().ToArray(), [], [])
                    { RecoveryWordIds = lane.ConfirmedWordIds };
                }).ToArray())).ToArray());
        }
        string archive = recovery.Install(local, remote, repairedCatalog);
        checkpointDigest = null;
        nextSettingsCheckpoint = 0;
        cloud.ClearCachedStatus();
        return new SettingsRepairResult(archive, id ?? saved?.Id);
    }
}

internal sealed partial class CloudSyncService
{
    internal void ClearCachedStatus() => ResetStatus();
    internal (string? ActiveConnection, RecoveryEndpoint[] Endpoints) ReadSettingsForRecovery()
    {
        var profile = Read();
        return (profile.ActiveId, profile.Endpoints.Select(endpoint => new RecoveryEndpoint(endpoint.Connection,
            endpoint.Lanes.Where(lane => lane.Enabled).Select(lane =>
            {
                var confirmed = lane.Inbox.SelectMany(batch => batch.Operations).Select(operation => operation.Id).ToHashSet();
                return new RecoveryLane(lane.Binding, lane.Identity, lane.Seen.Where(seen => seen.Native is not null &&
                    seen.Parents.Length > 0 && seen.Parents.All(confirmed.Contains)).Select(seen => seen.WordId)
                    .Concat(lane.RecoveryWordIds).Distinct().Order().ToArray());
            }).ToArray())).ToArray());
    }

    private static CloudLane AdoptConfirmedRecoveryWords(CloudLane lane, ImeDictionary current,
        IReadOnlyDictionary<Guid, IReadOnlyList<CloudOperation>> heads)
    {
        var actual = current.Words.ToLookup(WordKey.Of);
        var held = lane.Held.ToHashSet();
        var seen = lane.Seen.ToList();
        foreach (var id in lane.RecoveryWordIds)
        {
            var versions = heads.GetValueOrDefault(id);
            if (versions is null || versions.Select(item => item.Word).Distinct().ToArray() is not [CloudWord agreed] ||
                !CloudReplica.TryToNative(agreed, current.Id.Ime, out var native) || native is null) continue;
            var key = WordKey.Of(native);
            if (actual[key].ToArray() is [var word] && word == native && !seen.Any(item => item.WordId == id) && held.Remove(key))
                seen.Add(new CloudSeen(id, word, versions.Select(item => item.Id).ToArray()));
        }
        return lane with { Seen = seen, Held = held.ToArray(), RecoveryWordIds = [] };
    }
}
