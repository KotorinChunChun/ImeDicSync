using System.IO;
using System.Text;

namespace ImeSync;

internal static class DictionaryCatalogChecks
{
    private static readonly DictionaryId MicrosoftOriginal = new(ImeKind.Microsoft, "original");
    private static readonly DictionaryId GoogleOriginal = new(ImeKind.Google, "original");
    private static readonly DictionaryWord Original = new("たんご", "既存語", 100, "既存コメント");

    public static void ImportPreviewAndApply()
    {
        using var fixture = new Fixture();
        using var service = fixture.Open();
        string googleExport = Path.Combine(fixture.Directory, "google.txt");
        File.WriteAllText(googleExport, "# Google export\r\nたんご\t既存語\t名詞\t外部コメント\r\n" +
            "あお\t追加語\t名詞\t最初\r\nあお\t追加語\t名詞\t重複\r\n\t空のよみ\t名詞\r\n" +
            "かぜ\t項目不足\r\nおく\t対象外品詞\t抑制単語\r\n", new UTF8Encoding(true));

        var preview = service.PreviewImportAsync(ImeKind.Google, googleExport, ImeKind.Microsoft, MicrosoftOriginal)
            .GetAwaiter().GetResult();
        Require(preview.Added == 1 && preview.Duplicate == 2 && preview.Rejected == 3 &&
                preview.Issues.Select(item => item.Line).SequenceEqual([2, 4, 5, 6, 7]) &&
                preview.Issues.All(issue => issue.Reason.Length != 0),
            "Google純正形式のプレビュー件数や理由が一致しません。");
        Require(fixture.Microsoft.Read().Single().Words.SequenceEqual([Original]), "プレビューが既存辞書を書き換えました。");
        File.AppendAllText(googleExport, "ゆめ\t追加語二\t名詞\r\n");
        RequireInvalid(() => service.ImportDictionaryAsync(ImeKind.Google, googleExport, ImeKind.Microsoft,
            MicrosoftOriginal, null, expectedFingerprint: preview.Fingerprint).GetAwaiter().GetResult());
        Require(fixture.Microsoft.Read().Single().Words.SequenceEqual([Original]), "変更したファイルのプレビュー確認をすり抜けました。");

        preview = service.PreviewImportAsync(ImeKind.Google, googleExport, ImeKind.Microsoft, MicrosoftOriginal)
            .GetAwaiter().GetResult();
        var result = service.ImportDictionaryAsync(ImeKind.Google, googleExport, ImeKind.Microsoft,
            MicrosoftOriginal, null, expectedFingerprint: preview.Fingerprint).GetAwaiter().GetResult();
        Require(result.Preview.Added == 2 && result.State.Dictionaries.Single(item => item.Id == MicrosoftOriginal).Words
            .SequenceEqual([Original, new DictionaryWord("あお", "追加語", 100, "最初"), new DictionaryWord("ゆめ", "追加語二", 100)]),
            "重複した登録語を保持したまま有効な語を追加できませんでした。");

        string microsoftExport = Path.Combine(fixture.Directory, "microsoft.txt");
        File.WriteAllText(microsoftExport, "!Microsoft IME Dictionary Tool\r\n!comment\r\nみず\t水\t名詞\t追加\r\n",
            Encoding.Unicode);
        preview = service.PreviewImportAsync(ImeKind.Microsoft, microsoftExport, ImeKind.Google, null).GetAwaiter().GetResult();
        result = service.ImportDictionaryAsync(ImeKind.Microsoft, microsoftExport, ImeKind.Google,
            null, "新規取込", share: false, expectedFingerprint: preview.Fingerprint).GetAwaiter().GetResult();
        var imported = result.State.Dictionaries.Single(item => item.Name == "新規取込");
        Require(imported.Id.Ime == ImeKind.Google && imported.Words.SequenceEqual([new DictionaryWord("みず", "水", 1, "追加")]) &&
            result.State.Links.Count == 0, "UnicodeのMicrosoft書き出しをGoogleの単独新規辞書に取り込めませんでした。");

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        File.WriteAllText(microsoftExport, "!Microsoft IME Dictionary Tool\r\nゆき\t雪\t名詞\r\n", Encoding.GetEncoding(932));
        preview = service.PreviewImportAsync(ImeKind.Microsoft, microsoftExport, ImeKind.Google, imported.Id).GetAwaiter().GetResult();
        Require(preview is { Added: 1, Duplicate: 0, Rejected: 0 }, "Shift_JISのMicrosoft書き出しを読めませんでした。");
    }

