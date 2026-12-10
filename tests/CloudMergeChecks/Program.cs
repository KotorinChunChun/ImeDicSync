namespace ImeSync;

internal static class Program
{
    private static readonly CloudWord Maple = new("かえで", "楓試験", "g:1", "", "");
    private static readonly CloudWord Cedar = new("すぎ", "杉試験", "g:1", "", "");

    public static int Main()
    {
        (string Name, Action Run)[] cases =
        [
            ("両PCからの追加を併合", MergeIndependentAdds),
            ("両PCからの削除を併合", MergeIndependentDeletes),
            ("同じ語の同時編集を両方保持", PreserveConcurrentEdits),
            ("同じ語の編集と削除を両方保持", PreserveEditAndDelete),
            ("両案を参照した解決と古い履歴の再受信", ResolveObservedConflict),
            ("解決後に別の版が届いた場合は競合を再表示", PreserveLateEdit),
            ("受信順と再送に依存しない並び", OrderIndependentReplay),
            ("同じ操作IDの異なる内容を拒否", RejectConflictingReplay),
            ("未着の親があれば反映を保留", RejectIncompleteHistory),
            ("別の語を指す親を拒否", RejectWrongWordParent),
            ("循環する履歴を拒否", RejectCycle),
            ("無効なIDと重複した親を拒否", RejectInvalidOperation),
            ("必須項目のない単語を拒否", RejectIncompleteWord),
            ("単語IDがコメントから独立", StableIdentity),
            ("単語IDで項目の境界とUnicodeの違いを保持", UnambiguousIdentity),
            ("長い履歴でスタックを消費しない", MergeLongHistory)
        ];

        int failures = 0;
        foreach (var (name, run) in cases)
        {
            try
            {
                run();
                Console.WriteLine($"成功　{name}");
            }
            catch (Exception error)
            {
                failures++;
                Console.Error.WriteLine($"失敗　{name}　{error.Message}");
            }
        }
        Console.WriteLine($"{cases.Length - failures}/{cases.Length}件 成功");
        return failures == 0 ? 0 : 1;
    }

    private static void MergeIndependentAdds()
    {
        var map = CloudMerge.Heads([NewWord(Maple), NewWord(Cedar)]);
        Require(map.Count == 2, "両方のPCで追加した単語が残る必要があります。");
        Require(map.Values.SelectMany(heads => heads).Select(head => head.Word).ToHashSet().SetEquals([Maple, Cedar]),
            "新規単語の内容が一致する必要があります。");
    }

    private static void MergeIndependentDeletes()
    {
        var maple = NewWord(Maple);
        var cedar = NewWord(Cedar);
        var mapleDeleted = Next(maple, null);
        var cedarDeleted = Next(cedar, null);
        var map = CloudMerge.Heads([cedarDeleted, maple, mapleDeleted, cedar]);
        Require(map.Count == 2 && map.Values.All(heads => heads.Count == 1 && heads[0].Word is null),
            "両PCから削除した単語には削除記録だけが残ります。");
    }

    private static void PreserveConcurrentEdits()
    {
        var initial = NewWord(Maple);
        var editedA = Next(initial, Maple with { Comment = "PC A" });
        var editedB = Next(initial, Maple with { Surface = "楓の試験" });
        RequireHeads([initial, editedA, editedB], editedA, editedB);
    }

    private static void PreserveEditAndDelete()
    {
        var initial = NewWord(Maple);
        var edited = Next(initial, Maple with { Reading = "かえでのき" });
        var deleted = Next(initial, null);
        RequireHeads([deleted, initial, edited], edited, deleted);
    }

    private static void ResolveObservedConflict()
    {
        var initial = NewWord(Maple);
        var edited = Next(initial, Maple with { Comment = "候補" });
        var deleted = Next(initial, null);
        var resolution = new CloudOperation(Guid.NewGuid(), initial.WordId, [edited.Id, deleted.Id], null);
        RequireHeads([initial, edited, deleted, resolution, initial, edited], resolution);
    }

    private static void PreserveLateEdit()
    {
        var initial = NewWord(Maple);
        var edited = Next(initial, Maple with { Comment = "先着の編集" });
        var deleted = Next(initial, null);
        var resolution = new CloudOperation(Guid.NewGuid(), initial.WordId, [edited.Id, deleted.Id], deleted.Word);
        var late = Next(initial, Maple with { Comment = "遅れて到着した編集" });
        RequireHeads([late, resolution, initial, deleted, edited], resolution, late);
    }

    private static void OrderIndependentReplay()
    {
        var initial = NewWord(Maple);
        var editedA = Next(initial, Maple with { Comment = "PC A" });
        var editedB = Next(initial, Maple with { Comment = "PC B" });
        var cedar = NewWord(Cedar);
        var forward = CloudMerge.Heads([initial, editedA, editedB, cedar]);
        var reverse = CloudMerge.Heads([cedar, editedB with { Parents = editedB.Parents.ToArray() }, editedA, initial, editedB]);
        Require(forward.Keys.SequenceEqual(reverse.Keys), "単語IDの表示順は受信順に依存できません。");
        foreach (var (wordId, versions) in forward)
        {
            Require(versions.Select(version => version.Id).SequenceEqual(reverse[wordId].Select(version => version.Id)),
                "同じ語の競合候補は受信順や再送にかかわらず同じ順で表示します。");
        }
    }

