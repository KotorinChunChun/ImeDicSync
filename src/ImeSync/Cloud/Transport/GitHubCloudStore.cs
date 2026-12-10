using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ImeSync;

internal sealed class GitHubCloudStore : ICloudStore, ICloudMetadataStore, ICloudFormatStore
{
    private const string ApiVersion = "2026-03-10";
    private const int MaxTreeResponse = 8_000_000;
    private const int MaxMetadataResponse = 2_000_000;
    private const int MaxBlobResponse = 1_600_000;
    private static readonly Uri Api = new("https://api.github.com/");
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    private static readonly HttpClient SharedClient = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = RequestTimeout };

    private readonly HttpClient client;
    private readonly string repository;
    private readonly string branch;
    private readonly string token;
    private readonly ConcurrentDictionary<string, TreeEntry[]> trees = new(StringComparer.Ordinal);

    public CloudPayloadCodec Codec { get; set; } = CloudPayloadCodec.Plain;

    internal GitHubCloudStore(CloudConnection connection, string token, HttpMessageHandler? handler = null)
    {
        if (!GitHubLocation.TrySplitRepository(connection.Location, out string owner, out string name))
        {
            throw new ArgumentException("GitHubのリポジトリは所有者/リポジトリ名で指定してください。");
        }
        if (!GitHubLocation.IsBranchName(connection.Branch))
        {
            throw new ArgumentException("GitHubのブランチ名を確認してください。");
        }
        if (token.Length is 0 or > 1280 ||
            !Regex.IsMatch(token, @"\A[A-Za-z0-9._~-]+\z", RegexOptions.CultureInvariant))
        {
            throw new ArgumentException("GitHubトークンを確認してください。");
        }

        repository = $"repos/{owner}/{name}";
        branch = connection.Branch;
        this.token = token;
        client = handler is null ? SharedClient : new HttpClient(handler, disposeHandler: false) { Timeout = RequestTimeout };
    }

    public async Task CheckAsync(CancellationToken ct)
    {
        await RequirePrivateRepositoryAsync(ct).ConfigureAwait(false);
        _ = await ReadRootTreeShaAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<CloudBatch>> PullAsync(string channel, IReadOnlySet<Guid> known, CancellationToken ct)
    {
        var codec = Codec;
        string[] path = CloudBatchFiles.DirectoryParts(channel, codec.Layout);
        await RequirePrivateRepositoryAsync(ct).ConfigureAwait(false);
        string? sha = await FindTreeAsync(path, "GitHubの同期先に同名のファイルがあります。", ct).ConfigureAwait(false);
        if (sha is null)
        {
            return [];
        }

        var result = new List<CloudBatch>();
        foreach (var entry in await ReadTreeAsync(sha, ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            if (!CloudBatchFiles.TryGetId(entry.Path, out var id) || known.Contains(id))
            {
                continue;
            }
            if (entry.Type != "blob" || entry.Mode is not ("100644" or "100755"))
            {
                throw new InvalidDataException("GitHubの同期履歴に通常のファイル以外が含まれています。");
            }
            CloudBatchFiles.CheckSize(entry.Size ?? 0);

            // Read by blob SHA so a different device's new commit cannot change the
            // contents between listing the immutable tree and downloading a file.
            using var blob = await GetJsonAsync($"{repository}/git/blobs/{entry.Sha}", MaxBlobResponse, ct).ConfigureAwait(false);
            result.Add(CloudBatchFiles.Decode(
                codec.Open(DecodeContent(blob.RootElement), CloudBatchFiles.SealLocation(channel, id, codec.Layout)), id));
        }
        return result;
    }

    public async Task PushAsync(string channel, CloudBatch batch, CancellationToken ct)
    {
        var codec = Codec;
        string path = string.Join("/", CloudBatchFiles.DirectoryParts(channel, codec.Layout)) + "/" + CloudBatchFiles.Name(batch.Id);
        byte[] bytes = codec.Seal(CloudBatchFiles.Encode(batch), CloudBatchFiles.SealLocation(channel, batch.Id, codec.Layout));
        await RequirePrivateRepositoryAsync(ct).ConfigureAwait(false);

        string target = $"{repository}/contents/{path}";
        using var request = Request(HttpMethod.Put, target);
        request.Content = JsonContent.Create(new
        {
            message = "ImeDicSync dictionary update",
            content = Convert.ToBase64String(bytes),
            branch
        });

        HttpStatusCode status;
        using (var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
        {
            if (response.IsSuccessStatusCode)
            {
                return;
            }
            status = response.StatusCode;
            if (status is not (HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity))
            {
                ThrowStatus(response);
            }
        }

        // Omit "sha" from PUT. GitHub then requires the path to be new. An existing
        // file with identical bytes confirms a retry after an unknown commit result.
        using var verification = await GetExistingFileAsync(target, ct).ConfigureAwait(false);
        if (verification is null)
        {
            throw new IOException(status == HttpStatusCode.Conflict
                ? "別の端末の書き込みと重なりました。同期を再試行します。"
                : "GitHubへ書き込めません。トークンの権限とブランチの保護設定を確認してください。");
        }
        if (!DecodeContent(verification.RootElement).AsSpan().SequenceEqual(bytes))
        {
            throw new InvalidDataException("GitHubに同じ識別子で異なる内容の同期ファイルがあります。");
        }
    }

    public async Task<IReadOnlyDictionary<string, byte[]>> ReadMetadataAsync(string family, CancellationToken ct)
    {
        var codec = Codec;
        string[] parts = CloudMetadataFiles.DirectoryParts(family, codec.Layout);
        await RequirePrivateRepositoryAsync(ct).ConfigureAwait(false);
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        string? sha = await FindTreeAsync(parts, "GitHubの同期補助データの場所に同名のファイルがあります。", ct).ConfigureAwait(false);
        if (sha is null)
        {
            return result;
        }
        foreach (var entry in await ReadTreeAsync(sha, ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            if (!CloudMetadataFiles.TryReadKey(entry.Path, out string key))
            {
                continue;
            }
            if (entry.Type != "blob" || entry.Mode is not ("100644" or "100755"))
            {
                throw new InvalidDataException("GitHubの同期補助データに通常ファイル以外が含まれています。");
            }
            CloudBatchFiles.CheckSize(entry.Size ?? 0);
            using var blob = await GetJsonAsync($"{repository}/git/blobs/{entry.Sha}", MaxBlobResponse, ct).ConfigureAwait(false);
            byte[] bytes = DecodeContent(blob.RootElement);
            CloudBatchFiles.CheckSize(bytes.Length);
            result.Add(key, codec.Open(bytes, CloudMetadataFiles.SealLocation(family, key, codec.Layout)));
        }
        return result;
    }

    public async Task WriteMetadataAsync(string family, string key, byte[] bytes, CancellationToken ct)
    {
        CloudBatchFiles.CheckPayloadSize(bytes.Length);
        var codec = Codec;
        bytes = codec.Seal(bytes, CloudMetadataFiles.SealLocation(family, key, codec.Layout));
        string path = string.Join("/", CloudMetadataFiles.DirectoryParts(family, codec.Layout)) + "/" + CloudMetadataFiles.Name(key);
        await RequirePrivateRepositoryAsync(ct).ConfigureAwait(false);
        await PutFileAsync($"{repository}/contents/{path}", bytes, null, "ImeDicSync status update", ct).ConfigureAwait(false);
    }

    public async Task<byte[]?> ReadFormatAsync(CancellationToken ct)
    {
        await RequirePrivateRepositoryAsync(ct).ConfigureAwait(false);
        string? sha = await FindTreeAsync(["imesync"], "GitHubの同期先に同名のファイルがあります。", ct).ConfigureAwait(false);
        var entry = sha is null ? null
            : (await ReadTreeAsync(sha, ct).ConfigureAwait(false)).SingleOrDefault(item => item.Path == CloudFormat.FileName);
        if (entry is null)
        {
            return null;
        }
        if (entry.Type != "blob" || entry.Mode is not ("100644" or "100755"))
        {
            throw new InvalidDataException("GitHubの同期先の形式情報が通常のファイルではありません。");
        }
        CloudBatchFiles.CheckSize(entry.Size ?? 0);
        using var blob = await GetJsonAsync($"{repository}/git/blobs/{entry.Sha}", MaxBlobResponse, ct).ConfigureAwait(false);
        return DecodeContent(blob.RootElement);
    }

    public async Task WriteFormatAsync(byte[] bytes, byte[]? expected, CancellationToken ct)
    {
        await RequirePrivateRepositoryAsync(ct).ConfigureAwait(false);
        await PutFileAsync($"{repository}/contents/imesync/{CloudFormat.FileName}", bytes, expected ?? [],
            "ImeDicSync format update", ct).ConfigureAwait(false);
    }

    public async Task<bool> HasDataAsync(string layout, CancellationToken ct)
    {
        await RequirePrivateRepositoryAsync(ct).ConfigureAwait(false);
        foreach (var parts in new[] { new[] { "imesync", layout }, new[] { "imesync", "meta", layout } })
        {
            string? sha = await FindTreeAsync(parts, "GitHubの同期先に同名のファイルがあります。", ct).ConfigureAwait(false);
            if (sha is not null && (await ReadTreeAsync(sha, ct).ConfigureAwait(false)).Length > 0)
            {
                return true;
            }
        }
        return false;
    }

    private async Task<string?> FindTreeAsync(string[] parts, string conflictMessage, CancellationToken ct)
    {
        string sha = await ReadRootTreeShaAsync(ct).ConfigureAwait(false);
        foreach (string part in parts)
        {
            var entry = (await ReadTreeAsync(sha, ct).ConfigureAwait(false)).SingleOrDefault(item => item.Path == part);
            if (entry is null)
            {
                return null;
            }
            if (entry.Type != "tree")
            {
                throw new InvalidDataException(conflictMessage);
            }
            sha = entry.Sha;
        }
        return sha;
    }

    /// <summary>
    /// Creates or updates a small file. <paramref name="expected"/>: null updates whatever is there,
    /// an empty array requires the file to be absent, otherwise the current bytes must match.
    /// </summary>
    private async Task PutFileAsync(string target, byte[] bytes, byte[]? expected, string message, CancellationToken ct)
    {
        using var existing = await GetExistingFileAsync(target, ct).ConfigureAwait(false);
        var payload = new Dictionary<string, string>
        {
            ["message"] = message,
            ["content"] = Convert.ToBase64String(bytes),
            ["branch"] = branch
        };
        if (existing is not null)
        {
            var current = DecodeContent(existing.RootElement);
            if (current.AsSpan().SequenceEqual(bytes))
            {
                return;
            }
            if (expected is not null && !current.AsSpan().SequenceEqual(expected))
            {
                throw new IOException("同期先の形式情報が別のPCで変更されました。もう一度お試しください。");
            }
            payload["sha"] = ReadSha(existing.RootElement);
        }
        else if (expected is { Length: > 0 })
        {
            throw new IOException("同期先の形式情報が別のPCで変更されました。もう一度お試しください。");
        }

        using var request = Request(HttpMethod.Put, target);
        request.Content = JsonContent.Create(payload);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity)
        {
            using var verified = await GetExistingFileAsync(target, ct).ConfigureAwait(false);
            if (verified is not null && DecodeContent(verified.RootElement).AsSpan().SequenceEqual(bytes))
            {
                return;
            }
        }
        ThrowStatus(response);
    }

    private async Task RequirePrivateRepositoryAsync(CancellationToken ct)
    {
        using var metadata = await GetJsonAsync(repository, MaxMetadataResponse, ct).ConfigureAwait(false);
        var info = metadata.RootElement;
        if (!info.TryGetProperty("private", out var isPrivate) || isPrivate.ValueKind != JsonValueKind.True ||
            !info.TryGetProperty("visibility", out var visibility) || visibility.GetString() != "private")
        {
            throw new InvalidOperationException("GitHubの同期先には非公開リポジトリを指定してください。");
        }
        if ((info.TryGetProperty("archived", out var archived) && archived.ValueKind == JsonValueKind.True) ||
            (info.TryGetProperty("disabled", out var disabled) && disabled.ValueKind == JsonValueKind.True))
        {
            throw new InvalidOperationException("GitHubの同期先を書き込み可能な状態にしてください。");
        }
    }

    private async Task<string> ReadRootTreeShaAsync(CancellationToken ct)
    {
        using var request = Request(HttpMethod.Get, $"{repository}/branches/{Uri.EscapeDataString(branch)}");
        using var document = await ReadJsonAsync(request, MaxMetadataResponse, ct, branchLookup: true).ConfigureAwait(false);
        return ReadSha(document.RootElement.GetProperty("commit").GetProperty("commit").GetProperty("tree"));
    }

    private async Task<TreeEntry[]> ReadTreeAsync(string sha, CancellationToken ct)
    {
        if (trees.TryGetValue(sha, out var cached))
        {
            return cached;
        }

        using var json = await GetJsonAsync($"{repository}/git/trees/{sha}", MaxTreeResponse, ct).ConfigureAwait(false);
        if (json.RootElement.GetProperty("truncated").ValueKind != JsonValueKind.False)
        {
            throw new InvalidDataException("GitHubから同期ファイル一覧を完全に取得できませんでした。");
        }
        var result = json.RootElement.GetProperty("tree").EnumerateArray()
            .Select(item => new TreeEntry(
                item.GetProperty("path").GetString() ?? "",
                item.GetProperty("type").GetString() ?? "",
                item.GetProperty("mode").GetString() ?? "",
                ReadSha(item),
                item.TryGetProperty("size", out var size) && size.ValueKind == JsonValueKind.Number &&
                size.TryGetInt64(out long length) ? length : null))
            .ToArray();
        if (trees.Count >= 64)
        {
            trees.Clear();
        }
        trees.TryAdd(sha, result);
        return result;
    }

    private Task<JsonDocument> GetJsonAsync(string relativePath, int limit, CancellationToken ct) =>
        ReadOwnedRequestAsync(Request(HttpMethod.Get, relativePath), limit, ct);

    private async Task<JsonDocument> ReadOwnedRequestAsync(HttpRequestMessage request, int limit, CancellationToken ct)
    {
        using (request)
        {
            return await ReadJsonAsync(request, limit, ct).ConfigureAwait(false);
        }
    }

    private async Task<JsonDocument> ReadJsonAsync(HttpRequestMessage request, int limit, CancellationToken ct, bool branchLookup = false)
    {
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (branchLookup && response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Conflict)
        {
            throw new InvalidOperationException(
                "GitHubのブランチを読み込めません。空のリポジトリを使う場合はREADMEなどで初期コミットを作成してください。");
        }
        ThrowStatus(response);
        return await ReadResponseAsync(response, limit, ct).ConfigureAwait(false);
    }

    private async Task<JsonDocument?> GetExistingFileAsync(string target, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Get, $"{target}?ref={Uri.EscapeDataString(branch)}");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        ThrowStatus(response);
        return await ReadResponseAsync(response, MaxBlobResponse, ct).ConfigureAwait(false);
    }

    private static async Task<JsonDocument> ReadResponseAsync(HttpResponseMessage response, int limit, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RequestTimeout);
        if (response.Content.Headers.ContentLength > limit)
        {
            throw new InvalidDataException("GitHubの同期応答が対応サイズを超えています。");
        }
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using var payload = new MemoryStream();
        var buffer = new byte[65536];
        int count;
        while ((count = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) != 0)
        {
            if (payload.Length + count > limit)
            {
                throw new InvalidDataException("GitHubの同期応答が対応サイズを超えています。");
            }
            payload.Write(buffer, 0, count);
        }
        payload.Position = 0;
        try
        {
            return JsonDocument.Parse(payload);
        }
        catch (JsonException)
        {
            throw new InvalidDataException("GitHubからの同期応答を読み取れません。");
        }
    }

    private HttpRequestMessage Request(HttpMethod method, string path)
    {
        var message = new HttpRequestMessage(method, new Uri(Api, path));
        message.Headers.Accept.ParseAdd("application/vnd.github+json");
        message.Headers.UserAgent.ParseAdd($"{AppInfo.Name}/{AppInfo.Version}");
        message.Headers.Add("X-GitHub-Api-Version", ApiVersion);
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return message;
    }

    private static string ReadSha(JsonElement item)
    {
        string value = item.GetProperty("sha").GetString() ?? "";
        if (value.Length != 40 || !value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f'))
        {
            throw new InvalidDataException("GitHubのオブジェクト識別子が無効です。");
        }
        return value;
    }

    private static byte[] DecodeContent(JsonElement item)
    {
        if (item.GetProperty("encoding").GetString() != "base64")
        {
            throw new InvalidDataException("GitHubの同期ファイルを読み取れません。");
        }
        try
        {
            byte[] bytes = Convert.FromBase64String(item.GetProperty("content").GetString() ?? "");
            CloudBatchFiles.CheckSize(bytes.Length);
            return bytes;
        }
        catch (FormatException)
        {
            throw new InvalidDataException("GitHubの同期ファイルを読み取れません。");
        }
    }

    private static void ThrowStatus(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }
        var status = response.StatusCode;
        throw new HttpRequestException(status switch
        {
            HttpStatusCode.Unauthorized => "GitHubトークンの有効期限と設定を確認してください。",
            HttpStatusCode.TooManyRequests => "GitHubへのアクセスを一時的に制限されました。時間をおいて再試行してください。",
            HttpStatusCode.Forbidden when response.Headers.RetryAfter is not null ||
                (response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) && remaining.Contains("0")) =>
                "GitHubへのアクセスを一時的に制限されました。時間をおいて再試行してください。",
            HttpStatusCode.Forbidden => "GitHubトークンに同期先のContentsの読み書き権限が必要です。",
            HttpStatusCode.NotFound => "GitHubの同期先が見つかりません。リポジトリ、ブランチ、トークンの権限を確認してください。",
            _ when (int)status is >= 300 and < 400 =>
                "GitHubの同期先が移動しました。新しいリポジトリをアプリで設定してください。",
            _ => $"GitHubの同期に失敗しました（HTTP {(int)status}）。"
        }, null, status);
    }

    private sealed record TreeEntry(string Path, string Type, string Mode, string Sha, long? Size);
}
