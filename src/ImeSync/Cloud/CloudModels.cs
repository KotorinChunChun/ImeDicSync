namespace ImeSync;

internal enum CloudBackend { GitHub, OneDrive, GoogleDrive }

internal sealed record CloudConnection(string Id, CloudBackend Backend, string Location, string Branch)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? GitHubAppAccountId { get; init; }
}
internal sealed record CloudBinding(DictionaryId Dictionary, string Name);
internal sealed record CloudWord(string Reading, string Surface, string Part, string Comment, string Variant);
internal sealed record CloudOperation(Guid Id, Guid WordId, Guid[] Parents,
    [property: System.Text.Json.Serialization.JsonRequired] CloudWord? Word);
internal sealed record CloudBatch(Guid Id, CloudOperation[] Operations);
internal sealed record CloudChoice(Guid Operation, CloudWord? Word);
internal sealed record CloudConflict(string Channel, Guid WordId, IReadOnlyList<CloudChoice> Choices);
internal sealed record CloudSettingsView(CloudConnection? Active, IReadOnlyList<CloudConnection> Connections,
    IReadOnlyList<CloudBinding> Bindings, IReadOnlyList<ImeDictionary> Dictionaries,
    IReadOnlyList<CloudConflict> Conflicts, IReadOnlyList<string> Messages)
{
    public CloudConnection? Paused { get; init; }
}

internal interface ICloudStore
{
    Task CheckAsync(CancellationToken ct);
    Task<IReadOnlyList<CloudBatch>> PullAsync(string channel, IReadOnlySet<Guid> known, CancellationToken ct);
    Task PushAsync(string channel, CloudBatch batch, CancellationToken ct);
}

internal sealed record CloudSeen(Guid WordId, DictionaryWord? Native, Guid[] Parents);
internal sealed record CloudIntent(DictionaryWord Before, DictionaryWord After);
internal sealed record CloudApply(CloudSeen NextSeen, WordChange Change);
internal sealed record CloudLane(CloudBinding Binding, string Identity, IReadOnlyList<CloudBatch> Inbox,
    IReadOnlyList<CloudBatch> Outbox, IReadOnlyList<CloudSeen> Seen, IReadOnlyList<WordKey> Held,
    IReadOnlyList<CloudIntent> Edits, IReadOnlyList<CloudApply> Applying, bool Enabled = true, bool NeedsRebase = false)
{
    public DateTimeOffset? LastCheckedAtUtc { get; init; }
    public DateTimeOffset? LastSuccessfulSyncUtc { get; init; }
    public IReadOnlyList<DictionaryWord>? PausedWords { get; init; }
    public IReadOnlyList<Guid> RecoveryWordIds { get; init; } = [];
}
internal sealed record CloudEndpoint(CloudConnection Connection, IReadOnlyList<CloudLane> Lanes);
internal sealed record CloudProfile(string? ActiveId, IReadOnlyList<CloudEndpoint> Endpoints)
{
    public string? PausedId { get; init; }
    public static CloudProfile Empty { get; } = new(null, []);
    public CloudEndpoint? Active => Endpoints.SingleOrDefault(endpoint => endpoint.Connection.Id == ActiveId);
}
