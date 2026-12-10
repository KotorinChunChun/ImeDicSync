namespace ImeSync;

internal static class LocalDecisionChecks
{
    private static readonly DictionaryId Microsoft = new(ImeKind.Microsoft, "shared");
    private static readonly DictionaryId OtherMicrosoft = new(ImeKind.Microsoft, "outside");
    private static readonly DictionaryId Google = new(ImeKind.Google, "first");
    private static readonly DictionaryId OtherGoogle = new(ImeKind.Google, "second");
    private static readonly DictionaryId UnsharedGoogle = new(ImeKind.Google, "outside");
    private static readonly DictionaryWord BeforeGoogle = new("かすみ", "試験霞", 1);
    private static readonly DictionaryWord BeforeMicrosoft = BeforeGoogle with { PartOfSpeech = 100 };

    public static void ConcurrentEdits() => WithDictionaries((directory, microsoft, google) =>
    {
        var googleEdit = BeforeGoogle with { Surface = "試験夕霞" };
        var microsoftEdit = BeforeMicrosoft with { Surface = "試験朝霞" };
        using (var service = Start(directory, microsoft, google))
        {
            SeedPair(service, microsoft, google);
            google[Google][0] = googleEdit;
            microsoft[Microsoft][0] = microsoftEdit;
            var result = service.AutoSyncAsync().GetAwaiter().GetResult();
            var conflict = result.LocalConflicts.Single();
            Require(conflict.Original == new WordPair(BeforeGoogle, BeforeMicrosoft) &&
                conflict.Google == googleEdit && conflict.Microsoft == microsoftEdit,
                "表記が変わった両側の版を、同じ語として取り出せません。");
            Require(google[Google].SequenceEqual([googleEdit]) && microsoft[Microsoft].SequenceEqual([microsoftEdit]),
                "選択前の両案を保持できません。");
        }

        using var restarted = Start(directory, microsoft, google);
        var prior = restarted.RefreshAsync().GetAwaiter().GetResult().LocalConflicts.Single();
        googleEdit = googleEdit with { Comment = "保留後に再編集" };
        google[Google][0] = googleEdit;
        ExpectRejection(() => restarted.ResolveLocalConflictAsync(prior.Id, ImeKind.Microsoft).GetAwaiter().GetResult());
        var current = restarted.RefreshAsync().GetAwaiter().GetResult().LocalConflicts.Single();
        google.FailNextWrite = true;
        restarted.ResolveLocalConflictAsync(current.Id, ImeKind.Microsoft).GetAwaiter().GetResult();
        Require(new SyncProfileStore(directory).Read().Pending is not null, "一時失敗を反映待ちとして保持できません。");

        microsoftEdit = microsoftEdit with { Comment = "再試行前に編集" };
        microsoft[Microsoft][0] = microsoftEdit;
        var recovered = restarted.AutoSyncAsync().GetAwaiter().GetResult();
        var pending = recovered.LocalConflicts.Single();
        Require(google[Google].SequenceEqual([googleEdit]) && pending.Microsoft == microsoftEdit,
            "残す側の変更後に、古い選択を再適用しました。");
        var resolved = restarted.ResolveLocalConflictAsync(pending.Id, ImeKind.Microsoft).GetAwaiter().GetResult();
        Require(resolved.LocalConflicts.Count == 0 && google[Google].SequenceEqual([microsoftEdit with { PartOfSpeech = 1 }]) &&
            microsoft[Microsoft].SequenceEqual([microsoftEdit]), "選択したMicrosoft版を両側に残せません。");

        var sameResult = microsoftEdit with { Surface = "試験昼霞" };
        google[Google][0] = sameResult with { PartOfSpeech = 1 };
        microsoft[Microsoft][0] = sameResult;
        var sameEdit = restarted.SyncLocalAsync().GetAwaiter().GetResult();
        Require(sameEdit.LocalConflicts.Count == 0, "両側で同じ版にした語を競合としました。");

        google[Google][0] = googleEdit;
        microsoft[Microsoft][0] = microsoftEdit;
        var nextConflict = restarted.RefreshAsync().GetAwaiter().GetResult().LocalConflicts.Single();
        google.FailAfterNextWrite = true;
        restarted.ResolveLocalConflictAsync(nextConflict.Id, ImeKind.Microsoft).GetAwaiter().GetResult();
        Require(google[Google].SequenceEqual([microsoftEdit with { PartOfSpeech = 1 }]) &&
            new SyncProfileStore(directory).Read().Pending is not null, "書込済みで再読込が失敗した状態を再現できません。");

        microsoft[Microsoft][0] = sameResult;
        var savedBeforeReadFailure = restarted.SyncLocalAsync().GetAwaiter().GetResult();
        Require(savedBeforeReadFailure.LocalConflicts.Count == 0 &&
            google[Google].SequenceEqual([sameResult with { PartOfSpeech = 1 }]) &&
            microsoft[Microsoft].SequenceEqual([sameResult]),
            "書込済みの結果を保留前の状態と取り違え、あとからの外部編集を上書きしました。");
    });