    public static void CopyAndDeleteScope()
    {
        using var fixture = new Fixture();
        using var service = fixture.Open();
        string source = Path.Combine(fixture.Directory, "source.dic");
        byte[] original = [1, 5, 4, 2];
        File.WriteAllBytes(source, original);
        var oldCopy = service.PreviewCopyMicrosoftDictionaryAsync(source, "コピー", GoogleOriginal, true)
            .GetAwaiter().GetResult();
        var googleWord = new DictionaryWord("はな", "花", 1);
        service.EditAsync(GoogleOriginal, new WordChange(null, googleWord)).GetAwaiter().GetResult();
        RequireInvalid(() => service.CopyMicrosoftDictionaryAsync(source, "コピー", GoogleOriginal, true, oldCopy.Fingerprint)
            .GetAwaiter().GetResult());
        Require(File.ReadAllBytes(source).SequenceEqual(original) &&
                service.RefreshAsync().GetAwaiter().GetResult().Dictionaries.Count == 2,
            "共有先の変更を検出したときにコピーや取込元が変わりました。");
        var copyPreview = service.PreviewCopyMicrosoftDictionaryAsync(source, "コピー", GoogleOriginal, false)
            .GetAwaiter().GetResult();
        var copied = service.CopyMicrosoftDictionaryAsync(source, "コピー", GoogleOriginal,
            expectedFingerprint: copyPreview.Fingerprint).GetAwaiter().GetResult();
        var target = copied.Dictionaries.Single(item => item.Name == "コピー");
        string? file = service.GetMicrosoftDictionaryPathAsync(target.Id).GetAwaiter().GetResult();
        Require(file is not null && file != source && File.ReadAllBytes(file).SequenceEqual(original) &&
                copied.Links.Any(link => link.Microsoft == target.Id && link.Google == GoogleOriginal),
            "独立したコピーまたは選択された共有先が作られませんでした。");

        var deletion = service.PreviewDeleteDictionaryAsync(target.Id).GetAwaiter().GetResult();
        Require(deletion is [{ Name: "コピー", WordCount: 0 } item] && item.Id == target.Id,
            "コピーの削除プレビューに、共有している既存Google辞書が混入しました。");
        var word = new DictionaryWord("かぎ", "錠", 100, "追加");
        service.EditAsync(target.Id, new WordChange(null, word)).GetAwaiter().GetResult();
        RequireInvalid(() => service.DeleteDictionaryAsync(target.Id, expected: deletion).GetAwaiter().GetResult());
        deletion = service.PreviewDeleteDictionaryAsync(target.Id).GetAwaiter().GetResult();
        Require(deletion.Single().WordCount == 1, "削除プレビューの登録語件数が更新されませんでした。");
        var result = service.DeleteDictionaryAsync(target.Id, expected: deletion).GetAwaiter().GetResult();
        Require(!File.Exists(file) && File.ReadAllBytes(source).SequenceEqual(original) &&
            result.Dictionaries.Any(item => item.Id == GoogleOriginal) && result.Dictionaries.Any(item => item.Id == MicrosoftOriginal) &&
            result.Dictionaries.All(item => item.Id != target.Id),
            "コピー以外の辞書や取込元を削除しました。");
    }

