using System.Text.Json;

namespace ImeSync;

internal static class Program
{
    private const string Microsoft = "microsoft:test";
    private const string Google = "google:test";
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static async Task<int> Main()
    {
        const string prefix = "imesync-cli-checks-";
        string temporary = Path.GetFullPath(Path.GetTempPath());
        string path = Path.GetFullPath(Path.Combine(temporary, prefix + Guid.NewGuid().ToString("N")));
        int passed = 0;
        int failures = 0;

        try
        {
            var root = Directory.CreateDirectory(path);
            (string Name, Func<DirectoryInfo, Task> Run)[] cases =
            [
                ("辞書と品詞の一覧", ListsDictionariesAndParts),
                ("辞書コピーの選択語、差分の採用、単発実行", CopiesSelectedWords),
                ("設定の破損後にCLIで初期化・復元し、両辞書の単語を保持", RepairsSettings),
                ("単独Google辞書の削除と保留中の内容変更を保護", RemovesStandaloneGoogleDictionary),
                ("両IMEを起点に共有辞書を作成・同期・削除", SharesNewDictionaryPairs),
                ("辞書の引数を確認し既存辞書を保護", RejectsInvalidDictionaryCommands),
                ("単語の登録、検索、変更、削除", EditsWords),
                ("不正な引数から辞書を保護", RejectsInvalidEdits),
                ("PC内共有の確認、開始、双方向の反映、解除", SharesLocally),
                ("既存語を引き継いでPC内共有先を交換", ReplacesLocalPeer),
                ("同期済みと保留中の相手を候補から除外し、相手の取り違いを防ぐ", ListsAvailableSyncPeers),
                ("Microsoft追加辞書から同名のGoogle辞書を作成", CreatesSameNameGooglePeer),
                ("Google辞書から同名のMicrosoft辞書を作成・再利用・切替", SyncsFromGoogleByName),
                ("名前を指定して両IMEから相手を新規作成", CreatesNamedPeers),
                ("既存の同名辞書を再利用し、別名の共有を明示的に交換", UsesExistingSameNameGooglePeer),
                ("同名辞書の競合とプレビュー後の変更を拒否", RejectsAmbiguousOrChangedSameNameGooglePeer),
                ("同期フォルダーの登録、辞書設定、切替、同期停止", SelectsCloudConnection),
                ("競合の一覧、候補の表示、解決", ResolvesCloudConflict),
                ("両IMEの辞書ツール起動コマンド", OpensDictionaryTools),
                ("同じ状態フォルダーで操作を直列化", SerializesOperations),
                ("ATOKとMozcの接続、双方向の反映、削除の保留、解除", SyncsExternalImes),
                ("別配置を保護して旧サインイン起動だけを解除", ConfiguresStartup)
            ];
            foreach (var (name, run) in cases)
            {
                try
                {
                    await run(root.CreateSubdirectory($"case-{passed + failures + 1}"));
                    passed++;
                    Console.WriteLine($"成功　{name}");
                }
                catch (Exception error)
                {
                    failures++;
                    Console.Error.WriteLine($"失敗　{name}　{error.GetType().Name}　{error.Message}");
                }
            }
        }
        catch (Exception error)
        {
            failures++;
            Console.Error.WriteLine($"試験を開始できませんでした　{error.GetType().Name}　{error.Message}");
        }
        finally
        {
            try
            {
                if (Directory.Exists(path) &&
                    Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(path)!)
                        .Equals(Path.TrimEndingDirectorySeparator(temporary), StringComparison.OrdinalIgnoreCase) &&
                    Path.GetFileName(path).StartsWith(prefix, StringComparison.Ordinal))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
            catch (Exception error)
            {
                failures++;
                Console.Error.WriteLine($"試験用データの後片付けに失敗　{error.GetType().Name}　{error.Message}");
            }
        }

        Console.WriteLine($"{passed}/{passed + failures}件成功");
        return failures == 0 ? 0 : 1;
    }


    private static async Task CopiesSelectedWords(DirectoryInfo root)
    {
        var ms = new TestReplica.TestDictionary(ImeKind.Microsoft);
        var google = new TestReplica.TestDictionary(ImeKind.Google);
        var source = new DictionaryWord("こぴー", "複製", 100, "元のコメント");
        var destination = source with { PartOfSpeech = 1, Comment = "先のコメント" };
        ms.Apply(ms.Id, [new(null, source), new(null, new("べつ", "除外語", 100))], ms.Identity);
        google.Apply(google.Id, [new(null, destination)], google.Identity);
        using var fixture = new Fixture(root, ms, google);
        var sourceList = await fixture.Command("words", "list", Microsoft, "--search", "複製");
        var id = sourceList.GetProperty("words")[0].GetProperty("copyId").GetString()!;
        var args = new[] { "dictionaries", "copy", Microsoft, Google, "--words", id };
        var preview = await fixture.Command(args);
        Require(!preview.GetProperty("applied").GetBoolean(), "コピーを確定せずに適用しました。");
        var conflict = preview.GetProperty("conflicts").EnumerateArray().Single();
        var option = conflict.GetProperty("options").EnumerateArray().Single(item => item.GetProperty("fromSource").GetBoolean());
        var choice = $"{conflict.GetProperty("id").GetString()}={option.GetProperty("id").GetString()}";
        var confirm = preview.GetProperty("confirmation").GetString()!;
        await MustReject<ArgumentException>(() => fixture.Command([.. args, "--confirm", confirm]));
        Require((await fixture.Words(Google)).SequenceEqual([destination]), "未選択の差分をコピーしました。");
        await fixture.Command([.. args, "--confirm", confirm, "--keep", choice]);
        Require((await fixture.Words(Google)).SequenceEqual([destination with { Comment = source.Comment }]) &&
            (await fixture.Command("share", "list")).GetProperty("links").GetArrayLength() == 0,
            "選択語のみのコピー、コメントの採用、または同期設定の保護に失敗しました。");
    }

