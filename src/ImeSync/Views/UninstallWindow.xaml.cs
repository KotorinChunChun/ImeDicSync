using System.Windows;

namespace ImeSync;

internal partial class UninstallWindow : Window
{
    private readonly Func<UninstallPlan> plan;
    private readonly Func<string, UninstallPlan> apply;
    private UninstallPlan? shown;
    private bool finished;

    /// <param name="apply">Stops the app's own work, then removes what the plan lists.</param>
    public UninstallWindow(Func<UninstallPlan> plan, Func<string, UninstallPlan> apply)
    {
        this.plan = plan;
        this.apply = apply;
        InitializeComponent();
        Title = AppInfo.WindowTitle("アンインストールの準備");
    }

    /// <summary>Raised when the window closes after the app's work was stopped; the app must exit then.</summary>
    public event EventHandler? Finished;

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            Render(plan());
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Status.Text = $"削除する内容を確認できませんでした。{error.Message}";
        }
    }

    private void Render(UninstallPlan next)
    {
        shown = next;
        var remove = new List<string>();
        if (next.StartupRegistered)
        {
            remove.Add($"Windowsサインイン時の自動起動の登録（{next.StartupPath ?? "登録先不明"}）");
        }
        if (next.Credentials.Count > 0)
        {
            remove.Add($"Windows資格情報マネージャーのImeDicSyncの項目 {next.Credentials.Count}件（GitHubの認証情報と暗号化の鍵）");
        }
        remove.AddRange(next.Folders.Select(folder => $"設定・履歴・辞書の世代バックアップのフォルダー（{folder}）"));
        RemoveList.ItemsSource = remove.Count == 0 ? new List<string> { "削除する項目はありません" } : remove;
        KeepList.ItemsSource = next.Kept;
        BlockerList.ItemsSource = next.Blockers;
        ApplyButton.IsEnabled = !finished && next.CanApply;
        Status.Text = next.CanApply
            ? "削除すると、ImeDicSyncの同期は止まり、元に戻せません。"
            : next.Blockers.Count > 0 ? "上の理由を解消してから、もう一度開いてください。" : "";
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (shown is not { CanApply: true } current)
        {
            return;
        }
        finished = true;
        ApplyButton.IsEnabled = false;
        try
        {
            var remaining = apply(current.Confirm);
            Render(remaining);
            Status.Text = "削除しました。ImeDicSync.exeのあるフォルダーは、このウィンドウを閉じた後に手動で削除してください。";
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Status.Text = $"一部を削除できませんでした。{error.Message}　コマンドの「ImeDicSync.Cli.exe uninstall」で再実行できます。";
            Status.SetResourceReference(ForegroundProperty, "DictionaryDialogIssue");
        }
        CloseButton.Content = "閉じて終了";
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_Closed(object? sender, EventArgs e)
    {
        if (finished)
        {
            Finished?.Invoke(this, EventArgs.Empty);
        }
    }
}