    public static void StandaloneAndPair()
    {
        using var fixture = new Fixture();
        using var service = fixture.Open();
        var standalone = service.CreateDictionaryAsync(ImeKind.Microsoft, "単独", share: false).GetAwaiter().GetResult();
        Require(standalone.Dictionaries.Count(item => item.Name == "単独") == 1 && standalone.Links.Count == 0,
            "単独辞書の作成で共有先まで作りました。");
        var pair = service.CreateSharedDictionaryAsync(ImeKind.Google, "共有").GetAwaiter().GetResult();
        var link = pair.Links.Single();
        Require(pair.Dictionaries.Count(item => item.Name == "共有") == 2 &&
                service.PreviewDeleteDictionaryAsync(link.Google).GetAwaiter().GetResult().Count == 2,
            "既存の共有辞書作成または削除の動作が変わりました。");
        var once = service.CreateSharedDictionaryAsync(ImeKind.Google, "共有").GetAwaiter().GetResult();
        Require(once.Dictionaries.Count(item => item.Name == "共有") == 2, "共有辞書の作成を再試行すると重複しました。");
        var deletion = service.PreviewDeleteDictionaryAsync(link.Google, includeLinkedCompanion: false).GetAwaiter().GetResult();
        var after = service.DeleteDictionaryAsync(link.Google, includeLinkedCompanion: false, expected: deletion)
            .GetAwaiter().GetResult();
        Require(after.Dictionaries.Any(item => item.Id == link.Microsoft) && after.Dictionaries.All(item => item.Id != link.Google) &&
            after.Links.Count == 0, "片方だけを削除する指定で共有相手が保持されませんでした。");
    }

