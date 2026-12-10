namespace ImeSync;

internal interface ICloudMetadataStore
{
    Task<IReadOnlyDictionary<string, byte[]>> ReadMetadataAsync(string family, CancellationToken ct);
    Task WriteMetadataAsync(string family, string key, byte[] bytes, CancellationToken ct);
}

internal static class CloudMetadataFiles
{
    public static string[] DirectoryParts(string family, string layout = "v1") => (family, layout) switch
    {
        ("catalog" or "receipts", "v1" or "e1") => ["imesync", "meta", layout, family],
        _ => throw new ArgumentException("同期補助データの種類が無効です。", nameof(family))
    };

    public static string SealLocation(string family, string key, string layout) => $"meta/{layout}/{family}/{key}";

    public static bool IsKey(string key) => key.Length is 32 or 64 &&
        key.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    public static string Name(string key) => IsKey(key)
        ? key + ".json" : throw new ArgumentException("同期補助データの識別子が無効です。", nameof(key));

    public static bool TryReadKey(string name, out string key)
    {
        key = name.EndsWith(".json", StringComparison.Ordinal) ? name[..^5] : "";
        return IsKey(key);
    }
}
