using System.Security.Cryptography;
using System.Text.Json;

namespace ImeSync;

internal sealed class LocalSyncPlan
{
    internal static readonly IReadOnlyList<(uint Google, uint Microsoft)> CommonParts =
    [
        (1, 100), (2, 913), (4, 118), (5, 106), (6, 107), (7, 108), (8, 120), (9, 109),
        (10, 101), (11, 103), (12, 126), (13, 906), (14, 905), (15, 901), (16, 500),
        (17, 600), (18, 650), (19, 670), (20, 700), (21, 827), (22, 800), (23, 810),
        (24, 811), (25, 200), (26, 201), (27, 203), (28, 204), (29, 205), (30, 207),
        (31, 208), (32, 202), (33, 206), (34, 212), (35, 213), (40, 300), (43, 903)
    ];

    private readonly Dictionary<DictionaryId, WordIndex> dictionaries;
    private readonly Dictionary<(DictionaryId Id, WordKey Key), WordChange> changes = [];
    private readonly Dictionary<(DictionaryId Id, WordKey Key), DictionaryWord> pendingAfter = [];
    private readonly List<LocalWordConflict> conflicts = [];
    private readonly List<UnassignedLocalWord> unassigned = [];
    private readonly Dictionary<DictionaryId, PairMatcher> matches;
    private readonly Dictionary<string, int> notices = [];
    private readonly HashSet<DictionaryLink> linksWithNotices = [];
    private readonly List<RetainedWord> retained;
    private readonly HashSet<(DictionaryId, WordKey)> heldMicrosoft;
    private readonly List<LinkState> next = [];

