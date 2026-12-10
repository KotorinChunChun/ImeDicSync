using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ImeSync;

internal static class CatalogRecoveryChecks
{
    public static Task RunAsync(string root)
    {
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { Run(root); result.SetResult(); }
            catch (Exception error) { result.SetException(error); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task;
    }

    private static void Run(string root)
    {
        string state = Directory.CreateDirectory(Path.Combine(root, "catalog")).FullName;
        string catalog = Path.Combine(state, "microsoft-dictionaries.json");
        string cloudPath = Path.Combine(state, "cloud-sync.json");
        string mirror = Path.Combine(state + "-recovery", "microsoft-catalog.json");
        var native = new MicrosoftDictionaryProvider(state);
        var google = new Program.Provider(ImeKind.Google);
        var active = NewDictionary("追加辞書");
        var removed = NewDictionary("削除する辞書");
        var later = NewDictionary("世代保存後の辞書");
        var legacy = NewDictionary("旧形式の辞書");
        var word = new DictionaryWord("こりつしたじしょ", "隔離した辞書", 100);
        native.EnsureDictionary(active.Id, active.Name);
        native.EnsureDictionary(removed.Id, removed.Name);
        native.Apply(active.Id, [new(null, word)], active.Id.Value);
        var catalogJson = JsonNode.Parse(File.ReadAllText(catalog))!;
        catalogJson["Dictionaries"]!.AsArray().Add(JsonSerializer.SerializeToNode(new
        {
            Id = legacy.Id.Value, legacy.Name, Words = new[] { word }, Native = false
        }));
        var unconfirmedRemoval = new DictionaryWord("ほりゅう", "未確定消去", 100);
        catalogJson["Projections"]!.AsArray().Add(JsonSerializer.SerializeToNode(new
        {
            Identity = "isolated", Before = unconfirmedRemoval, After = (DictionaryWord?)null
        }));
        File.WriteAllText(catalog, catalogJson.ToJsonString());
        Require(native.CandidatesToPreserve(null).Contains(new("isolated", unconfirmedRemoval)), "未確定の変換候補削除は保護");
        File.WriteAllText(mirror, "broken");
        string nativePath = native.GetDictionaryPath(active.Id)!;
        var local = new SyncProfileStore(state);
        var link = new DictionaryLink(google.Id, active.Id);
        local.Write(SyncProfile.Empty with
        {
            ManagedDictionaries = [active, removed, legacy],
            Links = [new LinkState(link, google.Identity, active.Id.Value, [], [], [])]
        });
        var connection = new CloudConnection("isolated", CloudBackend.OneDrive, root, "");
        File.WriteAllText(cloudPath, JsonSerializer.Serialize(new CloudProfile(connection.Id, [new CloudEndpoint(connection, [])])));
        using var service = new LocalDictionaryService(state, native, google, () => false, () => { });
        var first = service.BackupSettingsAsync().GetAwaiter().GetResult();
        var removedFile = native.GetDictionaryPath(removed.Id)!;
        native.DeleteDictionary(removed.Id);
        Require(!File.Exists(removedFile), "削除直後のネイティブ実体");
        native.EnsureDictionary(later.Id, later.Name);
        // Some IME versions recreate a previously opened, deleted .dic while
        // opening the next file. Exercise this condition deterministically.
        if (!File.Exists(removedFile)) File.Copy(nativePath, removedFile);
        var newestCatalog = File.ReadAllBytes(catalog);
        var token = service.GetSettingsRepairConfirmationAsync(first.Id).GetAwaiter().GetResult();
        service.RestoreSettingsAsync(first.Id, token).GetAwaiter().GetResult();
        Require(native.GetDictionaryPath(removed.Id) is null, "健全な一覧で削除済み辞書に再接続");
        Require(newestCatalog.SequenceEqual(File.ReadAllBytes(catalog)), "健全な一覧を上書き");
        byte[] digest = SHA256.HashData(File.ReadAllBytes(nativePath));
        File.Delete(Path.Combine(state, "local-sync.sqlite3"));
        File.Delete(cloudPath);
        File.Delete(catalog);
        token = service.GetSettingsRepairConfirmationAsync(first.Id).GetAwaiter().GetResult();
        service.RestoreSettingsAsync(first.Id, token).GetAwaiter().GetResult();
        var restored = local.Read();
        Require(native.GetDictionaryPath(removed.Id) is null, "一覧の損失後に削除済み辞書に再接続");
        var expected = new[] { active.Id, later.Id, legacy.Id }.ToHashSet();
        Require(expected.SetEquals(restored.ManagedDictionaries.Select(item => item.Id)),
            "管理辞書の復元: " + string.Join(", ", restored.ManagedDictionaries.Select(item => item.Name)));
        Require(restored.Links.Single().Link == link, "3ファイル消去後のリンク復元");
        Require(service.GetCloudStateAsync().GetAwaiter().GetResult().Active?.Id == connection.Id, "3ファイル消去後の接続先復元");
        var found = native.Read();
        Require(found.Single(item => item.Id == legacy.Id).Words.SequenceEqual([word]) && found.All(item => item.Id != removed.Id),
            "最新の旧形式の語と辞書削除の保持");
        Require(found.Single(item => item.Id == active.Id).Words.SequenceEqual([word]) &&
            digest.SequenceEqual(SHA256.HashData(File.ReadAllBytes(nativePath))), "ネイティブ実体の保持");

        File.WriteAllText(catalog, "broken catalog");
        File.WriteAllText(mirror, "broken mirror");
        // Reproduce a deletion completed on a release without explicit tombstones.
        File.Delete(Path.Combine(state + "-recovery", "removed-microsoft-dictionaries", removed.Id.Value));
        new DictionaryBackupStore(state).Save(DictionaryBackupReason.Deletion, new(removed.Id, removed.Name, [], removed.Id.Value), null);
        token = service.GetSettingsRepairConfirmationAsync(first.Id).GetAwaiter().GetResult();
        var rollback = service.RestoreSettingsAsync(first.Id, token).GetAwaiter().GetResult();
        var fallback = native.Read();
        Require(File.ReadAllText(Path.Combine(rollback.ArchiveDirectory, "microsoft-dictionaries.json")) == "broken catalog" &&
            fallback.Any(item => item.Id == active.Id) && fallback.Any(item => item.Id == later.Id && item.Name == later.Name) &&
            fallback.All(item => item.Id != removed.Id && item.Id != legacy.Id),
            "破損したミラーへの安全なフォールバック");
        Console.WriteLine("成功　隔離した実物のMicrosoft .dic・旧形式カタログ、3管理ファイル全消失、破損ミラー、削除済み辞書を復活させない");
    }

    private static ManagedDictionary NewDictionary(string name)
    {
        var group = Guid.NewGuid();
        return new ManagedDictionary(new DictionaryId(ImeKind.Microsoft, $"imesync-{group:N}"), group, name);
    }

    private static void Require(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
    }
}
