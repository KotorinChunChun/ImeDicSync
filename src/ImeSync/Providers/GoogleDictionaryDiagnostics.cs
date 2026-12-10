using System.IO;

namespace ImeSync;

internal sealed record GoogleDictionaryDiagnostics(
    string AppVersion, string WindowsVersion, string Architecture,
    string ToolStatus, string? GoogleToolVersion, bool? GoogleWriteSupported)
{
    public string Outcome { get; init; } = "ok";
    public string? GoogleApprovedVersion { get; init; }
    public long? DatabaseBytes { get; init; }
    public int ExcludedEntryCount { get; init; }
    public string? Stage { get; init; }
    public string? Reason { get; init; }
    public int? ByteOffset { get; init; }
    public int? FieldNumber { get; init; }
    public int? WireType { get; init; }
    public int? DictionaryIndex { get; init; }
    public int? EntryIndex { get; init; }
    public string? HResult { get; init; }

    internal GoogleDictionaryDiagnostics WithIssue(GoogleDictionaryFormatIssue? issue) => this with
    {
        Stage = issue?.Stage ?? "storage", Reason = issue?.Reason ?? "invalid-data",
        ByteOffset = issue?.ByteOffset, FieldNumber = issue?.FieldNumber, WireType = issue?.WireType,
        DictionaryIndex = issue?.DictionaryIndex, EntryIndex = issue?.EntryIndex
    };
}

internal sealed record GoogleDictionaryFormatIssue(
    string Stage, string Reason, int? ByteOffset, int? FieldNumber,
    int? WireType, int? DictionaryIndex, int? EntryIndex);

internal readonly record struct GoogleDictionaryFormatLocation(
    int MessageOffset, int? DictionaryIndex = null, int? EntryIndex = null)
{
    internal InvalidDataException Corrupt(string reason, int? offset = null, int? field = null, int? wire = null,
        string? stage = null)
    {
        var error = new InvalidDataException("Google日本語入力の辞書データを正しく読み取れません。");
        error.Data[typeof(GoogleDictionaryFormatIssue)] = Describe(reason, offset, field, wire, stage);
        return error;
    }

    internal GoogleDictionaryFormatIssue Describe(string reason, int? offset = null, int? field = null, int? wire = null,
        string? stage = null) =>
        new(
            stage ?? (EntryIndex.HasValue ? "entry" : DictionaryIndex.HasValue ? "dictionary" : "storage"),
            reason, offset.HasValue ? MessageOffset + offset.Value : null, field, wire, DictionaryIndex, EntryIndex);
}
