using System.IO;

namespace ImeSync;

internal static class RecoveryOwnershipChecks
{
    public static async Task RunAsync(string root)
    {
        var ms = new Provider(ImeKind.Microsoft, "ms");
        var google = new Provider(ImeKind.Google, "a", "b");
        using (var service = Open("unlinked"))
        {
            var kept = new DictionaryWord("かすみ", "解除済み試験霞", 1);
            await Link("a", service);
            await Link("b", service);
            google["a"].Add(kept);
            google["b"].Add(kept);
            await service.SyncLocalAsync();
            await service.SetLinkAsync(google.Id("b"), null);
            await ResetAndRestore(service);
            google["a"].Remove(kept);
            await service.SyncLocalAsync();
            Require(google["a"].Count == 0 && google["b"].SequenceEqual([kept]) &&
                ms["ms"].SequenceEqual([ToMicrosoft(kept)]), "解除済みの共有先に由来する語をMSで保持");
        }

        ms = new Provider(ImeKind.Microsoft, "ms");
        google = new Provider(ImeKind.Google, "a", "b");
        using (var service = Open("multiple"))
        {
            var held = new DictionaryWord("はな", "共有開始前の試験花", 1);
            var ownedA = new DictionaryWord("いし", "共有先Ａの試験石", 1);
            var ownedB = new DictionaryWord("きり", "共有先Ｂの試験霧", 1);
            google["a"].Add(held);
            await Link("a", service);
            await Link("b", service, includeExisting: false);
            google["a"].Add(ownedA);
            google["b"].Add(ownedB);
            await service.SyncLocalAsync();
            Require(ms["ms"].ToHashSet().SetEquals([ToMicrosoft(held), ToMicrosoft(ownedA), ToMicrosoft(ownedB)]),
                "共有先2個とMSの初期状態");
            await ResetAndRestore(service);
            google["a"].Clear();
            await service.SyncLocalAsync();
            Require(google["a"].Count == 0 && google["b"].SequenceEqual([ownedB]) &&
                ms["ms"].ToHashSet().SetEquals([ToMicrosoft(held), ToMicrosoft(ownedB)]),
                "復元後にＡだけが所有する語をMSも削除し、開始前に対象外にした語とＢの語を保持");
            google["b"].Clear();
            await service.SyncLocalAsync();
            Require(google["a"].Count == 0 && google["b"].Count == 0 && ms["ms"].SequenceEqual([ToMicrosoft(held)]),
                "復元後にＢだけが所有する語をMSも削除");
        }
        Console.WriteLine("成功　設定復元後の共有解除済み語の保持、複数共有先ごとの削除、開始時に除外した語の保持");

        LocalDictionaryService Open(string name) => new(Path.Combine(root, name), ms, google, () => false, () => { });
        async Task Link(string name, LocalDictionaryService service, bool includeExisting = true)
        {
            await service.PreviewLinkAsync(google.Id(name), ms.Id("ms"), includeExisting);
            await service.SetLinkAsync(google.Id(name), ms.Id("ms"), includeExisting);
        }
    }

    private static async Task ResetAndRestore(LocalDictionaryService service)
    {
        var saved = await service.BackupSettingsAsync();
        await service.ResetSettingsAsync(await service.GetSettingsRepairConfirmationAsync(null));
        await service.RestoreSettingsAsync(saved.Id, await service.GetSettingsRepairConfirmationAsync(saved.Id));
        await service.SyncLocalAsync();
    }

    private static DictionaryWord ToMicrosoft(DictionaryWord word) => word with { PartOfSpeech = 100 };

    private static void Require(bool passed, string description)
    {
        if (!passed) throw new InvalidOperationException(description);
    }

    private sealed class Provider(ImeKind kind, params string[] names) : IDictionaryProvider
    {
        private readonly Dictionary<string, List<DictionaryWord>> dictionaries =
            names.ToDictionary(name => name, _ => new List<DictionaryWord>());
        public ImeKind Kind => kind;
        internal DictionaryId Id(string name) => new(kind, name);
        internal List<DictionaryWord> this[string name] => dictionaries[name];
        public IReadOnlyList<ImeDictionary> Read() => dictionaries.Select(pair =>
            new ImeDictionary(Id(pair.Key), pair.Key, pair.Value.ToArray(), pair.Key)).ToArray();
        public IReadOnlyList<PartOfSpeech> GetPartsOfSpeech() => [new(kind == ImeKind.Microsoft ? 100u : 1u, "名詞")];
        public void Apply(DictionaryId id, IReadOnlyList<WordChange> changes, string? expectedIdentity = null)
        {
            var words = this[id.Value];
            foreach (var change in changes)
            {
                if (change.Before is { } before) words.Remove(before);
                if (change.After is { } after && !words.Contains(after)) words.Add(after);
            }
        }
    }
}
