namespace ImeSync;

internal sealed record SelectedWord(string Surface, string? Reading = null);
internal sealed record SelectedWordSet(IReadOnlyList<SelectedWord> Words, int Skipped);

/// <summary>What can be registered at once, and what still needs a reading from the user.</summary>
internal sealed record SelectedWordPlan(IReadOnlyList<DictionaryWord> Ready, IReadOnlyList<SelectedWord> NeedsReading,
    int AlreadyRegistered, int Skipped);

internal static class SelectionWords
{
    /// <summary>Larger selections are shown for review, because they are often a whole document selected by mistake.</summary>
    public const int ImmediateLimit = 30;
    public const int Limit = 500;
    private static readonly char[] Invisible = ['\uFFFC', '\u200B', '\u200C', '\u200D', '\u2060', '\uFEFF', '\0'];

    public static SelectedWordSet Parse(string text)
    {
        var words = new List<SelectedWord>();
        var seen = new HashSet<SelectedWord>();
        int skipped = 0;
        foreach (var line in text.Split(['\r', '\n', '\v', '\f', '\u0085', '\u2028', '\u2029']))
        {
            var cells = line.Split(['\t', '\a']).Select(Clean).Where(cell => cell.Length > 0).ToArray();
            foreach (var word in cells is [var first, var second] && Pair(first, second) is { } pair
                         ? [pair] : cells.Select(cell => new SelectedWord(cell)))
            {
                if (word.Surface.Any(char.IsControl)) skipped++;
                else if (seen.Add(word)) words.Add(word);
            }
        }
        return new(words, skipped);
    }

    public static SelectedWordPlan Plan(SelectedWordSet selected, ImeDictionary dictionary, Func<string, string?> estimate)
    {
        int limit = dictionary.Id.Ime == ImeKind.Microsoft ? 60 : 100;
        uint part = DefaultPart(dictionary.Id.Ime);
        var keys = dictionary.Words.Select(WordKey.Of).ToHashSet();
        var surfaces = dictionary.Words.Select(word => word.Surface).ToHashSet(StringComparer.Ordinal);
        var pairs = dictionary.Words.Select(word => (word.Reading, word.Surface)).ToHashSet();
        var ready = new List<DictionaryWord>();
        var pending = new List<SelectedWord>();
        int registered = 0, skipped = selected.Skipped;
        foreach (var item in selected.Words)
        {
            if (item.Surface.Length > limit) { skipped++; continue; }
            if (item.Reading is null && surfaces.Contains(item.Surface)) { registered++; continue; }
            var reading = item.Reading ?? estimate(item.Surface);
            if (string.IsNullOrWhiteSpace(reading) || reading.Length > limit) { pending.Add(item with { Reading = null }); continue; }
            var word = DictionaryWordFormat.ForWrite(dictionary.Id.Ime, new DictionaryWord(reading, item.Surface, part));
            if (pairs.Contains((word.Reading, word.Surface)) || !keys.Add(WordKey.Of(word))) registered++;
            else ready.Add(word);
        }
        return new(ready, pending, registered, skipped);
    }

    public static uint DefaultPart(ImeKind kind) => kind == ImeKind.Microsoft ? 100u : 1u;

    private static string Clean(string cell)
    {
        var value = string.Concat(cell.Where(character => !Invisible.Contains(character))).Trim().TrimEnd('、', '。');
        // Bullets copied together with a list item are not part of the word.
        if (value.Length > 1 && value[0] is '・' or '•') value = value[1..];
        return value.Trim();
    }

    private static SelectedWord? Pair(string first, string second)
    {
        bool firstHiragana = first.All(IsHiragana), secondHiragana = second.All(IsHiragana);
        if (firstHiragana) return new(second, first);
        if (secondHiragana) return new(first, second);
        bool firstKana = first.All(IsKana), secondKana = second.All(IsKana);
        if (firstKana == secondKana) return null;
        return firstKana ? new(second, ToHiragana(first)) : new(first, ToHiragana(second));
    }

    private static bool IsHiragana(char value) => value is >= 'ぁ' and <= 'ゖ' or 'ー' or 'ゝ' or 'ゞ';
    private static bool IsKana(char value) => IsHiragana(value) || value is >= 'ァ' and <= 'ヶ' or 'ヽ' or 'ヾ';
    private static string ToHiragana(string value) => string.Concat(value.Select(character =>
        character is >= 'ァ' and <= 'ヶ' or 'ヽ' or 'ヾ' ? (char)(character - 0x60) : character));
}
