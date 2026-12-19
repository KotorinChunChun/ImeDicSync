using System.Text;

namespace ImeSync;

internal static class DictionaryHoldExportChecks
{
    public static void RunExport()
    {
        var microsoft = new Fixture(ImeKind.Microsoft);
        var google = new Fixture(ImeKind.Google);
        var valid = new DictionaryWord("こはくきつね", "試験琥珀狐", 1, "試験コメント");
        var altered = new DictionaryWord("abc", "試験青狐", 1, "省く\tコメント", "variant");
        var unsupported = new DictionaryWord("そらきつね", "試験空狐", 44);
        var duplicate = altered with { Variant = "another" };
        google.Put("export", [valid, altered, unsupported, duplicate]);
        microsoft.Put("export", [valid with { PartOfSpeech = 100 }]);
        var directory = Directory.CreateTempSubdirectory("ImeDicSync-HoldExport-");
        try
        {
            using var service = new LocalDictionaryService(directory.FullName, microsoft, google, () => false, () => { });
            string msPath = Path.Combine(directory.FullName, "ms.txt");
            var googleId = google.Id("export");
            var msPreview = service.PreviewDictionaryExportAsync(googleId, ImeKind.Microsoft, msPath).GetAwaiter().GetResult();
            Require(msPreview is { OutputCount: 2, SkippedCount: 2 } &&
                msPreview.Issues.Select(issue => (issue.Entry, issue.Skipped)).SequenceEqual([(2, false), (3, true), (4, true)]),
                "Microsoft IME用の書き出しプレビューで変更と除外を区別できません。");
            Require(!File.Exists(msPath), "プレビューの時点でファイルが作られました。");
            google.Put("export", [valid, altered, unsupported]);
            Reject(() => service.ExportDictionaryAsync(googleId, ImeKind.Microsoft, msPath, msPreview.Confirmation).GetAwaiter().GetResult());
            Require(!File.Exists(msPath), "古い確認値でファイルが作られました。");
            google.Put("export", [valid, altered, unsupported, duplicate]);
            service.ExportDictionaryAsync(googleId, ImeKind.Microsoft, msPath, msPreview.Confirmation).GetAwaiter().GetResult();
            Require(File.ReadAllBytes(msPath).AsSpan().StartsWith(Encoding.Unicode.GetPreamble()) &&
                File.ReadAllText(msPath).Contains("こはくきつね\t試験琥珀狐\t名詞\t試験コメント\r\n", StringComparison.Ordinal) &&
                File.ReadAllText(msPath).Contains("ａｂｃ\t試験青狐\t名詞\r\n", StringComparison.Ordinal),
                "Microsoft IME用の文字コード、列、登録内容が一致しません。");
            var msImport = service.PreviewImportAsync(ImeKind.Microsoft, msPath, ImeKind.Microsoft, null).GetAwaiter().GetResult();
            Require(msImport is { Added: 2, Rejected: 0 }, "Microsoft IME用のテキストを読み戻せません。");
            Reject(() => service.ExportDictionaryAsync(googleId, ImeKind.Microsoft, msPath, msPreview.Confirmation).GetAwaiter().GetResult());

            string googlePath = Path.Combine(directory.FullName, "google.txt");
            var msId = microsoft.Id("export");
            var googlePreview = service.PreviewDictionaryExportAsync(msId, ImeKind.Google, googlePath).GetAwaiter().GetResult();
            Reject(() => service.ExportDictionaryAsync(msId, ImeKind.Google, googlePath,
                $"2022-01-01T00:00:00.0000000+00:00.{googlePreview.Confirmation[(googlePreview.Confirmation.LastIndexOf('.') + 1)..]}")
                .GetAwaiter().GetResult());
            service.ExportDictionaryAsync(msId, ImeKind.Google, googlePath, googlePreview.Confirmation).GetAwaiter().GetResult();
            var googleImport = service.PreviewImportAsync(ImeKind.Google, googlePath, ImeKind.Google, null).GetAwaiter().GetResult();
            Require(googleImport is { Added: 1, Rejected: 0 } &&
                File.ReadAllBytes(googlePath).SequenceEqual(new UTF8Encoding(false).GetBytes("こはくきつね\t試験琥珀狐\t名詞\t試験コメント\r\n")),
                "Google日本語入力用の文字コード、列、登録内容が一致しません。");
            Require(google.Get("export").SequenceEqual([valid, altered, unsupported, duplicate]) &&
                microsoft.Get("export").SequenceEqual([valid with { PartOfSpeech = 100 }]), "書き出し元が変化しました。");
            google.Put("export", [valid], excluded: 1);
            Reject(() => service.PreviewDictionaryExportAsync(googleId, ImeKind.Google, Path.Combine(directory.FullName, "partial.txt"))
                .GetAwaiter().GetResult());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    public static void RunHold()
    {
        var microsoft = new Fixture(ImeKind.Microsoft);
        var google = new Fixture(ImeKind.Google);
        var original = new DictionaryWord("とびうおきん", "試験金飛魚", 1);
        var unrelated = new DictionaryWord("そらすずめ", "別辞書試験空雀", 100);
        google.Put("held", [original]);
        microsoft.Put("held", []);
        google.Put("other", []);
        microsoft.Put("other", []);
        google.Put("not-shared", []);
        var directory = Directory.CreateTempSubdirectory("ImeDicSync-HoldExport-");
        try
        {
            int opened = 0;
            using var service = new LocalDictionaryService(directory.FullName, microsoft, google, () => false, () => { }, () => opened++);
            var googleId = google.Id("held");
            var microsoftId = microsoft.Id("held");
            service.PreviewLinkAsync(googleId, microsoftId).GetAwaiter().GetResult();
            service.SetLinkAsync(googleId, microsoftId).GetAwaiter().GetResult();
            service.PreviewLinkAsync(google.Id("other"), microsoft.Id("other")).GetAwaiter().GetResult();
            service.SetLinkAsync(google.Id("other"), microsoft.Id("other")).GetAwaiter().GetResult();
            Require(microsoft.Get("held").SequenceEqual([original with { PartOfSpeech = 100 }]), "試験辞書を共有できません。");

            var beforeHold = service.SyncLocalAsync().GetAwaiter().GetResult();
            var googleOther = google.Id("other");
            var microsoftOther = microsoft.Id("other");
            var previousConfirmation = beforeHold.LocalProgress[googleOther].CheckedAt;
            Require(previousConfirmation is not null, "同期成功を記録していません。");

            google.Put("held", [], excluded: 1);
            var held = service.GetDictionaryHoldsAsync().GetAwaiter().GetResult();
            Require(held.Any(item => item.Dictionary == microsoftId && item.Issues.Any(issue => issue.Dictionary == googleId && issue.Code == "incomplete"))
                && held.All(item => item.Dictionary.Value == "held"), "保留対象と原因が一致しません。");
            service.OpenDictionaryHoldToolAsync(microsoftId, ImeKind.Google, googleId).GetAwaiter().GetResult();
            Require(opened == 1, "対象IMEの純正ツールを起動しませんでした。");

            microsoft.Put("other", [unrelated]);
            var stillHeld = service.RecheckDictionaryHoldAsync(microsoftId).GetAwaiter().GetResult().Hold;
            Require(stillHeld.IsHeld && microsoft.Get("held").Count == 1,
                "確認できない欠落が削除として反映されました。");
            Require(google.Get("other").SequenceEqual([unrelated with { PartOfSpeech = 1 }]) && google.Get("not-shared").Count == 0,
                "保留と関係のない同期対象や対象外辞書が意図しない状態になりました。");

            google.Remove("held");
            google.FailedRead = "held";
            var duringHold = service.SyncLocalAsync().GetAwaiter().GetResult();
            Require(duringHold.Messages.Any(text => text.Contains("読み取れません")) &&
                duringHold.LocalProgress[googleId].Status == "辞書の確認待ち" &&
                duringHold.LocalProgress[googleOther] is { Status: "差分なし", CheckedAt: { } addedAt } &&
                addedAt > previousConfirmation && duringHold.LocalProgress[microsoftOther].CheckedAt == addedAt,
                "保留中の辞書と正常な同期ペアの表示・確認時刻を分離できません。");
            microsoft.Put("other", []);
            var afterDeletion = service.SyncLocalAsync().GetAwaiter().GetResult();
            Require(google.Get("other").Count == 0 && microsoft.Get("held").Count == 1 &&
                afterDeletion.LocalProgress[googleOther].Status == "差分なし" &&
                afterDeletion.LocalProgress[googleOther].CheckedAt >= duringHold.LocalProgress[googleOther].CheckedAt,
                "無関係な障害の間、別の同期対象への削除・同期確認を継続できません。");
            held = service.GetDictionaryHoldsAsync().GetAwaiter().GetResult();
            Require(held.Any(item => item.Dictionary == googleId && item.Issues.Any(issue => issue.Code == "unreadable")),
                "読み取れない辞書を保留一覧に表示できません。");
            service.RecheckDictionaryHoldAsync(microsoftId).GetAwaiter().GetResult();
            Require(microsoft.Get("held").Count == 1, "読み取れない辞書から削除が伝播しました。");

            var edited = original with { Surface = "試験銀飛魚" };
            google.FailedRead = null;
            google.Put("held", [edited]);
            var resumed = service.RecheckDictionaryHoldAsync(microsoftId).GetAwaiter().GetResult().Hold;
            Require(!resumed.IsHeld && microsoft.Get("held").SequenceEqual([edited with { PartOfSpeech = 100 }]),
                "純正ツール相当で保存された語を読み直して同期を再開できません。");

            google.Put("held", [edited, new DictionaryWord("ひたいしょう", "変換対象外の試験語", 44)]);
            var unsupported = service.SyncLocalAsync().GetAwaiter().GetResult();
            Require(unsupported.LocalProgress[googleId].Status == "要確認" &&
                unsupported.LocalProgress[googleOther].Status == "差分なし",
                "他の同期ペアに変換できない語の警告が及びました。");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (Exception error) when (error is InvalidOperationException or IOException) { return; }
        throw new InvalidOperationException("安全条件に合わない保存またはプレビューを受け付けました。");
    }

    private sealed class Fixture(ImeKind kind) : IDictionarySnapshotProvider
    {
        private readonly Dictionary<string, ImeDictionary> dictionaries = new(StringComparer.Ordinal);

        public ImeKind Kind => kind;
        public DictionaryId Id(string name) => new(kind, name);
        public IReadOnlyList<DictionaryWord> Get(string name) => dictionaries[name].Words;
        public void Put(string name, IReadOnlyList<DictionaryWord> words, int excluded = 0) =>
            dictionaries[name] = new ImeDictionary(Id(name), name, words, "fixture-" + name) { ExcludedEntryCount = excluded };
        public void Remove(string name) => dictionaries.Remove(name);
        public string? FailedRead { get; set; }
        public IReadOnlyList<ImeDictionary> Read() => dictionaries.Values.ToArray();
        public DictionaryReadSnapshot ReadSnapshot() => new(Read(), FailedRead is { } id
            ? [new(Id(id), id, "試験用の読み取りエラー")] : []);
        public IReadOnlyList<PartOfSpeech> GetPartsOfSpeech() => kind == ImeKind.Microsoft
            ? [new(100, "名詞")] : [new(1, "名詞"), new(44, "抑制単語")];

        public void Apply(DictionaryId id, IReadOnlyList<WordChange> changes, string? expectedIdentity = null)
        {
            var dictionary = dictionaries[id.Value];
            var words = dictionary.Words.ToList();
            foreach (var change in changes)
            {
                if (change.Before is { } before) Require(words.Remove(before), "試験辞書の変更元が見つかりません。");
                if (change.After is { } after) words.Add(after);
            }
            dictionaries[id.Value] = dictionary with { Words = words };
        }
    }
}
