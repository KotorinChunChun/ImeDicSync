using System.Text;

namespace ImeSync;

internal static class ExternalImeChecks
{
    private static readonly ExternalWord Survey = new("そくりょう", "測量", 1);

    public static void ReadsAndWritesAtokFiles()
    {
        InFolder(folder =>
        {
            var atok = new AtokWordFiles(folder);
            Require(atok.Read("", null) is null, "一覧がないのに読み取りました。");
            var parsed = AtokWordFiles.Parse("!!atok_tango_text_header_1\r\nいちたろう\t一太郎\t固有商品*\t商品名\tしない\r\nわたなべ\t渡辺\t2$\r\nことば\t言葉\r\nか\t書\tカ行五段\r\n", "");
            Require(parsed.Words.SequenceEqual([new("いちたろう", "一太郎", 4, "商品名", "固有商品"), new("わたなべ", "渡辺", 6, "", "固有人姓"),
                new("ことば", "言葉", 1, "", "名詞")]) && parsed.Unsupported.Single().Surface == "書", "ATOKの単語ファイルの読み取り結果が違います。");
            Throws<InvalidDataException>(() => AtokWordFiles.Parse("よみ\t単語\t名詞", ""), "ヘッダーのないファイルを受け入れました。");

            atok.Apply("", [Survey with { Comment = "作業" }], [parsed.Words[0]]);
            byte[] added = File.ReadAllBytes(atok.AddPath);
            Require(added[0] == 0xFF && added[1] == 0xFE && Encoding.Unicode.GetString(added, 2, added.Length - 2) ==
                "!!ATOK_TANGO_TEXT_HEADER_1\r\nそくりょう\t測量\t名詞\t作業\r\n", "登録用ファイルの形式が違います。");
            Require(File.ReadAllText(atok.RemovePath).EndsWith("いちたろう\t一太郎\t固有商品\t商品名\r\n"), "削除用ファイルに元の品詞がありません。");
            atok.Apply("", [], []);
            Require(!File.Exists(atok.AddPath) && !File.Exists(atok.RemovePath), "不要になったファイルが残りました。");

            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            File.WriteAllBytes(atok.ExportedPath, Encoding.GetEncoding(932).GetBytes("!!ATOK_TANGO_TEXT_HEADER_1\r\nよし\t？田\t名詞\r\nそくりょう\t測量\t名詞\r\n"));
            var read = atok.Read("", null)!;
            Require(read.Words.Single().Surface == "測量" && read.Unsupported.Count == 1, "文字が欠けた単語を取り込みます。");
            Require(atok.Read("", read.Stamp) is null, "同じ一覧を読み直しました。");

            Require(atok.Accepts(Survey) && atok.Accepts(new(new string('あ', 32), "あ", 1)) && !atok.Accepts(new(new string('が', 17), "が", 1)) &&
                !atok.Accepts(new("ーあ", "あ", 1)) && !atok.Accepts(new("あ", new string('長', 65), 1)), "ATOKの文字数の制限が違います。");
            Require(atok.Transfer(2) == 1 && atok.Transfer(26) is null && atok.Transfer(40) is null && atok.Transfer(44) is null, "渡せない品詞の扱いが違います。");
        });
    }

    public static void EditsSkkDictionary()
    {
        const string original = ";; okuri-ari entries.\nかk /書/\n;; okuri-nasi entries.\nきしゃ /汽車/記者;新聞/\nそくりょう /測量/\n";
        byte[] bytes = [0xFF, 0xFE, .. Encoding.Unicode.GetBytes(original)];
        string Text(byte[] data) => Encoding.Unicode.GetString(data, 2, data.Length - 2);
        var updated = Text(SkkUserDictionary.Update(bytes, [new("きしゃ", "貴社", 1, "敬称"), new("ａｂｃ", "A/B;C", 1)], [Survey]));
        Require(updated == ";; okuri-ari entries.\nかk /書/\n;; okuri-nasi entries.\nきしゃ /汽車/記者;新聞/貴社;敬称/\nabc /(concat \"A\\057B\\073C\")/\n",
            "SKKのユーザー辞書の編集結果が違います。" + updated);
        Require(Text(SkkUserDictionary.Update(bytes, [], [])) == original, "変更がないのに辞書が変わりました。");
        Throws<InvalidDataException>(() => SkkUserDictionary.Update(Encoding.UTF8.GetBytes(original), [], []), "別の文字コードの辞書を書き換えます。");

        InFolder(folder =>
        {
            string path = Path.Combine(folder, "userdict.txt");
            File.WriteAllBytes(path, bytes);
            int stops = 0;
            bool restarted = true;
            var skk = new SkkUserDictionary(Path.Combine(folder, "state"), path, () =>
            {
                // The manager saves the words it holds when it ends.
                if (stops++ == 0) File.WriteAllBytes(path, [0xFF, 0xFE, .. Encoding.Unicode.GetBytes(original + "あらた /新/\n")]);
            }, () => { bool result = restarted; restarted = false; return result; });
            skk.Apply("", [new("きしゃ", "A/B", 1)], []);
            var words = skk.Read("", null).Words;
            Require(stops == 2 && words.Any(word => word.Surface == "新") && words.Count(word => word.Surface == "A/B") == 1,
                "終了時に保存された単語を失うか、再起動した管理プロセスを見落とします。");
            var busy = new SkkUserDictionary(Path.Combine(folder, "state"), path, () => { }, () => true);
            Throws<IOException>(() => busy.Apply("", [Survey], []), "使用中の辞書への反映を完了扱いにしました。");
        });
    }

