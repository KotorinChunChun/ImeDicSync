using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ImeSync;

internal sealed record GitHubRepositoryChoice(string Location, string DefaultBranch);

internal sealed class GitHubRepositoryCatalog(HttpMessageHandler? handler = null)
{
    internal const string DefaultRepositoryName = "ImeDictionary";

    private const string ApiVersion = "2026-03-10";
    private const int PageSize = 100;
    private static readonly Uri Api = new("https://api.github.com/");
    private static readonly HttpClient SharedClient = ConfigureClient(new(new HttpClientHandler { AllowAutoRedirect = false }));
    private readonly HttpClient client = handler is null ? SharedClient : ConfigureClient(new(handler, disposeHandler: false));

    public async Task<IReadOnlyList<GitHubRepositoryChoice>> ListAsync(string accessToken, CancellationToken ct)
    {
        var repositories = new Dictionary<string, GitHubRepositoryChoice>(StringComparer.OrdinalIgnoreCase);
        await foreach (var installation in ReadPagesAsync("user/installations", "installations", accessToken, ct).ConfigureAwait(false))
        {
            if (!installation.TryGetProperty("id", out var id) || id.ValueKind is not JsonValueKind.Number ||
                !id.TryGetInt64(out long installationId) || installationId <= 0 ||
                Text(installation, "suspended_at") is not null ||
                !installation.TryGetProperty("permissions", out var permissions) || Text(permissions, "contents") != "write")
            {
                continue;
            }

            string path = FormattableString.Invariant($"user/installations/{installationId}/repositories");
            await foreach (var repository in ReadPagesAsync(path, "repositories", accessToken, ct).ConfigureAwait(false))
            {
                // GitHub App tokens can write only where both the installation and the user allow it.
                if (repository.TryGetProperty("permissions", out var access) && Flag(access, "push") &&
                    ReadPrivateRepository(repository) is { } choice)
                {
                    repositories[choice.Location] = choice;
                }
            }
        }

        return repositories.Values.OrderBy(item => item.Location, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public async Task<GitHubRepositoryChoice> CreateAsync(string accessToken, string? name, CancellationToken ct)
    {
        string requestedName = string.IsNullOrWhiteSpace(name) ? DefaultRepositoryName : name.Trim();
        if (!GitHubLocation.TrySplitRepository($"owner/{requestedName}", out _, out _))
        {
            throw new ArgumentException("リポジトリ名には半角英数字、ハイフン、アンダースコア、ピリオドを使用してください。");
        }

        using var request = CreateRequest(HttpMethod.Post, "user/repos", accessToken);
        request.Content = JsonContent.Create(new { name = requestedName, @private = true, auto_init = true });
        using var result = await SendAsync(request, ct).ConfigureAwait(false);
        return ReadPrivateRepository(result.RootElement)
            ?? throw new InvalidOperationException("作成後のリポジトリを同期に使えるか確認できませんでした。GitHubで公開範囲と既定ブランチを確認してください。");
    }

    private async IAsyncEnumerable<JsonElement> ReadPagesAsync(string path, string key, string accessToken,
        [EnumeratorCancellation] CancellationToken ct)
    {
        long read = 0;
        for (int page = 1; ; page++)
        {
            string parameters = FormattableString.Invariant($"{path}?per_page={PageSize}&page={page}");
            using var request = CreateRequest(HttpMethod.Get, parameters, accessToken);
            using var result = await SendAsync(request, ct).ConfigureAwait(false);
            var root = result.RootElement;
            if (root.ValueKind is not JsonValueKind.Object ||
                !root.TryGetProperty(key, out var items) || items.ValueKind is not JsonValueKind.Array ||
                !root.TryGetProperty("total_count", out var totalCount) || totalCount.ValueKind is not JsonValueKind.Number ||
                !totalCount.TryGetInt64(out long total) || total < 0)
            {
                throw new InvalidDataException("GitHubのリポジトリ一覧を読み取れませんでした。");
            }
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind is not JsonValueKind.Object)
                {
                    throw new InvalidDataException("GitHubのリポジトリ一覧を読み取れませんでした。");
                }
                yield return item;
            }
            int received = items.GetArrayLength();
            read += received;
            if (received == 0 || read >= total)
            {
                yield break;
            }
        }
    }

    private static GitHubRepositoryChoice? ReadPrivateRepository(JsonElement item)
    {
        string? location = Text(item, "full_name");
        string? branch = Text(item, "default_branch");
        if (location is null || branch is null ||
            !GitHubLocation.TrySplitRepository(location, out _, out _) || !GitHubLocation.IsBranchName(branch) ||
            !Flag(item, "private") || Text(item, "visibility") != "private" || Flag(item, "archived") || Flag(item, "disabled"))
        {
            return null;
        }
        return new GitHubRepositoryChoice(location, branch);
    }

    private static string? Text(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool Flag(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;

    private async Task<JsonDocument> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                bool creating = request.Method == HttpMethod.Post;
                string message = response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized => "GitHubの認証が切れています。サインインし直してください。",
                    HttpStatusCode.TooManyRequests => "GitHubの利用上限に達しました。しばらく待ってから再試行してください。",
                    HttpStatusCode.Forbidden when IsRateLimited(response) =>
                        "GitHubの利用上限に達しました。しばらく待ってから再試行してください。",
                    HttpStatusCode.Forbidden when creating =>
                        "GitHubでリポジトリを作成できません。GitHub Appの「Repository creation」権限と、アカウントでの許可を確認してください。",
                    HttpStatusCode.Forbidden or HttpStatusCode.NotFound =>
                        "GitHub Appがアカウントと対象リポジトリにアクセスできるか確認してください。組織の承認が必要な場合があります。",
                    HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity when creating =>
                        "リポジトリ名が使用できません。同名のリポジトリがある場合は［既存から選択］で選んでください。",
                    _ => creating ? "GitHubでリポジトリを作成できませんでした。" : "GitHubのリポジトリ一覧を取得できませんでした。"
                };
                throw new InvalidOperationException(message);
            }
            using var content = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            return await JsonDocument.ParseAsync(content, cancellationToken: ct).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            throw new InvalidDataException("GitHubの応答を読み取れませんでした。");
        }
        catch (HttpRequestException)
        {
            throw new IOException("GitHubとの通信に失敗しました。通信環境を確認してください。");
        }
    }

    private static bool IsRateLimited(HttpResponseMessage response) =>
        response.Headers.RetryAfter is not null ||
        (response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) && remaining.Contains("0", StringComparer.Ordinal));

    private static HttpClient ConfigureClient(HttpClient client)
    {
        client.Timeout = TimeSpan.FromSeconds(15);
        client.MaxResponseContentBufferSize = 2_000_000;
        return client;
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string path, string accessToken)
    {
        if (accessToken.Length is 0 or > 1280 ||
            !Regex.IsMatch(accessToken, @"\A[A-Za-z0-9._~-]+\z", RegexOptions.CultureInvariant))
        {
            throw new ArgumentException("GitHubにサインインし直してください。");
        }
        var request = new HttpRequestMessage(method, new Uri(Api, path));
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.UserAgent.ParseAdd($"{AppInfo.Name}/{AppInfo.Version}");
        request.Headers.Add("X-GitHub-Api-Version", ApiVersion);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return request;
    }
}
