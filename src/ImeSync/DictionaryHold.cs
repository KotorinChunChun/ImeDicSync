namespace ImeSync;

internal sealed record DictionaryHoldIssue(DictionaryId Dictionary, string Name, string Code, string Reason)
{
    public string Label => $"{(Dictionary.Ime == ImeKind.Microsoft ? "Microsoft IME" : "Google日本語入力")}「{Name}」";
}
internal sealed record DictionaryHoldView(DictionaryId Dictionary, string Name, IReadOnlyList<DictionaryHoldIssue> Issues)
{
    public string Label => $"{(Dictionary.Ime == ImeKind.Microsoft ? "Microsoft IME" : "Google日本語入力")}「{Name}」";
    public bool IsHeld => Issues.Count > 0;
}
internal sealed record DictionaryHoldRecheck(DictionaryHoldView Hold, IReadOnlyList<string> Messages);
internal sealed record DictionaryHoldTool(DictionaryId Dictionary, string? MicrosoftDictionaryPath);

internal sealed partial class LocalDictionaryService
{
    public Task<DictionaryHoldView> GetDictionaryHoldAsync(DictionaryId id) => Run(() => ReadDictionaryHold(id));

    public Task<IReadOnlyList<DictionaryHoldView>> GetDictionaryHoldsAsync() => Run<IReadOnlyList<DictionaryHoldView>>(() =>
    {
        var view = ReadDictionaries();
        var profile = store.Read();
        var cloudSettings = cloud.State(view.Dictionaries);
        var activeBindings = cloud.ActiveBindings(view.Dictionaries);
        return view.Dictionaries.Select(dictionary => dictionary.Id)
            .Concat(view.ReadFailures.Select(failure => failure.Id))
            .Concat(HoldLinks(profile).SelectMany(link => new[] { link.Link.Microsoft, link.Link.Google }))
            .Concat(profile.Pending?.Updates.Select(update => update.Id) ?? [])
            .Concat(LifecycleDictionaries(profile).Select(dictionary => dictionary.Id))
            .Concat(cloudSettings.Bindings.Select(binding => binding.Dictionary))
            .Distinct()
            .Select(id => DescribeHold(id, view, profile, cloudSettings.Bindings, activeBindings))
            .Where(dictionary => dictionary.IsHeld).ToArray();
    });

    public Task<DictionaryHoldRecheck> RecheckDictionaryHoldAsync(DictionaryId id) => Run(() =>
    {
        ReadDictionaryHold(id);
        var result = SyncWithCloud(force: true);
        return new DictionaryHoldRecheck(ReadDictionaryHold(id), result.Messages);
    });

    public Task<DictionaryHoldTool> OpenDictionaryHoldToolAsync(DictionaryId id, ImeKind kind, DictionaryId? targetId = null) => Run(() =>
    {
        var hold = ReadDictionaryHold(id);
        var targets = hold.Issues.Select(issue => issue.Dictionary).Where(dictionary => dictionary.Ime == kind)
            .Distinct().ToArray();
        var target = targetId is null && targets.Length == 1 ? targets[0] : targetId ?? id;
        if (target.Ime != kind || target != id && !targets.Contains(target))
        {
            throw new InvalidOperationException("保留理由に表示された辞書のIDを指定してください。");
        }
        var open = kind == ImeKind.Microsoft ? openMicrosoftTool : openGoogleTool;
        if (open is null) throw new InvalidOperationException("選択したIMEの辞書ツールを利用できません。");

        string? path = null;
        if (kind == ImeKind.Microsoft && providers[kind] is IMicrosoftDictionaryFiles files)
        {
            try
            {
                path = files.GetDictionaryPath(target);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // The tool can still open when a locked dictionary path cannot be queried.
            }
        }
        open();
        return new DictionaryHoldTool(target, path);
    });

    private DictionaryHoldView ReadDictionaryHold(DictionaryId id)
    {
        var view = ReadDictionaries();
        var profile = store.Read();
        var settings = cloud.State(view.Dictionaries);
        return DescribeHold(id, view, profile, settings.Bindings, cloud.ActiveBindings(view.Dictionaries));
    }

