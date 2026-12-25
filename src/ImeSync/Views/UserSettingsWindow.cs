using System.Windows;
using System.Windows.Controls;

namespace ImeSync;

internal sealed class UserSettingsWindow : Window
{
    private readonly StartupRegistration startup = new(AppContext.BaseDirectory);
    public UserPreferences? Saved { get; private set; }
    public string? Page { get; private set; }

    public UserSettingsWindow(LocalDictionaryService service, UserPreferences current)
    {
        Title = AppInfo.WindowTitle("設定"); Width = 640; Height = 480; MinHeight = 410; MinWidth = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
        var grid = new DockPanel { Margin = new Thickness(14) };
        var footer = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 8, 0, 0) };
        var save = new Button { Content = "保存", Padding = new Thickness(10, 4, 10, 4) };
        var cancel = new Button { Content = "閉じる", IsCancel = true, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(6, 0, 0, 0) };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(cancel, Dock.Right); footer.Children.Add(cancel);
        DockPanel.SetDock(save, Dock.Right); footer.Children.Add(save);
        footer.Children.Add(status); DockPanel.SetDock(footer, Dock.Bottom); grid.Children.Add(footer);
        var tabs = new TabControl();
        grid.Children.Add(tabs); Content = grid;

        var general = Tab("一般");
        var startupRow = new StackPanel { Orientation = Orientation.Horizontal };
        general.Children.Add(startupRow);
        var boot = Check(startupRow, "Windowsサインイン時に起動", false);
        var apply = new Button { Content = "適用", Padding = new Thickness(8, 1, 8, 1), Margin = new Thickness(10, 0, 0, 8) };
        startupRow.Children.Add(apply);
        void RefreshStartup()
        {
            try
            {
                var current = startup.GetStatus();
                boot.IsChecked = current.Enabled && current.MatchesCurrentInstallation;
                boot.IsEnabled = apply.IsEnabled = current.CanChange;
                startupRow.ToolTip = current.Detail;
            }
            catch (Exception error) { boot.IsEnabled = apply.IsEnabled = false; status.Text = error.Message; }
        }
        RefreshStartup();
        apply.Click += (_, _) =>
        {
            try { status.Text = startup.SetEnabled(boot.IsChecked == true).Detail; }
            catch (Exception error) { status.Text = error.Message; }
            RefreshStartup();
        };
        var notify = Check(general, "競合や継続する問題を通知する", current.NotifyProblems);
        var shortcuts = new[] { "なし", "Ctrl + Alt + J", "Ctrl + Alt + K", "Ctrl + Alt + H", "Ctrl + Alt + U" };
        var shortcut = new ComboBox { ItemsSource = shortcuts, SelectedIndex = (int)current.Shortcut, MinWidth = 165, HorizontalAlignment = HorizontalAlignment.Left };
        Field(general, "単語登録のショートカット", shortcut);
        var selection = new ComboBox { ItemsSource = shortcuts, SelectedIndex = (int)current.SelectionShortcut, MinWidth = 165, HorizontalAlignment = HorizontalAlignment.Left };
        Field(general, "選択中の文字を登録するショートカット", selection);

        var sync = Tab("同期");
        var local = Number(sync, "PC内の確認間隔（秒）", current.LocalIntervalSeconds);
        var cloud = Number(sync, "PC間の確認間隔（秒）", current.CloudIntervalSeconds);
        var include = Check(sync, "同期を始めるときに登録済みの単語も含める", current.IncludeExistingWords);
        Link(sync, "PC間同期の接続・認証・暗号化", "cloud");
        Link(sync, "ATOK・ほかのIMEとの同期", "external");

        var backup = Tab("バックアップと保守");
        var retention = Number(backup, "辞書ごとに残す単語編集の世代数（0は無制限）", current.BackupGenerations);
        var cleanup = new Button { Content = "バックアップの整理対象を確認", Padding = new Thickness(8, 4, 8, 4),
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0) };
        cleanup.Click += async (_, _) =>
        {
            if (!int.TryParse(retention.Text, out int keep))
            {
                status.Text = "世代数は整数を指定してください。";
                return;
            }
            cleanup.IsEnabled = false;
            try
            {
                var preview = await service.PreviewDictionaryBackupCleanupAsync(keep);
                if (preview.Candidates.Count == 0)
                {
                    status.Text = "整理対象のバックアップはありません。";
                    return;
                }
                if (ConfirmBackupCleanup(preview))
                {
                    int removed = await service.CleanupDictionaryBackupsAsync(keep, preview.Fingerprint);
                    status.Text = $"単語編集のバックアップを{removed:N0}件整理しました。";
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException) { status.Text = error.Message; }
            finally { cleanup.IsEnabled = true; }
        };
        backup.Children.Add(cleanup);
        Link(backup, "辞書のバックアップと復元", "backup");
        Link(backup, "同期設定の修復・初期化", "repair");
        Link(backup, "辞書の診断", "diagnostics");

        var about = Tab("アプリ情報");
        about.Children.Add(new TextBlock { Text = $"{AppInfo.Name} v{AppInfo.Version}{Environment.NewLine}Microsoft IME・Google日本語入力・ATOK・Mozc・CorvusSKK", Margin = new Thickness(0, 0, 0, 10) });
        var id = new TextBox { IsReadOnly = true, Margin = new Thickness(0, 0, 0, 6) };
        Field(about, "このPCの同期用識別子", id);
        about.Children.Add(new TextBlock { Text = "相手PCの表示名は［単語の同期状況］から変更できます。", TextWrapping = TextWrapping.Wrap });
        if (!StartupRegistration.Managed) Link(about, "アンインストールの準備", "uninstall");
        Loaded += async (_, _) =>
        {
            try { id.Text = await service.GetCurrentDeviceIdAsync(); }
            catch (Exception error) { status.Text = error.Message; }
        };

        save.Click += async (_, _) =>
        {
            if (!int.TryParse(local.Text, out var localSeconds) || !int.TryParse(cloud.Text, out var cloudSeconds) ||
                !int.TryParse(retention.Text, out var count))
            { status.Text = "秒数と世代数は整数を指定してください。"; return; }
            save.IsEnabled = false;
            try
            {
                Saved = await service.UpdateUserPreferencesAsync(localSeconds, cloudSeconds, include.IsChecked == true,
                    notify.IsChecked == true, count, (QuickRegistrationShortcut)shortcut.SelectedIndex,
                    (QuickRegistrationShortcut)selection.SelectedIndex);
                DialogResult = true;
            }
            catch (Exception error) { status.Text = error.Message; }
            finally { save.IsEnabled = true; }
        };

        StackPanel Tab(string header)
        {
            var content = new StackPanel { Margin = new Thickness(12) };
            tabs.Items.Add(new TabItem { Header = header, Content = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } });
            return content;
        }
        static CheckBox Check(Panel panel, string text, bool enabled)
        {
            var box = new CheckBox { Content = text, IsChecked = enabled, Margin = new Thickness(0, 0, 0, 10) };
            panel.Children.Add(box);
            return box;
        }
        static void Field(Panel panel, string text, System.Windows.Controls.Control control)
        {
            panel.Children.Add(new Label { Content = text, Target = control, Padding = new Thickness(0, 0, 0, 3) });
            control.Margin = new Thickness(0, 0, 0, 10); control.Padding = new Thickness(5);
            panel.Children.Add(control);
        }
        static TextBox Number(Panel panel, string text, int value)
        {
            var box = new TextBox { Text = value.ToString(), Width = 110, HorizontalAlignment = HorizontalAlignment.Left };
            Field(panel, text, box);
            return box;
        }
        void Link(Panel panel, string label, string target)
        {
            var button = new Button { Content = label, Padding = new Thickness(8, 4, 8, 4),
                HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0) };
            button.Click += (_, _) => { Page = target; DialogResult = true; };
            panel.Children.Add(button);
        }
    }

    private bool ConfirmBackupCleanup(DictionaryBackupCleanupPreview preview)
    {
        var content = new DockPanel { Margin = new Thickness(14) };
        var caption = new TextBlock { Text = $"次の単語編集バックアップ {preview.Candidates.Count:N0} 件を削除します。",
            Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(caption, Dock.Top);
        content.Children.Add(caption);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 8, 0, 0) };
        var cancel = new Button { Content = "キャンセル", IsCancel = true, Margin = new Thickness(0, 0, 6, 0) };
        var confirm = new Button { Content = "表示した世代を削除" };
        buttons.Children.Add(cancel);
        buttons.Children.Add(confirm);
        DockPanel.SetDock(buttons, Dock.Bottom);
        content.Children.Add(buttons);
        content.Children.Add(new ListBox { ItemsSource = preview.Candidates.Select(item =>
            $"{(item.Dictionary.Ime == ImeKind.Google ? "Google日本語入力" : "Microsoft IME")}「{item.Name}」   {item.SavedAt.LocalDateTime:G}   {item.WordCount:N0}語   {item.Id}") });
        var window = new Window { Owner = this, Title = AppInfo.WindowTitle("バックアップの整理"),
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false, Width = 760, Height = 400, Content = content };
        confirm.Click += (_, _) => window.DialogResult = true;
        window.Loaded += (_, _) => cancel.Focus();
        return window.ShowDialog() == true;
    }
}