    private static async Task RepairsSettings(DirectoryInfo root)
    {
        using var fixture = new Fixture(root);
        await fixture.Command("words", "add", Google, "しゅうふく", "修復検証語", "1");
        await fixture.Command("share", "set", Google, Microsoft, "--include-existing");
        var saved = (await fixture.Command("repair", "backup")).GetProperty("backup");
        var id = saved.GetProperty("id").GetString()!;
        Require(saved.GetProperty("linkCount").GetInt32() == 1, "PC内共有の設定を退避できません。");

        string database = Path.Combine(root.FullName, "local-sync.sqlite3");
        await File.WriteAllTextAsync(database, "invalid dictionary management settings");
        var list = (await fixture.Command("repair", "list")).GetProperty("backups");
        Require(list.EnumerateArray().Any(item => item.GetProperty("id").GetString() == id), "破損後に設定バックアップを選べません。");
        var reset = await fixture.Command("repair", "reset");
        Require(!reset.GetProperty("applied").GetBoolean() && File.Exists(database), "確認前に初期化しました。");
        await MustReject<InvalidOperationException>(() => fixture.Command("repair", "reset", "--confirm", "wrong"));
        var cleared = await fixture.Command("repair", "reset", "--confirm", reset.GetProperty("confirmation").GetString()!);
        Require(Directory.Exists(cleared.GetProperty("archiveDirectory").GetString()), "破損した管理ファイルを退避できません。");
        Require((await fixture.Command("share", "list")).GetProperty("links").GetArrayLength() == 0, "初期化後にもPC内共有が残りました。");
        var restore = await fixture.Command("repair", "restore", id);
        Require(!restore.GetProperty("applied").GetBoolean(), "確認前に復元しました。");
        await fixture.Command("repair", "restore", id, "--confirm", restore.GetProperty("confirmation").GetString()!);
        Require((await fixture.Command("share", "list")).GetProperty("links").GetArrayLength() == 1, "PC内共有を復元できません。");
        foreach (var dictionary in new[] { Microsoft, Google })
            Require((await fixture.Words(dictionary)).Single().Surface == "修復検証語", "修復中に辞書の登録語が変わりました。");
    }

    private static async Task RemovesStandaloneGoogleDictionary(DirectoryInfo root)
    {
        var google = new LifecycleDictionary(ImeKind.Google, allowStandaloneRemoval: true);
        using var fixture = new Fixture(root, new LifecycleDictionary(ImeKind.Microsoft), google);
        await fixture.Command("words", "add", Google, "もと", "削除候補語", "1");
        await fixture.Command("share", "set", Google, Microsoft, "--include-existing");

        var initial = await fixture.Command("dictionaries", "delete", Google);
        Require(initial.GetProperty("targets").GetArrayLength() == 1, "削除対象は選んだ単独のGoogle辞書です。");
        var firstToken = initial.GetProperty("confirmation").GetString()!;

        await fixture.Command("words", "edit", Google, "もと", "削除候補語", "1", "--comment", "同件数で内容変更");
        await MustReject<InvalidOperationException>(() => fixture.Command("dictionaries", "delete", Google, "--confirm", firstToken));

        var refreshed = await fixture.Command("dictionaries", "delete", Google);
        google.StandaloneRemovalBlocked = true;
        await MustReject<IOException>(() => fixture.Command("dictionaries", "delete", Google, "--confirm",
            refreshed.GetProperty("confirmation").GetString()!));
        var original = (await fixture.Words(Google)).Single();
        google.Apply(new(ImeKind.Google, "test"), [new(original, original with { Comment = "保留後に純正側で変更" })], "existing");
        google.StandaloneRemovalBlocked = false;
        var resumed = await fixture.Command("sync", "--local");
        Require(resumed.GetProperty("messages")[0].GetString()!.Contains("中止しました"),
            "書き込みできるようになっても変更済み辞書の削除を再開しない必要があります。");
        Require((await fixture.Words(Google)).Single().Comment == "保留後に純正側で変更", "保留後に変更した内容が失われました。");

        var final = await fixture.Command("dictionaries", "delete", Google);
        await fixture.Command("dictionaries", "delete", Google, "--confirm", final.GetProperty("confirmation").GetString()!);
        Require((await fixture.Words(Microsoft)).Length == 1, "選んでいないMicrosoft辞書の単語を保持します。");
        await MustReject<InvalidOperationException>(() => fixture.Command("words", "list", Google));
    }


    private static async Task ListsDictionariesAndParts(DirectoryInfo root)
    {
        using var fixture = new Fixture(root);
        var status = await fixture.Command("status");
        var dictionaries = status.GetProperty("dictionaries").EnumerateArray().ToArray();
        Require(dictionaries.Length == 2 && dictionaries.Select(item => item.GetProperty("id").GetString())
            .ToHashSet().SetEquals([Microsoft, Google]), "両IMEの辞書IDが表示されません。");
        Require(dictionaries.All(item => item.GetProperty("wordCount").GetInt32() == 0 && !item.TryGetProperty("words", out _)),
            "状態表示には件数を出し、本文は含めません。");
        Require((await fixture.Command("dictionaries", "google")).GetProperty("dictionaries")[0]
            .GetProperty("id").GetString() == Google, "IME別の絞り込みが一致しません。");
        foreach (var (ime, code) in new[] { ("microsoft", 100), ("google", 1) })
        {
            Require((await fixture.Command("parts", ime)).GetProperty("parts")[0].GetProperty("code").GetInt32() == code,
                "品詞一覧がIMEと一致しません。");
        }
    }

    private static async Task SharesNewDictionaryPairs(DirectoryInfo root)
    {
        using var fixture = new Fixture(root, new LifecycleDictionary(ImeKind.Microsoft), new LifecycleDictionary(ImeKind.Google));
        var pairs = new List<(string SourceId, string PeerId)>();
        foreach (var (source, counterpart, name, part) in new[]
        {
            ("microsoft", "google", "Microsoft 起点の合成共有", "100"),
            ("google", "microsoft", "Google 起点の合成共有", "1")
        })
        {
            var created = await fixture.Command("dictionaries", "create", source, name);
            var dictionaries = created.GetProperty("dictionaries").EnumerateArray().ToArray();
            var pair = dictionaries.Where(item => item.GetProperty("name").GetString() == name).ToArray();
            Require(dictionaries.Length == 4 + pairs.Count * 2 && pair.Length == 2 && pair.All(item =>
                    item.GetProperty("localShared").GetBoolean() &&
                    item.GetProperty("wordCount").GetInt32() == 0 && !item.TryGetProperty("words", out _)),
                "両IMEに空の共有辞書を作成できません。");
            string originId = pair.Single(item => item.GetProperty("ime").GetString() == source).GetProperty("id").GetString()!;
            string peerId = pair.Single(item => item.GetProperty("ime").GetString() == counterpart).GetProperty("id").GetString()!;
            var links = created.GetProperty("links");
            Require(links.GetArrayLength() == pairs.Count + 1 && links.EnumerateArray().Any(link =>
                    link.GetProperty(source).GetString() == originId && link.GetProperty(counterpart).GetString() == peerId &&
                    link.GetProperty("active").GetBoolean()),
                "作成した辞書の共有が有効になりません。");
            pairs.Add((originId, peerId));

            await fixture.Command("words", "add", originId, "じしょついか", "共有の合成語", part);
            Require(await fixture.Words(peerId) is [{ Surface: "共有の合成語" }],
                "追加辞書から相手IMEの追加辞書へ単語を反映できません。");
        }

        for (int index = 0; index < pairs.Count; index++)
        {
            var proposal = await fixture.Command("dictionaries", "delete", pairs[index].PeerId);
            Require(!proposal.GetProperty("applied").GetBoolean() && proposal.GetProperty("targets").GetArrayLength() == 2,
                "削除の確定前に消える両辞書を表示して辞書を保持する必要があります。");
            Require(proposal.GetProperty("targets").EnumerateArray().All(item =>
                item.GetProperty("wordCount").GetInt32() >= 0 && item.TryGetProperty("ime", out _) && item.TryGetProperty("name", out _)),
                "削除対象にIME、辞書名、単語数を表示する必要があります。");
            await MustReject<InvalidOperationException>(() => fixture.Command("dictionaries", "delete", pairs[index].PeerId, "--confirm", "stale"));
            var confirmed = await fixture.Command("dictionaries", "delete", pairs[index].PeerId, "--confirm",
                proposal.GetProperty("confirmation").GetString()!);
            Require(confirmed.GetProperty("applied").GetBoolean(), "対象を確認した削除を実行する必要があります。");
            var removed = confirmed.GetProperty("summary");
            var remaining = pairs.Skip(index + 1).ToArray();
            Require(removed.GetProperty("links").GetArrayLength() == remaining.Length &&
                removed.GetProperty("dictionaries").EnumerateArray().Select(item => item.GetProperty("id").GetString())
                    .ToHashSet().SetEquals([Microsoft, Google, .. remaining.SelectMany(pair => new[] { pair.SourceId, pair.PeerId })]),
                "指定した辞書のペアだけを削除できません。");
        }
    }

