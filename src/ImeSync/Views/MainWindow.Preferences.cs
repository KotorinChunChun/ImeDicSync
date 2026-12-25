using System.Windows;

namespace ImeSync;

internal partial class MainWindow
{
    private UserPreferences userPreferences = new();
    internal event Action<TraySyncStatus>? TrayStatusChanged;
    internal event Action<UserPreferences>? PreferencesChanged;
    internal Action? RequestUninstall { get; set; }

    private async Task LoadPreferencesAsync()
    {
        try { ApplyPreferences(await service.GetUserPreferencesAsync()); }
        catch (Exception error) { ShowStatusDetails([$"設定　{error.Message}"]); }
    }

    private void ApplyPreferences(UserPreferences settings)
    {
        userPreferences = settings;
        timer.Interval = TimeSpan.FromSeconds(settings.LocalIntervalSeconds);
        PreferencesChanged?.Invoke(settings);
    }

    private async Task RememberRegistrationAsync(DictionaryId id)
    {
        try
        {
            await service.RememberRegistrationDictionaryAsync(id);
            userPreferences = userPreferences with { LastRegistrationDictionary = id };
        }
        catch (Exception error) { ShowStatusDetails(state.Messages.Append($"登録先の記憶　{error.Message}")); }
    }

    private async void AppSettings_Click(object sender, RoutedEventArgs e) => await OpenAppSettingsAsync();

    internal async Task OpenAppSettingsAsync()
    {
        string? page = null;
        await RunActionAsync("設定を読み込んでいます…", async () =>
        {
            var settings = await service.GetUserPreferencesAsync();
            var dialog = new UserSettingsWindow(service, settings) { Owner = this };
            ShowDictionaryDialog(dialog);
            if (dialog.Saved is { } saved) ApplyPreferences(saved);
            page = dialog.Page;
            return dialog.Saved is null ? null : "設定を保存しました";
        });
        switch (page)
        {
            case "cloud": await OpenCloudAsync(0); break;
            case "external": await OpenExternalImesAsync(); break;
            case "repair": SettingsRepair_Click(this, new RoutedEventArgs()); break;
            case "backup": DictionaryBackup_Click(this, new RoutedEventArgs()); break;
            case "diagnostics": StatusDetails_Click(this, new RoutedEventArgs()); break;
            case "uninstall": RequestUninstall?.Invoke(); break;
        }
    }

    internal Task QuickRegisterAsync()
    {
        if (!CanSyncFromTray) return Task.CompletedTask;
        return RunActionAsync("登録先の辞書を確認しています…", async () =>
        {
            var snapshot = await service.RefreshAsync();
            var dialog = new QuickRegistrationWindow(service, snapshot.Dictionaries, userPreferences.LastRegistrationDictionary);
            if (IsVisible) dialog.Owner = this;
            if (ShowDictionaryDialog(dialog) != true || dialog.Result is not { } next ||
                dialog.Registered is not { } id) return null;
            await RenderStateAsync(next);
            await RememberRegistrationAsync(id);
            return "単語を登録しました";
        });
    }

    private void PublishTrayStatus()
    {
        int conflicts = state.LocalConflicts.Count + state.CloudProgress.Values.Sum(progress => progress.Conflicts);
        var local = state.LocalProgress.Values.Select(value => value.CheckedAt).Where(value => value.HasValue).Max();
        var cloud = state.CloudProgress.Values.Select(value => value.CheckedAt).Where(value => value.HasValue).Max();
        bool problem = statusIssues.Length > 0 || conflicts > 0 || state.UnassignedWords.Count > 0 ||
            state.LocalProgress.Values.Any(item => item.Status == "辞書の確認待ち") ||
            state.CloudProgress.Values.Any(item => item.Status == "保留・要確認");
        TrayStatusChanged?.Invoke(new TraySyncStatus(busy || dialogSyncInProgress, problem, conflicts, local, cloud));
    }
}

internal sealed record TraySyncStatus(bool Working, bool Problem, int Conflicts, DateTimeOffset? LocalAt, DateTimeOffset? CloudAt);
