using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace ImeSync;

/// <summary>
/// Adds words to the user dictionary of CorvusSKK. Its README allows editing the file while the dictionary
/// manager is not running; the manager starts again by itself when the IME is used.
/// </summary>
internal sealed partial class SkkUserDictionary : IExternalIme
{
    private const string ManagerName = "imcrvmgr";
    private const string OkuriAri = ";; okuri-ari entries.";
    private const string OkuriNasi = ";; okuri-nasi entries.";
    private const int MaxBytes = 64 * 1024 * 1024;
    private readonly string path;
    private readonly string backup;
    private readonly Action stopManager;
    private readonly Func<bool> managerRunning;

    public SkkUserDictionary(string stateDirectory, string? path = null, Action? stopManager = null, Func<bool>? managerRunning = null)
    {
        this.path = path ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CorvusSKK", "userdict.txt");
        backup = Path.Combine(stateDirectory, "CorvusSKK", "previous.txt");
        this.stopManager = stopManager ?? StopManager;
        this.managerRunning = managerRunning ?? (() => WithManagers(processes => processes.Length > 0));
    }

    public ExternalImeKind Kind => ExternalImeKind.CorvusSkk;
    public string Name => "CorvusSKK";
    public bool WritesDirectly => true;
    // The user dictionary records every conversion the user has made, not only registered words.
    public bool ImportsWords => false;
    public bool HoldsDeletions => false;
    public ExternalImeStatus GetStatus() => new(Directory.Exists(Path.GetDirectoryName(path)));
    public void Approve(string version) { }

    // SKK has no parts of speech and stores conjugating words in another section, with an okurigana letter.
    public uint? Transfer(uint part) => part is 0 or 3 or (>= 25 and <= 40) or 42 or 44 ? null : 1;
    public bool Accepts(ExternalWord word) => word.Reading.Length > 0 && word.Reading[0] != ';' &&
        !word.Reading.Any(value => char.IsWhiteSpace(value) || char.IsControl(value)) && !word.Surface.Any(char.IsControl);

    public ExternalRead Read(string target, string? stamp)
    {
        var (lines, _) = Load();
        var words = new List<ExternalWord>();
        foreach (var (_, reading, candidates) in Entries(lines))
            words.AddRange(candidates.Select(candidate => new ExternalWord(reading, Unescape(candidate.Split(';', 2)[0]), 1)));
        return new(words, [], "");
    }

    ExternalRead? IExternalIme.Read(string target, string? stamp) => Read(target, stamp);

    public void Apply(string target, IReadOnlyList<ExternalWord> add, IReadOnlyList<ExternalWord> remove)
    {
        for (int attempt = 0; ; attempt++)
        {
            // The manager writes its own copy when it ends, so the file is read after that.
            stopManager();
            byte[]? original = File.Exists(path) ? ReadFile() : null;
            byte[] updated = Update(original, add, remove);
            if (original is not null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                AtomicFile.WriteAllBytes(backup, original);
            }
            byte[]? current = File.Exists(path) ? ReadFile() : null;
            if (original is null ? current is null : current is not null && current.AsSpan().SequenceEqual(original))
            {
                AtomicFile.WriteAllBytes(path, updated, replaceExisting: original is not null, overwrite: false);
                // A manager started in the meantime holds the old words and would write them back.
                if (!managerRunning()) return;
            }
            if (attempt == 2) throw new IOException("CorvusSKKの辞書が使用中のため、反映を保留しました。");
        }
    }

    internal static byte[] Update(byte[]? original, IReadOnlyList<ExternalWord> add, IReadOnlyList<ExternalWord> remove)
    {
        var (lines, newLine) = Decode(original);
        var removals = remove.Select(word => (ExternalKey.NormalizeReading(word.Reading), word.Surface)).ToHashSet();
        var additions = add.GroupBy(word => ExternalKey.NormalizeReading(word.Reading)).ToDictionary(group => group.Key, group => group.ToList());
        foreach (var (line, reading, candidates) in Entries(lines).ToArray())
        {
            string key = ExternalKey.NormalizeReading(reading);
            bool removes = candidates.Any(candidate => removals.Contains((key, Unescape(candidate.Split(';', 2)[0]))));
            // New candidates go to the end, so that the order SKK has learned is kept.
            bool adds = additions.Remove(key, out var words);
            if (!removes && !adds) continue;
            var kept = candidates.Where(candidate => !removals.Contains((key, Unescape(candidate.Split(';', 2)[0])))).ToList();
            var known = kept.Select(candidate => Unescape(candidate.Split(';', 2)[0])).ToHashSet();
            kept.AddRange((words ?? []).Where(word => known.Add(word.Surface)).Select(Candidate));
            lines[line] = kept.Count == 0 ? null : $"{reading} /{string.Join('/', kept)}/";
        }
        foreach (var (reading, words) in additions)
            lines.Add($"{reading} /{string.Join('/', words.DistinctBy(word => word.Surface).Select(Candidate))}/");
        string text = string.Join(newLine, lines.Where(line => line is not null)) + newLine;
        return [0xFF, 0xFE, .. Encoding.Unicode.GetBytes(text)];
    }