    private static void RejectConflictingReplay()
    {
        var initial = NewWord(Maple);
        var edited = Next(initial, Maple with { Comment = "PC A" });
        RequireInvalid([initial, edited, edited with { Word = edited.Word! with { Comment = "別の値" } }]);
        RequireInvalid([initial, edited, edited with { Parents = [] }]);
    }

    private static void RejectIncompleteHistory()
    {
        var initial = NewWord(Maple);
        var older = Next(initial, Maple with { Comment = "前の版" });
        var latest = Next(older, null);
        RequireInvalid([older, latest]);
        RequireInvalid([initial, latest]);
        RequireHeads([initial, latest, older], latest);
    }

    private static void RejectWrongWordParent()
    {
        var maple = NewWord(Maple);
        var cedar = NewWord(Cedar) with { Parents = [maple.Id] };
        RequireInvalid([maple, cedar]);
    }

    private static void RejectCycle()
    {
        var initial = NewWord(Maple);
        var next = Next(initial, Maple with { Comment = "変更" });
        RequireInvalid([initial with { Parents = [next.Id] }, next]);
        RequireInvalid([initial with { Parents = [initial.Id] }]);
    }

    private static void RejectInvalidOperation()
    {
        var initial = NewWord(Maple);
        var next = Next(initial, null);
        RequireInvalid([initial with { Id = Guid.Empty }]);
        RequireInvalid([initial with { WordId = Guid.Empty }]);
        RequireInvalid([initial, next with { Parents = [Guid.Empty] }]);
        RequireInvalid([initial, next with { Parents = [initial.Id, initial.Id] }]);
        RequireInvalid([initial with { Parents = null! }]);
    }

    private static void RejectIncompleteWord()
    {
        var initial = NewWord(Maple);
        RequireInvalid([initial with { Word = Maple with { Part = "" } }]);
        RequireInvalid([initial with { Word = Maple with { Reading = null! } }]);
        RequireInvalid([initial with { Word = Maple with { Variant = null! } }]);
    }

    private static void StableIdentity()
    {
        var initial = NewWord(Maple);
        var concurrent = NewWord(Maple with { Comment = "同じ語に別のコメント" });
        Require(initial.WordId == concurrent.WordId && initial.WordId != Guid.Empty,
            "同じ語を各PCで別々に登録しても同じ単語IDを使います。");
        RequireHeads([initial, concurrent], initial, concurrent);
    }

    private static void UnambiguousIdentity()
    {
        var baseWord = new CloudWord("a", "bc", "g:1", "", "");
        var changedBoundary = baseWord with { Reading = "ab", Surface = "c" };
        var changedWidth = baseWord with { Reading = "ａ" };
        var changedVariant = baseWord with { Variant = "ja" };
        var changedPos = baseWord with { Part = "g:2" };
        Guid[] ids = [CloudMerge.InitialWordId(baseWord), CloudMerge.InitialWordId(changedBoundary),
            CloudMerge.InitialWordId(changedWidth), CloudMerge.InitialWordId(changedVariant), CloudMerge.InitialWordId(changedPos)];
        Require(ids.Distinct().Count() == ids.Length, "項目境界や固有の文字列を保つ必要があります。");
    }

    private static void MergeLongHistory()
    {
        var operations = new List<CloudOperation>(75_000) { NewWord(Maple) };
        for (int index = 1; index < operations.Capacity; index++)
        {
            operations.Add(Next(operations[^1], Maple));
        }
        RequireHeads(operations.AsEnumerable().Reverse(), operations[^1]);
    }

    private static CloudOperation NewWord(CloudWord word) => new(Guid.NewGuid(), CloudMerge.InitialWordId(word), [], word);

    private static CloudOperation Next(CloudOperation previous, CloudWord? word) =>
        new(Guid.NewGuid(), previous.WordId, [previous.Id], word);

    private static void RequireHeads(IEnumerable<CloudOperation> history, params CloudOperation[] expected)
    {
        var map = CloudMerge.Heads(history);
        var actual = map.Values.SelectMany(heads => heads).Select(head => head.Id).Order().ToArray();
        Require(actual.SequenceEqual(expected.Select(head => head.Id).Order()), "最新版の候補が期待値と異なります。");
    }

    private static void RequireInvalid(IEnumerable<CloudOperation> operations)
    {
        try
        {
            CloudMerge.Heads(operations);
        }
        catch (InvalidDataException)
        {
            return;
        }
        throw new InvalidOperationException("不正な履歴が受理されました。");
    }

    private static void Require(bool condition, string description)
    {
        if (!condition)
        {
            throw new InvalidOperationException(description);
        }
    }
}
