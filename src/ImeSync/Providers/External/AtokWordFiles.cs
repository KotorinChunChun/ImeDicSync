using System.IO;
using System.Text;

namespace ImeSync;

/// <summary>
/// Exchanges words with ATOK through the text files of its dictionary utility. ATOK has no published way to
/// change a dictionary from another program, so the user exports and imports the files there.
/// Format: https://support.justsystems.com/faq/1032/app/servlet/qadoc?QID=029580 (parts: QID=043885).
/// </summary>
internal sealed class AtokWordFiles(string directory) : IExternalIme
{
    private const string Header = "!!ATOK_TANGO_TEXT_HEADER_1";
    private const int MaxBytes = 64 * 1024 * 1024;

    // Number, name, and the part of speech of Google Japanese Input that stands for it.
    // Verbs and adjectives are left out: ATOK describes them by stem, the other IMEs by dictionary form.
    private static readonly (int Number, string Name, uint Part)[] Parts =
    [
        (1, "名詞", 1), (2, "固有人姓", 6), (3, "固有人名", 7), (4, "固有人他", 5), (5, "固有地名", 9), (6, "固有組織", 8),
        (8, "固有一般", 4), (7, "固有商品", 4), (9, "名詞サ変", 10), (10, "名詞ザ変", 10), (11, "名詞形動", 11), (12, "名サ形動", 11),
        (13, "数詞", 12), (14, "副詞", 16), (15, "連体詞", 17), (16, "接続詞", 18), (17, "感動詞", 19), (18, "独立語", 43),
        (19, "接頭語", 20), (20, "冠数詞", 20), (21, "接尾語", 22), (22, "助数詞", 21), (39, "形容動詞", 11), (40, "形動タリ", 11),
        (41, "単漢字", 1), (42, "終助詞", 41), (70, "顔文字", 15)
    ];

    public string Folder => directory;
    /// <summary>Written by the user with ATOK's list output.</summary>
    public string ExportedPath => Path.Combine(directory, "ATOKの単語一覧.txt");
    public string AddPath => Path.Combine(directory, "ATOKへ登録.txt");
    public string RemovePath => Path.Combine(directory, "ATOKから削除.txt");

    public ExternalImeKind Kind => ExternalImeKind.Atok;
    public string Name => "ATOK";
    public bool WritesDirectly => false;
    public bool ImportsWords => true;
    public bool HoldsDeletions => true;
    // The files can also be carried to ATOK on another PC, so ATOK does not have to be installed here.
    public ExternalImeStatus GetStatus() => new(true);
    public void Approve(string version) { }

    public uint? Transfer(uint part) => part switch
    {
        2 or 13 or 14 => 1,
        23 or 24 => 22,
        _ => Parts.Any(item => item.Part == part) ? part : null
    };

    public bool Accepts(ExternalWord word) =>
        word.Surface.Length <= 64 && !word.Surface.Any(char.IsControl) && !word.Reading.Any(value => char.IsControl(value) || char.IsWhiteSpace(value)) &&
        word.Reading.Length > 0 && word.Reading[0] is not ('ー' or '゛' or '゜') &&
        // A character with a voiced sound mark counts as two.
        word.Reading.Sum(value => value.ToString().Normalize(NormalizationForm.FormD).Length > 1 ? 2 : 1) <= 32;

    public ExternalRead? Read(string target, string? stamp)
    {
        var file = new FileInfo(ExportedPath);
        if (!file.Exists) return null;
        string current = $"{file.LastWriteTimeUtc.Ticks}:{file.Length}";
        if (current == stamp) return null;
        var read = Parse(LocalDictionaryService.ReadExportText(ExportedPath), current);
        using var stream = File.OpenRead(ExportedPath);
        if (stream.ReadByte() == 0xFF) return read;
        // A Shift_JIS export replaces characters it cannot express with a question mark.
        var damaged = read.Words.Where(word => word.Surface.IndexOfAny(['?', '？']) >= 0).ToArray();
        return read with { Words = read.Words.Except(damaged).ToArray(), Unsupported = [.. read.Unsupported, .. damaged] };
    }

    public void Apply(string target, IReadOnlyList<ExternalWord> add, IReadOnlyList<ExternalWord> remove)
    {
        Directory.CreateDirectory(directory);
        Write(AddPath, add);
        Write(RemovePath, remove);
    }

    internal static ExternalRead Parse(string text, string stamp)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        if (!lines[0].Trim().StartsWith("!!ATOK_TANGO_TEXT_HEADER", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("ATOKの単語一覧ではありません。ATOKの辞書ユーティリティで「単語出力」したファイルを保存してください。");
        var words = new List<ExternalWord>();
        var unsupported = new List<ExternalWord>();
        foreach (var line in lines.Skip(1))
        {
            var cells = line.Split('\t');
            if (cells.Length < 2 || cells[0].Length == 0 || cells[1].Length == 0) continue;
            // ATOK marks how a word was registered after the part of speech. An omitted part means a noun.
            string name = cells.Length > 2 ? cells[2].Trim().TrimEnd('$', '*') : "";
            var part = Parts.FirstOrDefault(item => item.Name == (name.Length == 0 ? "名詞" : name) || item.Number.ToString() == name);
            var word = new ExternalWord(cells[0], cells[1], part.Part, cells.Length > 3 ? cells[3].Trim() : "", part.Name ?? "");
            (part.Name is null ? unsupported : words).Add(word);
        }
        return new(words, unsupported, stamp);
    }

    internal static byte[] Format(IEnumerable<ExternalWord> words)
    {
        var text = new StringBuilder(Header).Append("\r\n");
        foreach (var word in words)
        {
            string part = word.Native.Length > 0 ? word.Native : Parts.First(item => item.Part == word.Part).Name;
            text.Append(word.Reading).Append('\t').Append(word.Surface).Append('\t').Append(part);
            if (word.Comment.Length is > 0 and <= 64 && !word.Comment.Any(char.IsControl)) text.Append('\t').Append(word.Comment);
            text.Append("\r\n");
        }
        return [0xFF, 0xFE, .. Encoding.Unicode.GetBytes(text.ToString())];
    }

    private static void Write(string path, IReadOnlyList<ExternalWord> words)
    {
        if (words.Count == 0) { File.Delete(path); return; }
        byte[] data = Format(words);
        if (File.Exists(path) && new FileInfo(path).Length <= MaxBytes && File.ReadAllBytes(path).AsSpan().SequenceEqual(data)) return;
        AtomicFile.WriteAllBytes(path, data);
    }
}
