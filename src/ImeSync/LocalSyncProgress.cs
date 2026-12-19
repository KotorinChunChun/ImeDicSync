namespace ImeSync;

internal sealed partial class LocalDictionaryService
{
    private enum LocalPairStatus { Confirmed, Attention, Pending, Routing, Conflict, Unreadable }

    private readonly Dictionary<(DictionaryLink Link, string Google, string Microsoft), DateTimeOffset> localSyncConfirmed = new();

    private IReadOnlyDictionary<DictionaryId, DictionarySyncProgress> ReadLocalSyncProgress(DictionaryView view, SyncProfile profile,
        IReadOnlySet<(DictionaryId, string)> available, LocalSyncPlan? plan, bool confirmLocal, bool unscopedSyncFailure)
    {
        var pending = (profile.Pending?.Updates ?? []).Concat(plan?.Batch.Updates ?? [])
            .ToLookup(item => item.Id, item => item.Changes);
        var guarded = (profile.Pending?.DecisionGuards.Select(item => item.Id) ?? []).ToHashSet();
        if (profile.DictionaryOperation is { } operation)
        {
            guarded.Add(operation.First.Id);
            if (operation.Other is { } other) guarded.Add(other.Id);
        }
        var conflicts = (plan?.Conflicts ?? []).ToLookup(item => item.Link);
        var routing = (plan?.UnassignedWords ?? []).ToLookup(item => item.Microsoft);
        var keys = profile.Links.Select(item => (item.Link, item.GoogleIdentity, item.MicrosoftIdentity)).ToHashSet();
        foreach (var previous in localSyncConfirmed.Keys.Where(key => !keys.Contains(key)).ToArray())
            localSyncConfirmed.Remove(previous);

        var pairs = profile.Links.Select(item =>
        {
            var link = item.Link;
            var key = (link, item.GoogleIdentity, item.MicrosoftIdentity);
            bool readable = available.Contains((link.Google, item.GoogleIdentity)) &&
                available.Contains((link.Microsoft, item.MicrosoftIdentity));
            var unassigned = routing[link.Microsoft].Where(word => word.GoogleDestinations.Contains(link.Google)).ToArray();
            bool waiting = pending.Contains(link.Google) || pending.Contains(link.Microsoft) ||
                guarded.Contains(link.Google) || guarded.Contains(link.Microsoft);
            var status = !readable ? LocalPairStatus.Unreadable :
                conflicts.Contains(link) ? LocalPairStatus.Conflict : unassigned.Length > 0 ? LocalPairStatus.Routing :
                waiting ? LocalPairStatus.Pending :
                unscopedSyncFailure || plan is null || plan.LinksWithNotices.Contains(link)
                    ? LocalPairStatus.Attention : LocalPairStatus.Confirmed;
            if (confirmLocal && status == LocalPairStatus.Confirmed) localSyncConfirmed[key] = view.ReadCompletedAt;
            return new
            {
                Link = link,
                Status = status,
                CheckedAt = localSyncConfirmed.TryGetValue(key, out var confirmed) ? (DateTimeOffset?)confirmed : null,
                Routing = unassigned
            };
        }).ToArray();

        return pairs.SelectMany(pair => new[] { (Id: pair.Link.Google, Pair: pair), (Id: pair.Link.Microsoft, Pair: pair) })
            .GroupBy(item => item.Id).ToDictionary(group => group.Key, group =>
            {
                var linked = group.Select(item => item.Pair).ToArray();
                string label = linked.Max(item => item.Status) switch
                {
                    LocalPairStatus.Unreadable => "辞書の確認待ち",
                    LocalPairStatus.Conflict => "競合",
                    LocalPairStatus.Routing => "送付先待ち",
                    LocalPairStatus.Pending => "反映待ち",
                    LocalPairStatus.Attention => "要確認",
                    _ => "差分なし"
                };
                var targets = linked.SelectMany(item => new[] { item.Link.Google, item.Link.Microsoft }).Distinct();
                int count = targets.Sum(target => pending[target].SelectMany(changes => changes).Distinct().Count());
                var time = linked.Any(item => item.CheckedAt is null) ? null : linked.Min(item => item.CheckedAt);
                var unresolved = group.Key.Ime == ImeKind.Microsoft ? routing[group.Key] :
                    linked.SelectMany(item => item.Routing);
                return new DictionarySyncProgress(label, time, count, linked.Sum(item => conflicts[item.Link].Count()),
                    unresolved.Select(item => item.Id).Distinct().Count());
            });
    }
}
