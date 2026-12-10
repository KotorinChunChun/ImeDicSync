using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;

namespace ImeSync;

internal sealed partial class SettingsRepairWindow : Window
{
    private readonly LocalDictionaryService service;
    private bool busy;
    private string? confirmation;
    private string? restoreId;
    public bool Changed { get; private set; }

    public SettingsRepairWindow(LocalDictionaryService service)
    {
        this.service = service;
        InitializeComponent();
        Title = AppInfo.WindowTitle("同期設定の修復");
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        await ReloadAsync();
        if (Backups.Items.Count == 0)
            Status.Text = "保存済みの同期設定はありません。";
    });

    private async Task ReloadAsync(string? selectId = null)
    {
        var backups = await service.ListSettingsBackupsAsync();
        var rows = backups.OrderByDescending(item => item.CreatedAt).Select(item => new BackupRow(item)).ToList();
        Backups.ItemsSource = rows;
        Backups.SelectedItem = rows.FirstOrDefault(row => row.Backup.Id == selectId) ?? rows.FirstOrDefault();
    }

    private void Selection_Changed(object sender, SelectionChangedEventArgs e) =>
        RestoreButton.IsEnabled = Backups.SelectedItem is BackupRow;

    private async void Backup_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var saved = await service.BackupSettingsAsync();
        await ReloadAsync(saved.Id);
        Status.Text = "現在の同期設定を保存しました。";
    });

    private async void Reset_Click(object sender, RoutedEventArgs e) => await PreviewAsync(null);

    private async void Restore_Click(object sender, RoutedEventArgs e)
    {
        if (Backups.SelectedItem is BackupRow row)
            await PreviewAsync(row);
    }

    private Task PreviewAsync(BackupRow? row) => RunAsync(async () =>
    {
        restoreId = row?.Backup.Id;
        confirmation = await service.GetSettingsRepairConfirmationAsync(restoreId);
        ConfirmationText.Text = (row is null
            ? "管理ファイルを退避して初期化します。PC内同期とPC間同期は停止します。"
            : $"{row.SavedAt} の設定（PC内同期 {row.Backup.LinkCount} 件、接続先 {row.Backup.ConnectionCount} 件、PC間の辞書 {row.Backup.BindingCount} 件）で現在の設定を置き換えます。") +
            " 両IMEの辞書・登録語とバックアップは保持されます。";
        ApplyButton.Content = row is null ? "初期化する" : "この設定を復元する";
        ConfirmationPanel.Visibility = Visibility.Visible;
        Status.Text = "";
    });

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        ClearConfirmation();
        Actions.IsEnabled = !busy;
    }

    private void ClearConfirmation()
    {
        confirmation = null;
        restoreId = null;
        ConfirmationPanel.Visibility = Visibility.Collapsed;
    }

    private async void Apply_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var token = confirmation;
        var id = restoreId;
        if (token is null)
            return;
        ClearConfirmation();
        var result = id is null ? await service.ResetSettingsAsync(token) : await service.RestoreSettingsAsync(id, token);
        Changed = true;
        await ReloadAsync(result.BackupId);
        var outcome = id is null ? "管理データを初期化しました。" : "同期設定を復元しました。";
        Status.Text = $"{outcome} 以前の管理ファイルの退避先　{result.ArchiveDirectory}";
    });

    private async Task RunAsync(Func<Task> action)
    {
        if (busy)
            return;
        busy = true;
        Actions.IsEnabled = false;
        ConfirmationPanel.IsEnabled = false;
        try
        {
            await action();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Status.Text = error.Message;
        }
        finally
        {
            busy = false;
            Actions.IsEnabled = confirmation is null;
            ConfirmationPanel.IsEnabled = true;
            if (confirmation is not null)
                CancelAction.Focus();
        }
    }

    private void Window_Closing(object? sender, CancelEventArgs e) => e.Cancel = busy;

    private sealed record BackupRow(SettingsBackupInfo Backup)
    {
        public string SavedAt => Backup.CreatedAt.LocalDateTime.ToString("yyyy/MM/dd HH:mm:ss");
        public string Kind => Backup.Automatic ? "自動" : "個別保存";
    }
}
