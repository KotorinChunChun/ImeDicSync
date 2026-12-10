using System.Text.Json;

namespace ImeSync;

internal sealed record WordCopyOption(string Id, bool FromSource, DictionaryWord Word, DateTimeOffset? ObservedAt);
internal sealed record WordCopyConflict(string Id, string Reading, string Surface, IReadOnlyList<WordCopyOption> Options);
internal sealed record WordCopyIssue(DictionaryWord Word, string Reason);
internal sealed record WordCopyPreview(int Added, int Updated, int Unchanged, IReadOnlyList<WordCopyConflict> Conflicts,
    IReadOnlyList<WordCopyIssue> Skipped, string Fingerprint);

internal sealed partial class LocalDictionaryService
{
    public static string CopyWordId(DictionaryWord word) => Hash(JsonSerializer.SerializeToUtf8Bytes(word));

    public Task<WordCopyPreview> PreviewDictionaryCopyAsync(DictionaryId source, DictionaryId destination,
        IReadOnlyList<DictionaryWord>? selection = null) => Run(() =>
    {
        var profile = ReadSettledProfile();
        return PrepareWordCopy(profile, ReadDictionaries(), source, destination, selection).Preview;
    });

    public Task<LocalDictionaryState> ApplyDictionaryCopyAsync(DictionaryId source, DictionaryId destination,
        IReadOnlyList<DictionaryWord>? selection, string fingerprint, IReadOnlyDictionary<string, string> choices) => Run(() =>
    {
        var profile = ReadSettledProfile();
        var view = ReadDictionaries();
        var plan = PrepareWordCopy(profile, view, source, destination, selection);
        if (plan.Preview.Fingerprint != fingerprint)
            throw new InvalidOperationException("辞書またはコピー内容が変わりました。差分を確認し直してください。");
        if (choices.Count != plan.Preview.Conflicts.Count)
            throw new ArgumentException("すべての差分について、残す内容を1件ずつ選んでください。");

        var changes = new List<WordChange>();
        var expected = new Dictionary<CopyKey, DictionaryWord>();
        foreach (var group in plan.Groups)
        {
            var winner = group.Automatic;
            if (winner is null)
            {
                if (!choices.TryGetValue(group.Id, out var choice) ||
                    (winner = group.Candidates.SingleOrDefault(option => option.Option.Id == choice)) is null)
                    throw new ArgumentException("差分の候補から残す内容を選んでください。");
            }
            var saved = group.ResolveWord(winner);
            expected.Add(CopyKey.For(saved, destination.Ime == ImeKind.Microsoft), saved);
            changes.AddRange(group.Changes(saved));
        }
        if (changes.Count == 0) return ToState(view, profile);

        if (providers[destination.Ime] is ICopyWriteValidator validator)
        {
            validator.ValidateCopyWrites(changes.Select(change => change.After).OfType<DictionaryWord>().ToArray());
            // A native dictionary tool can save either dictionary during the isolated write check.
            view = ReadDictionaries();
            plan = PrepareWordCopy(profile, view, source, destination, selection);
            if (plan.Preview.Fingerprint != fingerprint)
                throw new InvalidOperationException("辞書またはコピー内容が変わりました。差分を確認し直してください。");
        }
        SaveDictionaryBackups(DictionaryBackupReason.Copy, [plan.Destination]);
        var result = ApplyWordEdits(profile, view, plan.Destination, changes);
        var current = result.Dictionaries.SingleOrDefault(item => item.Id == destination);
        if (current is null || current.ExcludedEntryCount != 0 || current.Identity != plan.Destination.Identity)
            throw new InvalidOperationException("コピー先の辞書を読み直せません。同期状況を確認してください。");
        var actual = current.Words.ToLookup(word => CopyKey.For(word, destination.Ime == ImeKind.Microsoft));
        if (expected.Any(entry => !actual[entry.Key].SequenceEqual([entry.Value])))
            throw new InvalidOperationException("コピー結果を確認できません。同期の保留を確認してから、差分を確認し直してください。");
        return result;
    });

