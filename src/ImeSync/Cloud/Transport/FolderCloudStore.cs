using System.IO;

namespace ImeSync;

internal sealed class FolderCloudStore : ICloudStore, ICloudMetadataStore, ICloudFormatStore
{
    private readonly string root;

    public CloudPayloadCodec Codec { get; set; } = CloudPayloadCodec.Plain;

    public FolderCloudStore(string root)
    {
        if (!Path.IsPathFullyQualified(root))
        {
            throw new ArgumentException("同期フォルダーを絶対パスで指定してください。", nameof(root));
        }
        this.root = Path.GetFullPath(root);
    }

    public Task CheckAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Directory.Exists(root))
        {
            throw new DirectoryNotFoundException("同期フォルダーが見つかりません。同期アプリと指定パスを確認してください。");
        }
        CheckDirectoryLink(root);
        return Task.CompletedTask;
    }

    public async Task<IReadOnlyList<CloudBatch>> PullAsync(string channel, IReadOnlySet<Guid> known, CancellationToken ct)
    {
        await CheckAsync(ct).ConfigureAwait(false);
        string? directory = GetChannelDirectory(channel, create: false, Codec);
        if (directory is null)
        {
            return [];
        }

        var result = new List<CloudBatch>();
        foreach (string path in Directory.EnumerateFiles(directory, "*.json"))
        {
            ct.ThrowIfCancellationRequested();
            if (CloudBatchFiles.TryGetId(Path.GetFileName(path), out var id) && !known.Contains(id))
            {
                var bytes = await ReadBatchFileAsync(path, ct).ConfigureAwait(false);
                var codec = Codec;
                result.Add(CloudBatchFiles.Decode(codec.Open(bytes, CloudBatchFiles.SealLocation(channel, id, codec.Layout)), id));
            }
        }
        return result;
    }

    public async Task PushAsync(string channel, CloudBatch batch, CancellationToken ct)
    {
        await CheckAsync(ct).ConfigureAwait(false);
        var codec = Codec;
        string directory = GetChannelDirectory(channel, create: true, codec)!;
        string target = Path.Combine(directory, CloudBatchFiles.Name(batch.Id));
        byte[] bytes = codec.Seal(CloudBatchFiles.Encode(batch), CloudBatchFiles.SealLocation(channel, batch.Id, codec.Layout));
        if (File.Exists(target))
        {
            await VerifySameFileAsync(target, bytes, ct).ConfigureAwait(false);
            return;
        }

        string temp = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await file.WriteAsync(bytes, ct).ConfigureAwait(false);
                await file.FlushAsync(ct).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            try
            {
                File.Move(temp, target);
            }
            catch (IOException) when (File.Exists(target))
            {
                await VerifySameFileAsync(target, bytes, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private string? GetChannelDirectory(string channel, bool create, CloudPayloadCodec codec)
        => GetDirectory(CloudBatchFiles.DirectoryParts(channel, codec.Layout), create);

    public async Task<IReadOnlyDictionary<string, byte[]>> ReadMetadataAsync(string family, CancellationToken ct)
    {
        await CheckAsync(ct).ConfigureAwait(false);
        var codec = Codec;
        var directory = GetDirectory(CloudMetadataFiles.DirectoryParts(family, codec.Layout), create: false);
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        if (directory is null)
        {
            return result;
        }
        foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
        {
            ct.ThrowIfCancellationRequested();
            if (CloudMetadataFiles.TryReadKey(Path.GetFileName(path), out var key))
            {
                result.Add(key, codec.Open(await ReadBatchFileAsync(path, ct).ConfigureAwait(false),
                    CloudMetadataFiles.SealLocation(family, key, codec.Layout)));
            }
        }
        return result;
    }

    public async Task WriteMetadataAsync(string family, string key, byte[] bytes, CancellationToken ct)
    {
        CloudBatchFiles.CheckPayloadSize(bytes.Length);
        await CheckAsync(ct).ConfigureAwait(false);
        var codec = Codec;
        string name = CloudMetadataFiles.Name(key);
        bytes = codec.Seal(bytes, CloudMetadataFiles.SealLocation(family, key, codec.Layout));
        string directory = GetDirectory(CloudMetadataFiles.DirectoryParts(family, codec.Layout), create: true)!;
        string target = Path.Combine(directory, name);
        if (new FileInfo(target).LinkTarget is not null)
        {
            throw new IOException("同期補助データにリンクを使えません。");
        }
        if (File.Exists(target) && (await ReadBatchFileAsync(target, ct).ConfigureAwait(false)).AsSpan().SequenceEqual(bytes))
        {
            return;
        }
        ct.ThrowIfCancellationRequested();
        AtomicFile.Write(target, stream => stream.Write(bytes));
    }

    public async Task<byte[]?> ReadFormatAsync(CancellationToken ct)
    {
        await CheckAsync(ct).ConfigureAwait(false);
        string? directory = GetDirectory(["imesync"], create: false);
        string target = Path.Combine(directory ?? root, CloudFormat.FileName);
        return directory is not null && File.Exists(target) ? await ReadBatchFileAsync(target, ct).ConfigureAwait(false) : null;
    }

    public async Task WriteFormatAsync(byte[] bytes, byte[]? expected, CancellationToken ct)
    {
        var current = await ReadFormatAsync(ct).ConfigureAwait(false);
        if (current is not null && current.AsSpan().SequenceEqual(bytes))
        {
            return;
        }
        if (expected is null ? current is not null : current is null || !current.AsSpan().SequenceEqual(expected))
        {
            throw new IOException("同期先の形式情報が別のPCで変更されました。もう一度お試しください。");
        }
        string target = Path.Combine(GetDirectory(["imesync"], create: true)!, CloudFormat.FileName);
        if (new FileInfo(target).LinkTarget is not null)
        {
            throw new IOException("同期先の形式情報にリンクを使えません。");
        }
        AtomicFile.Write(target, stream => stream.Write(bytes), replaceExisting: current is not null, overwrite: current is not null);
    }

    public async Task<bool> HasDataAsync(string layout, CancellationToken ct)
    {
        await CheckAsync(ct).ConfigureAwait(false);
        string[][] places = [["imesync", layout], ["imesync", "meta", layout]];
        return places.Any(parts => GetDirectory(parts, create: false) is { } directory &&
            Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.AllDirectories).Any());
    }

    private string? GetDirectory(string[] parts, bool create)
    {
        string current = root;
        foreach (string part in parts)
        {
            current = Path.Combine(current, part);
            CheckDirectoryLink(current);
            if (create)
            {
                Directory.CreateDirectory(current);
                CheckDirectoryLink(current);
            }
            else if (!Directory.Exists(current))
            {
                if (File.Exists(current))
                {
                    throw new IOException("同期フォルダーの場所に同名のファイルがあります。");
                }
                return null;
            }
        }
        return current;
    }

    private static void CheckDirectoryLink(string path)
    {
        if (new DirectoryInfo(path).LinkTarget is not null)
        {
            throw new IOException("同期フォルダーにリンク先を経由しないパスを指定してください。");
        }
    }

    private static async Task VerifySameFileAsync(string path, byte[] expected, CancellationToken ct)
    {
        var current = await ReadBatchFileAsync(path, ct).ConfigureAwait(false);
        if (!current.AsSpan().SequenceEqual(expected))
        {
            throw new InvalidDataException("同期先に同じ識別子で異なる内容のファイルがあります。");
        }
    }

    private static async Task<byte[]> ReadBatchFileAsync(string path, CancellationToken ct)
    {
        if (new FileInfo(path).LinkTarget is not null)
        {
            throw new IOException("同期ファイルが別の場所を指すリンクです。");
        }
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        long length = stream.Length;
        CloudBatchFiles.CheckSize(length);
        var bytes = new byte[(int)length];
        await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        if (stream.Length != length)
        {
            throw new IOException("読み取り中に同期ファイルが変わりました。");
        }
        return bytes;
    }
}
