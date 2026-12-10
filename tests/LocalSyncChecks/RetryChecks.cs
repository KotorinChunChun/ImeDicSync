namespace ImeSync;

internal static class RetryChecks
{
    public static void Resume()
    {
        var google = new DictionaryFixture(ImeKind.Google);
        var microsoft = new DictionaryFixture(ImeKind.Microsoft);
        var googleWord = new DictionaryWord("あずき", "試験小豆", 1);
        var microsoftWord = googleWord with { PartOfSpeech = 100 };
        var directory = Directory.CreateTempSubdirectory("imesync-retry-");
        try
        {
            using (var service = new LocalDictionaryService(directory.FullName, microsoft, google, () => false, () => { }))
            {
                service.PreviewLinkAsync(google.Id, microsoft.Id).GetAwaiter().GetResult();
                service.SetLinkAsync(google.Id, microsoft.Id).GetAwaiter().GetResult();
                microsoft.FailNextWrite = true;
                var partial = service.EditAsync(google.Id, new WordChange(null, googleWord)).GetAwaiter().GetResult();
                Check(google.Words.SequenceEqual([googleWord]) && microsoft.Words.Count == 0);
                Check(partial.Messages.Any(message => message.Contains("同期保留", StringComparison.Ordinal)));
            }

            using var restarted = new LocalDictionaryService(directory.FullName, microsoft, google, () => false, () => { });
            var result = restarted.SyncAsync().GetAwaiter().GetResult();
            Check(result.Messages.Count == 0);
            Check(google.Words.SequenceEqual([googleWord]) && microsoft.Words.SequenceEqual([microsoftWord]));
            restarted.SyncAsync().GetAwaiter().GetResult();
            Check(google.Words.Count == 1 && microsoft.Words.Count == 1);
        }
        finally
        {
            File.Delete(Path.Combine(directory.FullName, "local-sync.sqlite3"));
            directory.Delete();
        }
    }

    public static void HoldIncompleteDictionary()
    {
        var google = new DictionaryFixture(ImeKind.Google);
        var microsoft = new DictionaryFixture(ImeKind.Microsoft);
        var googleWord = new DictionaryWord("あずき", "試験小豆", 1);
        var microsoftWord = googleWord with { PartOfSpeech = 100 };
        google.Words.Add(googleWord);
        var directory = Directory.CreateTempSubdirectory("imesync-retry-");
        try
        {
            using var service = new LocalDictionaryService(directory.FullName, microsoft, google, () => false, () => { });
            service.PreviewLinkAsync(google.Id, microsoft.Id).GetAwaiter().GetResult();
            service.SetLinkAsync(google.Id, microsoft.Id).GetAwaiter().GetResult();
            Check(microsoft.Words.SequenceEqual([microsoftWord]));
            var store = new SyncProfileStore(directory.FullName);
            var before = store.Read();
            google.Words.Clear();
            google.ExcludedEntryCount = 1;

            var state = service.SyncLocalAsync().GetAwaiter().GetResult();
            Check(state.Dictionaries.Any(dictionary => dictionary.Id == google.Id && dictionary.ExcludedEntryCount == 1));
            Check(!state.LocalSharedDictionaries.Contains(google.Id));
            Check(microsoft.Words.SequenceEqual([microsoftWord]) && store.Read().Links.Single().Pairs.Count == 1);

            var pending = new PendingSync([new DictionaryUpdate(microsoft.Id, microsoft.Id.Value, [new(microsoftWord, null)])],
                before.Links, before.Retained);
            store.Write(before with { Pending = pending });
            service.SyncLocalAsync().GetAwaiter().GetResult();
            Check(microsoft.Words.SequenceEqual([microsoftWord]) && store.Read().Pending is not null);
        }
        finally
        {
            File.Delete(Path.Combine(directory.FullName, "local-sync.sqlite3"));
            directory.Delete();
        }
    }

    public static void ResumeExternalChanges()
    {
        foreach (var from in new[] { ImeKind.Google, ImeKind.Microsoft })
        {
            var google = new DictionaryFixture(ImeKind.Google);
            var microsoft = new DictionaryFixture(ImeKind.Microsoft);
            var source = from == ImeKind.Google ? google : microsoft;
            var target = from == ImeKind.Google ? microsoft : google;
            var original = new DictionaryWord("あずき", "試験小豆", from == ImeKind.Google ? 1u : 100u);
            var edited = original with { Surface = "試験白小豆" };
            uint otherPart = from == ImeKind.Google ? 100u : 1u;
            var directory = Directory.CreateTempSubdirectory("imesync-retry-");
            try
            {
                using (var first = new LocalDictionaryService(directory.FullName, microsoft, google, () => false, () => { }))
                {
                    first.PreviewLinkAsync(google.Id, microsoft.Id).GetAwaiter().GetResult();
                    first.SetLinkAsync(google.Id, microsoft.Id).GetAwaiter().GetResult();
                }

                source.Words.Add(original);
                using var restarted = new LocalDictionaryService(directory.FullName, microsoft, google, () => false, () => { });
                restarted.SyncLocalAsync().GetAwaiter().GetResult();
                Check(target.Words.SequenceEqual([original with { PartOfSpeech = otherPart }]));

                source.Words[0] = edited;
                restarted.AutoSyncAsync().GetAwaiter().GetResult();
                Check(target.Words.SequenceEqual([edited with { PartOfSpeech = otherPart }]));

                source.Words.Clear();
                target.FailNextWrite = true;
                restarted.AutoSyncAsync().GetAwaiter().GetResult();
                var store = new SyncProfileStore(directory.FullName);
                Check(store.Read().Pending is { ReplanOnRetry: true } && target.Words.Count == 1);
                int deletesBeforeRetry = target.Deletions;
                source.FailRead = true;
                var held = restarted.AutoSyncAsync().GetAwaiter().GetResult();
                Check(held.Messages.Any(message => message.Contains("反映待ちの変更", StringComparison.Ordinal)) &&
                    target.Words.Count == 1 && store.Read().Pending is not null);
                source.FailRead = false;
                source.Words.Add(edited);
                restarted.AutoSyncAsync().GetAwaiter().GetResult();
                Check(target.Words.Count == 1 && target.Deletions == deletesBeforeRetry && store.Read().Pending is null);

                source.Words.Clear();
                restarted.AutoSyncAsync().GetAwaiter().GetResult();
                Check(target.Words.Count == 0 && store.Read().Pending is null);
            }
            finally
            {
                File.Delete(Path.Combine(directory.FullName, "local-sync.sqlite3"));
                directory.Delete();
            }
        }
    }