    private static async Task RejectsInvalidDictionaryCommands(DirectoryInfo root)
    {
        using var fixture = new Fixture(root, new LifecycleDictionary(ImeKind.Microsoft), new LifecycleDictionary(ImeKind.Google));
        await MustReject<CliUsageException>(() => fixture.Command("dictionaries", "create", "unknown", "合成辞書"));
        await MustReject<CliUsageException>(() => fixture.Command("dictionaries", "create", "google"));
        await MustReject<CliUsageException>(() => fixture.Command("dictionaries", "delete", "invalid-id"));
        await MustReject<CliUsageException>(() => fixture.Command("dictionaries", "delete", Microsoft, "--unknown"));
        await MustReject<InvalidOperationException>(() => fixture.Command("dictionaries", "delete", Microsoft));
        await MustReject<InvalidOperationException>(() => fixture.Command("dictionaries", "delete", Google));

        foreach (var (ime, id) in new[] { ("microsoft", Microsoft), ("google", Google) })
        {
            var dictionaries = (await fixture.Command("dictionaries", ime)).GetProperty("dictionaries");
            Require(dictionaries.GetArrayLength() == 1 && dictionaries[0].GetProperty("id").GetString() == id,
                "辞書一覧のIME別絞り込みまたは既存辞書が変更されました。");
        }
    }

    private static async Task EditsWords(DirectoryInfo root)
    {
        using var fixture = new Fixture(root);
        await fixture.Command("words", "add", Microsoft, "しけん", "試験語", "100", "--comment", "合成コメント");
        Require((await fixture.Words(Google)).Length == 0, "未共有の辞書に単語が反映されました。");
        var matches = await fixture.Words(Microsoft, "合成");
        Require(matches is [{ Surface: "試験語", Comment: "合成コメント" }], "コメントによる検索結果が一致しません。");
        var unrelated = await fixture.Words(Microsoft, "対象外");
        Require(unrelated.Length == 0, "検索条件と異なる単語が表示されました。");

        await fixture.Command("words", "edit", Microsoft, "しけん", "試験語", "100",
            "--reading", "かいめい", "--surface", "改名試験", "--comment=");
        Require(await fixture.Words(Microsoft) is [{ Reading: "かいめい", Surface: "改名試験", Comment: "" }],
            "読み、表記、コメントが更新されません。");
        await fixture.Command("words", "delete", Microsoft, "かいめい", "改名試験", "100");
        Require((await fixture.Words(Microsoft)).Length == 0, "指定の語を削除できません。");
    }

    private static async Task RejectsInvalidEdits(DirectoryInfo root)
    {
        using var fixture = new Fixture(root);
        await fixture.Command("words", "add", Microsoft, "ご", "合成語", "100");
        await MustReject<CliUsageException>(() => fixture.Command("words", "edit", Microsoft, "ご", "合成語", "100"));
        await MustReject<CliUsageException>(() => fixture.Command("words", "edit", Microsoft, "ご", "合成語", "100",
            "--surface", "変更語", "--pos", "名詞"));
        await MustReject<CliUsageException>(() => fixture.Command("words", "delete", Microsoft, "ご", "合成語", "100",
            "--match-variant"));
        await MustReject<InvalidOperationException>(() => fixture.Command("words", "delete", Microsoft, "ご", "別の語", "100"));
        Require(await fixture.Words(Microsoft) is [{ Surface: "合成語" }], "失敗したコマンドで辞書の内容が変わりました。");
    }

    private static async Task SharesLocally(DirectoryInfo root)
    {
        using var fixture = new Fixture(root);
        await fixture.Command("words", "add", Microsoft, "もと", "元の合成語", "100");
        var preview = await fixture.Command("share", "preview", Google, Microsoft, "--include-existing");
        Require(preview.GetProperty("preview").GetProperty("toGoogle").GetInt32() == 1 &&
            (await fixture.Words(Google)).Length == 0, "事前表示の件数または辞書の内容が一致しません。");
        await fixture.Command("share", "set", Google, Microsoft, "--include-existing");
        var links = await fixture.Command("share", "list");
        Require(links.GetProperty("links")[0].GetProperty("active").GetBoolean(), "共有が有効になりません。");
        await fixture.Command("sync", "--local");
        Require(await fixture.Words(Google) is [{ Surface: "元の合成語", PartOfSpeech: 1 }], "既存語をGoogle側に反映できません。");
        await fixture.Command("words", "add", Google, "ついか", "追加の合成語", "1");
        Require(await fixture.Words(Microsoft, "追加の合成語") is [{ PartOfSpeech: 100 }], "追加語をMicrosoft側に反映できません。");
        await fixture.Command("words", "delete", Microsoft, "もと", "元の合成語", "100");
        Require((await fixture.Words(Google, "元の合成語")).Length == 0, "共有先から削除できません。");
        await fixture.Command("share", "remove", Google);
        await fixture.Command("words", "add", Google, "かいじょ", "解除後の合成語", "1");
        Require((await fixture.Words(Microsoft, "解除後の合成語")).Length == 0, "共有解除後も語が反映されました。");
    }


