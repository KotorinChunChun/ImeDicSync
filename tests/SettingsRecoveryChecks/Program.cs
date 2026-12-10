using System.IO;
using System.Text.Json;

namespace ImeSync;

internal static class Program
{
    internal sealed class Provider(ImeKind kind) : IDictionaryProvider
    {
        public ImeKind Kind => kind;
        internal DictionaryId Id { get; } = new(kind, "synthetic");
        internal string Identity { get; set; } = "original";
        internal List<DictionaryWord> Words { get; } = [];
        public IReadOnlyList<ImeDictionary> Read() => [new(Id, "試験用", Words.ToArray(), Identity)];
        public IReadOnlyList<PartOfSpeech> GetPartsOfSpeech() => [new(kind == ImeKind.Google ? 1u : 100u, "名詞")];
        public void Apply(DictionaryId id, IReadOnlyList<WordChange> changes, string? expectedIdentity = null)
        {
            foreach (var change in changes)
            {
                if (change.Before is not null) Words.Remove(change.Before);
                if (change.After is not null && !Words.Contains(change.After)) Words.Add(change.After);
            }
        }
    }

    private static async Task Main()
    {
        var root = Directory.CreateTempSubdirectory("ImeDicSync-repair-test-");
        try
        {
            await RecoveryOwnershipChecks.RunAsync(root.FullName);
            await CatalogRecoveryChecks.RunAsync(root.FullName);
            string state = Directory.CreateDirectory(Path.Combine(root.FullName, "state")).FullName;
            string folder = Directory.CreateDirectory(Path.Combine(root.FullName, "cloud")).FullName;
            string database = Path.Combine(state, "local-sync.sqlite3");
            string cloudFile = Path.Combine(state, "cloud-sync.json");
            var ms = new Provider(ImeKind.Microsoft);
            var google = new Provider(ImeKind.Google);
            using var service = new LocalDictionaryService(state, ms, google, () => false, () => { });
            var owned = new DictionaryWord("きょうゆう", "試験共有", 100);
            ms.Words.Add(owned);
            await service.PreviewLinkAsync(google.Id, ms.Id);
            await service.SetLinkAsync(google.Id, ms.Id);
            await service.SaveCloudConnectionAsync(CloudBackend.OneDrive, folder, "", null);
            await service.SetCloudBindingAsync(ms.Id, "cloud-check", true);
            await service.SyncAsync();
            var backup = await service.BackupSettingsAsync();
            Require(backup is { LinkCount: 1, ConnectionCount: 1, BindingCount: 1, Automatic: false } &&
                (await service.ListSettingsBackupsAsync()).Any(item => item.Automatic), "手動・自動世代");
            var native = new DictionaryWord("ほご", "試験保護", 100);
            ms.Words.Add(native);
            string stale = await service.GetSettingsRepairConfirmationAsync(null);
            File.WriteAllText(database, "broken-sqlite");
            File.WriteAllText(cloudFile, "broken-json");
            await Throws(() => service.ResetSettingsAsync(stale));
            CheckText(database, "broken-sqlite");
            File.WriteAllText(Path.Combine(state, "microsoft-dictionaries.json"), "isolated-catalog");
            string token = await service.GetSettingsRepairConfirmationAsync(null);
            var reset = await service.ResetSettingsAsync(token);
            CheckText(Path.Combine(reset.ArchiveDirectory, "local-sync.sqlite3"), "broken-sqlite");
            CheckText(Path.Combine(reset.ArchiveDirectory, "cloud-sync.json"), "broken-json");
            CheckText(Path.Combine(state, "microsoft-dictionaries.json"), "isolated-catalog");
            Require((await service.RefreshAsync()).Links.Count == 0 && (await service.GetCloudStateAsync()).Active is null, "初期化");
            Require(ms.Words.SequenceEqual([owned, native]) && google.Words.Count == 1, "辞書保持");

            File.WriteAllText(Path.Combine(state, "settings-repair.pending"), "damaged");
            Require((await service.ListSettingsBackupsAsync()).Any(item => item.Id == backup.Id), "破損した修復記録からの起動");
            google.Identity = "replaced";
            string restore = await service.GetSettingsRepairConfirmationAsync(backup.Id);
            await Throws(() => service.RestoreSettingsAsync(backup.Id, restore));
            CheckText(Path.Combine(state, "settings-repair.pending"), "damaged");
            google.Identity = "original";
            var restored = await service.RestoreSettingsAsync(backup.Id, restore);
            CheckText(Path.Combine(restored.ArchiveDirectory, "settings-repair.pending"), "damaged");
            var profile = new SyncProfileStore(state).Read();
            Require(profile is { Pending: null, DictionaryOperation: null, Links.Count: 1 } &&
                (await service.GetCloudStateAsync()).Bindings.Single().Dictionary == ms.Id, "共有と接続先の復元");
            string operation = new DirectoryInfo(restored.ArchiveDirectory).Parent!.Name;
            File.WriteAllText(database, "interrupted-replacement");
            File.WriteAllText(Path.Combine(state, "settings-repair.pending"), operation);
            Require((await service.RefreshAsync()).Links.Count == 1 && !File.Exists(Path.Combine(state, "settings-repair.pending")), "中断再開");
            await service.SyncAsync();
            var cloudState = JsonSerializer.Deserialize<CloudProfile>(File.ReadAllText(cloudFile))!;
            var lane = cloudState.Active!.Lanes.Single();
            Require(lane.Seen.Any(item => item.Native == owned) && lane.Held.Contains(WordKey.Of(native)) &&
                ms.Words.SequenceEqual([owned, native]) && google.Words.Count == 1, "既存語を採用し未共有語を保持");

            ms.Words.Remove(owned);
            await service.SyncAsync();
            Require(google.Words.Count == 0 && ms.Words.SequenceEqual([native]), "復元後の共有語削除");
            Console.WriteLine("成功　自動・手動退避、破損したSQLite/JSON・修復記録、確認の失効、辞書実体の検証、復元、途中再開、既存語・接続先・ローカル共有の保護");
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task Throws(Func<Task> action)
    {
        try { await action(); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException("失効・実体変更を検出しませんでした。");
    }

    private static void CheckText(string path, string expected) => Require(File.ReadAllText(path) == expected, path);
    private static void Require(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
    }
}
