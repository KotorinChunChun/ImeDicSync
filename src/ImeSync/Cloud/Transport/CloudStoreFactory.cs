using System.IO;
using System.Text.Json;

namespace ImeSync;

internal static class CloudStoreFactory
{
    public static ICloudStore Create(CloudConnection connection, string? token) =>
        connection.Backend switch
        {
            CloudBackend.GitHub => new GitHubCloudStore(connection, token ?? ""),
            CloudBackend.OneDrive or CloudBackend.GoogleDrive => new FolderCloudStore(connection.Location),
            _ => throw new ArgumentException("接続先を選んでください。", nameof(connection))
        };
}

internal static class CloudBatchFiles
{
    private const string Extension = ".json";
    internal const int MaxBatchSize = 1_000_000;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static string[] DirectoryParts(string channel, string layout = "v1")
    {
        if (layout is not ("v1" or "e1"))
        {
            throw new ArgumentException("同期データの形式が無効です。", nameof(layout));
        }
        if (channel.Length != 64 || !channel.All(IsLowerHex))
        {
            throw new ArgumentException("辞書の同期先が無効です。", nameof(channel));
        }
        return ["imesync", layout, channel];
    }

    private static bool IsLowerHex(char value) => value is >= '0' and <= '9' or >= 'a' and <= 'f';

    public static string Name(Guid id) => id.ToString("N") + Extension;

    public static bool TryGetId(string fileName, out Guid id)
    {
        id = Guid.Empty;
        return fileName.Length == 32 + Extension.Length &&
            fileName.EndsWith(Extension, StringComparison.Ordinal) &&
            Guid.TryParseExact(fileName.AsSpan(0, 32), "N", out id) && id != Guid.Empty &&
            Name(id) == fileName;
    }

    public static byte[] Encode(CloudBatch batch)
    {
        Validate(batch, batch.Id);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(batch, JsonOptions);
        CheckPayloadSize(bytes.Length);
        return bytes;
    }

    public static CloudBatch Decode(byte[] bytes, Guid id)
    {
        CheckSize(bytes.Length);
        try
        {
            var batch = JsonSerializer.Deserialize<CloudBatch>(bytes, JsonOptions);
            Validate(batch, id);
            return batch!;
        }
        catch (JsonException)
        {
            throw new InvalidDataException("同期ファイルの形式を読み取れません。");
        }
    }

    private static void Validate(CloudBatch? batch, Guid expected)
    {
        if (batch is null || batch.Id != expected || batch.Id == Guid.Empty ||
            batch.Operations is not { Length: > 0 } || batch.Operations.Any(item => item is null))
        {
            throw new InvalidDataException("同期ファイルの識別子または変更履歴が無効です。");
        }
    }

    /// <summary>Leaves room for the encryption envelope so a sealed file still fits <see cref="CheckSize"/>.</summary>
    internal static void CheckPayloadSize(long length)
    {
        if (length is <= 0 or > MaxBatchSize - CloudPayloadCodec.Overhead)
        {
            throw new InvalidDataException("同期ファイルのサイズが対応範囲外です。");
        }
    }

    /// <summary>Location bound into a sealed batch, so a file moved to another place fails to open.</summary>
    public static string SealLocation(string channel, Guid id, string layout) => $"{layout}/{channel}/{id:N}";

    internal static void CheckSize(long length)
    {
        if (length is <= 0 or > MaxBatchSize)
        {
            throw new InvalidDataException("同期ファイルのサイズが対応範囲外です。");
        }
    }
}