    public LocalSyncPlan(SyncProfile profile, IReadOnlyList<ImeDictionary> dictionaries,
        (DictionaryId Id, WordKey Key)? explicitMicrosoftDeletion = null,
        IReadOnlySet<(DictionaryId, WordKey)>? explicitMicrosoftDeletions = null)
    {
        this.dictionaries = dictionaries.ToDictionary(dictionary => dictionary.Id, dictionary => new WordIndex(dictionary));
        retained = profile.Retained.Where(IsRetained).ToList();
        heldMicrosoft = profile.Links.Where(link => this.dictionaries.TryGetValue(link.Link.Microsoft, out var index) &&
            link.MicrosoftIdentity == index.Model.Identity)
            .SelectMany(link => link.HeldMicrosoft.Select(key => (link.Link.Microsoft, key))).ToHashSet();
        matches = BuildMatchers(profile);
        var owners = profile.Links
            .SelectMany(link => link.Pairs.Select(pair => (Id: link.Link.Microsoft, Key: WordKey.Of(pair.Microsoft))))
            .CountBy(item => item).ToDictionary();
        var removalCandidates = new List<(WordIndex Dictionary, DictionaryWord Word)>();

        foreach (var link in profile.Links)
        {
            if (!TryGetPair(link, out var google, out var microsoft))
            {
                next.Add(link);
                continue;
            }

            var pairs = new List<WordPair>();
            foreach (var pair in link.Pairs)
            {
                var msId = (link.Link.Microsoft, WordKey.Of(pair.Microsoft));
                bool shared = owners[msId] > 1;
                var googleMatch = matches[link.Link.Google].Find(pair.Google);
                var microsoftMatch = matches[link.Link.Microsoft].Find(pair.Microsoft);
                if (googleMatch.Ambiguous || microsoftMatch.Ambiguous)
                {
                    Notice("変更前の語に対応する登録先を特定できないため保留", link.Link);
                    pairs.Add(pair);
                    continue;
                }

                var g = googleMatch.Word;
                var m = microsoftMatch.Word;
                if (g is null && m is null)
                {
                    continue;
                }
                if (g is null && m == pair.Microsoft)
                {
                    removalCandidates.Add((microsoft, m));
                    continue;
                }
                if (m is null && g == pair.Google)
                {
                    if (link.HeldGoogle.Contains(WordKey.Of(g)))
                    {
                        continue;
                    }
                    if (!shared || explicitMicrosoftDeletion == msId || explicitMicrosoftDeletions?.Contains(msId) == true)
                    {
                        Put(google, g, null);
                        continue;
                    }
                    if (AnotherGoogleOwnerRemoved(profile.Links, link.Link.Google, msId))
                    {
                        Ensure(link.Link, microsoft, pair.Microsoft);
                    }
                    else
                    {
                        Notice("Microsoftで削除された同期対象の語は、削除するGoogle辞書を選んでください", link.Link);
                    }
                    pairs.Add(pair);
                    continue;
                }
                if (g is not null && m is not null)
                {
                    bool googleChanged = g != pair.Google;
                    bool microsoftChanged = m != pair.Microsoft;
                    if ((!googleChanged && !microsoftChanged) || (TryConvert(g, ImeKind.Microsoft, out var equivalent) && equivalent == m))
                    {
                        pairs.Add(new WordPair(g, m));
                        continue;
                    }
                    if (!shared && !googleChanged && TryProject(link.Link, m, ImeKind.Google, out var updatedGoogle))
                    {
                        var desired = PreserveReadingWhenUnchanged(updatedGoogle, m, pair.Microsoft, g);
                        if (CanReplace(google, g, desired))
                        {
                            Put(google, g, desired);
                            pairs.Add(new WordPair(desired, m));
                            continue;
                        }
                    }
                    if (!shared && !microsoftChanged && !IsProtected(microsoft, msId.Item2) &&
                        TryProject(link.Link, g, ImeKind.Microsoft, out var updatedMicrosoft))
                    {
                        var desired = PreserveReadingWhenUnchanged(updatedMicrosoft, g, pair.Google, m);
                        if (CanReplace(microsoft, m, desired))
                        {
                            Put(microsoft, m, desired);
                            pairs.Add(new WordPair(g, desired));
                            continue;
                        }
                    }
                }

                Notice("同じ単語の変更が重なり、選択するまで保留", link.Link);
                var id = DecisionId(new { link.Link, link.GoogleIdentity, link.MicrosoftIdentity, original = pair, google = g, microsoft = m });
                conflicts.Add(new LocalWordConflict(id, link.Link, pair, g, m));
                pairs.Add(pair);
            }

            var knownGoogle = link.Pairs.Select(pair => WordKey.Of(pair.Google)).Concat(link.HeldGoogle).ToHashSet();
            knownGoogle.UnionWith(matches[link.Link.Google].Reserved);
            foreach (var word in google.UniqueWords(knownGoogle))
            {
                if (TryProject(link.Link, word, ImeKind.Microsoft, out var transfer) && Ensure(link.Link, microsoft, transfer))
                {
                    pairs.Add(new WordPair(word, transfer));
                }
            }
            next.Add(link with
            {
                Pairs = pairs,
                HeldGoogle = link.HeldGoogle.Where(key => !google.TryFind(key, out var word) || word is not null).ToArray(),
                HeldMicrosoft = link.HeldMicrosoft.Where(key => !microsoft.TryFind(key, out var word) || word is not null).ToArray()
            });
        }

        var assigned = next.SelectMany(link => link.Pairs.Select(pair =>
            (link.Link.Microsoft, WordKey.Of(pair.Microsoft)))).ToHashSet();
        foreach (var routes in next.GroupBy(link => link.Link.Microsoft).Select(group => group.ToArray()).ToArray())
        {
            var microsoftId = routes[0].Link.Microsoft;
            if (!this.dictionaries.TryGetValue(microsoftId, out var microsoft) ||
                microsoft.Model.ExcludedEntryCount > 0 ||
                !routes.Any(route => route.MicrosoftIdentity == microsoft.Model.Identity))
            {
                continue;
            }

            var available = routes.Where(link => TryGetPair(link, out _, out _, report: false))
                .ToDictionary(link => link.Link.Google);
            var defaultDestination = profile.DefaultGoogleDestinations.SingleOrDefault(destination => destination.Microsoft == microsoftId);
            foreach (var word in microsoft.UniqueWords(matches[microsoftId].Reserved))
            {
                var key = WordKey.Of(word);
                var id = (microsoftId, key);
                if (owners.ContainsKey(id) || assigned.Contains(id) || IsProtected(microsoft, key))
                {
                    continue;
                }

                DictionaryId? destination = routes.Length == 1 ? routes[0].Link.Google : defaultDestination?.Google;
                if (destination is null || !available.TryGetValue(destination, out var link))
                {
                    if (routes.Length > 1)
                    {
                        HoldForRouting(microsoft, word, available.Keys);
                    }
                    continue;
                }

                if (TryProject(link.Link, word, ImeKind.Google, out var transfer) &&
                    Ensure(link.Link, this.dictionaries[destination], transfer))
                {
                    var updated = link with { Pairs = [.. link.Pairs, new WordPair(transfer, word)] };
                    next[next.IndexOf(link)] = updated;
                    available[destination] = updated;
                    assigned.Add(id);
                }
                else if (routes.Length > 1)
                {
                    HoldForRouting(microsoft, word, available.Keys);
                }
            }
        }

        assigned = next.SelectMany(link => link.Pairs.Select(pair =>
            (link.Link.Microsoft, WordKey.Of(pair.Microsoft)))).ToHashSet();
        foreach (var (dictionary, word) in removalCandidates)
        {
            var key = WordKey.Of(word);
            if (!assigned.Contains((dictionary.Model.Id, key)) && !IsProtected(dictionary, key))
            {
                Put(dictionary, word, null);
            }
        }

        var updates = changes.GroupBy(item => item.Key.Id)
            .Select(group => new DictionaryUpdate(group.Key, this.dictionaries[group.Key].Model.Identity,
                group.Select(item => item.Value).ToArray())).ToArray();
        Batch = new PendingSync(updates, next, retained);
        Messages = notices.Select(pair => $"{pair.Key}（{pair.Value}件）").ToArray();
        Preview = new LinkPreview(
            updates.Where(update => update.Id.Ime == ImeKind.Google).Sum(CountAdds),
            updates.Where(update => update.Id.Ime == ImeKind.Microsoft).Sum(CountAdds),
            notices.Values.Sum());
    }

