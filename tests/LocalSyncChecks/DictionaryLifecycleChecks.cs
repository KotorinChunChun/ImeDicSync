using System.IO;
using System.Text.Json;

namespace ImeSync;

internal static class DictionaryLifecycleChecks
{
    public static void ResumeCreateAndDelete()
    {
        using var fixture = new Fixture();
        fixture.Google.NextFailure = "ensure";
        using (var service = fixture.Open())
        {
            RequireInjectedFailure(() => service.CreateSharedDictionaryAsync(ImeKind.Microsoft, "追加辞書"));
        }

        var pending = fixture.Store.Read().DictionaryOperation ?? throw new InvalidOperationException("作成予定が保存されていません。");
        var other = pending.Other ?? throw new InvalidOperationException("共有先が保存されていません。");
        Require(!pending.Delete &&
            fixture.Microsoft.Read().Count == 2 && fixture.Google.Read().Count == 1,
            "作成中断後の状態が一致しません。");
        using (var service = fixture.Open())
        {
            var state = service.SyncLocalAsync().GetAwaiter().GetResult();
            Require(state.Messages.Count == 0 && state.Links.Count == 1 &&
                state.LocalSharedDictionaries.SetEquals([pending.First.Id, other.Id]),
                "途中から再開した作成で同じ辞書が共有されていません。");
            service.EditAsync(pending.First.Id, new WordChange(null, new DictionaryWord("かすみ", "辞書試験霞", 100)))
                .GetAwaiter().GetResult();
            Require(fixture.Store.Read().ManagedDictionaries.Count == 2, "単語を書き込んだ後に辞書の管理情報が失われました。");

            fixture.Microsoft.NextFailure = "delete";
            RequireInjectedFailure(() => service.DeleteSharedDictionaryAsync(other.Id));
        }
        Require(fixture.Store.Read().DictionaryOperation is { Delete: true } &&
            fixture.Microsoft.Read().Count == 2 && fixture.Google.Read().Count == 1,
            "削除中断後の状態が一致しません。");
        using (var service = fixture.Open())
        {
            var state = service.SyncLocalAsync().GetAwaiter().GetResult();
            Require(state.Messages.Count == 0 && state.Links.Count == 0 && state.Dictionaries.Count == 2 &&
                fixture.Store.Read().ManagedDictionaries.Count == 0 && fixture.Store.Read().DictionaryOperation is null,
                "中断した辞書削除を引き継げませんでした。");
        }
    }

