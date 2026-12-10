using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ImeSync;

/// <summary>Stores that keep <c>imesync/format.json</c> and can seal their files.</summary>
internal interface ICloudFormatStore
{
    CloudPayloadCodec Codec { get; set; }

    /// <summary>Returns null when the destination has no format.json.</summary>
    Task<byte[]?> ReadFormatAsync(CancellationToken ct);

    /// <summary>Writes format.json only if its current bytes equal <paramref name="expected"/> (null: must not exist).</summary>
    Task WriteFormatAsync(byte[] bytes, byte[]? expected, CancellationToken ct);

    /// <summary>True when any batch or helper file exists under the given layout.</summary>
    Task<bool> HasDataAsync(string layout, CancellationToken ct);
}

internal sealed record CloudEncryptionSettings(
    [property: JsonPropertyName("algorithm")] string Algorithm,
    [property: JsonPropertyName("kdf")] string Kdf,
    [property: JsonPropertyName("iterations")] int Iterations,
    [property: JsonPropertyName("salt")] string Salt,
    [property: JsonPropertyName("check")] string Check);

internal sealed record CloudFormat(
    [property: JsonPropertyName("format")] int Format,
    [property: JsonPropertyName("encryption")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CloudEncryptionSettings? Encryption)
{
    /// <summary>The newest data format this build reads and writes.</summary>
    public const int Supported = 1;
    internal const string FileName = "format.json";
    internal const string Algorithm = "AES-256-GCM";
    internal const string Kdf = "PBKDF2-SHA256";
    internal const int DefaultIterations = 600_000;
    private const int MaxFormatBytes = 4096;

    public static CloudFormat Plain { get; } = new(Supported, null);

    public bool IsEncrypted => Encryption is not null;

    public byte[] Encode() => JsonSerializer.SerializeToUtf8Bytes(this);

    /// <summary>Parses and checks format.json. Throws when this build must not touch the destination.</summary>
    public static CloudFormat Decode(byte[] bytes)
    {
        if (bytes.Length is 0 or > MaxFormatBytes)
        {
            throw new InvalidDataException("同期先の形式情報（format.json）を読み取れません。");
        }
        CloudFormat? format;
        try
        {
            format = JsonSerializer.Deserialize<CloudFormat>(bytes);
        }
        catch (JsonException)
        {
            throw new InvalidDataException("同期先の形式情報（format.json）を読み取れません。");
        }
        if (format is null || format.Format < 1)
        {
            throw new InvalidDataException("同期先の形式情報（format.json）を読み取れません。");
        }
        if (format.Format > Supported)
        {
            throw new CloudFormatTooNewException(format.Format);
        }
        if (format.Encryption is { } encryption)
        {
            if (encryption.Algorithm != Algorithm || encryption.Kdf != Kdf)
            {
                throw new CloudFormatTooNewException(format.Format);
            }
            if (encryption.Iterations is < 100_000 or > 10_000_000 ||
                !TryBase64(encryption.Salt, 16) || !TryBase64(encryption.Check, CloudPayloadCodec.KeySize))
            {
                throw new InvalidDataException("同期先の暗号化の設定を読み取れません。");
            }
        }
        return format;
    }

    public static (CloudFormat Format, byte[] MasterKey) CreateEncrypted(string passphrase)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] key = CloudPayloadCodec.DeriveMasterKey(passphrase, salt, DefaultIterations);
        var settings = new CloudEncryptionSettings(Algorithm, Kdf, DefaultIterations, Convert.ToBase64String(salt),
            Convert.ToBase64String(CloudPayloadCodec.CheckValue(key)));
        return (new CloudFormat(Supported, settings), key);
    }

    /// <summary>Derives the key from a passphrase and confirms it against format.json.</summary>
    public byte[] Unlock(string passphrase)
    {
        var settings = Encryption ?? throw new InvalidOperationException("この同期先は暗号化されていません。");
        byte[] key = CloudPayloadCodec.DeriveMasterKey(passphrase, Convert.FromBase64String(settings.Salt), settings.Iterations);
        if (!Matches(key))
        {
            throw new InvalidOperationException("パスフレーズが違います。");
        }
        return key;
    }

    public bool Matches(byte[] key) => Encryption is { } settings && key.Length == CloudPayloadCodec.KeySize &&
        CryptographicOperations.FixedTimeEquals(CloudPayloadCodec.CheckValue(key), Convert.FromBase64String(settings.Check));

    private static bool TryBase64(string? value, int length)
    {
        if (value is null)
        {
            return false;
        }
        var buffer = new byte[length + 3];
        return Convert.TryFromBase64String(value, buffer, out int written) && written == length;
    }
}

internal sealed class CloudFormatTooNewException(int format)
    : InvalidOperationException($"この同期先は新しい版のImeDicSyncで作られています（形式{format}）。アプリを更新してください。");