    private static async Task ReplacesLocalPeer(DirectoryInfo root)
    {
        using var fixture = new Fixture(root, new LifecycleDictionary(ImeKind.Microsoft),
            new LifecycleDictionary(ImeKind.Google));
        await fixture.Command("words", "add", Microsoft, "せん", "変更前からある語", "100");
        await fixture.Command("share", "set", Google, Microsoft, "--include-existing");
        var created = await fixture.Command("dictionaries", "create", "google", "交換先", "--single");
        string target = created.GetProperty("dictionaries").EnumerateArray()
            .Single(item => item.GetProperty("name").GetString() == "交換先").GetProperty("id").GetString()!;
        await fixture.Command("words", "add", target, "ご", "新しい側にある語", "1");

        var preview = await fixture.Command("share", "replace-preview", Google, target, Microsoft, "--include-existing");
        var counts = preview.GetProperty("preview");
        Require(counts.GetProperty("toGoogle").GetInt32() == 1 && counts.GetProperty("toMicrosoft").GetInt32() == 1,
            "交換前に共有した語を含めて両方向の初回の反映件数を表示します。");
        Require((await fixture.Words(target, "変更前からある語")).Length == 0, "事前表示が辞書を変更しました。");
        await fixture.Command("share", "replace", Google, target, Microsoft, "--include-existing");
        Require((await fixture.Words(target, "変更前からある語")).Length == 1 &&
            (await fixture.Words(Microsoft, "新しい側にある語")).Length == 1 &&
            (await fixture.Words(Google, "変更前からある語")).Length == 1,
            "初回反映または解除された旧共有先の単語保持が行われませんでした。");
        var links = (await fixture.Command("share", "list")).GetProperty("links");
        Require(links.GetArrayLength() == 1 && links[0].GetProperty("google").GetString() == target,
            "共有先が入れ替わりませんでした。");
    }


    private static async Task ListsAvailableSyncPeers(DirectoryInfo root)
    {
        var ms = new LifecycleDictionary(ImeKind.Microsoft);
        var g = new LifecycleDictionary(ImeKind.Google);
        var m1 = new DictionaryId(ImeKind.Microsoft, "test");
        var m2 = new DictionaryId(ImeKind.Microsoft, "used");
        var m3 = new DictionaryId(ImeKind.Microsoft, "free");
        var g1 = new DictionaryId(ImeKind.Google, "test");
        var g2 = new DictionaryId(ImeKind.Google, "used");
        var g3 = new DictionaryId(ImeKind.Google, "free");
        ms.EnsureDictionary(m2, "使用中のMS辞書");
        ms.EnsureDictionary(m3, "未同期のMS辞書");
        g.EnsureDictionary(g2, "使用中のGoogle辞書");
        g.EnsureDictionary(g3, "未同期のGoogle辞書");
        using var first = new Fixture(root, ms, g);
        using var other = new Fixture(root, ms, g);
        await first.Command("words", "add", Microsoft, "もと", "保持する語", "100");
        await first.Command("sync", "select", Microsoft, Google, "--include-existing");
        await first.Command("sync", "set", "google:used", "microsoft:used");
        async Task<string[]> Candidates(string source) => (await first.Command("sync", "candidates", source))
            .GetProperty("candidates").EnumerateArray().Select(item => item.GetProperty("id").GetString()!).ToArray();

        Require((await Candidates(Microsoft)).SequenceEqual(["google:free"]) &&
            (await Candidates(Google)).SequenceEqual(["microsoft:free"]), "同期中の辞書が新しい相手に表示されました。");
        g.DeleteDictionary(g2);
        Require((await Candidates(Google)).SequenceEqual(["microsoft:free"]), "読込待ちの関係が候補に戻りました。");
        g.EnsureDictionary(g2, "使用中のGoogle辞書");
        await MustReject<InvalidOperationException>(() => first.Command("sync", "set", "google:used", Microsoft));
        await MustReject<InvalidOperationException>(() => first.Command("sync", "replace", Google, "google:used", Microsoft));
        await MustReject<InvalidOperationException>(() => first.Command("sync", "select", Google, "microsoft:used", "--replace", Microsoft));

        await first.Service.PreviewLocalPeerAsync(g1, m3, m1, true);
        await other.Command("sync", "select", "microsoft:free", "google:free");
        await MustReject<InvalidOperationException>(() => first.Service.SetLocalPeerAsync(g1, m3, m1, true));
        await other.Command("sync", "remove", "google:free");
        await first.Command("sync", "select", Google, "microsoft:free", "--replace", Microsoft, "--include-existing");

        var current = await first.Service.RefreshAsync();
        Require(current.Links.ToHashSet().SetEquals([new(g1, m3), new(g2, m2)]) &&
            (await first.Words(Microsoft, "保持する語")).Length == 1 &&
            (await first.Words("microsoft:free", "保持する語")).Length == 1, "相手を明示した変更後の同期設定または語が不正です。");
        await first.Command("sync", "set", Google, "microsoft:free", "--include-existing");
        await first.Command("sync", "remove", Google);
        Require((await Candidates(Google)).ToHashSet().SetEquals([Microsoft, "microsoft:free"]), "解除した相手が候補に戻りません。");
    }

    private static async Task CreatesSameNameGooglePeer(DirectoryInfo root)
    {
        using var fixture = new Fixture(root, new LifecycleDictionary(ImeKind.Microsoft), new LifecycleDictionary(ImeKind.Google));
        const string name = "同名追加辞書";
        var created = await fixture.Command("dictionaries", "create", "microsoft", name, "--single");
        string source = NamedDictionaryId(created, "microsoft", name);
        await fixture.Command("words", "add", source, "あらた", "試験新葉", "100");

        var preview = await fixture.Command("share", "same-name-preview", source, "--include-existing");
        Require(preview.GetProperty("createsGoogle").GetBoolean() && preview.GetProperty("name").GetString() == name &&
            preview.GetProperty("google").ValueKind == JsonValueKind.Null &&
            preview.GetProperty("preview").GetProperty("toGoogle").GetInt32() == 1,
            "同名辞書の新規作成と既存語の反映を確認できません。");
        Require((await fixture.Command("dictionaries", "google")).GetProperty("dictionaries").GetArrayLength() == 1 &&
            (await fixture.Command("share", "list")).GetProperty("links").GetArrayLength() == 0,
            "プレビューは辞書を作成したり共有を変更したりしてはいけません。");

        var result = await fixture.Command("share", "same-name", source, "--include-existing");
        string destination = NamedDictionaryId(result, "google", name);
        Require(await fixture.Words(destination) is [{ Surface: "試験新葉" }] &&
            result.GetProperty("links").GetArrayLength() == 1, "同名の共有辞書に登録語が反映されません。");
        var existing = await fixture.Command("share", "same-name-preview", source, "--include-existing");
        Require(existing.GetProperty("alreadyShared").GetBoolean() &&
            existing.GetProperty("google").GetString() == destination &&
            existing.GetProperty("preview").GetProperty("toGoogle").GetInt32() == 0,
            "成立済みの共有は同じ辞書と共有状態を保持する必要があります。");
    }

