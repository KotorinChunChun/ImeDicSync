using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ImeSync;

/// <summary>
/// An in-memory private GitHub repository for offline checks. It answers the REST calls
/// GitHubCloudStore makes: repository, branch, trees, blobs and the contents API.
/// </summary>
internal sealed class RepositoryGitHub : HttpMessageHandler
{
    private const string Repository = "/repos/owner/repo";
    private readonly object gate = new();
    private readonly Dictionary<string, string> treePaths = new(StringComparer.Ordinal);

    public Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string path = request.RequestUri!.AbsolutePath;
        if (request.RequestUri.Host != "api.github.com")
        {
            throw new InvalidOperationException("GitHub API以外へ送信しました。");
        }
        string? body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (gate)
        {
            if (path == Repository)
            {
                return Json(new { @private = true, visibility = "private" });
            }
            if (path == Repository + "/branches/main")
            {
                return Json(new { commit = new { commit = new { tree = new { sha = TreeSha("") } } } });
            }
            if (path.StartsWith(Repository + "/git/trees/", StringComparison.Ordinal))
            {
                string directory = treePaths[path[(Repository.Length + "/git/trees/".Length)..]];
                return Json(new { truncated = false, tree = Children(directory) });
            }
            if (path.StartsWith(Repository + "/git/blobs/", StringComparison.Ordinal))
            {
                string sha = path[(Repository.Length + "/git/blobs/".Length)..];
                var file = Files.Values.First(bytes => BlobSha(bytes) == sha);
                return Json(new { encoding = "base64", content = Convert.ToBase64String(file) });
            }
            if (path.StartsWith(Repository + "/contents/", StringComparison.Ordinal))
            {
                string file = Uri.UnescapeDataString(path[(Repository.Length + "/contents/".Length)..]);
                return request.Method == HttpMethod.Put ? Put(file, body!) : Get(file);
            }
        }
        throw new InvalidOperationException($"GitHubの予期しないURL {path}");
    }

    private HttpResponseMessage Get(string file) => Files.TryGetValue(file, out var bytes)
        ? Json(new { sha = BlobSha(bytes), encoding = "base64", content = Convert.ToBase64String(bytes) })
        : new HttpResponseMessage(HttpStatusCode.NotFound);

    private HttpResponseMessage Put(string file, string body)
    {
        using var payload = JsonDocument.Parse(body);
        var data = payload.RootElement;
        if (data.GetProperty("branch").GetString() != "main")
        {
            throw new InvalidOperationException("GitHubへの書き込みでブランチを指定しませんでした。");
        }
        string? sha = data.TryGetProperty("sha", out var revision) ? revision.GetString() : null;
        if (Files.TryGetValue(file, out var current) ? sha is null : sha is not null)
        {
            return new HttpResponseMessage(HttpStatusCode.UnprocessableEntity);
        }
        if (current is not null && sha != BlobSha(current))
        {
            return new HttpResponseMessage(HttpStatusCode.Conflict);
        }
        Files[file] = Convert.FromBase64String(data.GetProperty("content").GetString()!);
        return Json(new { });
    }

    private object[] Children(string directory)
    {
        string prefix = directory.Length == 0 ? "" : directory + "/";
        return Files.Keys.Where(file => file.StartsWith(prefix, StringComparison.Ordinal))
            .Select(file => file[prefix.Length..].Split('/')[0]).Distinct().Order(StringComparer.Ordinal)
            .Select(name =>
            {
                string full = prefix + name;
                return Files.TryGetValue(full, out var bytes)
                    ? (object)new { path = name, mode = "100644", type = "blob", sha = BlobSha(bytes), size = bytes.Length }
                    : new { path = name, mode = "040000", type = "tree", sha = TreeSha(full) };
            }).ToArray();
    }

    private string TreeSha(string directory)
    {
        string prefix = directory.Length == 0 ? "" : directory + "/";
        var content = string.Join("\n", Files.Where(file => file.Key.StartsWith(prefix, StringComparison.Ordinal))
            .OrderBy(file => file.Key, StringComparer.Ordinal).Select(file => file.Key + ":" + BlobSha(file.Value)));
        string sha = Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes("tree " + directory + "\n" + content)));
        treePaths[sha] = directory;
        return sha;
    }

    private static string BlobSha(byte[] bytes) => Convert.ToHexStringLower(SHA1.HashData(bytes));

    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
    };
}
