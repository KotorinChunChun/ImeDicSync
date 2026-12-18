using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;

namespace ImeSync;

internal partial class CloudWindow
{
    private readonly GitHubSetup githubSetup = new();
    private readonly CancellationTokenSource githubLifetime = new();
    private GitHubSignIn? githubAccount;
    private GitHubDeviceChallenge? githubChallenge;
    private CancellationTokenSource? githubLoginCancellation;
    private bool githubRepositoriesLoaded;

    private bool IsGitHubProvider =>
        (ProviderPicker.SelectedItem as ProviderRow)?.Backend == CloudBackend.GitHub;

    private async void GitHubLogin_Click(object sender, RoutedEventArgs e) =>
        await RunAsync("GitHub認証を開始しています…", async () =>
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(githubLifetime.Token);
            githubLoginCancellation = cancellation;
            GitHubSignIn account;
            try
            {
                var challenge = await githubSetup.BeginAsync(cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                githubChallenge = challenge;
                GitHubDeviceCode.Text = challenge.UserCode;
                GitHubAuthOverlay.Visibility = Visibility.Visible;
                GitHubDeviceCode.Focus();
                OpenGitHubDevicePage(challenge);
                account = await githubSetup.CompleteAsync(challenge, cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                githubAccount = account;
                githubRepositoriesLoaded = false;
                GitHubRepositoryPicker.ItemsSource = null;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                return "GitHub認証を取り消しました";
            }
            finally
            {
                githubLoginCancellation = null;
                githubChallenge = null;
                GitHubDeviceCode.Clear();
                GitHubDeviceStatus.Text = "";
                GitHubAuthOverlay.Visibility = Visibility.Collapsed;
            }

            StatusText.Text = "非公開リポジトリを読み込んでいます…";
            await ReloadGitHubRepositoriesAsync(account, githubLifetime.Token);
            return "GitHubにサインインしました。非公開リポジトリを選んでください。";
        });

    private void OpenGitHubDevicePage_Click(object sender, RoutedEventArgs e)
    {
        if (githubChallenge is { } challenge)
        {
            OpenGitHubDevicePage(challenge);
        }
    }

    private void OpenGitHubDevicePage(GitHubDeviceChallenge challenge)
    {
        GitHubDeviceStatus.Text = TryOpenBrowser(challenge.VerificationUri)
            ? ""
            : $"ブラウザーで {challenge.VerificationUri} を開いてください。";
    }

    private void CopyGitHubCode_Click(object sender, RoutedEventArgs e)
    {
        if (githubChallenge is not { } challenge)
        {
            return;
        }

        try
        {
            Clipboard.SetText(challenge.UserCode);
            GitHubDeviceStatus.Text = "認証コードをコピーしました。";
        }
        catch (ExternalException)
        {
            GitHubDeviceStatus.Text = "コピーできませんでした。表示されたコードを入力してください。";
        }
    }

    private void CancelGitHubLogin_Click(object sender, RoutedEventArgs e) =>
        githubLoginCancellation?.Cancel();

    private void GitHubInstall_Click(object sender, RoutedEventArgs e)
    {
        if (githubSetup.InstallationUri is { } uri)
        {
            StatusText.Text = TryOpenBrowser(uri)
                ? "GitHubで利用するリポジトリを許可し、再読込してください。"
                : $"ブラウザーで {uri} を開いてください。";
        }
    }

    private static bool TryOpenBrowser(Uri uri)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            return true;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private async void GitHubReload_Click(object sender, RoutedEventArgs e)
    {
        if (githubAccount is { } account)
        {
            await RefreshGitHubRepositoriesAsync(account);
        }
    }

    private Task RefreshGitHubRepositoriesAsync(GitHubSignIn account) =>
        RunAsync("非公開リポジトリを読み込んでいます…", async () =>
        {
            await ReloadGitHubRepositoriesAsync(account, githubLifetime.Token);
            return "非公開リポジトリを読み込みました";
        });

    private async Task ReloadGitHubRepositoriesAsync(GitHubSignIn account, CancellationToken cancellation)
    {
        var repositories = await githubSetup.ListAsync(account, cancellation);
        if (closed)
        {
            return;
        }

        var previous = (GitHubRepositoryPicker.SelectedItem as GitHubRepositoryRow)?.Repository.Location;
        var preferred = $"{account.Login}/{GitHubRepositoryCatalog.DefaultRepositoryName}";
        RenderGitHubRepositories(repositories, previous ?? preferred);
        githubRepositoriesLoaded = true;
    }

    private void RenderGitHubRepositories(IEnumerable<GitHubRepositoryChoice> repositories, string selectedLocation)
    {
        var rows = repositories.Select(item => new GitHubRepositoryRow(item)).ToArray();
        GitHubRepositoryPicker.ItemsSource = rows;
        GitHubRepositoryPicker.SelectedItem = rows.FirstOrDefault(item =>
            string.Equals(item.Repository.Location, selectedLocation, StringComparison.OrdinalIgnoreCase)) ?? rows.FirstOrDefault();
    }

    private async void GitHubUseRepository_Click(object sender, RoutedEventArgs e)
    {
        if (githubAccount is { } account && GitHubRepositoryPicker.SelectedItem is GitHubRepositoryRow row)
        {
            await RunAsync("接続先を確認しています…", () => UseGitHubRepositoryAsync(row.Repository, account));
        }
    }

    private async void GitHubCreateRepository_Click(object sender, RoutedEventArgs e)
    {
        if (githubAccount is not { } account)
        {
            return;
        }

        string name = GitHubNewRepositoryName.Text.Trim();
        if (name.Length == 0)
        {
            return;
        }

        await RunAsync("非公開リポジトリを作成しています…", async () =>
        {
            var repository = await githubSetup.CreateAsync(account, name, githubLifetime.Token);
            if (closed)
            {
                return null;
            }

            var repositories = (GitHubRepositoryPicker.ItemsSource as IEnumerable<GitHubRepositoryRow> ?? [])
                .Select(item => item.Repository)
                .Where(item => !string.Equals(item.Location, repository.Location, StringComparison.OrdinalIgnoreCase))
                .Append(repository)
                .OrderBy(item => item.Location, StringComparer.OrdinalIgnoreCase);
            RenderGitHubRepositories(repositories, repository.Location);
            return await UseGitHubRepositoryAsync(repository, account);
        });
    }

    private async Task<string?> UseGitHubRepositoryAsync(GitHubRepositoryChoice repository, GitHubSignIn account)
    {
        var next = await service.ConnectGitHubAppAsync(repository, account.AccountId);
        RenderState(next, useActiveConnection: true);
        return $"「{repository.Location}」に接続しました";
    }

    private void GitHubRepository_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        UpdateActions();

    private void ManualGitHubConnection_Changed(object sender, RoutedEventArgs e)
    {
        if (!rendering)
        {
            UpdateManualConnectionVisibility();
        }
    }

    private void UpdateManualConnectionVisibility() =>
        ManualConnectionPanel.Visibility = !IsGitHubProvider || ManualGitHubConnection.IsChecked == true
            ? Visibility.Visible
            : Visibility.Collapsed;

    private void UpdateGitHubActions()
    {
        bool configured = githubSetup.IsConfigured;
        bool signedIn = configured && githubAccount is not null;
        bool hasRepositories = GitHubRepositoryPicker.Items.Count > 0;
        GitHubLoginButton.IsEnabled = !busy && configured;
        GitHubLoginButton.Content = signedIn ? "アカウントを変更" : "GitHubで接続";
        GitHubAccountText.Text = !configured
            ? "GitHub Appの設定が必要です。トークンをお持ちの場合は手動で接続できます。"
            : signedIn ? $"サインイン中　{githubAccount!.Login}" : "";
        GitHubRepositoriesPanel.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;
        GitHubInstallButton.Visibility = githubSetup.InstallationUri is null ? Visibility.Collapsed : Visibility.Visible;
        GitHubReloadButton.IsEnabled = !busy && signedIn;
        GitHubUseRepositoryButton.IsEnabled = !busy && signedIn && GitHubRepositoryPicker.SelectedItem is GitHubRepositoryRow;
        GitHubCreateRepositoryButton.IsEnabled = !busy && signedIn && !string.IsNullOrWhiteSpace(GitHubNewRepositoryName.Text);
        GitHubRepositoryStatus.Visibility = hasRepositories ? Visibility.Collapsed : Visibility.Visible;
        GitHubRepositoryStatus.Text = githubRepositoriesLoaded
            ? "利用できる非公開リポジトリがありません。"
            : "［再読込］で利用できる非公開リポジトリを表示します。";
    }

    private sealed record GitHubRepositoryRow(GitHubRepositoryChoice Repository)
    {
        public string Display => Repository.Location;
    }
}