    private static async Task UsesExistingSameNameGooglePeer(DirectoryInfo root)
    {
        using var fixture = new Fixture(root, new LifecycleDictionary(ImeKind.Microsoft), new LifecycleDictionary(ImeKind.Google));
        const string name = "既存の同名辞書";
        string source = NamedDictionaryId(await fixture.Command("dictionaries", "create", "microsoft", name, "--single"), "microsoft", name);
        string destination = NamedDictionaryId(await fixture.Command("dictionaries", "create", "google", name, "--single"), "google", name);
        await fixture.Command("words", "add", source, "まつ", "試験松雲", "100");
        await fixture.Command("words", "add", destination, "たに", "試験谷雲", "1");
        await fixture.Command("share", "set", Google, source, "--include-existing");

        var preview = await fixture.Command("share", "same-name-preview", source, "--replace", Google, "--include-existing");
        Require(!preview.GetProperty("createsGoogle").GetBoolean() && preview.GetProperty("google").GetString() == destination &&
            preview.GetProperty("preview").GetProperty("toGoogle").GetInt32() == 1 &&
            preview.GetProperty("preview").GetProperty("toMicrosoft").GetInt32() == 1,
            "既存の同名辞書を指定し、両方向の追加をプレビューする必要があります。");
        var result = await fixture.Command("share", "same-name", source, "--replace", Google, "--include-existing");
        Require(result.GetProperty("links").GetArrayLength() == 1 &&
            result.GetProperty("links")[0].GetProperty("google").GetString() == destination &&
            (await fixture.Words(source)).Length == 2 && (await fixture.Words(destination)).Length == 2 &&
            await fixture.Words(Google) is [{ Surface: "試験松雲" }], "以前の別名辞書とその語を残して共有先を交換する必要があります。");
    }

    private static async Task SyncsFromGoogleByName(DirectoryInfo root)
    {
        using var fixture = new Fixture(root, new LifecycleDictionary(ImeKind.Microsoft), new LifecycleDictionary(ImeKind.Google));
        const string name = "逆方向の試験辞書";
        string source = NamedDictionaryId(await fixture.Command("dictionaries", "create", "google", name, "--single"), "google", name);
        await fixture.Command("words", "add", source, "もと", "起点の合成語", "1");
        var preview = await fixture.Command("sync", "same-name-preview", source, "--include-existing");
        Require(preview.GetProperty("createsPeer").GetBoolean() && preview.GetProperty("microsoft").ValueKind == JsonValueKind.Null &&
            preview.GetProperty("google").GetString() == source && preview.GetProperty("preview").GetProperty("toMicrosoft").GetInt32() == 1 &&
            (await fixture.Command("dictionaries", "microsoft")).GetProperty("dictionaries").GetArrayLength() == 1,
            "Microsoftへの新規作成または事前表示の反映件数が不正です。");
        var result = await fixture.Command("sync", "same-name", source, "--include-existing");
        var peer = NamedDictionaryId(result, "microsoft", name);
        Require(await fixture.Words(peer) is [{ Surface: "起点の合成語" }] &&
            (await fixture.Command("sync", "same-name-preview", source)).GetProperty("alreadyShared").GetBoolean(),
            "新たな同名相手に反映されないか、設定済みの相手を識別していません。");
        await fixture.Command("sync", "remove", peer, source);
        await fixture.Command("words", "add", peer, "さき", "相手の合成語", "100");
        await fixture.Command("sync", "select", source, Microsoft, "--include-existing");
        await MustReject<InvalidOperationException>(() => fixture.Command("sync", "same-name", source));
        await MustReject<InvalidOperationException>(() => fixture.Command("sync", "same-name", source, "--replace", "microsoft:stale"));
        var replace = await fixture.Command("sync", "same-name-preview", source, "--replace", Microsoft, "--include-existing");
        Require(replace.GetProperty("peer").GetString() == peer && replace.GetProperty("oldMicrosoft").GetString() == Microsoft &&
            !replace.GetProperty("createsPeer").GetBoolean() && replace.GetProperty("preview").GetProperty("toGoogle").GetInt32() == 1,
            "既存の同名相手への切替またはGoogle側への反映件数が不正です。");
        result = await fixture.Command("sync", "same-name", source, "--replace", Microsoft, "--include-existing");
        Require(result.GetProperty("links").GetArrayLength() == 1 && result.GetProperty("links")[0].GetProperty("microsoft").GetString() == peer &&
            (await fixture.Words(peer)).Length == 2 && (await fixture.Words(source)).Length == 2 &&
            await fixture.Words(Microsoft) is [{ Surface: "起点の合成語" }], "切替後のリンクまたは旧相手を含む語が不正です。");
        await MustReject<InvalidOperationException>(() => fixture.Command("sync", "remove", source, Microsoft));
        await fixture.Command("sync", "remove", source, peer);
        Require((await fixture.Command("sync", "list")).GetProperty("links").GetArrayLength() == 0 &&
            (await fixture.Words(peer)).Length == 2 && (await fixture.Words(source)).Length == 2, "同期解除で単語が失われました。");
    }

    private static async Task CreatesNamedPeers(DirectoryInfo root)
    {
        var ms = new LifecycleDictionary(ImeKind.Microsoft);
        ms.EnsureDictionary(new(ImeKind.Microsoft, "default"), "既定の試験辞書");
        using var fixture = new Fixture(root, ms, new LifecycleDictionary(ImeKind.Google));
        foreach (var (source, peerIme, part, direction) in new[] {
            (Microsoft, "google", "100", "toGoogle"), (Google, "microsoft", "1", "toMicrosoft") })
        {
            string name = "新規の相手" + peerIme;
            await fixture.Command("words", "add", source, "せん", "作成前の合成語", part);
            var preview = await fixture.Command("sync", "new-peer-preview", source, name, "--include-existing");
            Require(preview.GetProperty("preview").GetProperty(direction).GetInt32() == 1 &&
                !(await fixture.Command("dictionaries", peerIme)).GetProperty("dictionaries").EnumerateArray()
                    .Any(dictionary => dictionary.GetProperty("name").GetString() == name), "事前表示で辞書に変更がありました。");
            var result = await fixture.Command("sync", "new-peer", source, name, "--include-existing");
            string peer = NamedDictionaryId(result, peerIme, name);
            Require(await fixture.Words(peer) is [{ Surface: "作成前の合成語" }], "指定名の同期先に既存語が反映されません。");
            string newName = "切替後" + peerIme;
            string[] replace = [source, newName, "--replace", peer, "--include-existing"];
            await MustReject<InvalidOperationException>(() => fixture.Command("sync", "new-peer", source, newName, "--replace", peerIme + ":stale"));
            preview = await fixture.Command(["sync", "new-peer-preview", .. replace]);
            Require(preview.GetProperty("previous").GetString() == peer && preview.GetProperty("preview").GetProperty(direction).GetInt32() == 1 &&
                (await fixture.Command("sync", "list")).GetProperty("links").GetArrayLength() == 1 &&
                !(await fixture.Command("dictionaries", peerIme)).GetProperty("dictionaries").EnumerateArray()
                    .Any(dictionary => dictionary.GetProperty("name").GetString() == newName), "切替の事前確認で元の設定が変わりました。");
            result = await fixture.Command(["sync", "new-peer", .. replace]);
            string newPeer = NamedDictionaryId(result, peerIme, newName);
            var links = result.GetProperty("links");
            Require(links.GetArrayLength() == 1 && links[0].GetProperty(peerIme).GetString() == newPeer &&
                await fixture.Words(peer) is [{ Surface: "作成前の合成語" }] &&
                await fixture.Words(newPeer) is [{ Surface: "作成前の合成語" }], "新規辞書への切替または元の辞書の語保持に失敗しました。");
            await fixture.Command("sync", "remove", source, newPeer);
        }
        const string legacy = "従来コマンドの試験辞書";
        var legacyPreview = await fixture.Command("share", "new-google-preview", legacy);
        Require(legacyPreview.GetProperty("name").GetString() == legacy && !legacyPreview.GetProperty("includeExisting").GetBoolean() &&
            legacyPreview.GetProperty("preview").GetProperty("toGoogle").GetInt32() == 0, "従来の出力形式を確認できません。");
        var legacyResult = await fixture.Command("share", "new-google", legacy);
        Require(legacyResult.GetProperty("links")[0].GetProperty("microsoft").GetString() == "microsoft:default" &&
            legacyResult.GetProperty("links")[0].GetProperty("google").GetString() == NamedDictionaryId(legacyResult, "google", legacy),
            "従来コマンドの既定辞書との同期が成立しません。");
    }

