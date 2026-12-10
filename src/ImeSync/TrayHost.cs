using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace ImeSync;

internal sealed class TrayHost : IDisposable
{
    private readonly Icon icon;
    private readonly NotifyIcon notification;
    private readonly ContextMenuStrip menu;
    private readonly ToolStripMenuItem startup;
    private readonly StartupRegistration registration = new(AppContext.BaseDirectory);

    public TrayHost(MainWindow window, Action show, Action exit, Action uninstall)
    {
        var resource = System.Windows.Application.GetResourceStream(
            new Uri("pack://application:,,,/ImeDicSync;component/Assets/ImeSync.ico"))
            ?? throw new InvalidOperationException("ImeDicSyncのアイコンが見つかりません。");
        using var stream = resource.Stream;
        using var resourceIcon = new Icon(stream);
        icon = (Icon)resourceIcon.Clone();

        var manage = new ToolStripMenuItem("辞書管理") { Name = "OpenDictionaryManagement" };
        var sync = new ToolStripMenuItem("今すぐ同期") { Name = "SyncNow" };
        var settings = new ToolStripMenuItem("設定") { Name = "TraySettings" };
        startup = new ToolStripMenuItem("Windowsサインイン時に起動") { Name = "StartAtSignIn" };
        var quit = new ToolStripMenuItem("終了") { Name = "ExitImeSync" };
        var prepareUninstall = new ToolStripMenuItem("アンインストールの準備…") { Name = "PrepareUninstall" };
        settings.DropDownItems.Add(startup);
        settings.DropDownItems.Add(new ToolStripSeparator());
        settings.DropDownItems.Add(prepareUninstall);
        prepareUninstall.Click += (_, _) => uninstall();
        menu = new ContextMenuStrip();
        menu.Items.AddRange([manage, sync, settings, new ToolStripSeparator(), quit]);

        notification = new NotifyIcon { Icon = icon, Text = "ImeDicSync", ContextMenuStrip = menu };
        notification.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                show();
            }
        };
        manage.Click += (_, _) => show();
        sync.Click += async (_, _) =>
        {
            if (!window.CanSyncFromTray)
            {
                notification.ShowBalloonTip(4000, "ImeDicSync", "処理が終わってから同期をお試しください。", ToolTipIcon.Info);
                return;
            }
            await window.SyncNowAsync();
        };
        menu.Opening += (_, _) =>
        {
            sync.Enabled = window.CanSyncFromTray;
            startup.Enabled = UpdateStartup(registration.GetStatus);
        };
        startup.Click += (_, _) => UpdateStartup(() =>
            registration.SetEnabled(!IsCurrentStartup(registration.GetStatus())));
        quit.Click += (_, _) => exit();
        notification.Visible = true;
    }

    private bool UpdateStartup(Func<StartupStatus> action)
    {
        try
        {
            startup.Checked = IsCurrentStartup(action());
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            string message = "サインイン時の起動設定を確認できませんでした。" + error.Message;
            notification.ShowBalloonTip(5000, "ImeDicSync", message[..Math.Min(message.Length, 255)], ToolTipIcon.Warning);
            return false;
        }
    }

    private static bool IsCurrentStartup(StartupStatus status) => status.Enabled && status.MatchesCurrentInstallation;

    public void Dispose()
    {
        notification.Visible = false;
        notification.Dispose();
        menu.Dispose();
        icon.Dispose();
    }
}
