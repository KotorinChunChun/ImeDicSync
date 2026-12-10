namespace ImeSync;

internal static class MicrosoftReadingChecks
{
    private static readonly DictionaryWord NarrowMicrosoft = new("test1", "test1", 100, "Keep A1");
    private static readonly DictionaryWord WideMicrosoft = NarrowMicrosoft with { Reading = "ｔｅｓｔ１" };
    private static readonly DictionaryWord NarrowGoogle = NarrowMicrosoft with { PartOfSpeech = 1 };
    private static readonly DictionaryWord WideGoogle = WideMicrosoft with { PartOfSpeech = 1 };

    public static void AddFromMicrosoft() => WithDictionaries((directory, microsoft, google) =>
    {
        using var service = Start(directory, microsoft, google);
        LinkEmpty(service, google, microsoft);

        var added = service.EditAsync(microsoft.Id, new WordChange(null, NarrowMicrosoft)).GetAwaiter().GetResult();
        RequireClean(added);
        Require(microsoft.Words.SequenceEqual([WideMicrosoft]), "Microsoftに読みを全角にした語が登録されていません。");
        Require(google.Words.SequenceEqual([WideGoogle]), "Microsoftの読み・表記・コメントがGoogleに反映されていません。");

        RequireClean(service.SyncLocalAsync().GetAwaiter().GetResult());
        Require(microsoft.Words.Count == 1 && google.Words.Count == 1, "再同期で単語が増えました。");

        RequireClean(service.EditAsync(microsoft.Id, new WordChange(WideMicrosoft, null)).GetAwaiter().GetResult());
        Require(microsoft.Words.Count == 0 && google.Words.Count == 0, "Microsoftからの削除が両方に反映されていません。");
    });

    public static void AddFromGoogle() => WithDictionaries((directory, microsoft, google) =>
    {
        using var service = Start(directory, microsoft, google);
        LinkEmpty(service, google, microsoft);

        var added = service.EditAsync(google.Id, new WordChange(null, NarrowGoogle)).GetAwaiter().GetResult();
        RequireClean(added);
        Require(google.Words.SequenceEqual([NarrowGoogle]), "Googleの登録値が変更されました。");
        Require(microsoft.Words.SequenceEqual([WideMicrosoft]), "Googleで登録した語がMicrosoftに反映されていません。");

        RequireClean(service.SyncLocalAsync().GetAwaiter().GetResult());
        Require(microsoft.Words.Count == 1 && google.Words.Count == 1, "双方の読みの幅の違いで二重登録されました。");

        RequireClean(service.EditAsync(google.Id, new WordChange(NarrowGoogle, null)).GetAwaiter().GetResult());
        Require(microsoft.Words.Count == 0 && google.Words.Count == 0, "Googleからの削除が両方に反映されていません。");
    });

    public static void RecoverPending() => WithDictionaries((directory, microsoft, google) =>
    {
        var existingMicrosoft = new DictionaryWord("かすみ", "試験霞", 100);
        var existingGoogle = existingMicrosoft with { PartOfSpeech = 1 };
        var paired = new LinkState(new DictionaryLink(google.Id, microsoft.Id), google.Identity,
            microsoft.Identity, [new WordPair(existingGoogle, existingMicrosoft)], [], []);
        microsoft.Words.AddRange([existingMicrosoft, WideMicrosoft]);
        google.Words.Add(existingGoogle);

        var pending = new PendingSync(
            [
                new DictionaryUpdate(microsoft.Id, microsoft.Identity, [new WordChange(null, NarrowMicrosoft)]),
                new DictionaryUpdate(google.Id, google.Identity, [new WordChange(null, NarrowGoogle)])
            ],
            [paired with { Pairs = [.. paired.Pairs, new WordPair(NarrowGoogle, NarrowMicrosoft)] }], []);
        var store = new SyncProfileStore(directory);
        store.Write(new SyncProfile([paired], [], pending));

        using var service = Start(directory, microsoft, google);
        RequireClean(service.SyncLocalAsync().GetAwaiter().GetResult());
        Require(store.Read().Pending is null, "旧版の反映待ちが解消されていません。");
        Require(microsoft.Words.SequenceEqual([existingMicrosoft, WideMicrosoft]), "旧版ですでに保存したMicrosoft辞書に余計な変更がありました。");
        Require(google.Words.Count == 2 && google.Words.Contains(existingGoogle)
            && google.Words.Count(word => word == NarrowGoogle || word == WideGoogle) == 1,
            "反映待ちの語がGoogle辞書へ1件だけ反映されていません。");

        RequireClean(service.SyncLocalAsync().GetAwaiter().GetResult());
        Require(microsoft.Words.Count == 2 && google.Words.Count == 2, "回復後の再同期で単語が増えました。");
        RequireClean(service.EditAsync(microsoft.Id, new WordChange(WideMicrosoft, null)).GetAwaiter().GetResult());
        Require(microsoft.Words.SequenceEqual([existingMicrosoft]) && google.Words.SequenceEqual([existingGoogle]),
            "回復した語の同期が継続していません。");
    });