    private CopyPlan PrepareWordCopy(SyncProfile profile, DictionaryView view, DictionaryId sourceId,
        DictionaryId destinationId, IReadOnlyList<DictionaryWord>? selection)
    {
        var source = RequireModel(view, sourceId);
        var destination = RequireModel(view, destinationId);
        if (sourceId == destinationId || sourceId.Ime == destinationId.Ime && source.Identity.Length > 0 &&
            string.Equals(source.Identity, destination.Identity, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("コピー先には別の辞書を選んでください。");
        RequireCompleteDictionary(source);
        RequireCompleteDictionary(destination);
        if (IsUnavailableForLocalSync(destinationId, view, profile.Links))
            throw new InvalidOperationException("コピー先に関わる同期が保留されています。対象辞書を確認してください。");
        var selected = selection?.ToHashSet();
        if (selected is not null && (selected.Count == 0 || !selected.IsSubsetOf(source.Words)))
            throw new InvalidOperationException("コピー元の選択語がありません。一覧を確認し直してください。");

        bool normalize = sourceId.Ime == ImeKind.Microsoft || destinationId.Ime == ImeKind.Microsoft;
        CopyKey Key(DictionaryWord word) => CopyKey.For(word, normalize);
        var observed = ObserveCopyWords(view);
        var parts = providers[destinationId.Ime].GetPartsOfSpeech().Select(part => part.Code).ToHashSet();
        var skipped = new List<WordCopyIssue>();
        var groups = new List<CopyGroup>();
        var conflicts = new List<WordCopyConflict>();
        var targetWords = destination.Words.ToLookup(Key);
        var unresolved = new LocalSyncPlan(profile, view.Dictionaries).Conflicts
            .SelectMany(conflict => new (DictionaryId Id, DictionaryWord? Word)[]
            {
                (conflict.Link.Microsoft, conflict.Original.Microsoft), (conflict.Link.Microsoft, conflict.Microsoft),
                (conflict.Link.Google, conflict.Original.Google), (conflict.Link.Google, conflict.Google)
            }).Where(item => (item.Id == sourceId || item.Id == destinationId) && item.Word is not null)
            .Select(item => Key(item.Word!)).ToHashSet();
        int added = 0, updated = 0, unchanged = 0;
        var sourceGroups = (selected?.AsEnumerable() ?? source.Words).Distinct().GroupBy(Key)
            .OrderBy(group => group.Key.Reading, StringComparer.Ordinal).ThenBy(group => group.Key.Surface, StringComparer.Ordinal);
        foreach (var sourceGroup in sourceGroups)
        {
            var key = sourceGroup.Key;
            var existing = targetWords[key].ToArray();
            if (sourceId.Ime == ImeKind.Microsoft && destinationId.Ime == ImeKind.Google &&
                existing.DistinctBy(word => word.Reading).Skip(1).Any())
            {
                // Google preserves width. Only touch the exact spelling when several
                // of its readings correspond to a single Microsoft reading.
                var sourceReadings = sourceGroup.Select(word => word.Reading).ToHashSet(StringComparer.Ordinal);
                var matches = existing.Where(word => sourceReadings.Contains(word.Reading)).ToArray();
                if (matches.DistinctBy(word => word.Reading).Count() != 1)
                {
                    skipped.AddRange(sourceGroup.Select(word => new WordCopyIssue(word,
                        "Google日本語入力に文字幅の異なる読みが複数あり、コピー先の読みを特定できません。")));
                    continue;
                }
                existing = matches;
            }
            if (unresolved.Contains(key) || existing.GroupBy(WordKey.Of).Any(words => words.Count() > 1))
            {
                var why = unresolved.Contains(key) ? "先に同期の競合を解決してください。" : "コピー先で同じ識別情報の登録が重なり、安全に変更できません。";
                skipped.AddRange(sourceGroup.Select(word => new WordCopyIssue(word, why)));
                continue;
            }
            var candidates = new List<CopyCandidate>();
            foreach (var original in sourceGroup)
            {
                var mapped = DictionaryWordFormat.ForWrite(destinationId.Ime, original);
                if (sourceId.Ime != destinationId.Ime && !LocalSyncPlan.TryConvert(original, destinationId.Ime, out mapped))
                {
                    skipped.Add(new(original, "コピー先のIMEで扱えない品詞・文字数・属性です。"));
                    continue;
                }
                if (RestoreWriteIssue(destinationId, new WordChange(null, mapped), parts) is { } reason)
                    skipped.Add(new(original, reason));
                else
                    candidates.Add(Candidate(original, mapped, sourceId, true));
            }
            if (candidates.Count == 0) continue;
            candidates.AddRange(existing.Select(word => Candidate(word, word, destinationId, false)));
            candidates = candidates.OrderByDescending(candidate => candidate.Option.FromSource)
                .ThenBy(candidate => candidate.Option.Id, StringComparer.Ordinal).ToList();
            var winner = ChooseCopyCandidate(candidates);
            var group = new CopyGroup(Hash(JsonSerializer.SerializeToUtf8Bytes(key)), existing, candidates, winner);
            groups.Add(group);
            if (winner is null)
                conflicts.Add(new(group.Id, key.Reading, key.Surface, candidates.Select(c => c.Option).ToArray()));
            else if (existing.Length == 0) added++;
            else if (group.Changes(group.ResolveWord(winner)).Any()) updated++;
            else unchanged++;
        }

        // Include both actual snapshots and the outcome of the observation-time comparison.
        // A stable row count or a change only to a comment must never authorize an older preview.
        var token = Hash(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Source = Guard(source), Destination = Guard(destination), SourceName = source.Name, DestinationName = destination.Name,
            Selection = selected?.Select(CopyWordId).Order(StringComparer.Ordinal),
            Links = profile.Links.Where(link => link.Link.Google == destinationId || link.Link.Microsoft == destinationId)
                .Select(link => link.Link).OrderBy(link => link.Google.Value, StringComparer.Ordinal),
            Groups = groups.Select(g => new { g.Id, Winner = g.Automatic?.Option.Id, Options = g.Candidates.Select(c => c.Option) })
        }));
        return new(new(added, updated, unchanged, conflicts, skipped, token), destination, groups);

        CopyCandidate Candidate(DictionaryWord original, DictionaryWord mapped, DictionaryId dictionary, bool fromSource)
        {
            var observation = observed.GetValueOrDefault(dictionary)?.GetValueOrDefault(original);
            string id = (fromSource ? "source-" : "destination-") + CopyWordId(original);
            return new(new(id, fromSource, original, observation?.DetectedAt), mapped, observation);
        }
    }