    private static async Task RejectsAmbiguousOrChangedSameNameGooglePeer(DirectoryInfo root)
    {
        var googleProvider = new LifecycleDictionary(ImeKind.Google);
        using var fixture = new Fixture(root, new LifecycleDictionary(ImeKind.Microsoft), googleProvider);
        const string name = "照合用追加辞書";
        string source = NamedDictionaryId(await fixture.Command("dictionaries", "create", "microsoft", name, "--single"), "microsoft", name);
        var sourceId = new DictionaryId(ImeKind.Microsoft, source["microsoft:".Length..]);
        await fixture.Service.PreviewSameNameGoogleShareAsync(sourceId, null, false);
        googleProvider.EnsureDictionary(new DictionaryId(ImeKind.Google, "123"), name);
        try
        {
            await fixture.Service.ShareWithSameNameGoogleAsync(sourceId, null, false);
            throw new ApplicationException("プレビュー後に作られた同名辞書を確認なしに共有しました。");
        }
        catch (InvalidOperationException)
        {
        }
        Require((await fixture.Command("share", "list")).GetProperty("links").GetArrayLength() == 0,
            "確認対象が変わった場合は共有設定を保持する必要があります。");

        await fixture.Command("share", "set", "google:123", Microsoft);
        await MustReject<InvalidOperationException>(() => fixture.Command("share", "same-name", source));
        Require((await fixture.Command("share", "list")).GetProperty("links")[0]
            .GetProperty("microsoft").GetString() == Microsoft, "他の辞書の共有先を暗黙に外してはいけません。");

        googleProvider.EnsureDictionary(new DictionaryId(ImeKind.Google, "124"), name);
        await MustReject<InvalidOperationException>(() => fixture.Command("share", "same-name-preview", source));
    }

    private static string NamedDictionaryId(JsonElement state, string ime, string name) =>
        state.GetProperty("dictionaries").EnumerateArray().Single(item =>
            item.GetProperty("ime").GetString() == ime && item.GetProperty("name").GetString() == name)
            .GetProperty("id").GetString()!;

    private static async Task SelectsCloudConnection(DirectoryInfo root)
    {
        using var fixture = new Fixture(root.CreateSubdirectory("app"));
        string oneDrive = root.CreateSubdirectory("onedrive").FullName;
        string googleDrive = root.CreateSubdirectory("drive").FullName;
        await MustReject<CliUsageException>(() => fixture.Command("cloud", "connect", "onedrive", oneDrive, "--token-stdin"));
        var original = await fixture.Command("cloud", "connect", "onedrive", oneDrive);
        string originalId = original.GetProperty("active").GetProperty("id").GetString()!;
        await fixture.Command("cloud", "link", Google, "合成共有", "--include-existing");
        await fixture.Command("words", "add", Google, "ふぉるだ", "同期の合成語", "1");
        await fixture.Command("sync");
        Require(Directory.EnumerateFiles(oneDrive, "*.json", SearchOption.AllDirectories).Any(),
            "同期を実行しても隔離フォルダーにデータが保存されませんでした。");

        var switched = await fixture.Command("cloud", "connect", "google-drive", googleDrive);
        Require(switched.GetProperty("active").GetProperty("backend").GetString() == "google-drive" &&
            switched.GetProperty("bindings").GetArrayLength() == 0, "接続先の切替で旧設定が引き継がれました。");
        var stopped = await fixture.Command("cloud", "stop");
        Require(stopped.GetProperty("active").ValueKind == JsonValueKind.Null, "接続が停止しません。");
        var resumed = await fixture.Command("cloud", "activate", originalId);
        Require(resumed.GetProperty("active").GetProperty("id").GetString() == originalId &&
            resumed.GetProperty("bindings")[0].GetProperty("dictionary").GetString() == Google,
            "再接続で元の辞書設定が復元されません。");
        await fixture.Command("cloud", "unlink", Google);
        Require((await fixture.Command("cloud", "status")).GetProperty("bindings").GetArrayLength() == 0 &&
            (await fixture.Command("cloud", "connections")).GetProperty("connections").GetArrayLength() == 2,
            "辞書解除後に接続と辞書設定の一覧が一致しません。");
    }

    private static async Task ResolvesCloudConflict(DirectoryInfo root)
    {
        const string channel = "競合の合成共有";
        string folder = root.CreateSubdirectory("shared").FullName;
        using var first = new Fixture(root.CreateSubdirectory("first"));
        using var second = new Fixture(root.CreateSubdirectory("second"));
        foreach (var fixture in new[] { first, second })
        {
            await fixture.Command("cloud", "connect", "onedrive", folder);
            await fixture.Command("cloud", "link", Google, channel);
        }
        await first.Command("words", "add", Google, "きょうごう", "競合の合成語", "1");
        await first.Command("sync");
        await second.Command("sync");
        await first.Command("words", "edit", Google, "きょうごう", "競合の合成語", "1", "--surface", "合成案甲");
        await second.Command("words", "edit", Google, "きょうごう", "競合の合成語", "1", "--surface", "合成案乙");
        await first.Command("sync");
        await second.Command("sync");
        await first.Command("sync");

        var hidden = (await first.Command("cloud", "conflicts")).GetProperty("conflicts");
        Require(hidden.GetArrayLength() == 1 && hidden[0].GetProperty("choices").EnumerateArray()
            .All(choice => !choice.TryGetProperty("word", out _)), "通常の競合一覧に単語本文が含まれています。");
        var conflict = (await first.Command("cloud", "conflicts", "--show-words")).GetProperty("conflicts")[0];
        var choices = conflict.GetProperty("choices").EnumerateArray().ToArray();
        Require(choices.Select(choice => choice.GetProperty("word").GetProperty("surface").GetString())
            .ToHashSet().SetEquals(["合成案甲", "合成案乙"]), "競合の両候補を比較できません。");
        var chosen = choices.Single(choice => choice.GetProperty("word").GetProperty("surface").GetString() == "合成案乙");
        await first.Command("cloud", "resolve", channel, conflict.GetProperty("wordId").GetString()!,
            chosen.GetProperty("operation").GetString()!);
        await second.Command("sync");
        Require(await first.Words(Google) is [{ Surface: "合成案乙" }] &&
            await second.Words(Google) is [{ Surface: "合成案乙" }], "解決した単語が両端末で一致しません。");
        Require((await first.Command("cloud", "status")).GetProperty("conflictCount").GetInt32() == 0,
            "解決済みの競合が表示されています。");
    }

