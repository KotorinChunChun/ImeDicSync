using System.Security.Cryptography;
using System.Text.Json;

namespace ImeSync;

internal sealed record CloudDeltaCount(int Added, int Changed, int Removed);
internal sealed record PausedDictionaryChanges(string Name, int Added, int Removed, bool CanInclude)
{
    public int Changed { get; init; }
    public CloudDeltaCount Sending { get; init; } = new(0, 0, 0);
    public CloudDeltaCount KeptLocally { get; init; } = new(0, 0, 0);
    public int QueuedBeforePause { get; init; }
}
internal sealed record CloudResumePreview(CloudConnection Connection, IReadOnlyList<PausedDictionaryChanges> Dictionaries,
    string Fingerprint)
{
    public bool CanInclude => Dictionaries.Count > 0 && Dictionaries.All(item => item.CanInclude);
}

internal sealed partial class CloudSyncService
{
    public void Pause(IReadOnlyList<ImeDictionary> dictionaries)
    {
        var profile = Read();
        if (profile.Active is not { } endpoint) return;
        var updated = endpoint with
        {
            Lanes = endpoint.Lanes.Select(lane =>
            {
                if (!lane.Enabled) return lane;
                var dictionary = dictionaries.FirstOrDefault(item => item.Id == lane.Binding.Dictionary);
                return CaptureLocalEdits(lane, dictionary) with
                {
                    PausedWords = CanUseSnapshot(lane, dictionary) ? dictionary!.Words : null
                };
            }).ToArray()
        };
        Persist(profile with { ActiveId = null, PausedId = endpoint.Connection.Id,
            Endpoints = profile.Endpoints.Select(item => item.Connection.Id == endpoint.Connection.Id ? updated : item).ToArray() });
        ResetStatus();
    }

    public CloudResumePreview PreviewResume(IReadOnlyList<ImeDictionary> dictionaries) =>
        PlanResume(PausedEndpoint(Read()), dictionaries).Preview;

    private static (CloudResumePreview Preview, CloudLane[] Lanes) PlanResume(
        CloudEndpoint endpoint, IReadOnlyList<ImeDictionary> dictionaries)
    {
        var changes = new List<PausedDictionaryChanges>();
        var lanes = endpoint.Lanes.Select(lane =>
        {
            if (!lane.Enabled) return lane;
            int queued = lane.Outbox.Sum(batch => batch.Operations.Length);
            var dictionary = dictionaries.FirstOrDefault(item => item.Id == lane.Binding.Dictionary);
            if (lane.PausedWords is not { } old || lane.NeedsRebase || lane.Applying.Count > 0 || !CanUseSnapshot(lane, dictionary))
            {
                changes.Add(new(lane.Binding.Name, 0, 0, false) { QueuedBeforePause = queued });
                return lane;
            }

            var expected = new List<WordChange>();
            var resume = CloudReplica.Observe(lane, dictionary, expected.Add) with { PausedWords = null };
            var total = CountPauseChanges(old, dictionary.Words, []);
            var kept = CountPauseChanges(old, dictionary.Words, expected);
            var sending = new CloudDeltaCount(expected.Count(item => item.Before is null),
                expected.Count(item => item.Before is not null && item.After is not null), expected.Count(item => item.After is null));
            changes.Add(new(lane.Binding.Name, total.Added, total.Removed, true)
            {
                Changed = total.Changed,
                Sending = sending,
                KeptLocally = kept,
                QueuedBeforePause = queued
            });
            return resume;
        }).ToArray();
        var token = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            endpoint, Current = dictionaries.Where(dictionary => endpoint.Lanes.Any(lane => lane.Enabled && lane.Binding.Dictionary == dictionary.Id))
                .OrderBy(dictionary => dictionary.Id.Ime).ThenBy(dictionary => dictionary.Id.Value, StringComparer.Ordinal)
        })));
        return (new CloudResumePreview(endpoint.Connection, changes, token), lanes);
    }

    private static CloudDeltaCount CountPauseChanges(IReadOnlyList<DictionaryWord> old, IReadOnlyList<DictionaryWord> current,
        IReadOnlyList<WordChange> sent)
    {
        var left = old.ToLookup(WordKey.Of);
        var right = current.ToLookup(WordKey.Of);
        var sentBefore = sent.Select(change => change.Before).OfType<DictionaryWord>().ToHashSet();
        var sentAfter = sent.Select(change => change.After).OfType<DictionaryWord>().ToHashSet();
        var removed = old.Except(current).Where(word => !sentBefore.Contains(word)).Select(WordKey.Of);
        var added = current.Except(old).Where(word => !sentAfter.Contains(word)).Select(WordKey.Of);
        var keys = removed.Concat(added).ToHashSet();
        return new(keys.Count(key => !left.Contains(key)), keys.Count(key => left.Contains(key) && right.Contains(key)),
            keys.Count(key => !right.Contains(key)));
    }

    public void Resume(IReadOnlyList<ImeDictionary> dictionaries, bool includeChanges, string? fingerprint)
    {
        var profile = Read();
        var endpoint = PausedEndpoint(profile);
        if (!includeChanges)
        {
            Activate(endpoint.Connection.Id, dictionaries);
            return;
        }
        var (preview, lanes) = PlanResume(endpoint, dictionaries);
        if (!preview.CanInclude || preview.Fingerprint != fingerprint)
            throw new InvalidOperationException("停止中の変更を読み直してから再開してください。");

        Persist(profile with { ActiveId = endpoint.Connection.Id, PausedId = null,
            Endpoints = profile.Endpoints.Select(item => item.Connection.Id == endpoint.Connection.Id ? endpoint with { Lanes = lanes } : item).ToArray() });
        ResetStatus();
    }

    private static CloudEndpoint PausedEndpoint(CloudProfile profile) =>
        profile.Endpoints.FirstOrDefault(item => item.Connection.Id == profile.PausedId)
        ?? throw new InvalidOperationException("一時停止中の接続先がありません。");
}
