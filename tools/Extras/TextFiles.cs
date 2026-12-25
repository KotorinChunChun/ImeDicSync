using System.Text;

namespace ImeDicSync.Extras;

internal static class TextFiles
{
    private const long MaximumBytes = 64 * 1024 * 1024;

    /// <summary>Reads UTF-8, UTF-16 with a BOM, or Shift_JIS (what Excel saves as plain "CSV").</summary>
    public static string Read(string path)
    {
        if (new FileInfo(path).Length > MaximumBytes) throw new InvalidDataException("64 MiBを超えるファイルは読み取れません。");
        return Decode(File.ReadAllBytes(path));
    }

    public static string Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(Encoding.UTF8.Preamble)) return Encoding.UTF8.GetString(bytes[3..]);
        if (bytes.StartsWith(Encoding.Unicode.Preamble)) return Encoding.Unicode.GetString(bytes[2..]);
        if (bytes.StartsWith(Encoding.BigEndianUnicode.Preamble)) return Encoding.BigEndianUnicode.GetString(bytes[2..]);
        try
        {
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
        }
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(932, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback).GetString(bytes);
        }
        catch (DecoderFallbackException error)
        {
            throw new InvalidDataException("文字コードを読み取れません。UTF-8、UTF-16またはShift_JISで保存してください。", error);
        }
    }

    /// <summary>Creates a new file and never replaces an existing one.</summary>
    public static void WriteNew(string path, byte[] contents)
    {
        RequireNew(path);
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(contents);
    }

    public static void RequireNew(string path)
    {
        if (File.Exists(path) || Directory.Exists(path))
            throw new IOException($"保存先がすでにあります。別の名前を指定してください。{path}");
        if (!Directory.Exists(Path.GetDirectoryName(Path.GetFullPath(path))))
            throw new DirectoryNotFoundException($"保存先のフォルダーが見つかりません。{path}");
    }
}

internal sealed record CsvRow(int Line, string[] Fields);

internal static class Csv
{
    public static byte[] Write(IEnumerable<string[]> rows)
    {
        var text = new StringBuilder();
        foreach (var row in rows)
        {
            text.AppendJoin(',', row.Select(field => field.AsSpan().IndexOfAny(",\"\r\n") < 0 && field.Trim() == field
                ? field : $"\"{field.Replace("\"", "\"\"")}\"")).Append("\r\n");
        }
        // Excel needs the BOM to recognize UTF-8.
        return [.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes(text.ToString())];
    }

    public static IReadOnlyList<CsvRow> Read(string text)
    {
        var rows = new List<CsvRow>();
        var fields = new List<string>();
        var field = new StringBuilder();
        bool quoted = false, closed = false;
        int line = 1, start = 1;

        void EndField()
        {
            fields.Add(field.ToString());
            field.Clear();
            closed = false;
        }

        for (int index = 0; index < text.Length; index++)
        {
            char character = text[index];
            if (character == '\n') line++;
            if (quoted)
            {
                if (character != '"') field.Append(character);
                else if (index + 1 < text.Length && text[index + 1] == '"') { field.Append('"'); index++; }
                else { quoted = false; closed = true; }
            }
            else if (character == '"' && field.Length == 0 && !closed) quoted = true;
            else if (character == ',') EndField();
            else if (character == '\n')
            {
                EndField();
                rows.Add(new CsvRow(start, [.. fields]));
                fields.Clear();
                start = line;
            }
            else if (character != '\r') field.Append(character);
        }
        if (quoted) throw new InvalidDataException($"{start}行目からの引用符が閉じていません。");
        if (field.Length > 0 || fields.Count > 0 || closed)
        {
            EndField();
            rows.Add(new CsvRow(start, [.. fields]));
        }
        return rows;
    }
}
