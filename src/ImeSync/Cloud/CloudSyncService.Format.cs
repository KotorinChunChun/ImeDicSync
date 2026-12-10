namespace ImeSync;

internal enum CloudFormatUse
{
    /// <summary>Check access and format compatibility without requiring the encryption key.</summary>
    Inspect,
    /// <summary>Read sync data; an encrypted destination needs this PC's key.</summary>
    Read,
    /// <summary>Read and write sync data; also records format.json on an older destination.</summary>
    Write
}

internal sealed record CloudEncryptionStatus(bool Available, bool Encrypted, bool Unlocked, bool CanEnable, string Summary);

internal sealed class CloudLockedException(string message) : InvalidOperationException(message);

internal sealed partial class CloudSyncService
{
    internal const int MinimumPassphraseLength = 8;
    private const string PlainDataInEncryptedDestination =
        "暗号化した同期先に、暗号化されていない同期データがあります。古い版のImeDicSyncを使っているPCがあれば更新してください。";

    private async Task<(ICloudStore Store, CloudFormat? Format)> OpenStoreAsync(CloudConnection connection,
        CloudFormatUse use, CancellationToken ct, string? manualToken = null)
    {
        string? token = manualToken ?? await GetTokenAsync(connection, ct).ConfigureAwait(false);
        var store = openStore(connection, token);
        if (use == CloudFormatUse.Inspect)
        {
            await store.CheckAsync(ct).ConfigureAwait(false);
        }
        var format = await PrepareFormatAsync(store, connection, use, ct).ConfigureAwait(false);
        return (store, format);
    }

    /// <summary>
    /// Reads format.json, refuses a destination from a newer build, and sets the store's codec.
    /// Returns null for stores without format support (test doubles).
    /// </summary>
    private async Task<CloudFormat?> PrepareFormatAsync(ICloudStore store, CloudConnection connection, CloudFormatUse use,
        CancellationToken ct)
    {
        if (store is not ICloudFormatStore formatted)
        {
            return null;
        }
        byte[]? bytes = await formatted.ReadFormatAsync(ct).ConfigureAwait(false);
        if (bytes is null)
        {
            if (use == CloudFormatUse.Write)
            {
                await formatted.WriteFormatAsync(CloudFormat.Plain.Encode(), null, ct).ConfigureAwait(false);
            }
            formatted.Codec = CloudPayloadCodec.Plain;
            return CloudFormat.Plain;
        }
        var format = CloudFormat.Decode(bytes);
        if (!format.IsEncrypted || use == CloudFormatUse.Inspect)
        {
            formatted.Codec = CloudPayloadCodec.Plain;
            return format;
        }
        byte[] key = readCipherKey(connection.Id) ?? throw new CloudLockedException(
            "この同期先は暗号化されています。「PC間同期」→「接続先」でパスフレーズを入力してください。");
        if (!format.Matches(key))
        {
            throw new CloudLockedException("このPCに保存した鍵が同期先と一致しません。パスフレーズを入力し直してください。");
        }
        formatted.Codec = CloudPayloadCodec.Encrypted(key);
        return format;
    }

    public CloudEncryptionStatus EncryptionStatus()
    {
        var connection = Read().Active?.Connection;
        if (connection is null)
        {
            return new CloudEncryptionStatus(false, false, false, false, "接続先を設定すると暗号化を選べます。");
        }
        CloudEncryptionStatus? result = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        RunNetwork(async () =>
        {
            var (transport, format) = await OpenStoreAsync(connection, CloudFormatUse.Inspect, timeout.Token).ConfigureAwait(false);
            if (transport is not ICloudFormatStore store)
            {
                result = new CloudEncryptionStatus(false, false, false, false, "この接続先では暗号化を使えません。");
                return;
            }
            if (format?.IsEncrypted == true)
            {
                bool unlocked = readCipherKey(connection.Id) is { } key && format.Matches(key);
                result = new CloudEncryptionStatus(true, true, unlocked, false, unlocked
                    ? "暗号化されています。このPCでは鍵を保存済みです。"
                    : "暗号化されています。このPCで同期するにはパスフレーズを入力してください。");
                return;
            }
            bool hasData = await store.HasDataAsync(CloudPayloadCodec.PlainLayout, timeout.Token).ConfigureAwait(false);
            result = new CloudEncryptionStatus(true, false, false, !hasData, hasData
                ? "暗号化されていません。暗号化するには、空のリポジトリまたはフォルダーを新しい接続先にしてください。"
                : "暗号化されていません。辞書を同期する前なら、パスフレーズを決めて暗号化できます。");
        });
        return result!;
    }

    public void EnableEncryption(string passphrase)
    {
        CheckPassphrase(passphrase);
        var connection = Read().Active?.Connection ?? throw new InvalidOperationException("接続先を設定してください。");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        RunNetwork(async () =>
        {
            var (transport, format) = await OpenStoreAsync(connection, CloudFormatUse.Inspect, timeout.Token).ConfigureAwait(false);
            if (transport is not ICloudFormatStore store)
            {
                throw new InvalidOperationException("この接続先では暗号化を使えません。");
            }
            if (format?.IsEncrypted == true)
            {
                throw new InvalidOperationException("この同期先はすでに暗号化されています。パスフレーズの入力で利用できます。");
            }
            // Plaintext already sent stays readable (and in GitHub history), so only an unused destination qualifies.
            if (await store.HasDataAsync(CloudPayloadCodec.PlainLayout, timeout.Token).ConfigureAwait(false) ||
                await store.HasDataAsync(CloudPayloadCodec.EncryptedLayout, timeout.Token).ConfigureAwait(false))
            {
                throw new InvalidOperationException(
                    "この同期先には同期データがあります。暗号化するには、空のリポジトリまたはフォルダーを新しい接続先にしてください。");
            }
            var (encrypted, key) = CloudFormat.CreateEncrypted(passphrase);
            byte[]? current = await store.ReadFormatAsync(timeout.Token).ConfigureAwait(false);
            await store.WriteFormatAsync(encrypted.Encode(), current, timeout.Token).ConfigureAwait(false);
            writeCipherKey(connection.Id, key);
        });
        ResetStatus();
    }

    public void UnlockEncryption(string passphrase)
    {
        if (string.IsNullOrEmpty(passphrase))
        {
            throw new ArgumentException("パスフレーズを入力してください。", nameof(passphrase));
        }
        var connection = Read().Active?.Connection ?? throw new InvalidOperationException("接続先を設定してください。");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        RunNetwork(async () =>
        {
            var (_, format) = await OpenStoreAsync(connection, CloudFormatUse.Inspect, timeout.Token).ConfigureAwait(false);
            if (format?.IsEncrypted != true)
            {
                throw new InvalidOperationException("この同期先は暗号化されていません。");
            }
            writeCipherKey(connection.Id, format.Unlock(passphrase));
        });
        ResetStatus();
    }

    private static void CheckPassphrase(string passphrase)
    {
        if (passphrase.Length < MinimumPassphraseLength || passphrase.Length > 256 || passphrase.Any(char.IsControl))
        {
            throw new ArgumentException($"パスフレーズは{MinimumPassphraseLength}文字以上、256文字以下で、改行などの制御文字を含めずに指定してください。",
                nameof(passphrase));
        }
    }
}