    private static async Task OpensDictionaryTools(DirectoryInfo root)
    {
        using var fixture = new Fixture(root);
        await fixture.Command("tool", "open", "microsoft");
        await fixture.Command("tool", "open", "google");
        Require(fixture.MicrosoftToolOpens == 1 && fixture.GoogleToolOpens == 1,
            "各IMEの起動コマンドが対応する処理を呼び出していません。");
    }

    private static async Task SyncsExternalImes(DirectoryInfo root)
    {
        using var fixture = new Fixture(root);
        await fixture.Command("words", "add", Google, "そくりょう", "測量", "1");
        string export = Path.Combine(root.CreateSubdirectory("ATOK").FullName, "ATOKの単語一覧.txt");
        void Export(params string[] lines) => File.WriteAllText(export, "!!ATOK_TANGO_TEXT_HEADER_1\r\n" + string.Join("\r\n", lines), System.Text.Encoding.Unicode);
        async Task<string[]> Surfaces() => (await fixture.Service.RefreshAsync()).Dictionaries.Single(item => item.Id.Ime == ImeKind.Google)
            .Words.Select(word => word.Surface).Order(StringComparer.Ordinal).ToArray();
        async Task Connect(string ime, params string[] options)
        {
            string[] command = ["external", "connect", ime, Google, .. options];
            var preview = await fixture.Command(command);
            Require(!preview.GetProperty("applied").GetBoolean(), "確認せずに接続しました。");
            var applied = await fixture.Command([.. command, "--confirm", preview.GetProperty("confirmation").GetString()!]);
            Require(applied.GetProperty("applied").GetBoolean(), "接続できませんでした。");
        }

        Export("きじゅんてん\t基準点\t名詞");
        await Connect("atok");
        Require((await Surfaces()).SequenceEqual(new[] { "基準点", "測量" }.Order(StringComparer.Ordinal)), "ATOKの単語を取り込みません。");
        Require(File.ReadAllText(Path.Combine(root.FullName, "ATOK", "ATOKへ登録.txt")).Contains("そくりょう\t測量\t名詞"), "ATOKに渡すファイルがありません。");
        await Connect("mozc", "--target", "業務");

        // The automatic synchronization carries a word to every connected IME.
        await fixture.Command("words", "add", Google, "ひょうてい", "標定", "1");
        await fixture.Service.AutoSyncAsync();
        var mozc = new MozcDictionary(Path.Combine(root.FullName, "mozc-check"), Path.Combine(root.FullName, "mozc.db"));
        Require(mozc.Read("業務", null)!.Words.Count == 3, "Mozcへ自動で反映しません。");
        mozc.Apply("業務", [new("すいじゅん", "水準", 1)], [new("ひょうてい", "標定", 1)]);
        await fixture.Service.AutoSyncAsync();
        Require((await Surfaces()).SequenceEqual(new[] { "基準点", "水準", "測量" }.Order(StringComparer.Ordinal)), "Mozcでの追加と削除を反映しません。");

        await fixture.Command("external", "sync", "atok");
        var done = await fixture.Command("external", "done", "atok");
        Require(done[0].GetProperty("link").GetProperty("pendingAdd").GetInt32() == 0 &&
            !File.Exists(Path.Combine(root.FullName, "ATOK", "ATOKへ登録.txt")), "取り込み済みの記録が残りません。");
        await Task.Delay(20);
        Export("きじゅんてん\t基準点\t名詞", "すいじゅん\t水準\t名詞");
        var state = await fixture.Service.AutoSyncAsync();
        Require((await Surfaces()).Length == 3 && state.Messages.Any(message => message.StartsWith("ATOK")), "ATOKにない単語を保留しません。");
        await fixture.Command("external", "sync", "atok", "--deletions", "delete");
        Require((await Surfaces()).SequenceEqual(new[] { "基準点", "水準" }.Order(StringComparer.Ordinal)), "選んだ削除を反映しません。");
        await fixture.Service.AutoSyncAsync();
        Require(mozc.Read("業務", null)!.Words.Count == 2, "ATOKでの削除がMozcへ伝わりません。");

        await fixture.Command("external", "disconnect", "mozc");
        await fixture.Command("words", "add", Google, "かいじょ", "解除後", "1");
        await fixture.Service.AutoSyncAsync();
        Require(mozc.Read("業務", null)!.Words.Count == 2, "解除した後も反映しました。");
    }

    private static async Task ConfiguresStartup(DirectoryInfo root)
    {
        string directory = root.CreateSubdirectory("ImeDicSync with spaces").FullName;
        string executable = Path.Combine(directory, "ImeDicSync.exe");
        File.WriteAllBytes(executable, []);
        string? runValue = null;
        int writes = 0;
        var registration = new StartupRegistration(directory, () => runValue, value =>
        {
            runValue = value;
            writes++;
        });
        using var fixture = new Fixture(root, startupRegistration: registration);

        var disabled = await fixture.Command("startup", "status");
        Require(!disabled.GetProperty("enabled").GetBoolean() &&
            disabled.GetProperty("executablePath").ValueKind == JsonValueKind.Null &&
            !disabled.GetProperty("matchesCurrentInstallation").GetBoolean(), "未登録の起動状態が一致しません。");

        string previousExecutable = Path.Combine(root.FullName, "Previous installation", "ImeSync.exe");
        runValue = $"\"{previousExecutable}\" --tray";
        var previous = await fixture.Command("startup", "status");
        Require(previous.GetProperty("enabled").GetBoolean() &&
            previous.GetProperty("executablePath").GetString() == previousExecutable &&
            !previous.GetProperty("matchesCurrentInstallation").GetBoolean(), "別フォルダーの起動登録を識別できません。");

        await MustReject<IOException>(() => fixture.Command("startup", "enable"));
        await MustReject<IOException>(() => fixture.Command("startup", "disable"));
        Require(writes == 0, "別の配置の登録を変更しました。");
        runValue = null;
        await MustReject<IOException>(() => fixture.Command("startup", "enable"));
        runValue = $"\"{executable}\" --tray";
        var enabled = await fixture.Command("startup", "status");
        Require(enabled.GetProperty("matchesCurrentInstallation").GetBoolean(), "既存の起動登録を認識できません。");

        await MustReject<CliUsageException>(() => fixture.Command("startup"));
        await MustReject<CliUsageException>(() => fixture.Command("startup", "unknown"));
        await MustReject<CliUsageException>(() => fixture.Command("startup", "disable", "--extra"));
        Require(writes == 0, "引数エラーで起動設定を書き換えました。");

        string missingDirectory = root.CreateSubdirectory("Without executable").FullName;
        var missingInstallation = new StartupRegistration(missingDirectory, () => runValue, value =>
        {
            runValue = value;
            writes++;
        });
        using var missing = new Fixture(root.CreateSubdirectory("missing"), startupRegistration: missingInstallation);
        await MustReject<FileNotFoundException>(() => missing.Command("startup", "enable"));
        Require(writes == 0, "実行ファイルがない状態で起動先を書き換えました。");

        var removed = await fixture.Command("startup", "disable");
        Require(writes == 1 && runValue is null && !removed.GetProperty("enabled").GetBoolean(),
            "起動登録を無効にできません。");
    }

