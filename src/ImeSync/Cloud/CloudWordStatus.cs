using System.IO;
using System.Text.Json;

namespace ImeSync;

internal sealed record WordSyncStage(string? SyncName, string Site, string? Device, ImeKind? Ime,
    string Status, DateTimeOffset? ConfirmedAt, bool? Deleted = null)
{
    public string? DeviceId { get; init; }
    public string? DeviceAlias { get; init; }
}
internal sealed record WordSyncStatus(IReadOnlyList<WordSyncStage> Stages, IReadOnlyList<string> Messages);

internal sealed partial class CloudSyncService
{
    private const string ReceiptFamily = "receipts";
    private const int BothImes = 3;

    public void PublishWordReceipts(ICloudStore transport, CloudEndpoint endpoint, LocalDictionaryState state,
        SyncProfile local, CancellationToken cancellation)
    {
        if (transport is not ICloudMetadataStore metadata)
        {
            return;
        }
        var device = ReceiptDevice();
        var lanes = endpoint.Lanes.Where(lane => lane.Enabled).OrderBy(lane => Channel(lane.Binding.Name))
            .Select(lane =>
            {
                var targets = new ReceiptTargets(lane, state, local);
                var operations = new SortedDictionary<Guid, int>();
                var accepted = Operations(lane.Inbox);
                foreach (var item in CloudReplica.Heads(lane).Values)
                {
                    foreach (var operation in item.Where(head => accepted.ContainsKey(head.Id)))
                    {
                        int imes = targets.Verify(item, operation, accepted);
                        if (imes != 0)
                        {
                            operations.Add(operation.Id, imes);
                        }
                    }
                }
                return new ReceiptLane(Channel(lane.Binding.Name), operations);
            }).ToArray();
        string cache = Path.Combine(Path.GetDirectoryName(path)!, $"word-receipt-{endpoint.Connection.Id}.json");
        byte[] snapshot = JsonSerializer.SerializeToUtf8Bytes(lanes);
        if (File.Exists(cache) && File.ReadAllBytes(cache).AsSpan().SequenceEqual(snapshot))
        {
            return;
        }
        var packet = new ReceiptPacket(DateTimeOffset.UtcNow, lanes);
        metadata.WriteMetadataAsync(ReceiptFamily, device, JsonSerializer.SerializeToUtf8Bytes(packet), cancellation)
            .GetAwaiter().GetResult();
        AtomicFile.WriteAllBytes(cache, snapshot);
    }

