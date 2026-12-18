namespace ImeSync;

internal static class Program
{
    private sealed class Provider(ImeKind kind) : IDictionaryProvider, ICopyWriteValidator
    {
        public ImeKind Kind => kind;
        internal Dictionary<DictionaryId,List<DictionaryWord>> Entries { get; } = [];
        internal bool InterruptAfterOne { get; set; }
        internal Action? DuringValidation { get; set; }
        public void ValidateCopyWrites(IReadOnlyList<DictionaryWord> words) => DuringValidation?.Invoke();
        public IReadOnlyList<ImeDictionary> Read() => Entries.Select(kv =>
            new ImeDictionary(kv.Key, kv.Key.Value, kv.Value.ToArray(), kv.Key.Value)).ToArray();
        public IReadOnlyList<PartOfSpeech> GetPartsOfSpeech() =>
            kind == ImeKind.Microsoft ? [new(100,"名詞"), new(106,"人名")] : [new(1,"名詞"), new(5,"人名")];
        public void Apply(DictionaryId id,IReadOnlyList<WordChange> changes,string? expectedIdentity = null)
        {
            var words = Entries[id];
            foreach (var change in changes)
            {
                if (change.Before is not null) words.Remove(change.Before);
                if (change.After is not null && !words.Contains(change.After)) words.Add(change.After);
                if (InterruptAfterOne)
                {
                    InterruptAfterOne = false;
                    throw new IOException("試験用の書き込み中断");
                }
            }
        }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("ImeDicSync-copy-");
        private readonly Provider microsoft = new(ImeKind.Microsoft);
        private readonly Provider google = new(ImeKind.Google);
        public Fixture(ImeKind source, ImeKind target)
        {
            Source = new(source,"元"); Target = new(target,"先");
            SourceProvider.Entries[Source] = []; TargetProvider.Entries[Target] = [];
            Service = new LocalDictionaryService(Path.Combine(root.FullName,"state"), microsoft, google, () => false, () => {});
        }
        public LocalDictionaryService Service { get; }
        public DictionaryId Source { get; }
        public DictionaryId Target { get; }
        private Provider SourceProvider => Source.Ime == ImeKind.Microsoft ? microsoft : google;
        public Provider TargetProvider => Target.Ime == ImeKind.Microsoft ? microsoft : google;
        public List<DictionaryWord> Origin => SourceProvider.Entries[Source];
        public List<DictionaryWord> Destination => TargetProvider.Entries[Target];
        public Task<WordCopyPreview> Preview(IReadOnlyList<DictionaryWord>? chosen = null) =>
            Service.PreviewDictionaryCopyAsync(Source,Target,chosen);
        public Task<LocalDictionaryState> Apply(WordCopyPreview preview, Dictionary<string,string>? answers = null,
            IReadOnlyList<DictionaryWord>? chosen = null) =>
            Service.ApplyDictionaryCopyAsync(Source,Target,chosen,preview.Fingerprint,answers ?? []);
        public void Dispose()
        {
            Service.Dispose();
            root.Delete(recursive:true);
        }
    }