    public static void EditAndDelete()
    {
        WithDictionaries((directory, microsoft, google) =>
        {
            using var service = Start(directory, microsoft, google);
            SeedPair(service, microsoft, google);
            microsoft[Microsoft].Clear();
            // An in-app edit provides both versions even when every key field changes.
            var googleEdit = new DictionaryWord("つき", "試験月", 2);
            var result = service.EditAsync(Google, new WordChange(BeforeGoogle, googleEdit)).GetAwaiter().GetResult();
            var conflict = result.LocalConflicts.Single();
            Require(conflict.Google == googleEdit && conflict.Microsoft is null, "編集と削除を別案として取り出せません。");
            result = service.ResolveLocalConflictAsync(conflict.Id, ImeKind.Google).GetAwaiter().GetResult();
            Require(result.LocalConflicts.Count == 0 && google[Google].SequenceEqual([googleEdit]) &&
                microsoft[Microsoft].SequenceEqual([googleEdit with { PartOfSpeech = 913 }]),
                "編集案を選んだときに削除された側を復元できません。");
        });

        WithDictionaries((directory, microsoft, google) =>
        {
            using var service = Start(directory, microsoft, google);
            SeedPair(service, microsoft, google);
            google[Google].Clear();
            microsoft[Microsoft][0] = BeforeMicrosoft with { Comment = "編集側の案" };
            var result = service.SyncLocalAsync().GetAwaiter().GetResult();
            var conflict = result.LocalConflicts.Single();
            Require(conflict.Google is null && conflict.Microsoft is not null, "Googleの削除案を区別できません。");
            result = service.ResolveLocalConflictAsync(conflict.Id, ImeKind.Google).GetAwaiter().GetResult();
            Require(result.LocalConflicts.Count == 0 && google[Google].Count == 0 && microsoft[Microsoft].Count == 0,
                "削除案を選んだときに両側の語を削除できません。");
        });
    }

    public static void Routing() => WithDictionaries((directory, microsoft, google) =>
    {
        var first = BeforeMicrosoft;
        var second = first with { Reading = "つき", Surface = "試験月" };
        var third = first with { Reading = "ほし", Surface = "試験星" };
        var outside = first with { Reading = "くも", Surface = "試験雲" };
        microsoft[OtherMicrosoft].Add(outside);
        google[UnsharedGoogle].Add(outside with { PartOfSpeech = 1 });
        using (var service = Start(directory, microsoft, google))
        {
            Link(service, Google);
            Link(service, OtherGoogle);
            microsoft[Microsoft].Add(first);
            var state = service.AutoSyncAsync().GetAwaiter().GetResult();
            var item = state.UnassignedWords.Single();
            Require(item.Word == first && item.GoogleDestinations.ToHashSet().SetEquals([Google, OtherGoogle]) &&
                google[Google].Count == 0 && google[OtherGoogle].Count == 0, "所属先を選ぶ前に外部語を反映しました。");
            ExpectRejection(() => service.RouteLocalWordAsync(item.Id, UnsharedGoogle).GetAwaiter().GetResult());
            state = service.RouteLocalWordAsync(item.Id, OtherGoogle).GetAwaiter().GetResult();
            Require(state.UnassignedWords.Count == 0 && google[Google].Count == 0 &&
                google[OtherGoogle].SequenceEqual([first with { PartOfSpeech = 1 }]), "選んだGoogle辞書以外への反映がありました。");

            state = service.SetDefaultLocalDestinationAsync(Microsoft, Google).GetAwaiter().GetResult();
            Require(state.DefaultGoogleDestinations.SequenceEqual([new LocalDestination(Microsoft, Google)]),
                "既定の送付先が保存されません。");
        }

        microsoft[Microsoft].Add(second);
        using var restarted = Start(directory, microsoft, google);
        var refreshed = restarted.SyncLocalAsync().GetAwaiter().GetResult();
        Require(refreshed.UnassignedWords.Count == 0 && google[Google].SequenceEqual([second with { PartOfSpeech = 1 }]) &&
            google[OtherGoogle].SequenceEqual([first with { PartOfSpeech = 1 }]), "再起動後に保存済みの送付先を利用できません。");
        restarted.SetDefaultLocalDestinationAsync(Microsoft, null).GetAwaiter().GetResult();
        microsoft[Microsoft].Add(third);
        refreshed = restarted.SyncLocalAsync().GetAwaiter().GetResult();
        Require(refreshed.UnassignedWords.Single().Word == third && refreshed.DefaultGoogleDestinations.Count == 0 &&
            google[UnsharedGoogle].SequenceEqual([outside with { PartOfSpeech = 1 }]) && microsoft[OtherMicrosoft].SequenceEqual([outside]),
            "既定送付先の解除または対象外の辞書に影響がありました。");
    });