    private static DictionaryHoldView DescribeHold(DictionaryId id, DictionaryView view, SyncProfile profile,
        IReadOnlyList<CloudBinding> bindings, IReadOnlySet<DictionaryId> activeBindings)
    {
        var model = view.Dictionaries.SingleOrDefault(dictionary => dictionary.Id == id);
        var links = HoldLinks(profile).Where(link => link.Link.Microsoft == id || link.Link.Google == id).ToArray();
        var lifecycle = LifecycleDictionaries(profile).Where(dictionary => dictionary.Id == id).ToArray();
        var names = lifecycle.Concat(profile.ManagedDictionaries).GroupBy(dictionary => dictionary.Id)
            .ToDictionary(group => group.Key, group => group.First().Name);
        var affected = links.SelectMany(link => new[] { link.Link.Microsoft, link.Link.Google }).Append(id).ToHashSet();
        var issues = new List<DictionaryHoldIssue>();

        string Name(DictionaryId key) => view.Dictionaries.SingleOrDefault(dictionary => dictionary.Id == key)?.Name
            ?? view.ReadFailures.SingleOrDefault(failure => failure.Id == key)?.Name
            ?? names.GetValueOrDefault(key)
            ?? (key == CurrentMicrosoftDictionary ? "ユーザー辞書" : key.Value);

        void Add(DictionaryId key, string code, string reason) => issues.Add(new(key, Name(key), code, reason));

        foreach (var key in affected)
        {
            var current = view.Dictionaries.SingleOrDefault(dictionary => dictionary.Id == key);
            if (current is null)
            {
                string imeName = key.Ime == ImeKind.Microsoft ? "Microsoft IME" : "Google日本語入力";
                string detail = view.ReadFailures.SingleOrDefault(failure => failure.Id == key)?.Reason
                    ?? string.Join(" ", view.Messages.Where(message => message.StartsWith(imeName + "　", StringComparison.Ordinal) &&
                        !message.StartsWith(imeName + "　「", StringComparison.Ordinal)));
                Add(key, "unreadable", "辞書を読み取れません。辞書ツールで対象の保存先を確認し、保存後に再確認してください。"
                    + (detail.Length == 0 ? "" : $" ({detail})"));
                continue;
            }
            if (current.ExcludedEntryCount > 0)
            {
                Add(key, "incomplete", $"よみまたは表記が空の項目が{current.ExcludedEntryCount}件あります。辞書ツールで確認してください。");
                continue;
            }
            if (links.Any(link => (link.Link.Microsoft == key && link.MicrosoftIdentity != current.Identity) ||
                    (link.Link.Google == key && link.GoogleIdentity != current.Identity)) ||
                bindings.Any(binding => binding.Dictionary == key) && !activeBindings.Contains(key))
            {
                Add(key, "identity-changed", "同期を設定したときの辞書と一致しません。元の辞書を確認してください。");
            }
        }
        foreach (var key in (profile.Pending?.Updates.Select(update => update.Id) ?? [])
            .Concat(profile.Pending?.DecisionGuards.Select(guard => guard.Id) ?? []).Where(affected.Contains).Distinct())
        {
            Add(key, "pending-write", "変更を辞書へ書き戻した結果の確認を待っています。");
        }
        if (lifecycle.Length > 0)
        {
            Add(id, "pending-dictionary-operation", "辞書の作成・削除の完了を確認できていません。");
        }
        return new DictionaryHoldView(id, model?.Name ?? Name(id), issues);
    }

    private static IEnumerable<LinkState> HoldLinks(SyncProfile profile) =>
        profile.Links.Concat(profile.Pending?.NextLinks ?? []).Distinct();

    private static IEnumerable<ManagedDictionary> LifecycleDictionaries(SyncProfile profile)
    {
        if (profile.DictionaryOperation is not { } operation) yield break;
        yield return operation.First;
        if (operation.Other is { } other) yield return other;
    }
}
