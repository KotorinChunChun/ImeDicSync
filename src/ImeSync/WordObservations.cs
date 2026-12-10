using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace ImeSync;

// A native IME does not supply word edit times. A change happened somewhere
// between two complete reads. Overlapping intervals do not establish an order.
internal sealed record CopyWordObservation(DateTimeOffset PreviousReadAt, DateTimeOffset DetectedAt);
internal sealed record ObservedDictionary(DictionaryId Id, string Identity, DateTimeOffset ReadStartedAt,
    DateTimeOffset ReadCompletedAt,
    Dictionary<string, CopyWordObservation?> Words);

internal sealed partial class SyncProfileStore
{
    internal Dictionary<DictionaryId, Dictionary<DictionaryWord, CopyWordObservation>> ObserveWords(
        IReadOnlyList<ImeDictionary> dictionaries, DateTimeOffset startedAt, DateTimeOffset completedAt)
    {
        var valid = dictionaries.Where(dictionary => dictionary.ExcludedEntryCount == 0).ToArray();
        var result = new Dictionary<DictionaryId, Dictionary<DictionaryWord, CopyWordObservation>>();
        if (valid.Length == 0) return result;

        Directory.CreateDirectory(directory);
        using var database = Open();
        database.Execute("CREATE TABLE IF NOT EXISTS word_observations (id INTEGER PRIMARY KEY, payload TEXT NOT NULL);");
        string? payload = null;
        database.Execute("SELECT payload FROM word_observations WHERE id = 1;", (_, _, values, _) =>
        {
            payload = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(values));
            return 0;
        });
        var history = ReadObservations(payload);
        bool changed = false;
        if (completedAt < startedAt || history.Values.Any(item => item.ReadCompletedAt > startedAt))
        {
            startedAt = completedAt;
            history.Clear();
            changed = true;
        }

        var latestChange = history.Values.SelectMany(item => item.Words.Values)
            .Max(range => range?.DetectedAt);
        foreach (var model in valid)
        {
            history.TryGetValue(model.Id, out var previous);
            if (previous?.Identity != model.Identity) previous = null;
            var words = new Dictionary<string, CopyWordObservation?>(StringComparer.Ordinal);
            var known = new Dictionary<DictionaryWord, CopyWordObservation>();
            foreach (var word in model.Words)
            {
                // Store a digest rather than retaining the text of unlinked dictionaries.
                string key = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(word)));
                CopyWordObservation? observation = null;
                if (previous is not null && !previous.Words.TryGetValue(key, out observation))
                {
                    observation = new CopyWordObservation(previous.ReadStartedAt, completedAt);
                    changed = true;
                }
                words[key] = observation;
                if (observation is not null) known[word] = observation;
            }
            changed |= previous is null || previous.Words.Count != words.Count;
            // A complete, unchanged read after another change can establish order later.
            changed |= previous is not null && latestChange is { } latest &&
                previous.ReadStartedAt <= latest && startedAt > latest;
            history[model.Id] = new ObservedDictionary(model.Id, model.Identity, startedAt, completedAt, words);
            result.Add(model.Id, known);
        }

        // Persist all available snapshots together. With no change, the old (wider)
        // interval is still valid and an idle poll does not rewrite the database.
        if (changed)
        {
            string hex = Convert.ToHexString(JsonSerializer.SerializeToUtf8Bytes(history.Values));
            database.Execute($"INSERT OR REPLACE INTO word_observations (id, payload) VALUES (1, CAST(X'{hex}' AS TEXT));");
        }
        return result;
    }

    private static Dictionary<DictionaryId, ObservedDictionary> ReadObservations(string? payload)
    {
        if (payload is null) return [];
        try
        {
            var snapshots = JsonSerializer.Deserialize<ObservedDictionary[]>(payload);
            if (snapshots is null || snapshots.Any(item => item?.Id is null || item.Identity is null ||
                item.ReadStartedAt == default || item.ReadCompletedAt < item.ReadStartedAt ||
                item.Words is null || item.Words.Values.Any(range => range is not null &&
                    (range.PreviousReadAt > range.DetectedAt || range.DetectedAt > item.ReadCompletedAt))))
                return [];
            return snapshots.ToDictionary(item => item.Id);
        }
        catch (Exception error) when (error is JsonException or ArgumentException)
        {
            // The current read establishes a fresh baseline. No age is inferred from it.
            return [];
        }
    }
}

internal sealed partial class LocalDictionaryService
{
    private Dictionary<DictionaryId, Dictionary<DictionaryWord, CopyWordObservation>> ObserveCopyWords(
        DictionaryView view) => store.ObserveWords(view.Dictionaries, view.ReadStartedAt, view.ReadCompletedAt);

    private void RecordObservation(DictionaryView view, ICollection<string> messages)
    {
        try { ObserveCopyWords(view); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            messages.Add($"単語の変更検知日時を保存できませんでした。{error.Message}");
        }
    }
}
