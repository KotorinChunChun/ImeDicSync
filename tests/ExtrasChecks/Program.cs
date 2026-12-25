using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using ImeDicSync.Extras;

namespace ImeSync;

internal static class Program
{
    private const string Microsoft = "microsoft:test";
    private const string Google = "google:test";

    public static int Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        var root = Directory.CreateTempSubdirectory("imedicsync-extras-checks-");
        (string Name, Action<Fixture> Run)[] cases =
        [
            ("CSVの書き出しと再取り込みで内容が変わらない", RoundTripsCsv),
            ("CSVの取り込みは確認値を指定するまで書き込まない", ImportsAfterConfirmation),
            ("確認後にCSVが変わったら取り込まない", RejectsChangedCsv),
            ("取り込めない行をCSVの行番号で示す", ReportsCsvLines),
            ("Excelが保存したShift_JISのCSVを読み取る", ReadsShiftJis),
            ("既存ファイルを上書きしない", KeepsExistingFiles),
            ("よみ、重複、表記ゆれ、機密の点検", ChecksWords),
            ("Gboard用とMac用への変換", ExportsForPhones),
            ("文書から未登録の用語を集めて取り込む", CollectsTerms)
        ];
        int failures = 0;
        try
        {
            foreach (var (name, run) in cases)
            {
                try
                {
                    using var fixture = new Fixture(root.CreateSubdirectory(Guid.NewGuid().ToString("N")));
                    run(fixture);
                    Console.WriteLine($"成功　{name}");
                }
                catch (InvalidOperationException error) when (error.InnerException is
                    System.Runtime.InteropServices.COMException { HResult: unchecked((int)0x80040111) or unchecked((int)0x80040154) })
                {
                    Console.WriteLine($"省略　{name}　このWindowsには日本語の読みの推定がありません。");
                }
                catch (Exception error)
                {
                    failures++;
                    Console.Error.WriteLine($"失敗　{name}　{error.GetType().Name}　{error.Message}");
                }
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
        Console.WriteLine(failures == 0 ? $"{cases.Length}件に失敗なし" : $"{failures}/{cases.Length}件失敗");
        return failures == 0 ? 0 : 1;
    }

    private static void RoundTripsCsv(Fixture fixture)
    {
        fixture.Add(Microsoft, new("かんま", "a,b \"c\"", 100, "注記,あり"), new("すう", "0120", 100));
        string output = fixture.Run("csv", "export", Microsoft, fixture.File("words.csv"));
        Require(output.Contains("2件") && output.Contains("見える項目が 1件"), "件数またはExcelの注意がありません。");
        Require(File.ReadAllBytes(fixture.File("words.csv")).AsSpan().StartsWith(Encoding.UTF8.Preamble), "ExcelがUTF-8と判別できません。");

        output = fixture.Run("csv", "import", fixture.File("words.csv"), Microsoft);
        Require(output.Contains("追加 0件　登録済み 2件　取り込めない行 0件") && !output.Contains("--confirm"), "書き出した内容と一致しません。" + output);
        fixture.Confirm("csv", "import", fixture.File("words.csv"), Google, "--parts-from", "microsoft");
        Require(fixture.Words(Google).SequenceEqual([new("かんま", "a,b \"c\"", 1, "注記,あり"), new("すう", "0120", 1)]),
            "別のIMEの品詞に変換して取り込めません。");
    }

    private static void ImportsAfterConfirmation(Fixture fixture)
    {
        // Column order and extra columns are free; a missing part of speech means a noun.
        fixture.Write("words.csv", "単語,出現数,よみ\r\n基準点,3,きじゅんてん\r\n\"改,行\",1,かいぎょう\r\n");
        string[] command = ["csv", "import", fixture.File("words.csv"), Google];
        string output = fixture.Run(command);
        Require(output.Contains("辞書は変更していません") && fixture.Words(Google).Length == 0, "確認前に書き込みました。");
        fixture.Confirm(command);
        Require(fixture.Words(Google).SequenceEqual([new("きじゅんてん", "基準点", 1), new("かいぎょう", "改,行", 1)]), "取り込んだ内容が違います。");
        Require(!Directory.EnumerateFiles(Path.Combine(Path.GetTempPath(), "ImeDicSync.Extras")).Any(), "辞書の内容を含む一時ファイルが残りました。");
    }

    private static void RejectsChangedCsv(Fixture fixture)
    {
        fixture.Write("words.csv", "よみ,単語\r\nきじゅんてん,基準点\r\n");
        string[] command = ["csv", "import", fixture.File("words.csv"), Google];
        string confirmation = Confirmation(fixture.Run(command));
        fixture.Write("words.csv", "よみ,単語\r\nきじゅんてん,別の語\r\n");
        MustReject<InvalidOperationException>(() => fixture.Run([.. command, "--confirm", confirmation]));
        Require(fixture.Words(Google).Length == 0, "確認していない内容を書き込みました。");
    }

    private static void ReportsCsvLines(Fixture fixture)
    {
        fixture.Write("words.csv", "よみ,単語,品詞\r\n,よみなし,名詞\r\n\r\nふくすう,\"二\r\n行\",名詞\r\nひんし,品詞違い,存在しない品詞\r\n#よみ,記号,名詞\r\nただしい,正しい,名詞\r\n");
        string output = fixture.Run("csv", "import", fixture.File("words.csv"), Google);
        Require(output.Contains("追加 1件") && output.Contains("取り込めない行 4件"), "件数が違います。" + output);
        foreach (var line in new[] { "2行目　よみが空", "4行目　改行", "6行目　", "7行目　よみの先頭" })
            Require(output.Contains(line), $"「{line}」がありません。{output}");
        fixture.Write("bad.csv", "読み,語\r\nあ,い\r\n");
        MustReject<InvalidDataException>(() => fixture.Run("csv", "import", fixture.File("bad.csv"), Google));
    }

    private static void ReadsShiftJis(Fixture fixture)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        File.WriteAllBytes(fixture.File("words.csv"), Encoding.GetEncoding(932).GetBytes("よみ,単語\r\nたかさき,髙﨑\r\n"));
        fixture.Confirm("csv", "import", fixture.File("words.csv"), Microsoft);
        Require(fixture.Words(Microsoft).Single().Surface == "髙﨑", "文字が化けました。");
    }

