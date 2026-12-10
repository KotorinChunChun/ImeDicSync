namespace ImeSync;

internal static class WordObservationChecks
{
    public static void Verify()
    {
        var folder = Directory.CreateTempSubdirectory("imedicsync-observation-");
        try
        {
            var ms = new DictionaryId(ImeKind.Microsoft, "sample");
            var google = new DictionaryId(ImeKind.Google, "sample");
            var original = new DictionaryWord("けんしょう", "検証", 1);
            var left = original with { Comment = "一" };
            var right = original with { Comment = "二" };
            var store = new SyncProfileStore(folder.FullName);
            var t = DateTimeOffset.UnixEpoch.AddDays(2);
            ImeDictionary Model(DictionaryId id, DictionaryWord w, string identity = "v1", int excluded = 0)
                => new(id, "試験", [w], identity) { ExcludedEntryCount = excluded };
            var first = store.ObserveWords([Model(ms, original), Model(google, original)], t, t);
            if (first[ms].Count != 0 || first[google].Count != 0) throw new Exception("初回の更新時刻を推定しました。");
            var simultaneous = store.ObserveWords([Model(ms, left), Model(google, right)], t.AddMinutes(1), t.AddMinutes(1));
            if (simultaneous[ms][left] != simultaneous[google][right]) throw new Exception("同時の両側編集に順序が付きました。");

            var storeAgain = new SyncProfileStore(folder.FullName);
            var later = storeAgain.ObserveWords([Model(ms, right), Model(google, right)], t.AddMinutes(2), t.AddMinutes(2));
            if (later[ms][right].PreviousReadAt < later[google][right].DetectedAt ||
                later[ms][right].DetectedAt != t.AddMinutes(2)) throw new Exception("再起動後の変更順の読み戻しに失敗しました。");
            var missed = storeAgain.ObserveWords([Model(ms, original, excluded: 1), Model(google, left)], t.AddMinutes(3), t.AddMinutes(3));
            if (missed.ContainsKey(ms)) throw new Exception("不完全な辞書を更新済みとして扱いました。");
            var recovered = storeAgain.ObserveWords([Model(ms, left), Model(google, left)], t.AddMinutes(4), t.AddMinutes(4));
            if (recovered[ms][left].PreviousReadAt >= recovered[google][left].DetectedAt)
                throw new Exception("未読の期間に重なる編集を後勝ちにしました。");
            var reset = storeAgain.ObserveWords([Model(ms, left,"v2"), Model(google, left)], t.AddMinutes(5), t.AddMinutes(5));
            if (reset[ms].Count != 0) throw new Exception("辞書の再作成時に旧時刻を使いました。");

            // MS was read first. The two native edits could occur in either order during that scan.
            storeAgain.ObserveWords([Model(ms, left, "v2"), Model(google, right)], t.AddMinutes(6), t.AddMinutes(7));
            var overlap = storeAgain.ObserveWords([Model(ms, right, "v2"), Model(google, right)], t.AddMinutes(8), t.AddMinutes(9));
            if (overlap[ms][right].PreviousReadAt >= overlap[google][right].DetectedAt)
                throw new Exception("同じ読み取り中に発生し得た編集に順序が付きました。");
        }
        finally { folder.Delete(recursive: true); }
    }
}