    private static CopyCandidate? ChooseCopyCandidate(IReadOnlyList<CopyCandidate> candidates)
    {
        var first = candidates[0];
        if (candidates.All(other => other.Content == first.Content)) return first;
        return candidates.FirstOrDefault(candidate => candidate.Observation is { } own &&
            candidates.All(other => other.Content == candidate.Content || other.Observation is { } prior &&
                own.DetectedAt > prior.DetectedAt && own.PreviousReadAt >= prior.DetectedAt));
    }

    private sealed record CopyCandidate(WordCopyOption Option, DictionaryWord Mapped, CopyWordObservation? Observation)
    {
        public (uint Part, string Comment, string Variant) Content => (Mapped.PartOfSpeech, Mapped.Comment, Mapped.Variant);
    }

    private sealed record CopyKey(string Reading, string Surface)
    {
        public static CopyKey For(DictionaryWord word, bool normalize) =>
            new(normalize ? DictionaryWordFormat.ForWrite(ImeKind.Microsoft, word).Reading : word.Reading, word.Surface);
    }

    private sealed record CopyGroup(string Id, DictionaryWord[] Existing, List<CopyCandidate> Candidates,
        CopyCandidate? Automatic)
    {
        public DictionaryWord ResolveWord(CopyCandidate winner)
        {
            if (!winner.Option.FromSource || Existing.Length == 0) return winner.Mapped;
            // Preserve the destination's spelling when MS normalized the width of a reading.
            var same = Existing.FirstOrDefault(word => word == winner.Mapped)
                ?? Existing.FirstOrDefault(word => (word.PartOfSpeech, word.Comment, word.Variant) == winner.Content);
            return same ?? winner.Mapped with { Reading = Existing[0].Reading };
        }

        public IEnumerable<WordChange> Changes(DictionaryWord desired)
        {
            var before = Existing.FirstOrDefault(word => word == desired)
                ?? Existing.FirstOrDefault(word => WordKey.Of(word) == WordKey.Of(desired)) ?? Existing.FirstOrDefault();
            foreach (var other in Existing.Where(word => word != before)) yield return new(other, null);
            if (before != desired) yield return new(before, desired);
        }
    }

    private sealed record CopyPlan(WordCopyPreview Preview, ImeDictionary Destination, IReadOnlyList<CopyGroup> Groups);
}