    public static void AmbiguousNativeEdits() => WithDictionaries((directory, microsoft, google) =>
    {
        using var service = Start(directory, microsoft, google);
        SeedPair(service, microsoft, google);
        var possibleEdit = BeforeGoogle with { Surface = "試験薄霞" };
        var possibleAddition = BeforeGoogle with { Surface = "試験濃霞" };
        google[Google].Clear();
        google[Google].AddRange([possibleEdit, possibleAddition]);
        var held = service.SyncLocalAsync().GetAwaiter().GetResult();
        Require(held.Messages.Any(message => message.Contains("登録先を特定", StringComparison.Ordinal)) &&
            held.LocalConflicts.Count == 0 && microsoft[Microsoft].SequenceEqual([BeforeMicrosoft]),
            "対応が曖昧な純正ツールの変更を同期しました。");
        google[Google].Remove(possibleAddition);
        service.SyncLocalAsync().GetAwaiter().GetResult();
        Require(microsoft[Microsoft].SequenceEqual([possibleEdit with { PartOfSpeech = 100 }]),
            "対応を特定できるようになった変更を反映できませんでした。");
    });

    private static LocalDictionaryService Start(string directory, DictionaryFixture microsoft, DictionaryFixture google) =>
        new(directory, microsoft, google, () => false, () => { });

    private static void Link(LocalDictionaryService service, DictionaryId google)
    {
        service.PreviewLinkAsync(google, Microsoft).GetAwaiter().GetResult();
        service.SetLinkAsync(google, Microsoft).GetAwaiter().GetResult();
    }

    private static void SeedPair(LocalDictionaryService service, DictionaryFixture microsoft, DictionaryFixture google)
    {
        google[Google].Add(BeforeGoogle);
        Link(service, Google);
        Require(microsoft[Microsoft].SequenceEqual([BeforeMicrosoft]), "初回同期で共通の基準語を作成できません。");
    }

    private static void WithDictionaries(Action<string, DictionaryFixture, DictionaryFixture> check)
    {
        var directory = Directory.CreateTempSubdirectory("imesync-local-decision-");
        try
        {
            check(directory.FullName, new DictionaryFixture(ImeKind.Microsoft, [Microsoft, OtherMicrosoft]),
                new DictionaryFixture(ImeKind.Google, [Google, OtherGoogle, UnsharedGoogle]));
        }
        finally
        {
            File.Delete(Path.Combine(directory.FullName, "local-sync.sqlite3"));
            directory.Delete();
        }
    }

    private static void ExpectRejection(Action action)
    {
        try
        {
            action();
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            return;
        }
        throw new InvalidOperationException("期限切れまたは対象外の操作を受け付けました。");
    }

    private static void Require(bool condition, string reason)
    {
        if (!condition)
        {
            throw new InvalidOperationException(reason);
        }
    }

    private sealed class DictionaryFixture(ImeKind kind, IReadOnlyList<DictionaryId> ids) : IDictionaryProvider
    {
        private readonly Dictionary<DictionaryId, List<DictionaryWord>> words = ids.ToDictionary(id => id, _ => new List<DictionaryWord>());
        public ImeKind Kind => kind;
        public List<DictionaryWord> this[DictionaryId id] => words[id];
        public bool FailNextWrite { get; set; }
        public bool FailAfterNextWrite { get; set; }
        public IReadOnlyList<PartOfSpeech> GetPartsOfSpeech() => [];

        public IReadOnlyList<ImeDictionary> Read() =>
            words.Select(pair => new ImeDictionary(pair.Key, pair.Key.Value, pair.Value.ToArray(), pair.Key.Value)).ToArray();

        public void Apply(DictionaryId id, IReadOnlyList<WordChange> changes, string? expectedIdentity = null)
        {
            Require(id.Ime == Kind && expectedIdentity == id.Value, "隔離対象の辞書とは異なる書き込みです。");
            if (FailNextWrite)
            {
                FailNextWrite = false;
                throw new IOException("試験用の一時失敗");
            }
            foreach (var change in changes)
            {
                if (change.Before is { } before)
                {
                    words[id].Remove(before);
                }
                if (change.After is { } after && !words[id].Contains(after))
                {
                    words[id].Add(after);
                }
            }
            if (FailAfterNextWrite)
            {
                FailAfterNextWrite = false;
                throw new IOException("試験用の再読込失敗");
            }
        }
    }
}