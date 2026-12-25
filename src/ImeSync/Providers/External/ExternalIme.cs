using System.IO;
using System.Text;
using System.Text.Json;

namespace ImeSync;

internal enum ExternalImeKind { Atok, Mozc, CorvusSkk }
internal enum ExternalDeletionDecision { Hold, DeleteFromDictionary, ReturnToIme }

/// <summary>A word in the common form. Part uses the Google Japanese Input codes; Native keeps the other IME's own name.</summary>
internal sealed record ExternalWord(string Reading, string Surface, uint Part, string Comment = "", string Native = "");
internal sealed record ExternalKey(string Reading, string Surface, uint Part)
{
    public static ExternalKey Of(ExternalWord word) => new(NormalizeReading(word.Reading), word.Surface, word.Part);

    // Microsoft IME stores ASCII characters of a reading in full width, some of them as other symbols.
    public static string NormalizeReading(string reading) => DictionarySearch.Normalize(reading.Replace('\uFFE5', '\\')
        .Replace('\u201D', '"').Replace('\u2019', '\'').Replace('\u2018', '`')).ToLowerInvariant();
}
internal sealed record ExternalRead(IReadOnlyList<ExternalWord> Words, IReadOnlyList<ExternalWord> Unsupported, string Stamp);
internal sealed record ExternalImeStatus(bool Installed, string? Version = null, bool NeedsApproval = false);

/// <summary>An IME that is kept in step with one Microsoft IME or Google Japanese Input dictionary.</summary>
internal interface IExternalIme
{
    ExternalImeKind Kind { get; }
    string Name { get; }
    /// <summary>False if the user has to hand prepared files to the IME.</summary>
    bool WritesDirectly { get; }
    /// <summary>False if the IME's dictionary mixes learned conversions with registered words.</summary>
    bool ImportsWords { get; }
    /// <summary>True if words missing from the IME may only mean that the export was incomplete.</summary>
    bool HoldsDeletions { get; }
    ExternalImeStatus GetStatus();
    void Approve(string version);
    /// <summary>The part of speech a word has after a round trip through this IME, or null if it cannot be transferred.</summary>
    uint? Transfer(uint part);
    bool Accepts(ExternalWord word);
    /// <summary>Returns null if the IME's words are unknown or unchanged since the stamp.</summary>
    ExternalRead? Read(string target, string? stamp);
    void Apply(string target, IReadOnlyList<ExternalWord> add, IReadOnlyList<ExternalWord> remove);
}

/// <summary>What was last known to be the same on both sides, and what is waiting for the user.</summary>
internal sealed record ExternalImeLink(ExternalImeKind Ime, DictionaryId Dictionary, string Identity, string Target)
{
    public IReadOnlyList<ExternalWord> Base { get; init; } = [];
    public IReadOnlyList<ExternalWord> Held { get; init; } = [];
    public string? Stamp { get; init; }
    public int PendingAdd { get; init; }
    public int PendingRemove { get; init; }
    public int Unsupported { get; init; }
    public string? Problem { get; init; }
    public DateTimeOffset? ChangedAt { get; init; }
}

internal sealed class ExternalImeStore(string directory)
{
    public const string FileName = "external-ime.json";
    public const string FolderName = "ExternalIme";
    private string PathName => Path.Combine(directory, FileName);

    public IReadOnlyList<ExternalImeLink> Read()
    {
        if (!File.Exists(PathName)) return [];
        try
        {
            var links = JsonSerializer.Deserialize<ExternalImeLink[]>(File.ReadAllBytes(PathName));
            if (links is not null && links.All(link => link is { Dictionary: not null, Base: not null, Held: not null } && Enum.IsDefined(link.Ime)) &&
                links.DistinctBy(link => link.Ime).Count() == links.Length) return links;
        }
        catch (JsonException) { }
        throw new InvalidDataException("他のIMEとの接続設定を読み取れません。");
    }

    public void Write(IReadOnlyList<ExternalImeLink> links)
    {
        Directory.CreateDirectory(directory);
        AtomicFile.WriteAllBytes(PathName, JsonSerializer.SerializeToUtf8Bytes(links));
    }

    public static bool Same(ExternalImeLink first, ExternalImeLink second) =>
        JsonSerializer.Serialize(first with { ChangedAt = null }) == JsonSerializer.Serialize(second with { ChangedAt = null });
}