    public static void ResumeAfterSavedWrite()
    {
        foreach (var from in new[] { ImeKind.Google, ImeKind.Microsoft })
        {
            var google = new DictionaryFixture(ImeKind.Google);
            var microsoft = new DictionaryFixture(ImeKind.Microsoft);
            var source = from == ImeKind.Google ? google : microsoft;
            var target = from == ImeKind.Google ? microsoft : google;
            var sourceWord = new DictionaryWord("あずき", "試験小豆", from == ImeKind.Google ? 1u : 100u);
            var targetWord = sourceWord with { PartOfSpeech = from == ImeKind.Google ? 100u : 1u };
            var directory = Directory.CreateTempSubdirectory("imedicsync-saved-retry-");
            try
            {
                var store = new SyncProfileStore(directory.FullName);
                using (var first = new LocalDictionaryService(directory.FullName, microsoft, google, () => false, () => { }))
                {
                    first.PreviewLinkAsync(google.Id, microsoft.Id).GetAwaiter().GetResult();
                    first.SetLinkAsync(google.Id, microsoft.Id).GetAwaiter().GetResult();
                    source.Words.Add(sourceWord);
                    target.FailAfterNextWrite = true;
                    first.AutoSyncAsync().GetAwaiter().GetResult();
                    Check(target.Words.SequenceEqual([targetWord]) && store.Read().Pending is { ReplanOnRetry: true });
                }

                using var restarted = new LocalDictionaryService(directory.FullName, microsoft, google, () => false, () => { });
                source.FailRead = true;
                restarted.AutoSyncAsync().GetAwaiter().GetResult();
                Check(target.Words.SequenceEqual([targetWord]) && store.Read().Pending is not null);

                source.Words.Clear();
                source.FailRead = false;
                var recovered = restarted.AutoSyncAsync().GetAwaiter().GetResult();
                Check(source.Words.Count == 0 && target.Words.Count == 0 &&
                    store.Read().Pending is null && recovered.LocalConflicts.Count == 0);
                restarted.AutoSyncAsync().GetAwaiter().GetResult();
                Check(source.Words.Count == 0 && target.Words.Count == 0);
            }
            finally
            {
                File.Delete(Path.Combine(directory.FullName, "local-sync.sqlite3"));
                directory.Delete();
            }
        }
    }

    private static void Check(bool valid)
    {
        if (!valid)
        {
            throw new InvalidOperationException("再起動前後の辞書・同期状態が期待値と異なります。");
        }
    }

    private sealed class DictionaryFixture(ImeKind kind) : IDictionaryProvider
    {
        public DictionaryId Id { get; } = new(kind, "test");
        public ImeKind Kind { get; } = kind;
        public List<DictionaryWord> Words { get; } = [];
        public bool FailNextWrite { get; set; }
        public bool FailAfterNextWrite { get; set; }
        public bool FailRead { get; set; }
        public int Deletions { get; private set; }
        public int ExcludedEntryCount { get; set; }

        public IReadOnlyList<ImeDictionary> Read()
        {
            if (FailRead) throw new IOException("試験用の読み取り失敗");
            return [new(Id, "隔離辞書", Words.ToArray(), Id.Value) { ExcludedEntryCount = ExcludedEntryCount }];
        }
        public IReadOnlyList<PartOfSpeech> GetPartsOfSpeech() => [];

        public void Apply(DictionaryId id, IReadOnlyList<WordChange> changes, string? expectedIdentity = null)
        {
            if (FailNextWrite)
            {
                FailNextWrite = false;
                throw new IOException("試験用の一時的な書き込み失敗");
            }
            Check(id == Id && expectedIdentity == Id.Value);
            foreach (var change in changes)
            {
                if (change.Before is not null)
                {
                    Words.Remove(change.Before);
                }
                if (change.After is null)
                {
                    Deletions++;
                }
                if (change.After is not null && !Words.Contains(change.After))
                {
                    Words.Add(change.After);
                }
            }
            if (FailAfterNextWrite)
            {
                FailAfterNextWrite = false;
                throw new IOException("試験用の保存後再読込失敗");
            }
        }
    }
}