    private (List<string?> Lines, string NewLine) Load() => Decode(File.Exists(path) ? ReadFile() : null);

    private byte[] ReadFile()
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > MaxBytes) throw new InvalidDataException("CorvusSKKのユーザー辞書が大きすぎます。");
        var data = new byte[(int)stream.Length];
        stream.ReadExactly(data);
        return data;
    }

    private static (List<string?> Lines, string NewLine) Decode(byte[]? data)
    {
        if (data is null || data.Length == 0) return ([OkuriAri, OkuriNasi], "\n");
        if (!data.AsSpan().StartsWith(new byte[] { 0xFF, 0xFE }))
            throw new InvalidDataException("CorvusSKKのユーザー辞書の文字コードを確認できません。");
        string text;
        try { text = new UnicodeEncoding(false, false, true).GetString(data, 2, data.Length - 2); }
        catch (DecoderFallbackException error) { throw new InvalidDataException("CorvusSKKのユーザー辞書を読み取れません。", error); }
        string newLine = text.Contains("\r\n") ? "\r\n" : "\n";
        var lines = text.Split(newLine).ToList<string?>();
        if (lines[^1]!.Length == 0) lines.RemoveAt(lines.Count - 1);
        if (!lines.Contains(OkuriNasi)) throw new InvalidDataException("CorvusSKKのユーザー辞書の形式を確認できません。");
        return (lines, newLine);
    }

    private static IEnumerable<(int Line, string Reading, string[] Candidates)> Entries(List<string?> lines)
    {
        for (int line = lines.IndexOf(OkuriNasi) + 1; line < lines.Count; line++)
        {
            var value = lines[line]!;
            int space = value.IndexOf(" /", StringComparison.Ordinal);
            if (space <= 0 || value[0] == ';' || !value.EndsWith('/')) continue;
            yield return (line, value[..space], value[(space + 2)..].Split('/', StringSplitOptions.RemoveEmptyEntries));
        }
    }

    private static string Candidate(ExternalWord word) =>
        Escape(word.Surface) + (word.Comment.Length > 0 && !word.Comment.Any(char.IsControl) ? ";" + Escape(word.Comment) : "");

    // SKK dictionaries write separators inside a candidate as a Lisp expression.
    private static string Escape(string value) => value.IndexOfAny(['/', ';']) < 0 ? value :
        "(concat \"" + value.Replace("\\", "\\134").Replace("\"", "\\042").Replace("/", "\\057").Replace(";", "\\073") + "\")";

    private static string Unescape(string value) => Concat().Match(value) is { Success: true } match
        ? Octal().Replace(match.Groups[1].Value, code => ((char)Convert.ToInt32(code.Groups[1].Value, 8)).ToString()) : value;

    private static void StopManager()
    {
        // The same normal end request as "taskkill /im imcrvmgr.exe" in the README; the manager saves its words first.
        var timeout = Stopwatch.StartNew();
        while (WithManagers(processes => processes.Length > 0))
        {
            if (timeout.ElapsedMilliseconds > 5000) throw new IOException("CorvusSKKの辞書管理プロセスが終了しないため、反映を保留しました。");
            WithManagers(processes =>
            {
                foreach (var process in processes)
                {
                    var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "taskkill.exe")) { UseShellExecute = false, CreateNoWindow = true };
                    start.ArgumentList.Add("/PID");
                    start.ArgumentList.Add(process.Id.ToString());
                    using var kill = Process.Start(start);
                    kill?.WaitForExit(2000);
                }
                return true;
            });
            Thread.Sleep(300);
        }
    }

    private static T WithManagers<T>(Func<Process[], T> action)
    {
        using var current = Process.GetCurrentProcess();
        var all = Process.GetProcessesByName(ManagerName);
        try { return action(all.Where(process => process.SessionId == current.SessionId).ToArray()); }
        finally { foreach (var process in all) process.Dispose(); }
    }

    [GeneratedRegex("^\\(concat \"(.*)\"\\)$")] private static partial Regex Concat();
    [GeneratedRegex("\\\\([0-7]{3})")] private static partial Regex Octal();
}