    public PendingSync Batch { get; }
    public IReadOnlyList<string> Messages { get; }
    public IReadOnlySet<DictionaryLink> LinksWithNotices => linksWithNotices;
    public LinkPreview Preview { get; }
    public IReadOnlyList<LocalWordConflict> Conflicts => conflicts;
    public IReadOnlyList<UnassignedLocalWord> UnassignedWords => unassigned;

    private Dictionary<DictionaryId, PairMatcher> BuildMatchers(SyncProfile profile)
    {
        var originals = profile.Links.SelectMany(link => link.Pairs.SelectMany(pair =>
            new[]
            {
                (Id: link.Link.Google, Identity: link.GoogleIdentity, Word: pair.Google),
                (Id: link.Link.Microsoft, Identity: link.MicrosoftIdentity, Word: pair.Microsoft)
            })).ToLookup(item => (item.Id, item.Identity));
        var excluded = profile.Links.SelectMany(link =>
            link.HeldGoogle.Select(key => (Id: link.Link.Google, Key: key))
                .Concat(link.HeldMicrosoft.Select(key => (Id: link.Link.Microsoft, Key: key))))
            .Concat(retained.Select(item => (Id: item.PreviousLink.Microsoft, item.Key)))
            .ToLookup(item => item.Id, item => item.Key);
        var hints = profile.EditHints.ToLookup(item => (item.Id, item.Identity));
        return dictionaries.Values.ToDictionary(index => index.Model.Id, index =>
        {
            var identity = (index.Model.Id, index.Model.Identity);
            return new PairMatcher(index, originals[identity].Select(item => item.Word),
                excluded[index.Model.Id], hints[identity]);
        });
    }

    private void HoldForRouting(WordIndex microsoft, DictionaryWord word, IEnumerable<DictionaryId> destinations)
    {
        var id = DecisionId(new { microsoft.Model.Id, microsoft.Model.Identity, word });
        unassigned.Add(new UnassignedLocalWord(id, microsoft.Model.Id, word, destinations.ToArray()));
        Notice("複数のGoogle辞書に接続されたMicrosoft辞書に、所属を判断できない語があります");
    }

