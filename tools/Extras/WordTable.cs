using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ImeDicSync.Extras;

internal sealed record TableIssue(int Line, string Reason);
internal sealed record TableImport(bool Applied, int Added, int Duplicate, IReadOnlyList<TableIssue> Rejected, string? Confirmation);

/// <summary>Moves words between a dictionary and a CSV file that can be edited in a spreadsheet.</summary>
internal static partial class WordTable
{
    public static readonly string[] Header = ["よみ", "単語", "品詞", "コメント"];
    private const string DefaultPart = "名詞";

    /// <summary>Returns how many words a spreadsheet is likely to rewrite as a number, a date or a formula.</summary>
    public static int Export(DictionaryClient client, DictionaryInfo dictionary, string path, out int count)
    {
        TextFiles.RequireNew(path);
        var words = client.Words(dictionary);
        TextFiles.WriteNew(path, Csv.Write(
            words.Select(word => new[] { word.Reading, word.Surface, word.Part, word.Comment }).Prepend(Header)));
        count = words.Count;
        return words.Count(word => SpreadsheetValue().IsMatch(word.Surface) || SpreadsheetValue().IsMatch(word.Reading));
    }

    public static TableImport Import(DictionaryClient client, DictionaryInfo dictionary, string path, string? partsFrom, string? confirmation)
    {
        var rejected = new List<TableIssue>();
        var (contents, lines) = ToImportText(Csv.Read(TextFiles.Read(path)), rejected);
        if (lines.Count == 0)
            return new TableImport(false, 0, 0, rejected, null);

        // The CLI binds its confirmation to the path and contents, so the same CSV has to produce the same file name.
        byte[] bytes = [.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes(contents)];
        string folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ImeDicSync.Extras")).FullName;
        string file = Path.Combine(folder, $"import-{Convert.ToHexStringLower(SHA256.HashData(bytes))}.txt");
        try
        {
            File.WriteAllBytes(file, bytes);
            string[] command = ["dictionaries", "import", partsFrom ?? dictionary.Ime, file, dictionary.Ime, "--into", dictionary.Id];
            var result = client.Run(confirmation is null ? command : [.. command, "--confirm", confirmation]);
            var preview = result.GetProperty("preview");
            foreach (var issue in preview.GetProperty("issues").EnumerateArray())
            {
                if (issue.GetProperty("duplicate").GetBoolean()) continue;
                rejected.Add(new TableIssue(lines[issue.GetProperty("line").GetInt32() - 1], issue.GetProperty("reason").GetString()!));
            }
            int added = preview.GetProperty("added").GetInt32();
            bool applied = result.GetProperty("applied").GetBoolean();
            return new TableImport(applied, added, preview.GetProperty("duplicate").GetInt32(),
                rejected.OrderBy(issue => issue.Line).ToArray(),
                applied || added == 0 ? null : result.GetProperty("confirmation").GetString());
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static (string Contents, List<int> Lines) ToImportText(IReadOnlyList<CsvRow> rows, List<TableIssue> rejected)
    {
        if (rows.Count == 0) throw new InvalidDataException("CSVが空です。");
        var names = rows[0].Fields.Select(name => name.Trim()).ToArray();
        int Column(string name) => Array.IndexOf(names, name);
        int reading = Column("よみ"), surface = Column("単語"), part = Column("品詞"), comment = Column("コメント");
        if (reading < 0 || surface < 0)
            throw new InvalidDataException("CSVの1行目に「よみ」「単語」の列名が必要です。「品詞」「コメント」は省略できます。");

        var contents = new StringBuilder();
        var lines = new List<int>();
        foreach (var row in rows.Skip(1))
        {
            string Field(int column) => column >= 0 && column < row.Fields.Length ? row.Fields[column].Trim() : "";
            string[] values = [Field(reading), Field(surface), Field(part), Field(comment)];
            if (values.All(value => value.Length == 0)) continue;
            if (Problem(values) is { } problem)
            {
                rejected.Add(new TableIssue(row.Line, problem));
                continue;
            }
            if (values[2].Length == 0) values[2] = DefaultPart;
            contents.AppendJoin('\t', values[3].Length == 0 ? values[..3] : values).Append("\r\n");
            lines.Add(row.Line);
        }
        return (contents.ToString(), lines);
    }

    private static string? Problem(string[] values) =>
        values[0].Length == 0 ? "よみが空です。" :
        values[1].Length == 0 ? "単語が空です。" :
        values.Any(value => value.Any(char.IsControl)) ? "改行やタブを含む項目は登録できません。" :
        // The import text format treats these as comment lines and would drop the word silently.
        values[0][0] is '!' or '#' ? "よみの先頭に「!」「#」は使えません。" : null;

    [GeneratedRegex(@"^([=+\-@]|\d+([./:\-]\d+)*$|\d+(\.\d+)?[eE]\d+$)")]
    private static partial Regex SpreadsheetValue();
}
