using System.Security.Cryptography;
using System.Text.Json;

namespace ImeSync;

internal sealed record PausedDictionaryChanges(string Name, int Added, int Removed, bool CanInclude)
{
    public int Changed { get; init; }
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

    public CloudResumePreview PreviewResume(IReadOnlyList<ImeDictionary> dictionaries)
    {
        var profile = Read();
        var endpoint = PausedEndpoint(profile);
        var changes = endpoint.Lanes.Where(lane => lane.Enabled).Select(lane =>
        {
            var dictionary = dictionaries.FirstOrDefault(item => item.Id == lane.Binding.Dictionary);
            if (lane.PausedWords is not { } old || lane.NeedsRebase || lane.Applying.Count > 0 || !CanUseSnapshot(lane, dictionary))
                return new PausedDictionaryChanges(lane.Binding.Name, 0, 0, false);
            var left = old.ToLookup(WordKey.Of);
            var right = dictionary!.Words.ToLookup(WordKey.Of);
            int added = right.Count(item => !left.Contains(item.Key));
            int removed = left.Count(item => !right.Contains(item.Key));
            return new PausedDictionaryChanges(lane.Binding.Name, added, removed, true)
            {
                Changed = right.Count(item => left.Contains(item.Key) && !left[item.Key].ToHashSet().SetEquals(item))
            };
        }).ToArray();
        var token = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            endpoint, Current = dictionaries.Where(dictionary => endpoint.Lanes.Any(lane => lane.Enabled && lane.Binding.Dictionary == dictionary.Id))
                .OrderBy(dictionary => dictionary.Id.Ime).ThenBy(dictionary => dictionary.Id.Value, StringComparer.Ordinal)
        })));
        return new(endpoint.Connection, changes, token);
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
        var preview = PreviewResume(dictionaries);
        if (!preview.CanInclude || preview.Fingerprint != fingerprint)
            throw new InvalidOperationException("停止中の変更を読み直してから再開してください。");
        var lanes = endpoint.Lanes.Select(lane => !lane.Enabled ? lane : CloudReplica.Observe(lane,
            dictionaries.Single(dictionary => dictionary.Id == lane.Binding.Dictionary)) with { PausedWords = null }).ToArray();
        Persist(profile with { ActiveId = endpoint.Connection.Id, PausedId = null,
            Endpoints = profile.Endpoints.Select(item => item.Connection.Id == endpoint.Connection.Id ? endpoint with { Lanes = lanes } : item).ToArray() });
        ResetStatus();
    }

    private static CloudEndpoint PausedEndpoint(CloudProfile profile) =>
        profile.Endpoints.FirstOrDefault(item => item.Connection.Id == profile.PausedId)
        ?? throw new InvalidOperationException("一時停止中の接続先がありません。");
}