    private static LocalDictionaryService Start(string directory, DictionaryFixture microsoft, DictionaryFixture google) =>
        new(directory, microsoft, google, () => false, () => { });

    private static void LinkEmpty(LocalDictionaryService service, DictionaryFixture google, DictionaryFixture microsoft)
    {
        service.PreviewLinkAsync(google.Id, microsoft.Id).GetAwaiter().GetResult();
        RequireClean(service.SetLinkAsync(google.Id, microsoft.Id).GetAwaiter().GetResult());
    }

    private static void WithDictionaries(Action<string, DictionaryFixture, DictionaryFixture> test)
    {
        var directory = Directory.CreateTempSubdirectory("imesync-word-reading-");
        try
        {
            test(directory.FullName, new DictionaryFixture(ImeKind.Microsoft), new DictionaryFixture(ImeKind.Google));
        }
        finally
        {
            File.Delete(Path.Combine(directory.FullName, "local-sync.sqlite3"));
            directory.Delete();
        }
    }

    private static void RequireClean(LocalDictionaryState state) =>
        Require(state.Messages.Count == 0, string.Join(" / ", state.Messages));

    private static void Require(bool valid, string message)
    {
        if (!valid)
        {
            throw new InvalidOperationException(message);
        }
    }

    private sealed class DictionaryFixture(ImeKind kind) : IDictionaryProvider
    {
        public DictionaryId Id { get; } = new(kind, kind == ImeKind.Microsoft ? "microsoft" : "google");
        public ImeKind Kind { get; } = kind;
        public string Identity => Id.Value;
        public List<DictionaryWord> Words { get; } = [];

        public IReadOnlyList<ImeDictionary> Read() => [new(Id, "隔離辞書", Words.ToArray(), Identity)];
        public IReadOnlyList<PartOfSpeech> GetPartsOfSpeech() => [];

        public void Apply(DictionaryId id, IReadOnlyList<WordChange> changes, string? expectedIdentity = null)
        {
            Require(id == Id && expectedIdentity == Identity, "別の辞書への書き込みです。");
            foreach (var change in changes)
            {
                if (change.Before is { } before && change.Before != change.After)
                {
                    Words.Remove(before);
                }
                if (change.After is not { } after)
                {
                    continue;
                }
                var saved = Kind == ImeKind.Microsoft
                    ? after with { Reading = string.Concat(after.Reading.Select(ToWideAsciiLetterOrDigit)) }
                    : after;
                if (!Words.Contains(saved))
                {
                    Words.Add(saved);
                }
                Require(Words.Contains(after), "Microsoft IMEの再読込結果が今回の変更と一致しません。");
            }
        }

        private static char ToWideAsciiLetterOrDigit(char value) =>
            char.IsAsciiLetterOrDigit(value) ? (char)(value + ('Ａ' - 'A')) : value;
    }
}
