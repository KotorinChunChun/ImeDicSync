using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Windows.Globalization;

namespace ImeDicSync.Extras;

internal sealed record TermCandidate(string Reading, string Surface, int Count);

/// <summary>Finds terms that appear repeatedly in documents and are not registered yet.</summary>
internal static partial class TermCollector
{
    private const long MaximumPartBytes = 64 * 1024 * 1024;
    private static readonly string[] Extensions = [".txt", ".md", ".csv", ".tsv", ".docx", ".xlsx", ".pptx"];

    public static IReadOnlyList<string> Files(IEnumerable<string> paths) => paths.SelectMany(path =>
        Directory.Exists(path)
            ? Directory.EnumerateFiles(path, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
                .Where(file => Extensions.Contains(Path.GetExtension(file).ToLowerInvariant()) && !Path.GetFileName(file).StartsWith("~$"))
            : !File.Exists(path) ? throw new FileNotFoundException($"ファイルまたはフォルダーが見つかりません。{path}")
            : Extensions.Contains(Path.GetExtension(path).ToLowerInvariant()) ? [path]
            : throw new ArgumentException($"対応していない形式です（{string.Join(" ", Extensions)} に対応）。{path}"))
        .Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    public static string ReadText(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".docx" => Office(path, name => name.StartsWith("word/") && !name.Contains("/_rels/"), "p"),
        ".xlsx" => Office(path, name => name == "xl/sharedStrings.xml", "si"),
        ".pptx" => Office(path, name => name.StartsWith("ppt/slides/slide") || name.StartsWith("ppt/notesSlides/notesSlide"), "p"),
        _ => TextFiles.Read(path)
    };

    public static IReadOnlyList<TermCandidate> Collect(IEnumerable<string> texts, IReadOnlySet<string> registered, int minimumCount, int limit)
    {
        var counts = new Dictionary<string, int>();
        foreach (var text in texts)
        {
            foreach (Match match in Term().Matches(text))
                counts[match.Value] = counts.GetValueOrDefault(match.Value) + 1;
        }
        var frequent = counts.Where(item => item.Value >= minimumCount && !registered.Contains(item.Key))
            .OrderByDescending(item => item.Value).ThenBy(item => item.Key, StringComparer.Ordinal).ToArray();
        return OnStaThread(() => Candidates(frequent).Take(limit).ToArray());
    }

    private static IEnumerable<TermCandidate> Candidates(IEnumerable<KeyValuePair<string, int>> terms)
    {
        foreach (var (surface, count) in terms)
        {
            if (char.IsAsciiLetter(surface[0]))
            {
                // Windows cannot read Latin names aloud in Japanese, so the reading is left for the user.
                yield return new TermCandidate("", surface, count);
                continue;
            }
            var segments = JapanesePhoneticAnalyzer.GetWords(surface);
            // One segment containing kanji means Windows already knows the word (情報, 株式会社).
            if (segments.Count == 1 && Kanji().IsMatch(surface)) continue;
            string reading = string.Concat(segments.Select(segment => segment.YomiText)).Replace('ヴ', 'ゔ');
            yield return new TermCandidate(Reading().IsMatch(reading) ? reading : "", surface, count);
        }
    }

    // JapanesePhoneticAnalyzer fails with CLASS_E_CLASSNOTAVAILABLE outside a single-threaded apartment.
    private static T OnStaThread<T>(Func<T> work)
    {
        T result = default!;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { result = work(); }
            catch (Exception error) { failure = error; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return failure is null ? result
            : throw new InvalidOperationException("Windowsの日本語の読みの推定を利用できません。日本語の言語機能が入っているか確認してください。", failure);
    }

    private static string Office(string path, Func<string, bool> include, string block)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        var blocks = new List<string>();
        foreach (var entry in archive.Entries.Where(entry => entry.FullName.EndsWith(".xml") && include(entry.FullName)))
        {
            if (entry.Length > MaximumPartBytes) throw new InvalidDataException("文書の中身が大きすぎます。");
            using var part = entry.Open();
            using var reader = XmlReader.Create(part, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            // Excel stores phonetic guides in rPh; they would repeat every reading as text.
            blocks.AddRange(XDocument.Load(reader).Descendants().Where(element => element.Name.LocalName == block)
                .Select(element => string.Concat(element.Descendants().Where(text => text.Name.LocalName == "t" &&
                    !text.Ancestors().Any(parent => parent.Name.LocalName == "rPh")).Select(text => text.Value))));
        }
        return string.Join('\n', blocks);
    }

    // Runs of kanji and katakana, or Latin names that contain a capital letter.
    [GeneratedRegex(@"(?![ー々])[ァ-ヴー々〆ヶ\u4E00-\u9FFF]{3,30}|(?<![A-Za-z0-9])(?=[a-z0-9]*[A-Z])[A-Za-z][A-Za-z0-9]{2,29}(?![A-Za-z0-9])")]
    private static partial Regex Term();
    [GeneratedRegex(@"[\u4E00-\u9FFF々]")]
    private static partial Regex Kanji();
    [GeneratedRegex(@"^[ぁ-ゖー]+$")]
    private static partial Regex Reading();
}
