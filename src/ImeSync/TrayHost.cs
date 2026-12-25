using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.IO;
using System.Windows.Forms;

namespace ImeSync;

internal sealed class TrayHost : IDisposable
{
    private readonly Icon icon;
    private readonly NotifyIcon notification;
    private readonly MainWindow window;
    private readonly HwndSource? source;
    private readonly Icon workingIcon;
    private readonly Icon problemIcon;
    private readonly ToolStripMenuItem trayStatus;
    private UserPreferences preferences = new();
    private QuickRegistrationShortcut activeShortcut;
    private QuickRegistrationShortcut activeSelectionShortcut;
    private DateTimeOffset? firstProblemAt;
    private bool notified;
    private bool disposed;
    private const int HotKeyId = 0x4751;
    private const int SelectionHotKeyId = 0x4752;
    private readonly ContextMenuStrip menu;
    private readonly ToolStripMenuItem startup;
    private readonly StartupRegistration registration = new(AppContext.BaseDirectory);

    public TrayHost(MainWindow window, Action show, Action exit, Action uninstall)
    {
        this.window = window;
        var resource = System.Windows.Application.GetResourceStream(
            new Uri("pack://application:,,,/ImeDicSync;component/Assets/ImeSync.ico"))
            ?? throw new InvalidOperationException("ImeDicSyncのアイコンが見つかりません。");
        using var stream = resource.Stream;
        using var resourceIcon = new Icon(stream);
        icon = (Icon)resourceIcon.Clone();
        workingIcon = Badge(icon, Color.RoyalBlue);
        problemIcon = Badge(icon, Color.DarkOrange);
        source = HwndSource.FromHwnd(new WindowInteropHelper(window).EnsureHandle());
        source?.AddHook(HandleHotKey);
        window.TrayStatusChanged += UpdateSyncStatus;
        window.PreferencesChanged += ApplyPreferences;
        window.RegistrationNotice += ShowRegistrationNotice;

        var manage = new ToolStripMenuItem("辞書管理") { Name = "OpenDictionaryManagement" };
        var sync = new ToolStripMenuItem("今すぐ同期") { Name = "SyncNow" };
        var quick = new ToolStripMenuItem("単語を登録") { Name = "QuickRegisterWord" };
        quick.Click += async (_, _) => await window.QuickRegisterAsync();
        trayStatus = new ToolStripMenuItem("同期の状態を確認中") { Enabled = false };
        var openSettings = new ToolStripMenuItem("アプリ設定") { Name = "OpenAppSettingsFromTray" };
        openSettings.Click += async (_, _) => { show(); await window.OpenAppSettingsAsync(); };
        var settings = new ToolStripMenuItem("設定") { Name = "TraySettings" };
        startup = new ToolStripMenuItem("Windowsサインイン時に起動") { Name = "StartAtSignIn" };
        var quit = new ToolStripMenuItem("終了") { Name = "ExitImeSync" };
        var prepareUninstall = new ToolStripMenuItem("アンインストールの準備…") { Name = "PrepareUninstall" };
        settings.DropDownItems.Add(openSettings);
        settings.DropDownItems.Add(startup);
        if (!StartupRegistration.Managed)
        {
            settings.DropDownItems.Add(new ToolStripSeparator());
            settings.DropDownItems.Add(prepareUninstall);
        }
        prepareUninstall.Click += (_, _) => uninstall();
        menu = new ContextMenuStrip();
        menu.Items.AddRange([trayStatus, new ToolStripSeparator(), manage, quick, sync, settings, new ToolStripSeparator(), quit]);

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
            quick.Enabled = window.CanSyncFromTray;
            startup.Enabled = UpdateStartup(registration.GetStatus);
        };
        startup.Click += (_, _) => UpdateStartup(() =>
            registration.SetEnabled(!IsCurrentStartup(registration.GetStatus())));
        quit.Click += (_, _) => exit();
        notification.Visible = true;
    }

    private void UpdateSyncStatus(TraySyncStatus status)
    {
        if (disposed) return;
        string state = status.Problem ? "要対応" : status.Working ? "同期を確認中" :
            status.LocalAt is null && status.CloudAt is null ? "待機中" : "確認済み";
        trayStatus.Text = state;
        notification.Icon = status.Problem ? problemIcon : status.Working ? workingIcon : icon;
        string local = status.LocalAt?.ToLocalTime().ToString("MM/dd HH:mm") ?? "記録なし";
        string cloud = status.CloudAt?.ToLocalTime().ToString("MM/dd HH:mm") ?? "記録なし";
        notification.Text = $"ImeDicSync　{state}\nPC内 {local} / PC間 {cloud}";
        if (!status.Problem) { notified = false; firstProblemAt = null; return; }
        var now = DateTimeOffset.UtcNow;
        firstProblemAt ??= now;
        if (!preferences.NotifyProblems || notified ||
            status.Conflicts == 0 && (now - firstProblemAt.Value).TotalSeconds < 30) return;
        notified = true;
        var text = status.Conflicts > 0 ? $"単語の競合が{status.Conflicts:N0}件あります。" : "同期の要確認項目が続いています。";
        notification.ShowBalloonTip(4500, "ImeDicSync", text + " 辞書管理で確認してください。", ToolTipIcon.Warning);
    }

    private void ApplyPreferences(UserPreferences settings)
    {
        preferences = settings;
        if (source is null || (activeShortcut, activeSelectionShortcut) == (settings.Shortcut, settings.SelectionShortcut)) return;
        var (oldShortcut, oldSelection) = (activeShortcut, activeSelectionShortcut);
        // Release both first, so that the two settings can exchange their keys.
        ReleaseShortcuts();
        bool registered = TryShortcut(HotKeyId, settings.Shortcut, ref activeShortcut);
        registered &= TryShortcut(SelectionHotKeyId, settings.SelectionShortcut, ref activeSelectionShortcut);
        if (registered) return;
        if (activeShortcut != settings.Shortcut && oldShortcut != activeSelectionShortcut)
            TryShortcut(HotKeyId, oldShortcut, ref activeShortcut);
        if (activeSelectionShortcut != settings.SelectionShortcut && oldSelection != activeShortcut)
            TryShortcut(SelectionHotKeyId, oldSelection, ref activeSelectionShortcut);
        notification.ShowBalloonTip(4500, "ImeDicSync", "ショートカットを登録できませんでした。設定で別のキーを選択してください。", ToolTipIcon.Warning);
    }

    private bool TryShortcut(int id, QuickRegistrationShortcut shortcut, ref QuickRegistrationShortcut active)
    {
        if (shortcut == QuickRegistrationShortcut.Disabled) return true;
        uint key = shortcut switch
        {
            QuickRegistrationShortcut.ControlAltJ => 'J',
            QuickRegistrationShortcut.ControlAltK => 'K',
            QuickRegistrationShortcut.ControlAltH => 'H',
            _ => 'U'
        };
        if (source is null || !RegisterHotKey(source.Handle, id, 0x4003, key)) return false;
        active = shortcut;
        return true;
    }

    private void ReleaseShortcuts()
    {
        if (source is null) return;
        if (activeShortcut != QuickRegistrationShortcut.Disabled) UnregisterHotKey(source.Handle, HotKeyId);
        if (activeSelectionShortcut != QuickRegistrationShortcut.Disabled) UnregisterHotKey(source.Handle, SelectionHotKeyId);
        activeShortcut = activeSelectionShortcut = QuickRegistrationShortcut.Disabled;
    }

    private void ShowRegistrationNotice(string text, bool warning)
    {
        if (!disposed) notification.ShowBalloonTip(4500, "ImeDicSync", text[..Math.Min(text.Length, 255)],
            warning ? ToolTipIcon.Warning : ToolTipIcon.Info);
    }

    private IntPtr HandleHotKey(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != 0x0312 || wParam.ToInt32() is not (HotKeyId or SelectionHotKeyId) || disposed) return IntPtr.Zero;
        handled = true;
        bool selection = wParam.ToInt32() == SelectionHotKeyId;
        window.Dispatcher.BeginInvoke(new Action(async () =>
            await (selection ? window.RegisterSelectionAsync() : window.QuickRegisterAsync())));
        return IntPtr.Zero;
    }

    private static Icon Badge(Icon original, Color color)
    {
        using var bitmap = original.ToBitmap();
        using var graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using var fill = new SolidBrush(color);
        int size = Math.Max(4, bitmap.Width / 2);
        var area = new Rectangle(bitmap.Width - size - 1, bitmap.Height - size - 1, size, size);
        graphics.FillEllipse(fill, area);
        graphics.DrawEllipse(Pens.White, area);
        IntPtr handle = bitmap.GetHicon();
        try { return (Icon)Icon.FromHandle(handle).Clone(); }
        finally { DestroyIcon(handle); }
    }

    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr window, int id);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr icon);

    private bool UpdateStartup(Func<StartupStatus> action)
    {
        try
        {
            var state = action();
            startup.Checked = IsCurrentStartup(state);
            startup.ToolTipText = state.Detail;
            return state.CanChange;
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
        if (disposed) return;
        disposed = true;
        window.TrayStatusChanged -= UpdateSyncStatus;
        window.PreferencesChanged -= ApplyPreferences;
        window.RegistrationNotice -= ShowRegistrationNotice;
        if (source is { IsDisposed: false })
        {
            ReleaseShortcuts();
            source.RemoveHook(HandleHotKey);
        }
        notification.Visible = false;
        notification.Dispose();
        menu.Dispose();
        icon.Dispose();
        workingIcon.Dispose();
        problemIcon.Dispose();
    }
}
