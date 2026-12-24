using System.Text;
using System.Text.RegularExpressions;

namespace ImeDicSync.Extras;

internal sealed record CheckFinding(bool Warning, string Rule, string Dictionary, string Reading, string Surface, string Detail);

/// <summary>Reports words worth reviewing. It never changes a dictionary.</summary>
internal static partial class DictionaryCheck
{
    public static IReadOnlyList<CheckFinding> Run(IReadOnlyList<(DictionaryInfo Dictionary, IReadOnlyList<WordRow> Words)> targets)
    {
        var findings = new List<CheckFinding>();
        foreach (var (dictionary, words) in targets)
        {
            void Add(bool warning, string rule, WordRow word, string detail, string? shown = null) =>
                findings.Add(new CheckFinding(warning, rule, dictionary.Name, word.Reading, shown ?? word.Surface, detail));

            foreach (var word in words)
            {
                if (Sensitive(word) is { } kind)
                {
                    Add(dictionary.CloudShared, "機密の可能性", word, dictionary.CloudShared
                        ? $"{kind}の可能性があります。PC間で同期中の辞書です。" : $"{kind}の可能性があります。PC間で同期する前に確認してください。",
                        Mask(word.Surface));
                }
                if (word.Reading != word.Reading.Trim() || word.Surface != word.Surface.Trim())
                    Add(true, "空白", word, "よみまたは単語の前後に空白があります。");
                if (UntypableReading().IsMatch(word.Reading))
                    Add(true, "よみ", word, "よみに漢字またはカタカナがあり、入力しても候補に出ない可能性があります。");
                else if (word.Reading.Length == 1 && Hiragana().IsMatch(word.Reading))
                    Add(false, "短いよみ", word, "よみが1文字のため、ほかの変換の候補にも出やすくなります。");
            }

            foreach (var group in words.GroupBy(word => (word.Reading, word.Surface)).Where(group => group.Count() > 1))
                Add(false, "品詞違いの重複", group.First(), $"同じ単語が品詞違いで登録されています（{string.Join("、", group.Select(word => word.Part))}）。");

            foreach (var group in words.GroupBy(word => (word.Reading, Key: Fold(word.Surface))))
            {
                var spellings = group.Select(word => word.Surface).Distinct().ToArray();
                if (spellings.Length > 1)
                    Add(false, "表記ゆれ", group.First(), $"全角・半角、大文字・小文字、空白だけが違う登録があります（{string.Join("、", spellings)}）。");
            }
        }

        foreach (var ime in targets.GroupBy(target => target.Dictionary.Ime))
        {
            var repeated = ime.SelectMany(target => target.Words.Select(word => (word.Reading, word.Surface)).Distinct()
                    .Select(word => (word, target.Dictionary.Name)))
                .GroupBy(item => item.word).Where(group => group.Count() > 1);
            foreach (var group in repeated)
            {
                bool hidden = Sensitive(new WordRow(group.Key.Reading, group.Key.Surface, "", "")) is not null;
                findings.Add(new CheckFinding(false, "辞書間の重複", string.Join("、", group.Select(item => item.Name)), group.Key.Reading,
                    hidden ? Mask(group.Key.Surface) : group.Key.Surface, "同じIMEの複数の辞書に登録されています。"));
            }
        }
        return findings.OrderByDescending(finding => finding.Warning).ToArray();
    }

    private static string? Sensitive(WordRow word)
    {
        string surface = word.Surface.Normalize(NormalizationForm.FormKC);
        if (Token().IsMatch(surface)) return "アクセストークン";
        if (PasswordLabel().IsMatch(word.Reading + "\n" + word.Comment) && PasswordValue().IsMatch(surface)) return "パスワード";
        if (Email().IsMatch(surface)) return "メールアドレス";
        if (Phone().IsMatch(surface)) return "電話番号";
        return LongNumber().IsMatch(surface) ? "カード番号や個人番号などの長い番号" : null;
    }

    private static string Mask(string value) => value.Length <= 4 ? "…" : value[..2] + "…";

    private static string Fold(string value) =>
        string.Concat(value.Normalize(NormalizationForm.FormKC).Where(character => !char.IsWhiteSpace(character))).ToUpperInvariant();

    [GeneratedRegex(@"[\p{IsCJKUnifiedIdeographs}ァ-ヶｦ-ﾟ]")]
    private static partial Regex UntypableReading();
    [GeneratedRegex(@"^[ぁ-ゖ]$")]
    private static partial Regex Hiragana();
    [GeneratedRegex(@"\b(gh[pousr]_|github_pat_|glpat-|xox[abprs]-|sk-|AKIA|AIza)[A-Za-z0-9_\-]{12,}|-----BEGIN ")]
    private static partial Regex Token();
    [GeneratedRegex(@"ぱすわーど|パスワード|あんしょう|暗証|password|passwd", RegexOptions.IgnoreCase)]
    private static partial Regex PasswordLabel();
    // The word "パスワード" itself is a normal entry; only values that look like a password count.
    [GeneratedRegex(@"^(?=.*[0-9!-/:-@\[-`{-~])[!-~]{4,}$")]
    private static partial Regex PasswordValue();
    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9\-]+(\.[A-Za-z0-9\-]+)+")]
    private static partial Regex Email();
    [GeneratedRegex(@"(?<!\d)(0\d{1,4}[\-(]\d{1,4}[\-)]\d{3,4}|0\d{9,10}|\+81[\-\d]{9,13})(?!\d)")]
    private static partial Regex Phone();
    [GeneratedRegex(@"(?<!\d)\d([ \-]?\d){11,18}(?!\d)")]
    private static partial Regex LongNumber();
}
