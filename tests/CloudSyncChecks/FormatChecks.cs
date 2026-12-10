using System.Text;
using System.Text.Json;

namespace ImeSync;

/// <summary>Checks for format.json and the optional encryption of sync data.</summary>
internal static class FormatChecks
{
    private const string Passphrase = "offline check passphrase";
    private static readonly DictionaryWord Secret = new("ひみつごよみ", "秘密語試験", 1, "暗号化の確認");

    public static async Task RunAsync(DirectoryInfo root)
    {
        CheckCodec();
        CheckFormatFile();
        await CheckPlainFolderAsync(root.CreateSubdirectory("plain"));
        await CheckEncryptedFolderAsync(root.CreateSubdirectory("encrypted"));
        await CheckEncryptedGitHubAsync(root.CreateSubdirectory("github"));
    }

    private static void CheckCodec()
    {
        var key = Enumerable.Range(1, CloudPayloadCodec.KeySize).Select(value => (byte)value).ToArray();
        var codec = CloudPayloadCodec.Encrypted(key);
        byte[] plain = Encoding.UTF8.GetBytes("""{"word":"秘密語試験"}""");
        byte[] sealedBytes = codec.Seal(plain, "e1/channel/file");
        Require(codec.Open(sealedBytes, "e1/channel/file").AsSpan().SequenceEqual(plain) &&
            codec.Seal(plain, "e1/channel/file").AsSpan().SequenceEqual(sealedBytes) &&
            !codec.Seal(plain, "e1/channel/other").AsSpan().SequenceEqual(sealedBytes) &&
            sealedBytes.AsSpan().IndexOf(plain.AsSpan(10, 8)) < 0,
            "暗号化の往復、同じ内容の再送で同じバイト列、場所ごとに異なる暗号文を確認できません。");
        Throws<InvalidDataException>(() => codec.Open(sealedBytes, "e1/channel/other"), "別の場所へ移したファイルを復号しました。");
        var tampered = sealedBytes.ToArray();
        tampered[^1] ^= 1;
        Throws<InvalidDataException>(() => codec.Open(tampered, "e1/channel/file"), "改変したファイルを復号しました。");
        var otherKey = key.Select(value => (byte)(value ^ 0x5a)).ToArray();
        Throws<InvalidDataException>(() => CloudPayloadCodec.Encrypted(otherKey).Open(sealedBytes, "e1/channel/file"),
            "別の鍵で復号しました。");
        Require(CloudPayloadCodec.Plain.Seal(plain, "v1/x").AsSpan().SequenceEqual(plain), "平文の形式で内容を変更しました。");
        Console.WriteLine("成功　暗号化の往復、再送時の同一性、移動・改変・別の鍵の検出");
    }

    private static void CheckFormatFile()
    {
        Require(CloudFormat.Decode(CloudFormat.Plain.Encode()) is { Format: 1, IsEncrypted: false }, "形式1を読み取れません。");
        Throws<CloudFormatTooNewException>(() => CloudFormat.Decode("""{"format":2}"""u8.ToArray()), "新しい形式を受け付けました。");
        var (encrypted, key) = CloudFormat.CreateEncrypted(Passphrase);
        var decoded = CloudFormat.Decode(encrypted.Encode());
        Require(decoded.IsEncrypted && decoded.Matches(key) && decoded.Unlock(Passphrase).AsSpan().SequenceEqual(key),
            "暗号化の設定を読み戻せないか、パスフレーズを照合できません。");
        Throws<InvalidOperationException>(() => decoded.Unlock("wrong passphrase"), "誤ったパスフレーズを受け付けました。");
        var unknown = JsonSerializer.SerializeToUtf8Bytes(encrypted with
        {
            Encryption = encrypted.Encryption! with { Algorithm = "FUTURE-CIPHER" }
        });
        Throws<CloudFormatTooNewException>(() => CloudFormat.Decode(unknown), "知らない暗号方式を受け付けました。");
        Require(!Encoding.UTF8.GetString(encrypted.Encode()).Contains(Passphrase, StringComparison.Ordinal),
            "形式情報にパスフレーズが含まれています。");
        Console.WriteLine("成功　形式情報の版の判定、知らない暗号方式の拒否、パスフレーズの照合");
    }