    public WordSyncStatus WordStatus(DictionaryId id, DictionaryWord query, LocalDictionaryState state, SyncProfile local)
    {
        var model = state.Dictionaries.SingleOrDefault(item => item.Id == id);
        var stages = new List<WordSyncStage>();
        var messages = new List<string>();
        var endpoint = Read().Active;
        var links = local.Links.Where(link => link.Link.Microsoft == id || link.Link.Google == id).ToArray();
        bool Applies(CloudLane lane) => lane.Binding.Dictionary == id || links.Any(link =>
            lane.Binding.Dictionary == link.Link.Google && link.GoogleIdentity == lane.Identity &&
            model?.Identity == link.MicrosoftIdentity ||
            lane.Binding.Dictionary == link.Link.Microsoft && link.MicrosoftIdentity == lane.Identity &&
            model?.Identity == link.GoogleIdentity);
        var lanes = (endpoint?.Lanes ?? []).Where(lane => lane.Enabled && Applies(lane)).ToArray();
        if (endpoint is null || lanes.Length == 0)
        {
            stages.Add(new WordSyncStage(null, "cloud", null, null, "not-configured", null));
        }

        IReadOnlyDictionary<string, byte[]> receipts = new Dictionary<string, byte[]>();
        string? device = null;
        if (endpoint is not null && lanes.Length > 0)
        {
            try
            {
                device = ReceiptDevice();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                var (transport, _) = OpenStoreAsync(endpoint.Connection, CloudFormatUse.Read, timeout.Token)
                    .GetAwaiter().GetResult();
                if (transport is ICloudMetadataStore metadata)
                {
                    receipts = metadata.ReadMetadataAsync(ReceiptFamily, timeout.Token).GetAwaiter().GetResult();
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                messages.Add($"相手PCの同期状況を取得できませんでした。{DisplayError(error)}");
            }
        }
        var peers = new Dictionary<string, ReceiptPacket>(StringComparer.Ordinal);
        foreach (var (key, bytes) in receipts.Where(item => item.Key.Length == 32 && item.Key != device))
        {
            try
            {
                if (JsonSerializer.Deserialize<ReceiptPacket>(bytes, StateOptions) is { Lanes: not null } packet &&
                    packet.CheckedAt <= DateTimeOffset.UtcNow.AddMinutes(5) && packet.Lanes.All(lane =>
                        lane is { Channel.Length: 64, Operations: not null } && CloudMetadataFiles.IsKey(lane.Channel)) &&
                    packet.Lanes.Select(lane => lane.Channel).Distinct().Count() == packet.Lanes.Length)
                {
                    peers.Add(key, packet);
                }
            }
            catch (JsonException)
            {
                messages.Add("相手PCの確認記録の一部を読み取れませんでした。");
            }
        }

        foreach (var configured in lanes)
        {
            var lane = configured;
            var snapshot = state.Dictionaries.SingleOrDefault(item => item.Id == lane.Binding.Dictionary);
            if (lane.Applying.Count == 0 && !lane.NeedsRebase && !IsPending(local, lane.Binding.Dictionary) &&
                CanUseSnapshot(lane, snapshot))
            {
                // Show a freshly saved local edit before its first background poll.
                // This observation is read-only and any transient IDs stay on this copy of the lane.
                lane = CloudReplica.Observe(lane, snapshot);
            }
            var accepted = Operations(lane.Inbox);
            var known = Operations(lane.Inbox.Concat(lane.Outbox));
            var heads = CloudReplica.Heads(lane).Values.Where(group => group.Any(operation =>
                FindWordVersions(operation, known).Any(word => Matches(word, id.Ime, query)))).ToArray();
            if (heads.Any(group => group.Any(operation => operation.Word is not null &&
                Matches(operation.Word, id.Ime, query))))
            {
                heads = heads.Where(group => group.Any(operation => operation.Word is not null &&
                    Matches(operation.Word, id.Ime, query))).ToArray();
            }
            string name = lane.Binding.Name;
            if (heads.Length != 1 || heads[0].Select(operation => operation.Word).Distinct().Skip(1).Any())
            {
                stages.Add(new WordSyncStage(name, "cloud", null, null, heads.Length == 0 ? "not-observed" : "conflict", null));
                continue;
            }
            var updates = heads[0];
            var current = updates.Where(item => accepted.ContainsKey(item.Id)).ToArray();
            bool stored = current.Length == updates.Count;
            bool deleted = updates[0].Word is null;
            var targets = new ReceiptTargets(lane, state, local);
            int localImes = targets.Verify(updates, updates[0], known);
            var now = DateTimeOffset.UtcNow;
            AddImeStages(stages, name, "local", null, localImes, now, deleted);
            stages.Add(new WordSyncStage(name, "cloud", null, null, stored ? "stored" : "pending",
                stored ? lane.LastCheckedAtUtc : null, deleted));
            var participating = peers.Where(item => item.Value.Lanes.Any(entry => entry.Channel == Channel(name))).ToArray();
            if (participating.Length == 0)
            {
                AddImeStages(stages, name, "peer", null, 0, null, deleted);
            }
            foreach (var (key, packet) in participating)
            {
                var evidence = packet.Lanes.Single(entry => entry.Channel == Channel(name)).Operations;
                int verified = stored ? current.Aggregate(BothImes, (flags, operation) =>
                    flags & evidence.GetValueOrDefault(operation.Id)) : 0;
                AddImeStages(stages, name, "peer", $"PC-{key[..8]}", verified, packet.CheckedAt, deleted, key);
            }
        }

        if (!stages.Any(stage => stage.Site == "local"))
        {
            int verified = CurrentLocalImes(id, query, model, links, state, local);
            AddImeStages(stages, null, "local", null, verified, DateTimeOffset.UtcNow, null);
        }
        if (lanes.Length > 0 && !stages.Any(stage => stage.Site == "peer"))
        {
            AddImeStages(stages, null, "peer", null, 0, null, null);
        }
        return new WordSyncStatus(stages, messages.Distinct().ToArray());
    }

    private static int CurrentLocalImes(DictionaryId id, DictionaryWord query, ImeDictionary? model, LinkState[] links,
        LocalDictionaryState state, SyncProfile local)
    {
        if (model is not { ExcludedEntryCount: 0 } || IsPending(local, id) ||
            model.Words.Where(word => WordKey.Of(word) == WordKey.Of(query)).Take(2).ToArray() is not [var actual])
        {
            return 0;
        }
        bool microsoft = id.Ime == ImeKind.Microsoft;
        int flags = Flag(id.Ime);
        foreach (var link in links.Where(link => model.Identity == (microsoft ? link.MicrosoftIdentity : link.GoogleIdentity)))
        {
            var peerId = microsoft ? link.Link.Google : link.Link.Microsoft;
            var identity = microsoft ? link.GoogleIdentity : link.MicrosoftIdentity;
            var peer = state.Dictionaries.SingleOrDefault(item => item.Id == peerId && item.Identity == identity);
            if (peer is { ExcludedEntryCount: 0 } && !IsPending(local, peerId) &&
                link.Pairs.Any(pair => microsoft ? pair.Microsoft == actual && peer.Words.Contains(pair.Google)
                    : pair.Google == actual && peer.Words.Contains(pair.Microsoft)))
            {
                flags |= Flag(peerId.Ime);
            }
        }
        return flags;
    }

    private static void AddImeStages(List<WordSyncStage> stages, string? name, string site, string? peer,
        int imes, DateTimeOffset? checkedAt, bool? deleted, string? deviceId = null)
    {
        foreach (var ime in Enum.GetValues<ImeKind>())
        {
            bool confirmed = (imes & Flag(ime)) != 0;
            stages.Add(new WordSyncStage(name, site, peer, ime,
                !confirmed ? "unconfirmed" : deleted == true ? "absent" : "present",
                confirmed ? checkedAt : null, deleted) { DeviceId = deviceId });
        }
    }

    internal string ReceiptDevice()
    {
        string directory = Path.GetDirectoryName(path)!;
        string identity = Path.Combine(directory, "word-receipt-device");
        if (!File.Exists(identity))
        {
            Directory.CreateDirectory(directory);
            AtomicFile.Write(identity, stream =>
            {
                using var writer = new StreamWriter(stream, leaveOpen: true);
                writer.Write(Guid.NewGuid().ToString("N"));
            }, overwrite: false);
        }
        string value = File.ReadAllText(identity);
        return value.Length == 32 && CloudMetadataFiles.IsKey(value)
            ? value : throw new InvalidDataException("PCの同期状況IDを読み取れません。");
    }

    private static Dictionary<Guid, CloudOperation> Operations(IEnumerable<CloudBatch> batches) =>
        batches.SelectMany(batch => batch.Operations).GroupBy(operation => operation.Id)
            .ToDictionary(group => group.Key, group => group.First());

    private static IReadOnlyList<CloudWord> FindWordVersions(CloudOperation operation,
        IReadOnlyDictionary<Guid, CloudOperation> known)
    {
        var queue = new Queue<CloudOperation>();
        var visited = new HashSet<Guid>();
        var words = new HashSet<CloudWord>();
        queue.Enqueue(operation);
        while (queue.TryDequeue(out var next))
        {
            if (!visited.Add(next.Id))
            {
                continue;
            }
            if (next.Word is { } word)
            {
                words.Add(word);
                continue;
            }
            foreach (var parent in next.Parents)
            {
                if (known.TryGetValue(parent, out var previous))
                {
                    queue.Enqueue(previous);
                }
            }
        }
        return words.ToArray();
    }

    private static bool Matches(CloudWord word, ImeKind ime, DictionaryWord query) =>
        CloudReplica.TryToNative(word, ime, out var native) && WordKey.Of(native!) == WordKey.Of(query);

    private static int Flag(ImeKind ime) => ime == ImeKind.Microsoft ? 1 : 2;

    private static bool IsPending(SyncProfile profile, DictionaryId id) =>
        profile.Pending?.Updates.Any(update => update.Id == id) == true ||
        profile.DictionaryOperation is { } operation &&
        (operation.First.Id == id || operation.Other?.Id == id || operation.ExistingGoogle == id);

    private sealed record ReceiptPacket(DateTimeOffset CheckedAt, ReceiptLane[] Lanes);
    private sealed record ReceiptLane(string Channel, SortedDictionary<Guid, int> Operations);

    private sealed class ReceiptTargets
    {
        private readonly CloudLane lane;
        private readonly ImeDictionary? model;
        private readonly Dictionary<WordKey, DictionaryWord[]> words;
        private readonly IReadOnlyList<(LinkState Link, Dictionary<WordKey, DictionaryWord[]>? Words)> peers;
        private readonly IReadOnlyDictionary<Guid, CloudSeen> seen;

        public ReceiptTargets(CloudLane lane, LocalDictionaryState state, SyncProfile local)
        {
            this.lane = lane;
            seen = lane.Seen.ToDictionary(item => item.WordId);
            var dictionaries = state.Dictionaries.ToDictionary(item => item.Id);
            model = Complete(lane.Binding.Dictionary, lane.Identity);
            words = Index(model);
            var id = lane.Binding.Dictionary;
            bool microsoft = id.Ime == ImeKind.Microsoft;
            peers = local.Links.Where(link => microsoft
                    ? link.Link.Microsoft == id && link.MicrosoftIdentity == lane.Identity
                    : link.Link.Google == id && link.GoogleIdentity == lane.Identity)
                .Select(link =>
                {
                    var target = microsoft ? link.Link.Google : link.Link.Microsoft;
                    var peer = Complete(target, microsoft ? link.GoogleIdentity : link.MicrosoftIdentity);
                    return (link, peer is null ? null : Index(peer));
                }).ToArray();

            ImeDictionary? Complete(DictionaryId dictionary, string identity) =>
                dictionaries.GetValueOrDefault(dictionary) is { ExcludedEntryCount: 0 } snapshot &&
                snapshot.Identity == identity && !IsPending(local, dictionary) ? snapshot : null;
        }

        public int Verify(IReadOnlyList<CloudOperation> heads, CloudOperation operation,
            IReadOnlyDictionary<Guid, CloudOperation> known)
        {
            if (model is null || lane.NeedsRebase || heads.Any(head => head.Word != operation.Word) ||
                !seen.TryGetValue(operation.WordId, out var observation) ||
                heads.Any(head => !observation.Parents.Contains(head.Id)))
            {
                return 0;
            }
            var versions = FindWordVersions(operation, known);
            bool deleted = operation.Word is null;
            var projected = Project(versions, model.Id.Ime);
            if (projected.Length == 0 || !Check(words, projected, deleted))
            {
                return 0;
            }
            int flags = Flag(model.Id.Ime);
            var otherIme = model.Id.Ime == ImeKind.Microsoft ? ImeKind.Google : ImeKind.Microsoft;
            var otherWords = projected.Select(word => LocalSyncPlan.TryConvert(word, otherIme, out var converted)
                ? converted : null).ToArray();
            if (otherWords.Any(word => word is null))
            {
                return flags;
            }
            var expected = otherWords.OfType<DictionaryWord>().ToArray();
            bool verified = deleted
                ? peers.Count > 0 && peers.All(peer => peer.Words is not null && Check(peer.Words, expected, true))
                : peers.Any(peer => peer.Words is not null && Check(peer.Words, expected, false) &&
                    peer.Link.Pairs.Any(pair => model.Id.Ime == ImeKind.Microsoft
                        ? projected.Contains(pair.Microsoft) && expected.Contains(pair.Google)
                        : projected.Contains(pair.Google) && expected.Contains(pair.Microsoft)));
            return verified ? flags | Flag(otherIme) : flags;
        }

        private static Dictionary<WordKey, DictionaryWord[]> Index(ImeDictionary? dictionary) =>
            dictionary?.Words.GroupBy(WordKey.Of).ToDictionary(group => group.Key, group => group.ToArray()) ?? [];

        private static DictionaryWord[] Project(IReadOnlyList<CloudWord> versions, ImeKind ime)
        {
            var result = new List<DictionaryWord>();
            foreach (var word in versions)
            {
                if (!CloudReplica.TryToNative(word, ime, out var converted))
                {
                    return [];
                }
                result.Add(converted!);
            }
            return result.ToArray();
        }

        private static bool Check(Dictionary<WordKey, DictionaryWord[]> contents, DictionaryWord[] expected, bool deleted) =>
            expected.All(word => deleted ? !contents.ContainsKey(WordKey.Of(word)) :
                contents.GetValueOrDefault(WordKey.Of(word)) is { Length: 1 } actual && actual[0] == word);
    }
}
