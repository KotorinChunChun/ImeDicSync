using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ImeSync;

internal sealed record GitHubSignIn(long AccountId, string Login);

internal sealed class GitHubDeviceChallenge(
    string clientId, string deviceCode, string userCode, Uri verificationUri, DateTimeOffset expiresAt, int pollSeconds)
{
    internal string ClientId { get; } = clientId;
    internal string DeviceCode { get; } = deviceCode;
    internal DateTimeOffset ExpiresAt { get; } = expiresAt;
    internal int PollSeconds { get; } = pollSeconds;

    public string UserCode { get; } = userCode;
    public Uri VerificationUri { get; } = verificationUri;
}

internal sealed class GitHubAppAuthentication
{
    private const string DeviceGrant = "urn:ietf:params:oauth:grant-type:device_code";
    private const string SignInAgain = "GitHubの再認証が必要です。GitHubで接続し直してください。";
    private const string AuthorizationFailed = "GitHubの認証を完了できませんでした。もう一度接続してください。";
    private static readonly Uri DeviceEndpoint = new("https://github.com/login/device/code");
    private static readonly Uri TokenEndpoint = new("https://github.com/login/oauth/access_token");
    private static readonly Uri VerificationPage = new("https://github.com/login/device");
    private static readonly Uri AccountEndpoint = new("https://api.github.com/user");
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(2);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly HttpClient SharedClient = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(20),
        MaxResponseContentBufferSize = 1_000_000
    };

    private readonly string? clientId;
    private readonly HttpClient http;
    private readonly Func<string, string?> readCredential;
    private readonly Action<string, string> writeCredential;
    private readonly TimeProvider clock;

    public GitHubAppAuthentication() : this(LoadConfiguration()) { }

    private GitHubAppAuthentication(Configuration configuration)
        : this(configuration.ClientId, configuration.AppSlug, SharedClient, CloudCredentialStore.Read, CloudCredentialStore.Write) { }

    internal GitHubAppAuthentication(
        string? clientId, string? appSlug, HttpClient http, Func<string, string?> readCredential,
        Action<string, string> writeCredential, TimeProvider? clock = null)
    {
        this.clientId = NormalizeClientId(clientId);
        this.http = http;
        this.readCredential = readCredential;
        this.writeCredential = writeCredential;
        this.clock = clock ?? TimeProvider.System;
        appSlug = appSlug?.Trim();
        if (!string.IsNullOrEmpty(appSlug) && Regex.IsMatch(appSlug, @"\A[a-zA-Z0-9-]{1,100}\z"))
        {
            InstallationUri = new Uri($"https://github.com/apps/{appSlug}/installations/new");
        }
    }

    public bool IsConfigured => clientId is not null;
    public Uri? InstallationUri { get; }

    public async Task<GitHubDeviceChallenge> BeginAsync(CancellationToken cancellationToken)
    {
        string id = RequireClientId();
        var challenge = await PostAsync<DeviceResponse>(DeviceEndpoint,
            [new("client_id", id), new("scope", "offline_access")], cancellationToken).ConfigureAwait(false);

        if (challenge.Error is "incorrect_client_credentials" or "device_flow_disabled")
        {
            throw new InvalidOperationException("GitHub AppのClient IDとデバイス認証の設定を確認してください。");
        }
        if (challenge.Error is not null || !IsToken(challenge.DeviceCode) ||
            string.IsNullOrWhiteSpace(challenge.UserCode) ||
            !Regex.IsMatch(challenge.UserCode, @"\A[A-Z0-9]{4}-[A-Z0-9]{4}\z", RegexOptions.IgnoreCase) ||
            !Uri.TryCreate(challenge.VerificationUri, UriKind.Absolute, out Uri? page) || page != VerificationPage ||
            challenge.ExpiresIn is not (> 0 and <= 3600) || challenge.Interval is < 1 or > 3600)
        {
            throw new InvalidOperationException("GitHubから有効な認証コードを取得できませんでした。");
        }

        return new GitHubDeviceChallenge(id, challenge.DeviceCode!, challenge.UserCode, VerificationPage,
            clock.GetUtcNow().AddSeconds(challenge.ExpiresIn.Value), challenge.Interval ?? 5);
    }

    public async Task<GitHubSignIn> CompleteAsync(GitHubDeviceChallenge challenge, CancellationToken cancellationToken)
    {
        string id = RequireClientId();
        if (!string.Equals(id, challenge.ClientId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("GitHub Appの設定が変わりました。サインインをやり直してください。");
        }

        int interval = challenge.PollSeconds;
        while (true)
        {
            var remaining = challenge.ExpiresAt - clock.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
            {
                throw ExpiredCode();
            }
            var delay = TimeSpan.FromSeconds(interval);
            await Task.Delay(delay < remaining ? delay : remaining, clock, cancellationToken).ConfigureAwait(false);
            if (clock.GetUtcNow() >= challenge.ExpiresAt)
            {
                throw ExpiredCode();
            }

            var token = await PostAsync<TokenResponse>(TokenEndpoint,
                [new("client_id", id), new("device_code", challenge.DeviceCode), new("grant_type", DeviceGrant)],
                cancellationToken).ConfigureAwait(false);
            if (token.Error == "authorization_pending")
            {
                continue;
            }
            if (token.Error == "slow_down")
            {
                interval = Math.Max(interval + 5, Math.Clamp(token.Interval ?? 0, 0, 3600));
                continue;
            }
            if (token.Error is "expired_token" or "token_expired")
            {
                throw ExpiredCode();
            }
            if (token.Error == "access_denied")
            {
                throw new InvalidOperationException("GitHubの認証が取り消されました。");
            }

            EnsureToken(token, AuthorizationFailed);
            var account = await ReadAccountAsync(token.AccessToken!, cancellationToken).ConfigureAwait(false);
            var session = FromToken(account, token);
            await Task.Run(() => WithSessionLock(id, account.AccountId, cancellationToken, () =>
            {
                WriteSession(id, session);
                writeCredential(LatestKey(id), account.AccountId.ToString(CultureInfo.InvariantCulture));
                return true;
            }), cancellationToken).ConfigureAwait(false);

            return account;
        }
    }

    public GitHubSignIn? LastSignIn()
    {
        if (clientId is not { } id ||
            !long.TryParse(readCredential(LatestKey(id)), NumberStyles.None, CultureInfo.InvariantCulture, out long accountId) ||
            accountId <= 0)
        {
            return null;
        }
        return ReadSession(id, accountId)?.Account;
    }

    public Task<string> GetAccessTokenAsync(long accountId, CancellationToken cancellationToken)
    {
        string id = RequireClientId();
        cancellationToken.ThrowIfCancellationRequested();
        var session = ReadSession(id, accountId) ?? throw new InvalidOperationException(SignInAgain);
        if (CanUse(session))
        {
            return Task.FromResult(session.AccessToken);
        }

        return Task.Run(() => WithSessionLock(id, accountId, cancellationToken, () =>
        {
            var current = ReadSession(id, accountId) ?? throw new InvalidOperationException(SignInAgain);
            if (CanUse(current))
            {
                return current.AccessToken;
            }
            if (!IsToken(current.RefreshToken) || current.RefreshExpiresAt <= clock.GetUtcNow())
            {
                throw new InvalidOperationException(SignInAgain);
            }

            // Refresh tokens rotate, so GUI and CLI reread and replace the pair under the same lock.
            // Once the request starts, finish storing its reply even if the caller stops waiting.
            var token = PostAsync<TokenResponse>(TokenEndpoint,
                [new("client_id", id), new("refresh_token", current.RefreshToken!), new("grant_type", "refresh_token")],
                CancellationToken.None).GetAwaiter().GetResult();
            EnsureToken(token, SignInAgain);
            var updated = FromToken(current.Account, token);
            WriteSession(id, updated);
            return updated.AccessToken;
        }), cancellationToken);
    }

    private bool CanUse(Session session) => session.AccessExpiresAt > clock.GetUtcNow() + RefreshMargin;

    private async Task<GitHubSignIn> ReadAccountAsync(string accessToken, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, AccountEndpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.Add("X-GitHub-Api-Version", "2026-03-10");
        var user = await ReadResponseAsync<AccountResponse>(request, isOAuth: false, cancellationToken).ConfigureAwait(false);
        if (user.Id <= 0 || string.IsNullOrWhiteSpace(user.Login) ||
            !Regex.IsMatch(user.Login, @"\A[a-zA-Z0-9][a-zA-Z0-9-]{0,99}\z"))
        {
            throw new InvalidOperationException("GitHubのアカウントを確認できませんでした。");
        }
        return new GitHubSignIn(user.Id, user.Login);
    }

    private async Task<T> PostAsync<T>(Uri endpoint, KeyValuePair<string, string>[] parameters, CancellationToken cancellationToken)
        where T : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new FormUrlEncodedContent(parameters)
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return await ReadResponseAsync<T>(request, isOAuth: true, cancellationToken).ConfigureAwait(false);
    }

    private async Task<T> ReadResponseAsync<T>(HttpRequestMessage request, bool isOAuth, CancellationToken cancellationToken)
        where T : class
    {
        request.Headers.UserAgent.ParseAdd("ImeDicSync");
        try
        {
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode &&
                !(isOAuth && response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized))
            {
                throw new InvalidOperationException(response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized => SignInAgain,
                    HttpStatusCode.TooManyRequests => "GitHubの利用制限に達しました。時間をおいて再試行してください。",
                    _ => "GitHubの認証サービスに接続できませんでした。"
                });
            }
            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("GitHubから認証応答を受け取れませんでした。");
        }
        catch (HttpRequestException)
        {
            throw new InvalidOperationException("GitHubとの通信が失敗しました。ネットワークを確認してください。");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException("GitHubの認証要求が時間内に完了しませんでした。");
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("GitHubの認証応答を読み取れませんでした。");
        }
    }

    private static void EnsureToken(TokenResponse token, string failure)
    {
        if (token.Error is not null || !IsToken(token.AccessToken) ||
            token.TokenType is not null && !token.TokenType.Equals("bearer", StringComparison.OrdinalIgnoreCase) ||
            token.ExpiresIn is not (> 0 and <= 86400) ||
            !IsToken(token.RefreshToken) || token.RefreshExpiresIn is not (> 0 and <= 31_536_000))
        {
            throw new InvalidOperationException(failure);
        }
    }

    private Session FromToken(GitHubSignIn account, TokenResponse token)
    {
        var now = clock.GetUtcNow();
        return new Session(account, token.AccessToken!, now.AddSeconds(token.ExpiresIn!.Value),
            token.RefreshToken!, now.AddSeconds(token.RefreshExpiresIn!.Value));
    }

    private Session? ReadSession(string id, long accountId)
    {
        if (accountId <= 0 || readCredential(AccountKey(id, accountId)) is not { } stored)
        {
            return null;
        }
        try
        {
            var session = JsonSerializer.Deserialize<Session>(stored, JsonOptions);
            return session?.Account?.AccountId == accountId && !string.IsNullOrWhiteSpace(session.Account.Login) &&
                IsToken(session.AccessToken) && IsToken(session.RefreshToken) ? session : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void WriteSession(string id, Session session) =>
        writeCredential(AccountKey(id, session.Account.AccountId), JsonSerializer.Serialize(session, JsonOptions));

    private static T WithSessionLock<T>(string clientId, long accountId, CancellationToken cancellationToken, Func<T> work)
    {
        using var identity = WindowsIdentity.GetCurrent();
        string sid = identity.User?.Value ?? throw new InvalidOperationException("現在のWindowsアカウントを確認できません。");
        using var mutex = new Mutex(false, @"Global\ImeDicSync-GitHubApp-" + Hash($"{sid}:{AccountKey(clientId, accountId)}"));
        bool owns = false;
        try
        {
            try
            {
                owns = WaitHandle.WaitAny([mutex, cancellationToken.WaitHandle]) == 0;
            }
            catch (AbandonedMutexException)
            {
                owns = true;
            }
            cancellationToken.ThrowIfCancellationRequested();
            return work();
        }
        finally
        {
            if (owns)
            {
                mutex.ReleaseMutex();
            }
        }
    }

    private string RequireClientId() => clientId ?? throw new InvalidOperationException("GitHub AppのClient IDが設定されていません。");
    private static InvalidOperationException ExpiredCode() => new("GitHubの認証コードの有効期限が切れました。接続し直してください。");
    private static bool IsToken(string? token) =>
        token is { Length: > 0 and <= 1280 } && Regex.IsMatch(token, @"\A[A-Za-z0-9._~-]+\z");

    private static string AccountKey(string id, long accountId) => $"{LatestKey(id)}-{accountId.ToString(CultureInfo.InvariantCulture)}";
    private static string LatestKey(string id) => "app-device-" + Hash(id);
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static string? NormalizeClientId(string? value)
    {
        var trimmed = value?.Trim();
        return trimmed is { Length: >= 3 and <= 128 } && Regex.IsMatch(trimmed, @"\A[A-Za-z0-9_.-]+\z") ? trimmed : null;
    }

    private static Configuration LoadConfiguration()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "ImeDicSync.GitHubApp.json");
        Configuration? stored = null;
        try
        {
            if (File.Exists(path))
            {
                stored = JsonSerializer.Deserialize<Configuration>(File.ReadAllText(path), JsonOptions);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            // An invalid optional configuration must not prevent manual GitHub connections.
        }

        return new Configuration(
            Environment.GetEnvironmentVariable("IMEDICSYNC_GITHUB_APP_CLIENT_ID") ?? stored?.ClientId,
            Environment.GetEnvironmentVariable("IMEDICSYNC_GITHUB_APP_SLUG") ?? stored?.AppSlug);
    }

    private sealed record Configuration(string? ClientId, string? AppSlug);
    private sealed record Session(GitHubSignIn Account, string AccessToken, DateTimeOffset AccessExpiresAt,
        string RefreshToken, DateTimeOffset RefreshExpiresAt);

    private sealed record DeviceResponse(
        [property: JsonPropertyName("device_code")] string? DeviceCode,
        [property: JsonPropertyName("user_code")] string? UserCode,
        [property: JsonPropertyName("verification_uri")] string? VerificationUri,
        [property: JsonPropertyName("expires_in")] int? ExpiresIn,
        int? Interval,
        string? Error);

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string? AccessToken,
        [property: JsonPropertyName("token_type")] string? TokenType,
        [property: JsonPropertyName("expires_in")] int? ExpiresIn,
        [property: JsonPropertyName("refresh_token")] string? RefreshToken,
        [property: JsonPropertyName("refresh_token_expires_in")] int? RefreshExpiresIn,
        int? Interval,
        string? Error);

    private sealed record AccountResponse(long Id, string? Login);
}
