using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace ImeDicSync.Extras;

internal sealed record DictionaryInfo(string Id, string Ime, string Name, int WordCount, bool CloudShared);
internal sealed record WordRow(string Reading, string Surface, string Part, string Comment);

/// <summary>Runs one ImeDicSync.Cli command and returns its "result" element.</summary>
internal delegate JsonElement CliCommand(params string[] args);

internal sealed class DictionaryClient(CliCommand run)
{
    private readonly Dictionary<string, Dictionary<uint, string>> parts = [];

    public JsonElement Run(params string[] args) => run(args);

    public IReadOnlyList<DictionaryInfo> Dictionaries() => run("dictionaries").GetProperty("dictionaries").EnumerateArray()
        .Select(item => new DictionaryInfo(Text(item, "id"), Text(item, "ime"), Text(item, "name"),
            item.GetProperty("wordCount").GetInt32(), item.GetProperty("cloudShared").GetBoolean())).ToArray();

    public DictionaryInfo Find(string id) => Dictionaries().SingleOrDefault(item => item.Id == id)
        ?? throw new InvalidOperationException($"辞書「{id}」が見つかりません。ImeDicSync.Cli.exe dictionaries で辞書IDを確認してください。");

    public IReadOnlyList<WordRow> Words(DictionaryInfo dictionary)
    {
        var names = Parts(dictionary.Ime);
        return run("words", "list", dictionary.Id).GetProperty("words").EnumerateArray().Select(item =>
        {
            uint code = item.GetProperty("partOfSpeech").GetUInt32();
            return new WordRow(Text(item, "reading"), Text(item, "surface"), names.GetValueOrDefault(code, $"品詞{code}"),
                Text(item, "comment"));
        }).ToArray();
    }

    private Dictionary<uint, string> Parts(string ime)
    {
        if (!parts.TryGetValue(ime, out var names))
        {
            names = run("parts", ime).GetProperty("parts").EnumerateArray()
                .ToDictionary(item => item.GetProperty("code").GetUInt32(), item => Text(item, "name"));
            parts.Add(ime, names);
        }
        return names;
    }

    private static string Text(JsonElement item, string name) => item.GetProperty(name).GetString() ?? "";
}

internal static class CliProcess
{
    public const string FileName = "ImeDicSync.Cli.exe";
    public const string PathVariable = "IMEDICSYNC_CLI";

    public static CliCommand Open(string? path)
    {
        string file = path ?? Environment.GetEnvironmentVariable(PathVariable) ?? Path.Combine(AppContext.BaseDirectory, FileName);
        if (Directory.Exists(file)) file = Path.Combine(file, FileName);
        if (!File.Exists(file))
        {
            throw new FileNotFoundException(
                $"{FileName} が見つかりません。ImeDicSyncと同じフォルダーに置くか、--cli または環境変数 {PathVariable} で場所を指定してください。");
        }
        return args => Run(file, args);
    }

    private static JsonElement Run(string file, string[] args)
    {
        var start = new ProcessStartInfo(file, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{FileName} を起動できません。");
        process.StandardInput.Close();
        var error = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        try
        {
            using var document = JsonDocument.Parse(output);
            var root = document.RootElement;
            return root.GetProperty("success").GetBoolean()
                ? root.GetProperty("result").Clone()
                : throw new InvalidOperationException(root.GetProperty("error").GetString());
        }
        catch (Exception problem) when (problem is JsonException or KeyNotFoundException)
        {
            throw new InvalidOperationException(
                $"{FileName} の応答を読み取れません（終了コード {process.ExitCode}）。{error.Result.Trim()}", problem);
        }
    }
}