    private static void KeepsExistingFiles(Fixture fixture)
    {
        fixture.Add(Google, new DictionaryWord("よみ", "単語", 1));
        fixture.Write("existing", "keep");
        foreach (var command in new[] { new[] { "csv", "export", Google }, ["check", Google, "--out"], ["phone", "export", Google, "mac"], ["collect", fixture.File("existing"), "--out"] })
            MustReject<IOException>(() => fixture.Run([.. command, fixture.File("existing")]));
        Require(File.ReadAllText(fixture.File("existing")) == "keep", "既存ファイルを変更しました。");
    }

    private static void ChecksWords(Fixture fixture)
    {
        // Assembled at run time so that the public-tree scan does not take the sample for a real token.
        string token = "gh" + "p_" + new string('a', 30);
        fixture.Add(Google,
            new("カナ", "仮名", 1), new("あ", "亜", 1), new("ゆれ", "ABC", 1), new("ゆれ", "ＡＢＣ", 1),
            new("めーる", "someone@example.com", 1), new("でんわ", "03-1234-5678", 1), new("とーくん", token, 1),
            new("ぱすわーど", "Secret-123", 1), new("ぱすわーど", "パスワード", 1), new("ふつう", "普通の語", 1));
        string output = fixture.Run("check", Google, "--out", fixture.File("report.csv"));
        foreach (var expected in new[] { "注意　[合成辞書] カナ", "参考　[合成辞書] あ", "表記ゆれ", "メールアドレス", "電話番号", "アクセストークン", "→ Se…　機密の可能性　パスワード", "1辞書 10語" })
            Require(output.Contains(expected), $"「{expected}」がありません。{output}");
        string report = File.ReadAllText(fixture.File("report.csv"));
        Require(!(output + report).Contains(token) && !(output + report).Contains("Secret-123"), "機密らしい値をそのまま出力しました。");
        Require(!output.Contains("普通の語") && !output.Contains("→ パスワード"), "問題のない語を報告しました。");

        var words = new[] { new WordRow("めーる", "someone@example.com", "名詞", "") };
        DictionaryInfo Info(string id, bool shared) => new(id, "google", id, 1, shared);
        Require(DictionaryCheck.Run([(Info("a", true), words)]).Single().Warning, "PC間同期中の辞書の機密を注意として示しません。");
        var repeated = DictionaryCheck.Run([(Info("a", false), words), (Info("b", false), words)]);
        Require(repeated.Count == 3 && repeated.Single(item => item.Rule == "辞書間の重複") is { Dictionary: "a、b", Surface: "so…" }, "辞書間の重複を確認できません。");
    }