    private static void Check(bool ok,string label)
    {
        if (!ok) throw new InvalidOperationException(label);
    }
    private static async Task Rejected(Func<Task> action, string label)
    {
        try { await action(); }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException) { return; }
        throw new InvalidOperationException(label);
    }

    private static async Task Main()
    {
        foreach (var from in Enum.GetValues<ImeKind>())
        foreach (var to in Enum.GetValues<ImeKind>())
        {
            using var f = new Fixture(from,to);
            uint Part(ImeKind ime, bool name = false) => ime == ImeKind.Microsoft ? name ? 106u : 100u : name ? 5u : 1u;
            var input = new DictionaryWord("めいし","試験",Part(from),"元コメント");
            var newWord = input with { Surface="追加", Comment="" };
            var left = input with { Surface="元だけ" };
            f.Origin.AddRange([input,newWord,left]);
            var old = input with { PartOfSpeech=Part(to,true), Comment="先コメント" };
            var other = old with { Surface="先だけ" };
            f.Destination.AddRange([old,other]);
            DictionaryWord[] selected = [input,newWord];
            var preview = await f.Preview(selected);
            Check(preview.Added == 1 && preview.Conflicts.Count == 1 && preview.Skipped.Count == 0,"選択・手動差分");
            var conflict = preview.Conflicts.Single();
            await Rejected(() => f.Apply(preview, chosen:selected),"未選択の差分でコピーできた");
            Check(f.Destination.SequenceEqual([old,other]),"確認前に変更");
            var state = await f.Apply(preview,new() { [conflict.Id] = conflict.Options.Single(i=>i.FromSource).Id },selected);
            var expected = new[] { input with { PartOfSpeech=Part(to) }, newWord with { PartOfSpeech=Part(to) }, other };
            Check(f.Destination.ToHashSet().SetEquals(expected) && f.Origin.SequenceEqual([input,newWord,left]) &&
                state.Links.Count == 0,"コピー先・元・同期関係");
            var generations = await f.Service.ListDictionaryBackupsAsync(f.Target);
            Check(generations.Single() is { WordCount: 2, Reason: DictionaryBackupReason.Copy },"コピー前世代");
            var all = await f.Preview();
            Check(all.Added == 1 && all.Unchanged == 2 && all.Conflicts.Count == 0,"全件コピーの分類");
            await f.Apply(all);
            Check(f.Destination.Count == 4 && f.Destination.Contains(left with { PartOfSpeech=Part(to) }),"全件コピー");
            var nothing = await f.Preview();
            Check(nothing.Unchanged == 3 && nothing.Added + nothing.Updated + nothing.Conflicts.Count == 0,"再実行の重複");
            Console.WriteLine($"成功　{from} → {to} の選択・全件・重複・元と先の保持");
        }
        await CheckObservationOrder();
        await CheckGoogleReadingAliases();
        await CheckDuplicatesAndFingerprint();
        await CheckPartialRetry();
        await CheckMoveAndBatch();
        await CheckChangeDuringValidation();
    }

    private static async Task CheckObservationOrder()
    {
        using var f = new Fixture(ImeKind.Google,ImeKind.Microsoft);
        var g = new DictionaryWord("abc","同じ語",1,"Google");
        var m = g with { Reading="ａｂｃ", PartOfSpeech=100, Comment="MS" };
        await f.Preview();
        f.Destination.Add(m);
        await f.Preview();
        await f.Preview(); // A complete unchanged read bounds the next edit.
        f.Origin.Add(g);
        var laterSource = await f.Preview();
        Check(laterSource.Updated == 1 && laterSource.Conflicts.Count == 0,"新しいコピー元の優先");
        await f.Apply(laterSource);
        Check(f.Destination.Single() == (m with { Comment="Google" }),"MSの読み幅、後変更コメント");
        await f.Preview();
        f.Destination[0] = m with { Comment="先で変更" };
        var laterTarget = await f.Preview();
        Check(laterTarget.Unchanged == 1 && laterTarget.Conflicts.Count == 0,"新しいコピー先の保持");
        f.Origin[0] = g with { Comment="同じ観測の元" };
        f.Destination[0] = m with { Comment="同じ観測の先" };
        var together = await f.Preview();
        var both = together.Conflicts.Single().Options;
        Check(both[0].ObservedAt == both[1].ObservedAt && both[0].ObservedAt.HasValue,"同時観測された差分");
        var target = both.Single(c=>!c.FromSource);
        var held = f.Destination.ToArray();
        await f.Apply(together,new() { [together.Conflicts[0].Id] = target.Id });
        Check(f.Destination.SequenceEqual(held),"選択したコピー先を保持");
        Console.WriteLine("成功　読み幅、観測された変更順の両方向、同一観測時の手動採用");
    }

    private static async Task CheckGoogleReadingAliases()
    {
        using var f = new Fixture(ImeKind.Microsoft, ImeKind.Google);
        var source = new DictionaryWord("ａｂ", "合成語", 100, "元");
        var exact = source with { PartOfSpeech = 1 };
        var narrow = exact with { Reading = "ab" };
        var mixed = exact with { Reading = "ａb" };
        f.Origin.Add(source);
        f.Destination.AddRange([narrow, exact]);
        var equal = await f.Preview();
        Check(equal.Unchanged == 1 && equal.Updated == 0, "幅違いの別読みを自動削除の対象にした");
        await f.Apply(equal);
        Check(f.Destination.SequenceEqual([narrow, exact]), "完全一致と幅違いの両登録を保持");

        f.Destination[1] = exact with { Comment = "先の違い" };
        var differing = await f.Preview();
        var conflict = differing.Conflicts.Single();
        Check(conflict.Options.Count == 2 && conflict.Options.All(option => option.Word.Reading == source.Reading),
            "差分には完全一致の読みのみを表示");
        await f.Apply(differing, new() { [conflict.Id] = conflict.Options.Single(option => option.FromSource).Id });
        Check(f.Destination.ToHashSet().SetEquals([exact, narrow]), "手動採用が別の読みに波及");

        f.Destination.Remove(exact);
        f.Destination.Add(mixed);
        var ambiguous = await f.Preview();
        Check(ambiguous.Skipped.Single().Word == source && ambiguous.Conflicts.Count == 0 &&
            ambiguous.Updated + ambiguous.Added + ambiguous.Unchanged == 0, "完全一致なしの幅違い複数を保留");
        await f.Apply(ambiguous);
        Check(f.Destination.SequenceEqual([narrow, mixed]), "保留時に別の読みを変更");

        f.Destination.Clear();
        f.Destination.AddRange([narrow with { Comment = "別" }, narrow with { PartOfSpeech = 5, Comment = "別" }]);
        var unique = await f.Preview();
        var oneReading = unique.Conflicts.Single();
        await f.Apply(unique, new() { [oneReading.Id] = oneReading.Options.Single(option => option.FromSource).Id });
        Check(f.Destination.SequenceEqual([narrow]), "読みが一意のときは複数の品詞から元を選んでもGoogleの読みを保持");
        Console.WriteLine("成功　Googleの幅違いの読みを保持、完全一致を優先、複数の曖昧な候補を保留");
    }

    private static async Task CheckDuplicatesAndFingerprint()
    {
        using var f = new Fixture(ImeKind.Google,ImeKind.Google);
        var first = new DictionaryWord("ふくすう","複数候補",1,"元");
        var second = first with { PartOfSpeech=5 };
        var old = first with { Comment="先1" };
        var other = second with { Comment="先2" };
        f.Origin.AddRange([first,second]);
        f.Destination.AddRange([old,other]);
        var preview = await f.Preview();
        Check(preview.Conflicts.Single().Options.Count == 4,"4候補を表示");
        f.Destination[1] = other with { Comment="確認中に変更" };
        await Rejected(()=>f.Apply(preview),"古い確認の受理");
        var current = await f.Preview();
        var row = current.Conflicts.Single();
        var choice = row.Options.Single(o=>o.FromSource && o.Word == first);
        await f.Apply(current,new() { [row.Id]=choice.Id });
        Check(f.Destination.SequenceEqual([first]) && f.Origin.Count == 2,"選択した1候補に集約");
        Console.WriteLine("成功　複数候補・古い確認・重複をまとめた後の件数");
    }
    private static async Task CheckChangeDuringValidation()
    {
        using var f = new Fixture(ImeKind.Google, ImeKind.Microsoft);
        var word = new DictionaryWord("よみ", "対象", 1, "元");
        f.Origin.Add(word);
        var preview = await f.Preview();
        f.TargetProvider.DuringValidation = () => f.Origin[0] = word with { Comment = "純正ツールで変更" };
        await Rejected(() => f.Apply(preview), "事前検証中のコピー元変更を見逃した");
        Check(f.Destination.Count == 0 && (await f.Service.ListDictionaryBackupsAsync(f.Target)).Count == 0,
            "変更の再確認前に辞書を操作した");
        Console.WriteLine("成功　保存前の品詞確認中に純正辞書が変わった場合は差分を再確認");
    }

    private static async Task CheckMoveAndBatch()
    {
        using var f = new Fixture(ImeKind.Google, ImeKind.Microsoft);
        var first = new DictionaryWord("かたかな", "合成語", 1);
        var second = new DictionaryWord("ほか", "既存語", 1);
        f.Origin.AddRange([first, second]);
        var preview = await f.Preview([first]);
        Check(preview.CanMove && DictionarySearch.Matches(first, "名詞", DictionarySearch.Normalize("ｶﾀｶﾅ")),
            "幅とかなを吸収する検索、または移動プレビュー");
        await f.Service.ApplyDictionaryCopyAsync(f.Source, f.Target, [first], preview.Fingerprint, new Dictionary<string,string>(), move: true);
        Check(f.Origin.SequenceEqual([second]) && f.Destination.SequenceEqual([first with { PartOfSpeech = 100 }]), "保存後に選択語だけを移動");
        var deleted = new WordChange(second, null);
        await f.Service.EditWordsAsync(f.Source, f.Source.Value, [deleted]);
        await f.Service.EditWordsAsync(f.Source, f.Source.Value, [new(null, second)]);
        Check(f.Origin.SequenceEqual([second]) && (await f.Service.ListDictionaryBackupsAsync(f.Source)).Count >= 3,
            "削除と取り消しで対象外の語を保持し、操作前の状態を保存");
        Console.WriteLine("成功　表記ゆれの検索、選択語の移動、削除・取り消しとバックアップ");
    }

    private static async Task CheckPartialRetry()
    {
        using var f = new Fixture(ImeKind.Google,ImeKind.Microsoft);
        var a = new DictionaryWord("あ","試験一",1);
        var b = new DictionaryWord("い","試験二",1);
        var unsupported = a with { Reading="う", PartOfSpeech=44 };
        f.Origin.AddRange([a,b,unsupported]);
        var preview = await f.Preview();
        Check(preview.Added == 2 && preview.Skipped.Single().Word == unsupported,"未対応の品詞");
        f.TargetProvider.InterruptAfterOne = true;
        await Rejected(()=>f.Apply(preview),"書き込み中断を完了扱い");
        await f.Service.SyncLocalAsync();
        Check(f.Destination.Count == 2 && f.Destination.Select(word=>word.Surface).ToHashSet().SetEquals([a.Surface,b.Surface]),"再試行");
        Console.WriteLine("成功　未対応品詞の除外と中断した一括コピーの再試行");
    }
}