    private static async Task CheckPlainFolderAsync(DirectoryInfo root)
    {
        string destination = root.CreateSubdirectory("destination").FullName;
        using var pc = new TestReplica(root.CreateSubdirectory("pc").FullName, ImeKind.Google);
        await pc.Service.SaveCloudConnectionAsync(CloudBackend.OneDrive, destination, "", null);
        Require(!File.Exists(Path.Combine(destination, "imesync", "format.json")), "接続しただけで同期先に書き込みました。");
        Require(await pc.Service.GetCloudEncryptionAsync() is { CanEnable: true, Encrypted: false },
            "未使用の同期先で暗号化を選べません。");
        await pc.Service.SetCloudBindingAsync(pc.Primary.Id, "平文試験", includeExisting: true);
        await pc.Add(pc.Primary, Secret);
        await pc.Sync();
        var format = CloudFormat.Decode(await File.ReadAllBytesAsync(Path.Combine(destination, "imesync", "format.json")));
        Require(format is { Format: 1, IsEncrypted: false } && Directory.Exists(Path.Combine(destination, "imesync", "v1")),
            "従来の同期先に形式1の情報を記録していません。");
        Require(await pc.Service.GetCloudEncryptionAsync() is { CanEnable: false, Encrypted: false },
            "平文のデータがある同期先で暗号化を選べる状態です。");
        await Reject(() => pc.Service.EnableCloudEncryptionAsync(Passphrase), "平文のデータがある同期先を暗号化しました。");

        await File.WriteAllTextAsync(Path.Combine(destination, "imesync", "format.json"), """{"format":2}""");
        var result = await pc.Sync();
        Require(result.Messages.Any(message => message.Contains("新しい版", StringComparison.Ordinal)),
            "新しい形式の同期先で更新を促しませんでした。");
        Console.WriteLine("成功　従来の同期先に形式1を記録し、新しい形式では同期を止めて更新を案内");
    }

    private static async Task CheckEncryptedFolderAsync(DirectoryInfo root)
    {
        string destination = root.CreateSubdirectory("destination").FullName;
        using var first = new TestReplica(root.CreateSubdirectory("first").FullName, ImeKind.Google);
        using var second = new TestReplica(root.CreateSubdirectory("second").FullName, ImeKind.Google);
        await ShareEncryptedAsync(first, second, CloudBackend.OneDrive, destination, null);

        var files = Directory.EnumerateFiles(destination, "*", SearchOption.AllDirectories).ToArray();
        Require(!Directory.Exists(Path.Combine(destination, "imesync", "v1")) &&
            Directory.Exists(Path.Combine(destination, "imesync", "e1")) && files.Length > 1,
            "暗号化したデータを従来の場所に書き込んだか、暗号化の場所に書き込んでいません。");
        RequireNoPlaintext(files.ToDictionary(path => path, File.ReadAllBytes));

        Directory.CreateDirectory(Path.Combine(destination, "imesync", "v1", new string('a', 64)));
        await File.WriteAllTextAsync(Path.Combine(destination, "imesync", "v1", new string('a', 64), Guid.NewGuid().ToString("N") + ".json"), "{}");
        var warned = await first.Sync();
        Require(warned.Messages.Any(message => message.Contains("暗号化されていない同期データ", StringComparison.Ordinal)),
            "暗号化した同期先に平文のデータが混ざったことを警告しませんでした。");
        Console.WriteLine("成功　フォルダー型の同期先を暗号化し、2台目はパスフレーズ入力後だけ同期");
    }

