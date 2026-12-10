namespace ImeSync;

internal static class MicrosoftProjectionChecks
{
    private static readonly DictionaryId Default = new(ImeKind.Microsoft, "default");
    private static readonly DictionaryId Extra = new(ImeKind.Microsoft, "additional");
    private static readonly DictionaryId Managed = new(ImeKind.Microsoft, "imesync-00000000000000000000000000000000");
    private static readonly DictionaryId Google = new(ImeKind.Google, "shared");
    private static readonly DictionaryId OtherGoogle = new(ImeKind.Google, "other");
    private static readonly DictionaryWord Entry = new("みず", "試験水", 100);
    private static readonly DictionaryWord AlreadyInDefault = new("もり", "試験森", 100, "既定辞書");

    public static void SelectsOnlySharedExternalDictionaries()
    {
        var native = new ImeDictionary(Extra, "追加辞書", [Entry], "source-id");
        var google = new ImeDictionary(Google, "共有先", [], "google-id");
        var other = new ImeDictionary(OtherGoogle, "他の共有先", [], "other-id");
        var unlinked = new ImeDictionary(new DictionaryId(ImeKind.Microsoft, "unlinked"), "共有していない辞書",
            [AlreadyInDefault], "unlinked-id");
        LinkState[] links =
        [
            new(new(Google, Default), "unavailable", "default-id", [], [], []),
            new(new(OtherGoogle, Managed), "unavailable", Managed.Value, [], [], []),
            Link(native, google),
            Link(native, other)
        ];

        var result = MicrosoftDictionaryProvider.SharedExternalWords(links, [native, google, other, unlinked]);
        Require(result.Complete && result.Words.SequenceEqual([Entry]),
            "管理辞書または共有外の辞書を選択したか、同じ追加辞書を重複して選択しました。");
        result = MicrosoftDictionaryProvider.SharedExternalWords([], [native, google, other, unlinked]);
        Require(result.Complete && result.Words.Count == 0, "共有をすべて解除した追加辞書を投影対象から外せません。");
    }

    public static void DefersOnlyUnsafeChanges()
    {
        const string identity = "active-user-dictionary";
        var native = new ImeDictionary(Extra, "追加辞書", [Entry], "source-id");
        var google = new ImeDictionary(Google, "共有先", [], "google-id");
        var other = new ImeDictionary(OtherGoogle, "別の共有先", [], "other-id");
        LinkState[] links = [Link(native, google)];
        Require(MicrosoftDictionaryProvider.SharedExternalWords(links, [google]) is { Complete: false, Words: [] } &&
            MicrosoftDictionaryProvider.SharedExternalWords(links, [native]) is { Complete: false, Words: [] } &&
            MicrosoftDictionaryProvider.SharedExternalWords(links, [native, google with { ExcludedEntryCount = 1 }])
                is { Complete: false, Words: [] } &&
            MicrosoftDictionaryProvider.SharedExternalWords(links, [native with { Identity = "replaced" }, google])
                is { Complete: false, Words: [] } &&
            MicrosoftDictionaryProvider.SharedExternalWords(links, [native, google with { Identity = "replaced" }])
                is { Complete: false, Words: [] },
            "実体の変わった辞書、欠けた辞書、または不完全な辞書で完了扱いにしました。");
        Require(MicrosoftDictionaryProvider.SharedExternalWords(links, [native with { Words = [] }, google])
                is { Complete: true, Words: [] },
            "利用できる追加辞書から登録語が無くなったことを判定できません。");
        Require(MicrosoftDictionaryProvider.SharedExternalWords([.. links, Link(native, other)], [native, google])
                is { Complete: false, Words: [var eligible] } && eligible == Entry,
            "他に読み取れる共有先がある追加辞書からの安全な追加を保留しました。");

        var oldCopy = new MicrosoftDictionaryProvider.Projection(identity, null, Entry);
        var managedWord = new DictionaryWord("つき", "試験月", 100);
        var desired = new[] { Entry with { Comment = "別の辞書でも変更" }, managedWord }.ToLookup(WordKey.Of);
        var incomplete = MicrosoftDictionaryProvider.PlanDictionaryProjection([oldCopy], identity,
            [AlreadyInDefault, Entry], desired, complete: false);
        Require(incomplete.Changes.SequenceEqual([new WordChange(null, managedWord)]) &&
            incomplete.Projections.Contains(oldCopy),
            "読めない共有元がある場合に、安全な追加まで保留したか前回の投影を変更しました。");

        var restored = MicrosoftDictionaryProvider.PlanDictionaryProjection(incomplete.Projections, identity,
            [AlreadyInDefault, Entry, managedWord], new[] { managedWord }.ToLookup(WordKey.Of));
        Require(restored.Changes.SequenceEqual([new WordChange(Entry, null)]),
            "完全なスナップショットに戻ったあと不要になった投影を削除できません。");
    }