    public static void SyncsMozcDatabase()
    {
        InFolder(folder =>
        {
            var mozc = new MozcDictionary(Path.Combine(folder, "state"), Path.Combine(folder, "user_dictionary.db"));
            Require(mozc.Read("業務", null)!.Words.Count == 0, "空の辞書を読めません。");
            mozc.Apply("業務", [Survey, new("かく", "描く", 26, "動詞")], []);
            mozc.Apply("別", [new("べつ", "別", 1)], []);
            mozc.Apply("業務", [new("ついか", "追加", 1)], [Survey]);
            Require(mozc.Read("業務", null)!.Words.ToHashSet().SetEquals([new("かく", "描く", 26, "動詞"), new("ついか", "追加", 1)]) &&
                mozc.Read("別", null)!.Words.Count == 1, "Mozcの辞書の内容が違います。");
        });
    }

    public static void PlansBothDirections()
    {
        var atok = new AtokWordFiles("unused");
        var mozc = new MozcDictionary("unused", Path.Combine(Path.GetTempPath(), "unused.db"));
        var skk = new SkkUserDictionary("unused", "unused", () => { }, () => false);
        foreach (var kind in new[] { ImeKind.Microsoft, ImeKind.Google })
        {
            DictionaryWord Here(string reading, string surface, uint part = 1) => kind == ImeKind.Google ? new(reading, surface, part)
                : LocalSyncPlan.TryConvert(new(reading, surface, part), ImeKind.Microsoft, out var word) ? word : throw new InvalidOperationException();
            var link = new ExternalImeLink(ExternalImeKind.Mozc, new(kind, "test"), "id", "業務")
            {
                Base = [new("abc", "英字", 1), new("けした", "こちらで削除", 1), new("きえた", "相手で削除", 1)]
            };
            var dictionary = new ImeDictionary(link.Dictionary, "業務",
                [Here("abc", "英字"), Here("きえた", "相手で削除"), Here("こちら", "こちらで追加"), Here("かく", "書く", 26)], "id");
            var read = new ExternalRead([new("ABC", "英字", 1), new("けした", "こちらで削除", 1), new("あいて", "相手で追加", 1), new("よくせい", "抑制", 44)], [], "");

            var plan = ExternalSyncPlan.Create(mozc, dictionary, link, read);
            Require(plan.ToIme.Select(word => word.Surface).Order().SequenceEqual(new[] { "こちらで追加", "書く" }.Order()) &&
                plan.RemoveFromIme.Single().Surface == "こちらで削除" && plan.RemoveFromDictionary.Single().Surface == "相手で削除" &&
                plan.ToDictionary.Count == (kind == ImeKind.Google ? 2 : 1) && plan.Unsupported == (kind == ImeKind.Google ? 0 : 1), "Mozcとの差分が違います。");
            // Applying the plan has to lead to a state with nothing left to do.
            var after = dictionary with { Words = [.. dictionary.Words.Except(plan.RemoveFromDictionary), .. plan.ToDictionary] };
            var there = new ExternalRead([.. read.Words.Except(plan.RemoveFromIme), .. plan.ToIme], [], "");
            var settled = ExternalSyncPlan.Create(mozc, after, link with { Base = plan.NextBase }, there);
            Require(settled.ToIme.Count + settled.RemoveFromIme.Count + settled.ToDictionary.Count + settled.RemoveFromDictionary.Count == 0,
                "反映した後も差分が残ります。");

            Require(ExternalSyncPlan.Create(mozc, dictionary, link, new([], [], "")) is { RemoveFromDictionary.Count: 0, Held.Count: 2 },
                "空になった相手から削除を伝えます。");
            var held = ExternalSyncPlan.Create(atok, dictionary, link, read);
            Require(held is { RemoveFromDictionary.Count: 0, Held.Count: 1, Unsupported: >= 1 } && held.ToIme.Single().Surface == "こちらで追加",
                "ATOKの一覧にない単語を確認なしで削除します。");
            var waiting = link with { Base = held.NextBase, Held = held.Held };
            var repeated = ExternalSyncPlan.Create(atok, after, waiting with { Held = [] }, null);
            Require(repeated.ToIme.Any(word => word.Surface == "こちらで追加") && repeated.RemoveFromIme.Any(word => word.Surface == "こちらで削除"),
                "ATOKに取り込むまで残すべき変更が消えました。");
            var returned = ExternalSyncPlan.Create(atok, dictionary, waiting, null, ExternalDeletionDecision.ReturnToIme);
            Require(returned.Held.Count == 0 && returned.ToIme.Any(word => word.Surface == "相手で削除"), "保留した単語をATOKへ戻せません。");
            var deleted = ExternalSyncPlan.Create(atok, dictionary, waiting, null, ExternalDeletionDecision.DeleteFromDictionary);
            Require(deleted.RemoveFromDictionary.Single().Surface == "相手で削除", "保留した単語を辞書から削除できません。");

            var mirror = ExternalSyncPlan.Create(skk, dictionary, link, read);
            Require(mirror is { ToDictionary.Count: 0, RemoveFromDictionary.Count: 0 } && mirror.ToIme.Count == 2 && mirror.RemoveFromIme.Count == 1,
                "SKKの学習内容を取り込むか、登録した単語を反映しません。");
        }
    }

    private static void InFolder(Action<string> action)
    {
        var folder = Directory.CreateTempSubdirectory("imesync-external-checks-");
        try { action(folder.FullName); }
        finally { folder.Delete(recursive: true); }
    }

    private static void Throws<T>(Action action, string message) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException(message);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