    private static async Task SerializesOperations(DirectoryInfo root)
    {
        var firstReading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var letFirstFinish = new ManualResetEventSlim();
        var firstProvider = new ObservedMicrosoftProvider(() =>
        {
            firstReading.TrySetResult();
            if (!letFirstFinish.Wait(TimeSpan.FromSeconds(5)))
            {
                throw new TimeoutException("最初の操作を終了できませんでした。");
            }
        });
        var secondProvider = new ObservedMicrosoftProvider(() => secondReading.TrySetResult());
        using var first = new Fixture(root, firstProvider);
        using var second = new Fixture(root, secondProvider);

        var firstOperation = first.Command("status");
        try
        {
            await firstReading.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var secondOperation = second.Command("status");
            await Task.WhenAny(secondReading.Task, Task.Delay(250));
            Require(!secondReading.Task.IsCompleted, "先行する操作の途中に、別の操作が同じ状態フォルダーを使いました。");
            letFirstFinish.Set();
            await Task.WhenAll(firstOperation, secondOperation);
            Require(secondReading.Task.IsCompleted, "先行する操作の完了後に、後続の操作を開始できません。");
        }
        finally
        {
            letFirstFinish.Set();
        }
    }

    private static async Task MustReject<T>(Func<Task> operation) where T : Exception
    {
        try
        {
            await operation();
        }
        catch (T)
        {
            return;
        }
        throw new InvalidOperationException("想定した失敗が報告されませんでした。");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly LocalDictionaryService service;
        private readonly CliCommands commands;
        public LocalDictionaryService Service => service;
        public int MicrosoftToolOpens { get; private set; }
        public int GoogleToolOpens { get; private set; }

        public Fixture(DirectoryInfo root, IDictionaryProvider? microsoft = null, IDictionaryProvider? google = null,
            IStartupRegistration? startupRegistration = null)
        {
            microsoft ??= new TestReplica.TestDictionary(ImeKind.Microsoft);
            google ??= new TestReplica.TestDictionary(ImeKind.Google);
            service = new LocalDictionaryService(root.FullName, microsoft, google, () => false, () => { },
                openGoogleTool: () => GoogleToolOpens++, openMicrosoftTool: () => MicrosoftToolOpens++,
                externalImes: [new AtokWordFiles(Path.Combine(root.FullName, "ATOK")),
                    new MozcDictionary(Path.Combine(root.FullName, "mozc-state"), Path.Combine(root.FullName, "mozc.db"))]);
            commands = new CliCommands(service, TextReader.Null, hasStandardInput: false, startupRegistration);
        }

        public async Task<JsonElement> Command(params string[] args) =>
            JsonSerializer.SerializeToElement(await commands.ExecuteAsync(args), Json);

        public async Task<DictionaryWord[]> Words(string dictionary, string? search = null)
        {
            var response = await Command(search is null ? ["words", "list", dictionary] : ["words", "list", dictionary, "--search", search]);
            return response.GetProperty("words").Deserialize<DictionaryWord[]>(Json)!;
        }

        public void Dispose() => service.Dispose();
    }

    private sealed class LifecycleDictionary(ImeKind kind, bool allowStandaloneRemoval = false)
        : IDictionaryProvider, IDictionaryLifecycleProvider, IStandaloneDictionaryRemovalProvider
    {
        private readonly Dictionary<DictionaryId, ImeDictionary> dictionaries = new()
        {
            [new(kind, "test")] = new(new(kind, "test"), "既存の合成辞書", [], "existing")
        };

        public ImeKind Kind => kind;

        public IReadOnlyList<ImeDictionary> Read() => dictionaries.Values.ToArray();

        public IReadOnlyList<PartOfSpeech> GetPartsOfSpeech() =>
            [new(kind == ImeKind.Microsoft ? 100u : 1u, "名詞")];

        public void EnsureDictionary(DictionaryId id, string name)
        {
            Require(id.Ime == Kind, "追加先のIMEが一致しません。");
            if (!dictionaries.TryAdd(id, new ImeDictionary(id, name, [], id.Value)))
            {
                Require(dictionaries[id].Name == name, "同じ辞書IDに別の名前を指定しました。");
            }
        }

        public void DeleteDictionary(DictionaryId id)
        {
            Require(id.Ime == Kind && id.Value != "test", "削除対象が追加辞書と一致しません。");
            dictionaries.Remove(id);
        }

        public bool StandaloneRemovalBlocked { get; set; }

        public bool CanRemoveStandaloneDictionary(DictionaryId id) =>
            allowStandaloneRemoval && id.Ime == Kind && id.Value == "test";

        public void RemoveStandaloneDictionary(DictionaryId id, Guid operationId)
        {
            Require(CanRemoveStandaloneDictionary(id) && operationId != Guid.Empty, "単独削除の対象に一致しません。");
            if (StandaloneRemovalBlocked)
                throw new IOException("テスト中の辞書が使用中です。");
            dictionaries.Remove(id);
        }

        public void Apply(DictionaryId id, IReadOnlyList<WordChange> changes, string? expectedIdentity = null)
        {
            var dictionary = dictionaries[id];
            Require(dictionary.Identity == expectedIdentity, "単語の書き込み先が一致しません。");
            var words = dictionary.Words.ToList();
            foreach (var change in changes)
            {
                if (change.Before is not null)
                {
                    words.Remove(change.Before);
                }
                if (change.After is not null && !words.Contains(change.After))
                {
                    words.Add(change.After);
                }
            }
            dictionaries[id] = dictionary with { Words = words };
        }
    }

    private sealed class ObservedMicrosoftProvider(Action onRead) : IDictionaryProvider
    {
        private readonly TestReplica.TestDictionary inner = new(ImeKind.Microsoft);
        public ImeKind Kind => inner.Kind;
        public IReadOnlyList<PartOfSpeech> GetPartsOfSpeech() => inner.GetPartsOfSpeech();
        public void Apply(DictionaryId id, IReadOnlyList<WordChange> changes, string? expectedIdentity = null) =>
            inner.Apply(id, changes, expectedIdentity);

        public IReadOnlyList<ImeDictionary> Read()
        {
            onRead();
            return inner.Read();
        }
    }
}