    public static void KeepsUnownedDefaultWords()
    {
        const string identity = "active-user-dictionary";
        var sameKeyInSource = AlreadyInDefault with { Comment = "追加辞書" };
        var afterFirstSync = MicrosoftDictionaryProvider.PlanDictionaryProjection([], identity,
            [AlreadyInDefault], new[] { Entry, Entry, sameKeyInSource }.ToLookup(WordKey.Of));
        Require(afterFirstSync.Changes.SequenceEqual([new WordChange(null, Entry)]) &&
            afterFirstSync.Projections.Single().After == Entry,
            "既定辞書の既存語を所有扱いにしたか、重複語を書き込みました。");

        var remaining = MicrosoftDictionaryProvider.PlanDictionaryProjection(afterFirstSync.Projections,
            identity, [AlreadyInDefault, Entry], new[] { Entry }.ToLookup(WordKey.Of));
        Require(remaining.Changes.Count == 0 && remaining.Projections.Single().After == Entry,
            "別の追加辞書にも残っている語を削除しました。");

        var removed = MicrosoftDictionaryProvider.PlanDictionaryProjection(remaining.Projections,
            identity, [AlreadyInDefault, Entry], Array.Empty<DictionaryWord>().ToLookup(WordKey.Of));
        Require(removed.Changes.SequenceEqual([new WordChange(Entry, null)]) &&
            removed.Projections.Single().Before == Entry,
            "最後の共有元から無くなったとき、自動で登録した語だけを削除できません。");

        var independentlyEdited = MicrosoftDictionaryProvider.PlanDictionaryProjection(remaining.Projections,
            identity, [AlreadyInDefault, Entry with { Comment = "既定辞書で編集" }],
            Array.Empty<DictionaryWord>().ToLookup(WordKey.Of));
        Require(independentlyEdited.Changes.Count == 0 && independentlyEdited.Projections.Length == 0,
            "既定辞書で変更された語を所有扱いにしました。");
    }

    private static LinkState Link(ImeDictionary microsoft, ImeDictionary google) =>
        new(new(google.Id, microsoft.Id), google.Identity, microsoft.Identity, [], [], []);

    public static void ReportsCandidateRegistration()
    {
        const string identity = "active-user-dictionary";
        var edited = Entry with { Comment = "編集後" };
        var registered = new MicrosoftDictionaryProvider.Projection(identity, null, Entry);
        string Status(MicrosoftDictionaryProvider.Projection[] projections, DictionaryWord[] current, string active = identity) =>
            MicrosoftDictionaryProvider.CandidateRegistration(projections, active, current, Entry);

        Require(Status([registered], [Entry]) == "registered", "反映済みの語を登録済みと表示しません。");
        Require(Status([registered with { After = edited }], [Entry]) == "pending", "未反映の編集を登録待ちと表示しません。");
        Require(Status([registered with { Before = Entry, After = null }], [Entry]) == "pending-removal",
            "未反映の削除を削除待ちと表示しません。");
        Require(Status([], [Entry]) == "native" && Status([], [AlreadyInDefault]) == "absent",
            "既定辞書に元からある語と未登録の語を区別しません。");
        Require(Status([registered], [Entry], active: "other-user-dictionary") == "native",
            "別の変換用辞書に対する反映記録を現在の辞書のものとして扱いました。");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