    private static void ExportsForPhones(Fixture fixture)
    {
        fixture.Add(Google, new("あんど", "R&D <部>", 1), new("めも", "メモ", 1));
        fixture.Run("phone", "export", Google, "gboard", fixture.File("gboard.zip"));
        using (var archive = ZipFile.OpenRead(fixture.File("gboard.zip")))
        using (var reader = new StreamReader(archive.GetEntry("dictionary.txt")!.Open()))
            Require(reader.ReadToEnd() == "# Gboard Dictionary version:1\nあんど\tR&D <部>\t\nめも\tメモ\t\n", "Gboardの形式が違います。");

        fixture.Run("phone", "export", Google, "mac", fixture.File("words.plist"));
        using var plist = System.Xml.XmlReader.Create(fixture.File("words.plist"),
            new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Ignore });
        var entries = XDocument.Load(plist).Root!.Element("array")!.Elements("dict").Select(item => string.Join('|', item.Elements().Select(value => value.Value)));
        Require(entries.SequenceEqual(["phrase|R&D <部>|shortcut|あんど", "phrase|メモ|shortcut|めも"]), "Macの形式が違います。");
        MustReject<CliUsageException>(() => fixture.Run("phone", "export", Google, "other", fixture.File("x")));
    }

    private static void CollectsTerms(Fixture fixture)
    {
        fixture.Add(Google, new DictionaryWord("ひょうていてん", "標定点", 1));
        var documents = Directory.CreateDirectory(fixture.File("docs")).FullName;
        File.WriteAllText(Path.Combine(documents, "a.txt"), "標定点を使う。基準点測量の情報。SharePointに置く。株式会社。一度だけ出る点群処理。");
        Zip(Path.Combine(documents, "b.docx"), "word/document.xml",
            "<w:document xmlns:w=\"w\"><w:p><w:r><w:t>基準点</w:t></w:r><w:r><w:t>測量と標定点と株式会社</w:t></w:r></w:p></w:document>");
        Zip(Path.Combine(documents, "c.xlsx"), "xl/sharedStrings.xml",
            "<sst xmlns=\"s\"><si><t>SharePoint</t></si><si><t>ジオイドモデル</t><rPh><t>ジオイドモデル</t></rPh></si></sst>");
        File.WriteAllText(Path.Combine(documents, "broken.docx"), "not a zip");
        File.WriteAllText(Path.Combine(documents, "ignored.bin"), "基準点測量 基準点測量");

        string output = fixture.Run("collect", documents, "--out", fixture.File("terms.csv"));
        Require(output.Contains("3ファイルから候補 2件") && output.Contains("broken.docx"), output);
        var rows = Csv.Read(TextFiles.Read(fixture.File("terms.csv"))).Select(row => string.Join('|', row.Fields)).ToArray();
        Require(rows.SequenceEqual(["よみ|単語|品詞|コメント|出現数", "|SharePoint|名詞||2", "きじゅんてんそくりょう|基準点測量|名詞||2"]), string.Join(" / ", rows));

        output = fixture.Confirm("csv", "import", fixture.File("terms.csv"), Google);
        Require(output.Contains("追加 1件") && output.Contains("2行目　よみが空") && fixture.Words(Google).Length == 2, "集めた語を取り込めません。" + output);
    }

    private static void Zip(string path, string entry, string contents)
    {
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        using var writer = new StreamWriter(archive.CreateEntry(entry).Open());
        writer.Write(contents);
    }

    private static string Confirmation(string output) => output.Split("--confirm ")[1].Trim();

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void MustReject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException("拒否する必要がある操作が成功しました。");
    }

    private sealed class Fixture : IDisposable
    {
        private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        private readonly DirectoryInfo files;
        private readonly TestReplica replica;
        private readonly DictionaryClient client;

        public Fixture(DirectoryInfo root)
        {
            files = root.CreateSubdirectory("files");
            replica = new TestReplica(root.CreateSubdirectory("state").FullName, ImeKind.Microsoft);
            var commands = new CliCommands(replica.Service, TextReader.Null, false);
            client = new DictionaryClient(args => JsonSerializer.SerializeToElement(commands.ExecuteAsync(args).GetAwaiter().GetResult(), Json));
        }

        public string File(string name) => Path.Combine(files.FullName, name);
        public void Write(string name, string text) => System.IO.File.WriteAllText(File(name), text);

        public string Run(params string[] args)
        {
            var output = new StringWriter();
            new ExtrasCommands(client, output).Execute(args);
            return output.ToString();
        }

        public string Confirm(params string[] args) => Run([.. args, "--confirm", Confirmation(Run(args))]);

        public void Add(string id, params DictionaryWord[] words)
        {
            var dictionary = Dictionary(id);
            dictionary.Apply(dictionary.Id, words.Select(word => new WordChange(null, word)).ToArray(), dictionary.Identity);
        }

        public DictionaryWord[] Words(string id) => [.. Dictionary(id).Read().Single().Words];
        public void Dispose() => replica.Dispose();

        private TestReplica.TestDictionary Dictionary(string id) => id == Microsoft ? replica.Primary : replica.Secondary;
    }
}