    internal static string DecisionId<T>(T snapshot) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(snapshot)));

    internal static DictionaryWord PreserveReadingWhenUnchanged(DictionaryWord projected, DictionaryWord source,
        DictionaryWord originalSource, DictionaryWord originalTarget) =>
        source.Reading == originalSource.Reading ? projected with { Reading = originalTarget.Reading } : projected;

    private bool CanReplace(WordIndex dictionary, DictionaryWord before, DictionaryWord desired)
    {
        var desiredKey = WordKey.Of(desired);
        if (desiredKey == WordKey.Of(before))
        {
            return true;
        }

        return dictionary.TryFind(desiredKey, out var existing) && existing is null &&
            !pendingAfter.ContainsKey((dictionary.Model.Id, desiredKey));
    }

    private bool TryGetPair(LinkState link, out WordIndex google, out WordIndex microsoft, bool report = true)
    {
        dictionaries.TryGetValue(link.Link.Google, out var g);
        dictionaries.TryGetValue(link.Link.Microsoft, out var m);
        google = g!;
        microsoft = m!;
        if (g?.Model.ExcludedEntryCount > 0 || m?.Model.ExcludedEntryCount > 0) return false;
        if (g is not null && m is not null && g.Model.Identity == link.GoogleIdentity &&
            m.Model.Identity == link.MicrosoftIdentity)
        {
            return true;
        }

        if (report)
        {
            Notice("辞書を読み取れないか、別の辞書に切り替わったため同期を保留", link.Link);
        }
        return false;
    }

    private bool Ensure(DictionaryLink link, WordIndex dictionary, DictionaryWord desired)
    {
        var key = WordKey.Of(desired);
        if (changes.TryGetValue((dictionary.Model.Id, key), out var pending))
        {
            if (pending.After == desired)
            {
                return true;
            }
            Notice("同じ単語に異なる変更があり、変更を保留", link);
            return false;
        }
        if (pendingAfter.TryGetValue((dictionary.Model.Id, key), out var projected))
        {
            if (projected == desired)
            {
                return true;
            }
            Notice("同じ単語に異なる変更があり、変更を保留", link);
            return false;
        }
        if (!dictionary.TryFind(key, out var current) || (current is not null && current != desired))
        {
            Notice("同じ単語のコメントまたは属性が異なるため、変更を保留", link);
            return false;
        }
        if (current is null)
        {
            Put(dictionary, null, desired);
        }
        return true;
    }

    private bool AnotherGoogleOwnerRemoved(IReadOnlyList<LinkState> links, DictionaryId currentGoogle,
        (DictionaryId Id, WordKey Key) microsoft)
    {
        foreach (var other in links.Where(item => item.Link.Microsoft == microsoft.Id && item.Link.Google != currentGoogle))
        {
            if (!TryGetPair(other, out var google, out _, report: false))
            {
                continue;
            }
            if (other.Pairs.Any(pair => WordKey.Of(pair.Microsoft) == microsoft.Key &&
                google.TryFind(WordKey.Of(pair.Google), out var value) && value is null))
            {
                return true;
            }
        }
        return false;
    }

    private void Put(WordIndex dictionary, DictionaryWord? before, DictionaryWord? after)
    {
        var id = (dictionary.Model.Id, WordKey.Of((before ?? after)!));
        if (before == after)
        {
            return;
        }
        if (after is not null)
        {
            pendingAfter[(dictionary.Model.Id, WordKey.Of(after))] = after;
        }
        if (!changes.TryAdd(id, new WordChange(before, after)) && changes[id] != new WordChange(before, after))
        {
            throw new InvalidOperationException("同一単語の同期変更を確定できません。");
        }
    }

    private bool TryProject(DictionaryLink link, DictionaryWord word, ImeKind target, out DictionaryWord transfer)
    {
        if (TryConvert(word, target, out transfer))
        {
            return true;
        }
        Notice("異なるIMEで扱える品詞、文字数、属性の範囲外", link);
        return false;
    }

    internal static bool TryConvert(DictionaryWord word, ImeKind target, out DictionaryWord transfer)
    {
        var mapping = CommonParts.FirstOrDefault(item =>
            word.PartOfSpeech == (target == ImeKind.Google ? item.Microsoft : item.Google));
        if (mapping == default || word.Variant.Length != 0 || word.Comment.Length > 32 ||
            (target == ImeKind.Microsoft && (word.Reading.Length > 60 || word.Surface.Length > 60)))
        {
            transfer = null!;
            return false;
        }

        transfer = DictionaryWordFormat.ForWrite(target,
            word with { PartOfSpeech = target == ImeKind.Google ? mapping.Google : mapping.Microsoft });
        return true;
    }

    private bool IsRetained(RetainedWord entry)
    {
        return !dictionaries.TryGetValue(entry.PreviousLink.Microsoft, out var index) ||
            index.Model.Identity != entry.MicrosoftIdentity ||
            !index.TryFind(entry.Key, out var word) || word is not null;
    }

    private bool IsProtected(WordIndex dictionary, WordKey key)
        => heldMicrosoft.Contains((dictionary.Model.Id, key)) ||
            retained.Any(item => item.PreviousLink.Microsoft == dictionary.Model.Id &&
            item.MicrosoftIdentity == dictionary.Model.Identity && item.Key == key);

    private void Notice(string description, DictionaryLink? link = null)
    {
        notices[description] = notices.GetValueOrDefault(description) + 1;
        if (link is not null) linksWithNotices.Add(link);
    }

    private static int CountAdds(DictionaryUpdate update) => update.Changes.Count(change => change.Before is null);

    private sealed class PairMatcher
    {
        private readonly WordIndex index;
        private readonly Dictionary<WordKey, WordMatch> replacements = [];
        public HashSet<WordKey> Reserved { get; } = [];

        public PairMatcher(WordIndex index, IEnumerable<DictionaryWord> originals, IEnumerable<WordKey> excluded,
            IEnumerable<LocalEditHint> hints)
        {
            this.index = index;
            var known = originals.DistinctBy(WordKey.Of).ToDictionary(WordKey.Of);
            var missing = known.Where(pair => index.TryFind(pair.Key, out var current) && current is null)
                .ToDictionary();
            if (missing.Count == 0)
            {
                return;
            }

            foreach (var hint in hints)
            {
                var original = WordKey.Of(hint.Original);
                var changed = WordKey.Of(hint.After);
                if (missing.ContainsKey(original) && !known.ContainsKey(changed) &&
                    index.TryFind(changed, out var current) && current is not null && Reserved.Add(changed))
                {
                    replacements.Add(original, new WordMatch(current, false));
                    missing.Remove(original);
                }
            }
            if (missing.Count == 0)
            {
                return;
            }

            var byReading = missing.Keys.ToLookup(key => (key.Reading, key.PartOfSpeech));
            var bySurface = missing.Keys.ToLookup(key => (key.Surface, key.PartOfSpeech));
            var byBoth = missing.Keys.ToLookup(key => (key.Reading, key.Surface));
            var candidates = new Dictionary<WordKey, List<WordMatch>>();
            var tracked = known.Keys.Concat(excluded).Concat(Reserved).ToHashSet();
            // Native tools expose no entry ID. Only an unambiguous reading or surface anchor
            // can distinguish an edit from a separate addition and deletion.
            foreach (var (word, duplicate) in index.UntrackedWords(tracked))
            {
                var key = WordKey.Of(word);
                var owners = byReading[(key.Reading, key.PartOfSpeech)].Concat(bySurface[(key.Surface, key.PartOfSpeech)])
                    .Concat(byBoth[(key.Reading, key.Surface)]).Where(previous => previous.Variant == key.Variant)
                    .Distinct().ToArray();
                if (owners.Length == 0)
                {
                    continue;
                }

                Reserved.Add(key);
                foreach (var owner in owners)
                {
                    if (!candidates.TryGetValue(owner, out var found))
                    {
                        found = [];
                        candidates.Add(owner, found);
                    }
                    found.Add(new WordMatch(word, duplicate || owners.Length > 1));
                }
            }
            foreach (var (key, choices) in candidates)
            {
                replacements.Add(key, choices.Count == 1 ? choices[0] : new WordMatch(null, true));
            }
        }

        public WordMatch Find(DictionaryWord previous)
        {
            var key = WordKey.Of(previous);
            if (!index.TryFind(key, out var current))
            {
                return new WordMatch(null, true);
            }
            return current is not null ? new WordMatch(current, false) : replacements.GetValueOrDefault(key);
        }
    }

    private readonly record struct WordMatch(DictionaryWord? Word, bool Ambiguous);

    private sealed class WordIndex(ImeDictionary dictionary)
    {
        private readonly Dictionary<WordKey, DictionaryWord[]> words = dictionary.Words.GroupBy(WordKey.Of)
            .ToDictionary(group => group.Key, group => group.ToArray());
        public ImeDictionary Model { get; } = dictionary;

        public bool TryFind(WordKey key, out DictionaryWord? value)
        {
            var matches = words.GetValueOrDefault(key);
            value = matches is { Length: 1 } ? matches[0] : null;
            return matches is null or { Length: 1 };
        }

        public IEnumerable<(DictionaryWord Word, bool Duplicate)> UntrackedWords(HashSet<WordKey> excluding) =>
            words.Where(pair => !excluding.Contains(pair.Key)).Select(pair => (pair.Value[0], pair.Value.Length > 1));

        public IEnumerable<DictionaryWord> UniqueWords(HashSet<WordKey> excluding)
            => words.Where(pair => pair.Value.Length == 1 && !excluding.Contains(pair.Key)).Select(pair => pair.Value[0]);
    }
}
