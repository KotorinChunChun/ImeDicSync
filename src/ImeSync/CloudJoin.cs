namespace ImeSync;

internal sealed partial class LocalDictionaryService
{
    public Task<CloudJoinChoices> GetCloudJoinChoicesAsync() =>
        Run(() => cloud.JoinChoices(ReadDictionaries().Dictionaries));

    public Task<CloudJoinPreview> PreviewCloudJoinAsync(CloudJoinRequest request) => Run(() =>
    {
        var (_, plan, _, _) = PlanCloudJoin(request);
        return plan.Preview;
    });

    public Task<CloudJoinResult> JoinCloudDictionaryAsync(CloudJoinRequest request, string fingerprint) => Run(() =>
    {
        var (profile, plan, existing, creation) = PlanCloudJoin(request);
        if (plan.Preview.Fingerprint != fingerprint)
        {
            throw new InvalidOperationException("同期先または辞書の内容が変更されました。反映件数を確認し直してください。");
        }
        var target = existing;
        if (creation is not null)
        {
            profile = profile with { DictionaryOperation = creation };
            store.Write(profile);
            ApplyDictionaryOperation(profile);
            target = ReadJoinDictionary(creation.First.Id);
        }
        var joined = cloud.CommitJoin(plan, target!, ReadJoinDictionary,
            (id, changes, identity) => providers[id.Ime].Apply(id, changes, identity));
        if (joined.Dictionary.Ime == ImeKind.Google)
        {
            var messages = joined.Messages.ToList();
            ProcessGoogleReload(messages);
            joined = joined with { Messages = messages.ToArray() };
        }
        return joined;
    });

    private (SyncProfile Profile, CloudSyncService.JoinPlan Join, ImeDictionary? Existing,
        DictionaryLifecycleOperation? Creation) PlanCloudJoin(CloudJoinRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Channel) ||
            (request.Existing is null) == (request.NewName is null) ||
            request.Existing is { } id && id.Ime != request.Ime ||
            request.Existing is null && request.IncludeExisting)
        {
            throw new ArgumentException("同期辞書名と、使用する既存辞書または新規辞書名を指定してください。");
        }

        var profile = ReadSettledProfile();
        var view = ReadLifecycleDictionaries(request.Ime);
        var existing = request.Existing is { } selected ? RequireModel(view, selected) : null;
        if (existing is not null)
        {
            RequireCompleteDictionary(existing);
        }
        var creation = request.NewName is { } name
            ? PlanCreate(profile, view, request.Ime, name, share: false, allowExisting: false)
            : null;
        var normalized = request with { NewName = creation?.First.Name };
        return (profile, cloud.PlanJoin(normalized, existing), existing, creation);
    }

    private ImeDictionary ReadJoinDictionary(DictionaryId id) =>
        RequireModel(ReadLifecycleDictionaries(id.Ime), id);

    private void ProcessGoogleReload(ICollection<string> messages)
    {
        if (!needsGoogleReload())
        {
            return;
        }
        try
        {
            reloadGoogle();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            messages.Add($"Googleの変換への反映待ち　{error.Message}");
        }
    }
}
