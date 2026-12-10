using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace ImeSync;

/// <summary>Offline checks for the GitHub transport. No request leaves the process.</summary>
internal static class GitHubChecks
{
    private const string Token = "offline-check-token";

    public static async Task RunAsync()
    {
        Require(GitHubLocation.NormalizeRepository(" https://github.com/owner-1/dict.repo/ ") == "owner-1/dict.repo" &&
            GitHubLocation.NormalizeBranch(" ") == "main" &&
            GitHubLocation.NormalizeBranch("release/v1") == "release/v1",
            "GitHubの所有者/リポジトリ名とブランチを正規化できません。");
        foreach (string location in new[] { "-owner/repo", "owner/..", "owner/repo/extra", "https://example.com/owner/repo", "owner/re po" })
        {
            Throws<ArgumentException>(() => GitHubLocation.NormalizeRepository(location), $"不正なリポジトリ {location} を受け付けました。");
        }
        foreach (string branch in new[] { "-x", ".hidden", "a..b", "a/.b", "topic.lock", "a//b", "trailing." })
        {
            Throws<ArgumentException>(() => GitHubLocation.NormalizeBranch(branch), $"不正なブランチ {branch} を受け付けました。");
        }
        Console.WriteLine("成功　GitHubの所有者/リポジトリ名とブランチの検証");

        var publicRepository = new FakeGitHub("""{"private":false,"visibility":"public"}""");
        await ThrowsAsync<InvalidOperationException>(() => Store(publicRepository).CheckAsync(CancellationToken.None),
            "公開リポジトリを同期先として受け付けました。");
        Require(publicRepository.Requests.All(request =>
                request.Host == "api.github.com" && request.Scheme == "https" && request.Authorization == $"Bearer {Token}" &&
                request.UserAgent.StartsWith($"{AppInfo.Name}/{AppInfo.Version}", StringComparison.Ordinal)),
            "GitHub以外の宛先、または想定外の認証ヘッダーで送信しました。");
        Console.WriteLine("成功　公開リポジトリを拒否し、トークンはGitHub APIにだけ送信");

        var moved = new FakeGitHub(null, HttpStatusCode.MovedPermanently);
        var error = await ThrowsAsync<HttpRequestException>(() => Store(moved).CheckAsync(CancellationToken.None),
            "移動したリポジトリの転送先へ接続しました。");
        Require(moved.Requests.Count == 1 && !error.Message.Contains(Token, StringComparison.Ordinal),
            "転送応答に追従したか、エラーにトークンが含まれています。");
        Console.WriteLine("成功　転送応答に追従せず、エラーにトークンを含めない");

        Throws<ArgumentException>(() => new GitHubCloudStore(
                new CloudConnection("id", CloudBackend.GitHub, "owner/repo", "main"), "bad token\r\nX-Injected: 1", new FakeGitHub(null)),
            "改行を含むトークンを受け付けました。");
        Console.WriteLine("成功　ヘッダーに使えない文字を含むトークンを拒否");

        await CheckMetadataAsync();
    }

    private static async Task CheckMetadataAsync()
    {
        var handler = new MetadataGitHub();
        ICloudMetadataStore store = new GitHubCloudStore(
            new CloudConnection("id", CloudBackend.GitHub, "owner/repo", "main"), Token, handler);
        await store.WriteMetadataAsync("receipts", handler.Key, [1, 2], CancellationToken.None);
        await store.WriteMetadataAsync("receipts", handler.Key, [1, 2], CancellationToken.None);
        await store.WriteMetadataAsync("receipts", handler.Key, [3, 4], CancellationToken.None);
        var saved = await store.ReadMetadataAsync("receipts", CancellationToken.None);
        Require(handler.Writes == 2 && saved.TryGetValue(handler.Key, out var bytes) &&
            bytes.AsSpan().SequenceEqual(new byte[] { 3, 4 }),
            "GitHubの補助ファイルに同じ内容を重複保存したか、書き戻した結果が異なります。");
        Console.WriteLine("成功　非公開GitHub向けに確認記録を保存・更新・読み戻し、同じ記録の書き込みを省略");
    }

    private static GitHubCloudStore Store(FakeGitHub handler) =>
        new(new CloudConnection("id", CloudBackend.GitHub, "owner/repo", "main"), Token, handler);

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

    private static async Task<T> ThrowsAsync<T>(Func<Task> action, string message) where T : Exception
    {
        try
        {
            await action();
        }
        catch (T error)
        {
            return error;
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

    private sealed record SeenRequest(string Scheme, string Host, string? Authorization, string UserAgent);

    private sealed class FakeGitHub(string? body, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public List<SeenRequest> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new(request.RequestUri!.Scheme, request.RequestUri.Host,
                request.Headers.Authorization?.ToString(), request.Headers.UserAgent.ToString()));
            var response = new HttpResponseMessage(status);
            if (status is HttpStatusCode.MovedPermanently)
            {
                response.Headers.Location = new Uri("https://attacker.invalid/repos/owner/repo");
            }
            if (body is not null)
            {
                response.Content = new StringContent(body, Encoding.UTF8, "application/json");
            }
            return Task.FromResult(response);
        }
    }

    private sealed class MetadataGitHub : HttpMessageHandler
    {
        private readonly string[] trees = Enumerable.Range(1, 5).Select(value => new string((char)('0' + value), 40)).ToArray();
        private const string Repository = "/repos/owner/repo";
        private byte[]? contents;
        public string Key { get; } = new('a', 32);
        public int Writes { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath;
            var names = new[] { "imesync", "meta", "v1", "receipts", Key + ".json" };
            if (path == Repository)
            {
                return Json("""{"private":true,"visibility":"private"}""");
            }
            if (path == Repository + "/branches/main")
            {
                return Json(JsonSerializer.Serialize(new { commit = new { commit = new { tree = new { sha = trees[0] } } } }));
            }
            int index = Array.FindIndex(trees, sha => path == Repository + "/git/trees/" + sha);
            if (index >= 0)
            {
                bool last = index == trees.Length - 1;
                var entry = new { path = names[index], mode = last ? "100644" : "040000",
                    type = last ? "blob" : "tree", sha = last ? new string('9', 40) : trees[index + 1],
                    size = last ? contents?.Length : null };
                return Json(JsonSerializer.Serialize(new { truncated = false, tree = new[] { entry } }));
            }
            if (path.StartsWith(Repository + "/git/blobs/", StringComparison.Ordinal) ||
                path == Repository + "/contents/imesync/meta/v1/receipts/" + Key + ".json")
            {
                if (request.Method == HttpMethod.Put)
                {
                    using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                    var data = payload.RootElement;
                    Require(data.GetProperty("branch").GetString() == "main" &&
                        data.TryGetProperty("sha", out var revision) == (contents is not null) &&
                        (contents is null || revision.GetString() == new string('9', 40)),
                        "GitHubの補助ファイル更新に現在のSHAを指定しませんでした。");
                    contents = Convert.FromBase64String(data.GetProperty("content").GetString()!);
                    Writes++;
                    return Json("{}");
                }
                return contents is null ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : Json(JsonSerializer.Serialize(new
                    {
                        sha = new string('9', 40), encoding = "base64", content = Convert.ToBase64String(contents)
                    }));
            }
            throw new InvalidOperationException($"GitHubの予期しないURL {path}");
        }

        private static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(content, Encoding.UTF8, "application/json")
        };
    }
}