    public static void ResumeNewPeerSync()
    {
        foreach (var sourceKind in new[] { ImeKind.Google, ImeKind.Microsoft })
        {
            foreach (var interruptedBy in new[] { "none", "source-edit", "peer-rename", "peer-edit" })
            {
                using var fixture = new Fixture();
                var source = sourceKind == ImeKind.Google ? fixture.Google : fixture.Microsoft;
                var destination = sourceKind == ImeKind.Google ? fixture.Microsoft : fixture.Google;
                var sourceId = source.Read().Single().Id;
                var oldPeer = destination.Read().Single().Id;
                var word = new DictionaryWord("こだま", "試験木霊", sourceKind == ImeKind.Google ? 1u : 100u);
                source.Apply(sourceId, [new(null, word)]);
                using (var service = fixture.Open())
                {
                    service.PreviewLocalPeerAsync(sourceId, oldPeer, null, true).GetAwaiter().GetResult();
                    service.SetLocalPeerAsync(sourceId, oldPeer, null, true).GetAwaiter().GetResult();
                    var preview = service.PreviewSameNamePeerAsync(sourceId, oldPeer, true).GetAwaiter().GetResult();
                    Require(preview.CreatesPeer && preview.Preview.ToMicrosoft + preview.Preview.ToGoogle == 1,
                        "同名の新規同期先と1件の反映を確認できません。");
                    destination.NextFailure = "after-ensure";
                    RequireInjectedFailure(() => service.SyncWithSameNamePeerAsync(sourceId, oldPeer, true));
                }
                var reserved = fixture.Store.Read().DictionaryOperation!.First.Id;
                var outsideWord = new DictionaryWord("ひかり", "試験光", destination.Kind == ImeKind.Google ? 1u : 100u);
                if (interruptedBy == "source-edit") source.Apply(sourceId, [new(null, outsideWord with { PartOfSpeech = word.PartOfSpeech })]);
                if (interruptedBy == "peer-rename") destination.Rename(reserved, "利用者が変更した名前");
                if (interruptedBy == "peer-edit") destination.Apply(reserved, [new(null, outsideWord)]);
                using var reopened = fixture.Open();
                var result = reopened.SyncLocalAsync().GetAwaiter().GetResult();
                var current = fixture.Store.Read();
                var peer = current.Links.Single().Link;
                var active = sourceKind == ImeKind.Google ? peer.Microsoft : peer.Google;
                Require(current.DictionaryOperation is null && current.Pending is null && destination.Read().Count == 2 &&
                    current.ManagedDictionaries.Count(item => item.Id == reserved) == (interruptedBy == "peer-rename" ? 0 : 1), "予約した辞書を重複作成しました。");
                Require(destination.Read().Single(item => item.Id == oldPeer).Words.Single().Surface == word.Surface,
                    "旧同期先の単語が変わりました。");
                var saved = destination.Read().Single(item => item.Id == reserved);
                if (interruptedBy != "none")
                    Require(active == oldPeer && result.Messages.Count > 0 &&
                        (interruptedBy == "peer-edit" ? saved.Words.SequenceEqual([outsideWord]) : saved.Words.Count == 0) &&
                        (interruptedBy != "peer-rename" || saved.Name == "利用者が変更した名前"),
                        "中断中の変更を確認せずリンクを切り替えました。");
                else
                    Require(active == reserved && saved.Words.Single().Surface == word.Surface && result.Messages.Count == 0,
                        "同じIDで作成と初回同期を再開できません。");
            }
        }
    }

    public static void KeepFormerPartner()
    {
        using var fixture = new Fixture();
        using var service = fixture.Open();
        var linked = service.CreateSharedDictionaryAsync(ImeKind.Google, "解除する辞書").GetAwaiter().GetResult();
        var link = linked.Links.Single();
        service.SetLinkAsync(link.Google, null).GetAwaiter().GetResult();
        var result = service.DeleteSharedDictionaryAsync(link.Microsoft).GetAwaiter().GetResult();
        Require(result.Dictionaries.Any(dictionary => dictionary.Id == link.Google) &&
            result.Dictionaries.All(dictionary => dictionary.Id != link.Microsoft) &&
            fixture.Store.Read().ManagedDictionaries.Single().Id == link.Google,
            "共有解除済みの相手側まで削除しました。");
        service.DeleteSharedDictionaryAsync(link.Google).GetAwaiter().GetResult();
    }

