using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace ImeSync;

/// <summary>
/// Seals the bytes of each sync file. Plain keeps the historical v1 layout.
/// Encrypted data lives under a separate layout so older builds never mix it with plaintext.
/// </summary>
internal sealed class CloudPayloadCodec
{
    internal const int KeySize = 32;
    internal const string PlainLayout = "v1";
    internal const string EncryptedLayout = "e1";
    internal const int Overhead = 4 + NonceSize + TagSize;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private static readonly byte[] Magic = "IDS1"u8.ToArray();

    private readonly byte[]? encryptionKey;
    private readonly byte[]? nonceKey;

    private CloudPayloadCodec(byte[]? masterKey)
    {
        if (masterKey is null)
        {
            return;
        }
        if (masterKey.Length != KeySize)
        {
            throw new ArgumentException("暗号化の鍵の長さが正しくありません。", nameof(masterKey));
        }
        encryptionKey = Derive(masterKey, "ImeDicSync payload key v1");
        nonceKey = Derive(masterKey, "ImeDicSync payload nonce v1");
    }

    public static CloudPayloadCodec Plain { get; } = new(null);

    public static CloudPayloadCodec Encrypted(byte[] masterKey) => new(masterKey);

    public bool IsEncrypted => encryptionKey is not null;

    /// <summary>Folder name under <c>imesync/</c> and <c>imesync/meta/</c>.</summary>
    public string Layout => IsEncrypted ? EncryptedLayout : PlainLayout;

    public byte[] Seal(byte[] plain, string location)
    {
        if (!IsEncrypted)
        {
            return plain;
        }
        byte[] associated = Encoding.UTF8.GetBytes(location);
        // A synthetic nonce: re-sending the same file at the same location yields identical
        // bytes, which the stores rely on to confirm a retried write.
        byte[] nonce;
        using (var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, nonceKey!))
        {
            hmac.AppendData(associated);
            hmac.AppendData([0]);
            hmac.AppendData(plain);
            nonce = hmac.GetHashAndReset()[..NonceSize];
        }
        byte[] output = new byte[Overhead + plain.Length];
        Magic.CopyTo(output, 0);
        nonce.CopyTo(output, Magic.Length);
        using var aes = new AesGcm(encryptionKey!, TagSize);
        aes.Encrypt(nonce, plain, output.AsSpan(Overhead), output.AsSpan(Magic.Length + NonceSize, TagSize), associated);
        return output;
    }

    public byte[] Open(byte[] sealedBytes, string location)
    {
        if (!IsEncrypted)
        {
            return sealedBytes;
        }
        if (sealedBytes.Length <= Overhead || !sealedBytes.AsSpan(0, Magic.Length).SequenceEqual(Magic))
        {
            throw new InvalidDataException("暗号化された同期ファイルではありません。");
        }
        byte[] plain = new byte[sealedBytes.Length - Overhead];
        try
        {
            using var aes = new AesGcm(encryptionKey!, TagSize);
            aes.Decrypt(sealedBytes.AsSpan(Magic.Length, NonceSize), sealedBytes.AsSpan(Overhead),
                sealedBytes.AsSpan(Magic.Length + NonceSize, TagSize), plain, Encoding.UTF8.GetBytes(location));
        }
        catch (AuthenticationTagMismatchException)
        {
            throw new InvalidDataException("同期ファイルを復号できません。パスフレーズが違うか、ファイルが変更されています。");
        }
        return plain;
    }

    /// <summary>A value stored in format.json to confirm a passphrase. It cannot be turned back into the keys.</summary>
    public static byte[] CheckValue(byte[] masterKey) => Derive(masterKey, "ImeDicSync passphrase check v1");

    public static byte[] DeriveMasterKey(string passphrase, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(passphrase.Normalize(NormalizationForm.FormC)), salt,
            iterations, HashAlgorithmName.SHA256, KeySize);

    private static byte[] Derive(byte[] masterKey, string purpose) =>
        HKDF.Expand(HashAlgorithmName.SHA256, masterKey, KeySize, Encoding.UTF8.GetBytes(purpose));
}