    public static void BackupAndRestoreSelectedWords()
    {
        using var fixture = new Fixture();
        using var service = fixture.Open();
        var created = Complete(service.CreateSharedDictionaryAsync(ImeKind.Microsoft, "バックアップ試験"));
        var originalLink = created.Links.Single();
        Complete(service.UpdateUserPreferencesAsync(15, 60, true, true, 1, QuickRegistrationShortcut.Disabled, QuickRegistrationShortcut.Disabled));
        var microsoft = originalLink.Microsoft;
        var google = originalLink.Google;
        var restoreWord = new DictionaryWord("はくろ", "復元試験白露", 100, "保存時");
        var leaveDeleted = new DictionaryWord("ゆうぎり", "削除維持試験夕霧", 100);
        var remoteAddition = new DictionaryWord("さみだれ", "相手追加試験五月雨", 1);
        Complete(service.EditAsync(microsoft, new WordChange(null, restoreWord)));
        Complete(service.EditAsync(microsoft, new WordChange(null, leaveDeleted)));

        string importPath = Path.Combine(fixture.Directory, "backup-test.txt");
        File.WriteAllText(importPath, "あきかぜ\t取込試験秋風\t名詞\n");
        Complete(service.ImportDictionaryAsync(ImeKind.Google, importPath, ImeKind.Microsoft, microsoft, null));
        var savedBeforeCleanup = Complete(service.ListDictionaryBackupsAsync(microsoft));
        var import = savedBeforeCleanup.Single(item => item.Reason == DictionaryBackupReason.Import);
        Require(savedBeforeCleanup.Count(item => item.Reason == DictionaryBackupReason.WordEdit) == 2,
            "世代上限を設定しても単語の編集だけでは既存バックアップを削除しません。");
        var oldCleanup = Complete(service.PreviewDictionaryBackupCleanupAsync(1));
        Require(import.Reason == DictionaryBackupReason.Import && import.WordCount == 2, "取込前の2件が保存されませんでした。");

        Complete(service.EditAsync(microsoft, new WordChange(restoreWord, null)));
        Complete(service.EditAsync(microsoft, new WordChange(leaveDeleted, null)));
        var beforeCleanup = Complete(service.ListDictionaryBackupsAsync(microsoft));
        Require(savedBeforeCleanup.All(beforeCleanup.Contains), "編集によって既存世代が失われました。");
        RequireInvalid(() => Complete(service.CleanupDictionaryBackupsAsync(1, oldCleanup.Fingerprint)));
        var cleanup = Complete(service.PreviewDictionaryBackupCleanupAsync(1));
        Require(cleanup.Candidates.Count == 3 && cleanup.Candidates.All(item =>
            item.Reason == DictionaryBackupReason.WordEdit && item.Dictionary == microsoft), "整理対象が単語編集の世代に限られていません。");
        Require(Complete(service.ListDictionaryBackupsAsync(microsoft)).Count == beforeCleanup.Count,
            "確認画面を開いただけで世代を削除しました。");
        Require(Complete(service.CleanupDictionaryBackupsAsync(1, cleanup.Fingerprint)) == 3 &&
            Complete(service.ListDictionaryBackupsAsync(microsoft)).Contains(import), "整理後に取込前の世代を保持できません。");
        var preview = Complete(service.PreviewDictionaryRestoreAsync(import.Id, microsoft));
        Require(preview.Differences.Select(item => item.Saved).ToHashSet().SetEquals([restoreWord, leaveDeleted]),
            "直前の辞書と現在の差分が一致しませんでした。");
        string selected = preview.Differences.Single(item => item.Saved == restoreWord).Id;

        var changedByPeer = restoreWord with { PartOfSpeech = 1, Comment = "相手で変更" };
        Complete(service.EditAsync(google, new WordChange(null, changedByPeer)));
        RequireInvalid(() => Complete(service.RestoreDictionaryBackupAsync(import.Id, microsoft, [selected])));
        var changed = Complete(service.PreviewDictionaryRestoreAsync(import.Id, microsoft)).Differences.Single(item => item.Saved == restoreWord);
        Require(changed.Current?.Comment == "相手で変更", "相手側の最新の同一語が差分に表示されませんでした。");
        var afterDelete = Complete(service.EditAsync(google, new WordChange(changedByPeer, null)));
        Require(afterDelete.Dictionaries.Where(item => item.Id == microsoft || item.Id == google)
            .All(item => item.Words.All(word => word.Surface != restoreWord.Surface)), "相手からの削除が両辞書に反映されませんでした。");
        var latest = Complete(service.PreviewDictionaryRestoreAsync(import.Id, microsoft)).Differences.Single(item => item.Saved == restoreWord);
        Complete(service.EditAsync(google, new WordChange(null, remoteAddition)));
        var result = Complete(service.RestoreDictionaryBackupAsync(import.Id, microsoft, [latest.Id]));
        var expected = new[] { restoreWord, new DictionaryWord("あきかぜ", "取込試験秋風", 100), remoteAddition with { PartOfSpeech = 100 } };
        Require(result.Restored == 1 && result.State.Dictionaries.Single(item => item.Id == microsoft).Words.ToHashSet().SetEquals(expected) &&
            result.State.Dictionaries.Single(item => item.Id == google).Words.ToHashSet().SetEquals(expected.Select(word => word with { PartOfSpeech = 1 })),
            "選ばなかった語、相手からの追加、または共有辞書への反映が一致しませんでした。");

        var newTarget = Complete(service.CreateDictionaryAsync(ImeKind.Google, "共有切替試験", share: false))
            .Dictionaries.Single(item => item.Name == "共有切替試験");
        Complete(service.PreviewReplaceLinkAsync(google, newTarget.Id, microsoft, true));
        Complete(service.ReplaceLinkAsync(google, newTarget.Id, microsoft, true));
        var shareBackups = Complete(service.ListDictionaryBackupsAsync()).Where(item => item.Reason == DictionaryBackupReason.SharingChanged);
        Require(shareBackups.Select(item => (item.Dictionary, item.WordCount)).ToHashSet().SetEquals([(microsoft, 3), (google, 3), (newTarget.Id, 0)]),
            "共有先の切り替え前の辞書や語数が一致しませんでした。");

        var deleted = Complete(service.DeleteDictionaryAsync(microsoft, includeLinkedCompanion: false));
        var deletion = Complete(service.ListDictionaryBackupsAsync(microsoft)).Single(item => item.Reason == DictionaryBackupReason.Deletion);
        Require(deletion.WordCount == 3 && deleted.Dictionaries.All(item => item.Id != microsoft), "辞書削除前の3件が残りませんでした。");
        var target = Complete(service.CreateDictionaryAsync(ImeKind.Microsoft, "復元先試験", share: false))
            .Dictionaries.Single(item => item.Name == "復元先試験");
        var finalCleanup = Complete(service.PreviewDictionaryBackupCleanupAsync(1));
        Complete(service.CleanupDictionaryBackupsAsync(1, finalCleanup.Fingerprint));
        var existing = Complete(service.ListDictionaryBackupsAsync());
        Require(existing.Contains(import) && existing.Contains(deletion) && shareBackups.All(existing.Contains),
            "一括取り込み・削除・同期先変更の世代が整理されました。");
        var deletedPreview = Complete(service.PreviewDictionaryRestoreAsync(deletion.Id, target.Id));
        var last = Complete(service.RestoreDictionaryBackupAsync(deletion.Id, target.Id, [deletedPreview.Differences.Single(item => item.Saved == restoreWord).Id]));
        Require(last.Restored == 1 && last.State.Dictionaries.Single(item => item.Id == target.Id).Words.SequenceEqual([restoreWord]) &&
            last.State.Dictionaries.Single(item => item.Id == MicrosoftOriginal).Words.SequenceEqual([Original]),
            "削除済み辞書からの選択復元または選択外辞書の保持に失敗しました。");

        static T Complete<T>(Task<T> task) => task.GetAwaiter().GetResult();
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static void RequireInvalid(Action action)
    {
        try
        {
            action();
        }
        catch (InvalidOperationException)
        {
            return;
        }
        throw new InvalidOperationException("古いプレビューが拒否されませんでした。");
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo directory = System.IO.Directory.CreateTempSubdirectory("ime-catalog-checks-");
        public string Directory => directory.FullName;
        public Provider Microsoft { get; }
        private Provider Google { get; }

        public Fixture()
        {
            Microsoft = new Provider(Directory, MicrosoftOriginal, [Original]);
            Google = new Provider(Directory, GoogleOriginal, []);
        }

        public LocalDictionaryService Open() => new(Directory, Microsoft, Google, () => false, () => { });
        public void Dispose() => directory.Delete(recursive: true);
    }

    private sealed class Provider(string directory, DictionaryId id, IReadOnlyList<DictionaryWord> words)
        : IDictionaryProvider, IDictionaryLifecycleProvider, IMicrosoftDictionaryFiles
    {
        private readonly Dictionary<DictionaryId, ImeDictionary> dictionaries =
            new() { [id] = new ImeDictionary(id, "既存辞書", words, id.Value) };
        public ImeKind Kind => id.Ime;

        public IReadOnlyList<ImeDictionary> Read() => dictionaries.Values.ToArray();
        public IReadOnlyList<PartOfSpeech> GetPartsOfSpeech() => Kind == ImeKind.Microsoft
            ? [new(100, "名詞")] : [new(1, "名詞"), new(44, "抑制単語")];

        public string? GetDictionaryPath(DictionaryId target) => File.Exists(PathFor(target)) ? PathFor(target) : null;

        public DictionaryCopySource ReadDictionaryCopy(string source, DictionaryId? stage = null)
        {
            byte[] contents = File.ReadAllBytes(source);
            if (stage is not null)
            {
                File.WriteAllBytes(PathFor(stage), contents);
            }
            return new DictionaryCopySource([], Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(contents)));
        }

        public void DiscardDictionaryCopy(DictionaryId target) => File.Delete(PathFor(target));

        public void EnsureDictionaryCopy(DictionaryId target, string name) => EnsureDictionary(target, name);

        public void EnsureDictionary(DictionaryId target, string name) =>
            dictionaries.TryAdd(target, new ImeDictionary(target, name, [], target.Value));

        public void DeleteDictionary(DictionaryId target)
        {
            File.Delete(PathFor(target));
            dictionaries.Remove(target);
        }

        public void Apply(DictionaryId target, IReadOnlyList<WordChange> changes, string? expectedIdentity = null)
        {
            var model = dictionaries[target];
            var result = model.Words.ToList();
            foreach (var change in changes)
            {
                if (change.Before is { } old)
                {
                    result.Remove(old);
                }
                if (change.After is { } added && !result.Contains(added))
                {
                    result.Add(added);
                }
            }
            dictionaries[target] = model with { Words = result };
        }

        private string PathFor(DictionaryId target) => Path.Combine(directory, $"{target.Ime}-{target.Value}.dic");
    }
}