    private static async Task CheckEncryptedGitHubAsync(DirectoryInfo root)
    {
        var repository = new RepositoryGitHub();
        ICloudStore Open(CloudConnection connection, string? token) => new GitHubCloudStore(connection, token ?? "", repository);
        using var first = new TestReplica(root.CreateSubdirectory("first").FullName, ImeKind.Google, Open);
        using var second = new TestReplica(root.CreateSubdirectory("second").FullName, ImeKind.Google, Open);
        await ShareEncryptedAsync(first, second, CloudBackend.GitHub, "owner/repo", "offline-check-token");

        Require(repository.Files.Keys.All(path => path == "imesync/format.json" || path.StartsWith("imesync/e1/", StringComparison.Ordinal) ||
                path.StartsWith("imesync/meta/e1/", StringComparison.Ordinal)) &&
            repository.Files.Keys.Any(path => path.StartsWith("imesync/e1/", StringComparison.Ordinal)),
            "GitHubで暗号化の場所以外に同期データを書き込みました。");
        RequireNoPlaintext(repository.Files);
        Console.WriteLine("成功　GitHubの同期先を暗号化し、平文の語や同期名を送らない");
    }

    private static async Task ShareEncryptedAsync(TestReplica first, TestReplica second, CloudBackend backend, string location,
        string? token)
    {
        string branch = backend == CloudBackend.GitHub ? "main" : "";
        await first.Service.SaveCloudConnectionAsync(backend, location, branch, token);
        await Reject(() => first.Service.EnableCloudEncryptionAsync("short"), "短いパスフレーズを受け付けました。");
        var enabled = await first.Service.EnableCloudEncryptionAsync(Passphrase);
        Require(enabled is { Encrypted: true, Unlocked: true } && first.CipherKeys.Count == 1, "暗号化を有効にできません。");
        await first.Service.SetCloudBindingAsync(first.Primary.Id, "暗号化試験", includeExisting: true);
        await first.Add(first.Primary, Secret);
        var sent = await first.Sync();
        Require(!sent.Messages.Any(message => message.Contains("失敗", StringComparison.Ordinal)), string.Join(" / ", sent.Messages));

        await second.Service.SaveCloudConnectionAsync(backend, location, branch, token);
        Require(await second.Service.GetCloudEncryptionAsync() is { Encrypted: true, Unlocked: false },
            "2台目で暗号化済みと判定しません。");
        await second.Service.SetCloudBindingAsync(second.Primary.Id, "暗号化試験", includeExisting: true);
        var locked = await second.Sync();
        Require(locked.Messages.Any(message => message.Contains("パスフレーズ", StringComparison.Ordinal)) &&
            !await second.Contains(second.Primary, Secret), "鍵の無いPCが同期したか、パスフレーズの入力を案内しませんでした。");
        await Reject(() => second.Service.UnlockCloudEncryptionAsync("wrong passphrase"), "誤ったパスフレーズで鍵を保存しました。");
        Require(second.CipherKeys.Count == 0, "誤ったパスフレーズで鍵を保存しました。");
        Require(await second.Service.UnlockCloudEncryptionAsync(Passphrase) is { Unlocked: true } &&
            second.CipherKeys.Values.Single().AsSpan().SequenceEqual(first.CipherKeys.Values.Single()),
            "正しいパスフレーズで同じ鍵を導出できません。");
        await second.Sync();
        Require(await second.Contains(second.Primary, Secret), "暗号化した同期先から語を受信できません。");
    }

    private static void RequireNoPlaintext(IReadOnlyDictionary<string, byte[]> files)
    {
        foreach (var (path, bytes) in files)
        {
            string text = Encoding.UTF8.GetString(bytes);
            Require(!text.Contains(Secret.Surface, StringComparison.Ordinal) && !text.Contains(Secret.Reading, StringComparison.Ordinal) &&
                !text.Contains("暗号化試験", StringComparison.Ordinal) && !text.Contains(Passphrase, StringComparison.Ordinal),
                $"同期先のファイルに平文が含まれています: {Path.GetFileName(path)}");
        }
    }

    private static void Throws<T>(Action action, string message) where T : Exception
    {
        try
        {
            action();
        }
        catch (T)
        {
            return;
        }
        throw new InvalidOperationException(message);
    }

    private static async Task Reject(Func<Task> action, string message)
    {
        try
        {
            await action();
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or IOException)
        {
            return;
        }
        throw new InvalidOperationException(message);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