/// <summary>Compares both sides with their last common state, so that additions and deletions can be told apart.</summary>
internal sealed record ExternalSyncPlan(IReadOnlyList<ExternalWord> ToIme, IReadOnlyList<ExternalWord> RemoveFromIme,
    IReadOnlyList<DictionaryWord> ToDictionary, IReadOnlyList<DictionaryWord> RemoveFromDictionary,
    IReadOnlyList<ExternalWord> Held, int Unsupported, IReadOnlyList<ExternalWord> NextBase)
{
    public static ExternalSyncPlan Create(IExternalIme ime, ImeDictionary dictionary, ExternalImeLink link, ExternalRead? read,
        ExternalDeletionDecision decision = ExternalDeletionDecision.Hold)
    {
        int unsupported = 0;
        var here = new Dictionary<ExternalKey, (ExternalWord Common, List<DictionaryWord> Words)>();
        foreach (var word in dictionary.Words)
        {
            if (ToCommon(ime, dictionary.Id.Ime, word) is not { } common) { unsupported++; continue; }
            if (here.TryGetValue(ExternalKey.Of(common), out var entry)) entry.Words.Add(word);
            else here.Add(ExternalKey.Of(common), (common, [word]));
        }
        var before = Index(link.Base);
        var next = new List<ExternalWord>();
        var toIme = new List<ExternalWord>();
        var removeFromIme = new List<ExternalWord>();
        var toDictionary = new List<DictionaryWord>();
        var deletions = new List<ExternalKey>();

        if (read is null)
        {
            // Only this side is known. The common state stays as it is until the IME confirms the changes.
            var held = link.Held.Select(ExternalKey.Of).Where(here.ContainsKey).ToHashSet();
            deletions.AddRange(held);
            toIme.AddRange(here.Where(item => !before.ContainsKey(item.Key)).Select(item => item.Value.Common));
            foreach (var (key, word) in before)
            {
                if (held.Contains(key)) continue;
                next.Add(word);
                if (!here.ContainsKey(key)) removeFromIme.Add(word);
            }
        }
        else
        {
            var there = Index(read.Words);
            var unreadable = read.Unsupported.Select(word => (ExternalKey.NormalizeReading(word.Reading), word.Surface)).ToHashSet();
            var registered = dictionary.Words.Select(WordKey.Of).ToHashSet();
            unsupported += ime.ImportsWords ? read.Unsupported.Count : 0;
            foreach (var key in here.Keys.Concat(there.Keys).Concat(before.Keys).Distinct())
            {
                bool local = here.TryGetValue(key, out var mine);
                bool remote = there.TryGetValue(key, out var theirs);
                bool known = before.TryGetValue(key, out var old);
                if (local && remote) next.Add(theirs!);
                else if (local && unreadable.Contains((key.Reading, key.Surface)))
                {
                    // The IME has this word under a part of speech that cannot be compared.
                    if (known) next.Add(old!);
                }
                else if (local && known && ime.ImportsWords) deletions.Add(key);
                else if (local) Send(mine.Common);
                else if (remote && known)
                {
                    removeFromIme.Add(theirs!);
                    if (!ime.WritesDirectly) next.Add(theirs!);
                }
                else if (remote && ime.ImportsWords)
                {
                    if (ToDictionaryWord(dictionary.Id.Ime, theirs!) is { } word && registered.Add(WordKey.Of(word)))
                    {
                        toDictionary.Add(word);
                        next.Add(theirs!);
                    }
                    else unsupported++;
                }
            }
        }

        var removeFromDictionary = new List<DictionaryWord>();
        var waiting = new List<ExternalWord>();
        // Losing most words at once looks like a reset or an incomplete read rather than deliberate deletions.
        bool hold = ime.HoldsDeletions || deletions.Count > 10 && deletions.Count * 4 > before.Count ||
            deletions.Count > 0 && read is { Words.Count: 0 };
        foreach (var key in deletions)
        {
            if (decision == ExternalDeletionDecision.ReturnToIme) Send(here[key].Common);
            else if (decision == ExternalDeletionDecision.DeleteFromDictionary || !hold) removeFromDictionary.AddRange(here[key].Words);
            else { waiting.Add(before[key]); next.Add(before[key]); }
        }
        return new(toIme, removeFromIme, toDictionary, removeFromDictionary, waiting, unsupported, next);

        void Send(ExternalWord word)
        {
            toIme.Add(word);
            if (ime.WritesDirectly) next.Add(word);
        }
    }

    /// <summary>The common state once the user has handed the prepared files to the IME.</summary>
    public IReadOnlyList<ExternalWord> BaseAfterHandover()
    {
        var removed = RemoveFromIme.Select(ExternalKey.Of).ToHashSet();
        return [.. NextBase.Where(word => !removed.Contains(ExternalKey.Of(word))), .. ToIme];
    }

    private static Dictionary<ExternalKey, ExternalWord> Index(IEnumerable<ExternalWord> words)
    {
        var result = new Dictionary<ExternalKey, ExternalWord>();
        foreach (var word in words) result.TryAdd(ExternalKey.Of(word), word);
        return result;
    }

    private static ExternalWord? ToCommon(IExternalIme ime, ImeKind kind, DictionaryWord word)
    {
        if (word.Variant.Length > 0) return null;
        if (kind == ImeKind.Microsoft)
        {
            if (!LocalSyncPlan.TryConvert(word, ImeKind.Google, out var converted)) return null;
            word = converted;
        }
        return ime.Transfer(word.PartOfSpeech) is { } part &&
            new ExternalWord(word.Reading, word.Surface, part, word.Comment) is var common && ime.Accepts(common) ? common : null;
    }

    private static DictionaryWord? ToDictionaryWord(ImeKind kind, ExternalWord word)
    {
        if (word.Reading.Any(char.IsControl) || word.Surface.Any(char.IsControl) ||
            string.IsNullOrWhiteSpace(word.Reading) || string.IsNullOrWhiteSpace(word.Surface)) return null;
        var google = new DictionaryWord(word.Reading, word.Surface, word.Part, word.Comment.Any(char.IsControl) ? "" : word.Comment);
        if (kind == ImeKind.Google)
            return google.Reading.Length <= 100 && google.Surface.Length <= 100
                ? google with { Comment = google.Comment.Length <= 100 ? google.Comment : "" } : null;
        return LocalSyncPlan.TryConvert(google with { Comment = google.Comment.Length <= 32 ? google.Comment : "" },
            ImeKind.Microsoft, out var microsoft) ? microsoft : null;
    }
}
