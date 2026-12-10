namespace ImeSync;

internal sealed class GitHubSetup
{
    private readonly GitHubAppAuthentication authentication = new();
    private readonly GitHubRepositoryCatalog catalog = new();

    public bool IsConfigured => authentication.IsConfigured;
    public Uri? InstallationUri => authentication.InstallationUri;

    public GitHubSignIn? LastSignIn() => authentication.LastSignIn();

    public Task<GitHubDeviceChallenge> BeginAsync(CancellationToken cancellation) => authentication.BeginAsync(cancellation);

    public Task<GitHubSignIn> CompleteAsync(GitHubDeviceChallenge challenge, CancellationToken cancellation) =>
        authentication.CompleteAsync(challenge, cancellation);

    public async Task<IReadOnlyList<GitHubRepositoryChoice>> ListAsync(GitHubSignIn signIn, CancellationToken cancellation)
    {
        string token = await authentication.GetAccessTokenAsync(signIn.AccountId, cancellation).ConfigureAwait(false);
        return await catalog.ListAsync(token, cancellation).ConfigureAwait(false);
    }

    public async Task<GitHubRepositoryChoice> CreateAsync(GitHubSignIn signIn, string? name, CancellationToken cancellation)
    {
        string token = await authentication.GetAccessTokenAsync(signIn.AccountId, cancellation).ConfigureAwait(false);
        return await catalog.CreateAsync(token, name, cancellation).ConfigureAwait(false);
    }
}