    public static void DeleteWithUnconfirmedRegistration()
    {
        using var fixture = new Fixture();
        using var service = fixture.Open();
        var originalMicrosoft = fixture.Microsoft.Read().Single().Id;
        var originalGoogle = fixture.Google.Read().Single().Id;
        var protectedWord = new DictionaryWord("きぞん", "保護試験", 100);
        fixture.Microsoft.Apply(originalMicrosoft, [new(null, protectedWord)]);
        var target = service.CreateDictionaryAsync(ImeKind.Microsoft, "削除対象", share: false)
            .GetAwaiter().GetResult().Dictionaries.Single(item => item.Name == "削除対象");
        DictionaryWord[] saved = [new("あさ", "保存試験朝", 100), new("よる", "保存試験夜", 100)];
        fixture.Microsoft.Apply(target.Id, saved.Select(word => new WordChange(null, word)).ToArray());
        fixture.Microsoft.FailNextReadback = true;
        var unsaved = new DictionaryWord("まだ", "未確認試験", 100);
        service.EditAsync(target.Id, new WordChange(null, unsaved)).GetAwaiter().GetResult();
        var store = fixture.Store;
        var profile = store.Read();
        var pending = profile.Pending ?? throw new InvalidOperationException("読み戻し不一致を再現できませんでした。");
        var update = pending.Updates.Single();
        var initial = service.PreviewDeleteDictionaryAsync(target.Id).GetAwaiter().GetResult();
        Require(initial is [{ WordCount: 2, PendingChangeCount: 1 } preview] && preview.Id == target.Id &&
            store.Read().Pending?.Updates.Single().Changes.Single().After == unsaved,
            "登録済み語と未確認の編集を区別できないか、確認だけで保留が失われました。");

        ExpectRejection(() => service.DeleteDictionaryAsync(target.Id).GetAwaiter().GetResult());
        var changed = unsaved with { Comment = "確認後に変更" };
        var newer = update with { Changes = [new(null, changed)] };
        store.Write(profile with { Pending = pending with { Updates = [newer] } });
        ExpectRejection(() => service.DeleteDictionaryAsync(target.Id, expected: initial).GetAwaiter().GetResult());
        Require(store.Read().Pending?.Updates.Single().Changes.Single().After == changed &&
            fixture.Microsoft.Read().Single(item => item.Id == target.Id).Words.SequenceEqual(saved),
            "古い削除確認によって新しい編集または保存済みの語が失われました。");

        var current = service.PreviewDeleteDictionaryAsync(target.Id).GetAwaiter().GetResult();
        var alsoPending = new DictionaryUpdate(originalMicrosoft, originalMicrosoft.Value, [new(protectedWord, null)]);
        store.Write(profile with { Pending = pending with { Updates = [newer, alsoPending] } });
        ExpectRejection(() => service.DeleteDictionaryAsync(target.Id, expected: current).GetAwaiter().GetResult());
        Require(store.Read().Pending?.Updates.Count == 2 && store.Read().DictionaryOperation is null &&
            fixture.Microsoft.Read().Single(item => item.Id == originalMicrosoft).Words.SequenceEqual([protectedWord]),
            "他辞書を含む保留を取り消しました。");

        store.Write(profile with { Pending = pending with { Updates = [newer] } });
        current = service.PreviewDeleteDictionaryAsync(target.Id).GetAwaiter().GetResult();
        fixture.Microsoft.NextFailure = "delete";
        RequireInjectedFailure(() => service.DeleteDictionaryAsync(target.Id, expected: current));
        var interrupted = store.Read();
        Require(interrupted.DictionaryOperation is { Delete: true } &&
            interrupted.Pending?.Updates.Single().Changes.Single().After == changed,
            "辞書の削除に失敗した時点で未確認の編集を破棄しました。");
        var pendingFile = Directory.GetFiles(Path.Combine(fixture.StateDirectory, "DictionaryBackups", "PendingEdits"), "*.json").Single();
        using var pendingBackup = JsonDocument.Parse(File.ReadAllBytes(pendingFile));
        var recorded = pendingBackup.RootElement.GetProperty("Updates").Deserialize<DictionaryUpdate[]>()!.Single();
        Require(recorded.Id == target.Id && recorded.Changes.Single().After == changed,
            "未確認の編集を保存済みの語と分けて退避できませんでした。");
        var result = service.SyncLocalAsync().GetAwaiter().GetResult();
        Require(result.Dictionaries.Select(item => item.Id).ToHashSet().SetEquals([originalMicrosoft, originalGoogle]) &&
            result.Dictionaries.Single(item => item.Id == originalMicrosoft).Words.SequenceEqual([protectedWord]) &&
            result.Dictionaries.Single(item => item.Id == originalGoogle).Words.Count == 0 && store.Read().Pending is null,
            "確認済みの対象とその保留だけを削除できませんでした。");
        var backups = service.ListDictionaryBackupsAsync(target.Id).GetAwaiter().GetResult();
        var backup = backups.Single(item => item.Reason == DictionaryBackupReason.Deletion);
        Require(backups.Any(item => item.Reason == DictionaryBackupReason.WordEdit),
            "既存の単語編集バックアップが辞書削除後も保持される必要があります。");
        var restore = service.PreviewDictionaryRestoreAsync(backup.Id, originalMicrosoft).GetAwaiter().GetResult();
        Require(backup.Reason == DictionaryBackupReason.Deletion && backup.WordCount == 2 &&
            restore.Differences.All(item => item.BlockedReason is null) &&
            restore.Differences.Select(item => item.Saved).ToHashSet().SetEquals(saved),
            "削除直前に実際に保存されていた2語を復元できません。");
    }

