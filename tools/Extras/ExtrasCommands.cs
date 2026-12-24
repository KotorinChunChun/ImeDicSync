using System.Globalization;
using ImeSync;

namespace ImeDicSync.Extras;

internal sealed class ExtrasCommands(DictionaryClient client, TextWriter output)
{
    public const string Usage = """
        collect <ファイルまたはフォルダー> [...] --out <候補.csv> [--min-count <回数>] [--max <件数>]
        csv export <辞書ID> <出力先.csv>
        csv import <CSV> <辞書ID> [--parts-from <microsoft|google>] [--confirm <確認値>]
        check [<辞書ID> ...] [--out <結果.csv>]
        phone export <辞書ID> <gboard|mac> <出力先>

        共通のオプション
          --cli <ImeDicSync.Cli.exeの場所>

        辞書IDは ImeDicSync.Cli.exe dictionaries で確認します。
        csv import は確認値を指定するまで辞書を変更しません。
        終了コードは成功0、処理エラー1、書式エラー2です。
        """;

    public void Execute(string[] args)
    {
        switch (args)
        {
            case ["collect", .. var rest]: Collect(rest); break;
            case ["csv", "export", .. var rest]: ExportTable(rest); break;
            case ["csv", "import", .. var rest]: ImportTable(rest); break;
            case ["check", .. var rest]: Check(rest); break;
            case ["phone", "export", .. var rest]: ExportPhone(rest); break;
            default: throw new CliUsageException("コマンドを確認してください。help で一覧を表示できます。");
        }
    }

    private void Collect(string[] args)
    {
        var options = new CliArguments(args, ["out", "min-count", "max"]);
        options.RequireCount(1, int.MaxValue);
        string path = options.Get("out") ?? throw new CliUsageException("--out で候補の保存先を指定してください。");
        int minimum = Number(options, "min-count", 2), limit = Number(options, "max", 200);
        TextFiles.RequireNew(path);
        var files = TermCollector.Files(options.Values);
        var registered = client.Dictionaries().SelectMany(client.Words).Select(word => word.Surface).ToHashSet();

        var texts = new List<string>();
        foreach (var file in files)
        {
            try
            {
                texts.Add(TermCollector.ReadText(file));
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or System.Xml.XmlException)
            {
                output.WriteLine($"読み取れないため除外　{file}　{error.Message}");
            }
        }
        var candidates = TermCollector.Collect(texts, registered, minimum, limit);
        if (candidates.Count == 0)
        {
            output.WriteLine($"{texts.Count}ファイルを調べました。{minimum}回以上出てくる未登録の候補はありません。");
            return;
        }
        TextFiles.WriteNew(path, Csv.Write(candidates
            .Select(item => new[] { item.Reading, item.Surface, "名詞", "", item.Count.ToString(CultureInfo.InvariantCulture) })
            .Prepend([.. WordTable.Header, "出現数"])));
        output.WriteLine($"{texts.Count}ファイルから候補 {candidates.Count}件を保存しました。{path}");
        output.WriteLine($"よみは推定です。よみが空の {candidates.Count(item => item.Reading.Length == 0)}件を含めて見直し、不要な行を消してから csv import で取り込んでください。");
    }

    private void ExportTable(string[] args)
    {
        var options = new CliArguments(args);
        options.RequireCount(2);
        int risky = WordTable.Export(client, client.Find(options[0]), options[1], out int count);
        output.WriteLine($"{count}件を保存しました。{options[1]}");
        if (risky > 0)
            output.WriteLine($"数値・日付・数式に見える項目が {risky}件あります。Excelでは「データ」→「テキストまたはCSVから」で文字列として読み込んでください。");
    }

    private void ImportTable(string[] args)
    {
        var options = new CliArguments(args, ["parts-from", "confirm"]);
        options.RequireCount(2);
        if (options.Get("parts-from") is not (null or "microsoft" or "google"))
            throw new CliUsageException("--parts-from には microsoft または google を指定してください。");
        var result = WordTable.Import(client, client.Find(options[1]), options[0], options.Get("parts-from"), options.Get("confirm"));
        output.WriteLine($"{(result.Applied ? "取り込みました" : "確認のみ（辞書は変更していません）")}　追加 {result.Added}件　登録済み {result.Duplicate}件　取り込めない行 {result.Rejected.Count}件");
        foreach (var issue in result.Rejected) output.WriteLine($"  {issue.Line}行目　{issue.Reason}");
        if (result.Confirmation is not null) output.WriteLine($"取り込むには同じコマンドに次を付けます　--confirm {result.Confirmation}");
    }

    private void Check(string[] args)
    {
        var options = new CliArguments(args, ["out"]);
        if (options.Get("out") is { } path) TextFiles.RequireNew(path);
        var all = client.Dictionaries();
        var targets = options.Values.Count == 0 ? all : options.Values.Distinct().Select(id => all.SingleOrDefault(item => item.Id == id)
            ?? throw new InvalidOperationException($"辞書「{id}」が見つかりません。")).ToArray();
        var findings = DictionaryCheck.Run(targets.Select(item => (item, client.Words(item))).ToArray());

        foreach (var item in findings)
            output.WriteLine($"{Level(item)}　[{item.Dictionary}] {item.Reading} → {item.Surface}　{item.Rule}　{item.Detail}");
        output.WriteLine($"{targets.Count}辞書 {targets.Sum(item => item.WordCount)}語を点検しました。注意 {findings.Count(item => item.Warning)}件　参考 {findings.Count(item => !item.Warning)}件");
        if (options.Get("out") is { } report)
        {
            TextFiles.WriteNew(report, Csv.Write(findings
                .Select(item => new[] { Level(item), item.Rule, item.Dictionary, item.Reading, item.Surface, item.Detail })
                .Prepend(["区分", "種類", "辞書", "よみ", "単語", "内容"])));
            output.WriteLine($"結果を保存しました。{report}");
        }

        static string Level(CheckFinding item) => item.Warning ? "注意" : "参考";
    }

    private void ExportPhone(string[] args)
    {
        var options = new CliArguments(args);
        options.RequireCount(3);
        if (options[1] is not ("gboard" or "mac")) throw new CliUsageException("形式には gboard または mac を指定してください。");
        TextFiles.RequireNew(options[2]);
        var (contents, count, skipped) = PhoneExport.Create(options[1], client.Words(client.Find(options[0])));
        TextFiles.WriteNew(options[2], contents);
        output.WriteLine($"{count}件を保存しました（使えない文字を含む {skipped}件を除外）。{options[2]}");
        output.WriteLine("このファイルは暗号化されません。スマートフォンへ送るときは内容に注意してください。");
    }

    private static int Number(CliArguments options, string name, int fallback) => options.Get(name) is not { } text ? fallback
        : int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value) && value > 0 ? value
        : throw new CliUsageException($"--{name} には1以上の整数を指定してください。");
}