    private static void ExpectRejection(Action action)
    {
        try
        {
            action();
        }
        catch (InvalidOperationException)
        {
            return;
        }
        throw new InvalidOperationException("確認していない保留中の変更がある削除を受け付けました。");
    }

    private static void RequireInjectedFailure(Func<Task<LocalDictionaryState>> operation)
    {
        try
        {
            operation().GetAwaiter().GetResult();
        }
        catch (IOException error) when (error.Message == "試験用の中断")
        {
            return;
        }
        throw new InvalidOperationException("試験用の中断が発生しませんでした。");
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
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("imesync-lifecycle-checks-");
        public Provider Microsoft { get; } = new(ImeKind.Microsoft);
        public Provider Google { get; } = new(ImeKind.Google);
        public SyncProfileStore Store => new(directory.FullName);
        public string StateDirectory => directory.FullName;

        public LocalDictionaryService Open() => new(directory.FullName, Microsoft, Google, () => false, () => { });
        public void Dispose() => directory.Delete(recursive: true);
    }

    private sealed class Provider : IDictionaryProvider, IDictionaryLifecycleProvider
    {
        private readonly Dictionary<DictionaryId, ImeDictionary> dictionaries = new();
        public ImeKind Kind { get; }
        public string? NextFailure { get; set; }
        public bool FailNextReadback { get; set; }

        public Provider(ImeKind kind)
        {
            Kind = kind;
            var id = new DictionaryId(kind, "original");
            dictionaries.Add(id, new ImeDictionary(id, $"{kind} 既存辞書", [], id.Value));
        }

        public IReadOnlyList<ImeDictionary> Read() => dictionaries.Values.ToArray();
        public IReadOnlyList<PartOfSpeech> GetPartsOfSpeech() => Kind == ImeKind.Microsoft ? [new(100, "名詞")] : [new(1, "名詞")];

        public void EnsureDictionary(DictionaryId id, string name)
        {
            MaybeFail("ensure");
            if (dictionaries.TryGetValue(id, out var existing) && existing.Name != name)
                throw new InvalidOperationException("既存の辞書名が変わりました。");
            dictionaries.TryAdd(id, new ImeDictionary(id, name, [], id.Value));
            MaybeFail("after-ensure");
        }

        public void Rename(DictionaryId id, string name) => dictionaries[id] = dictionaries[id] with { Name = name };

        public void DeleteDictionary(DictionaryId id)
        {
            MaybeFail("delete");
            dictionaries.Remove(id);
        }

        public void Apply(DictionaryId id, IReadOnlyList<WordChange> changes, string? expectedIdentity = null)
        {
            if (FailNextReadback)
            {
                FailNextReadback = false;
                throw new InvalidOperationException("Microsoft IME の再読込結果が今回の変更と一致しません。");
            }
            var original = dictionaries[id];
            var words = original.Words.ToList();
            foreach (var change in changes)
            {
                if (change.Before is { } before)
                {
                    words.Remove(before);
                }
                if (change.After is { } after && !words.Contains(after))
                {
                    words.Add(after);
                }
            }
            dictionaries[id] = original with { Words = words };
        }

        private void MaybeFail(string operation)
        {
            if (NextFailure == operation)
            {
                NextFailure = null;
                throw new IOException("試験用の中断");
            }
        }
    }
}
