using System.Security.Principal;
using System.Windows;

namespace ImeSync;

public partial class App : Application
{
    private Mutex? instance;
    private EventWaitHandle? activation;
    private RegisteredWaitHandle? activationWait;
    private LocalDictionaryService? service;
    private TrayHost? tray;
    private bool exiting;
    private System.Windows.Forms.Control? managementDispatcher;
    private KotorinToys.Integration.ManagementEndpoint? management;

    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args.FirstOrDefault() == MicrosoftCopyCheck.WorkerArgument)
        {
            Shutdown(MicrosoftCopyCheck.RunWorker(e.Args));
            return;
        }
        base.OnStartup(e);
        using var identity = WindowsIdentity.GetCurrent();
        string name = $@"Local\ImeSync-{identity.User!.Value}";
        bool startInTray = e.Args.Contains("--tray", StringComparer.OrdinalIgnoreCase) ||
            e.Args.Contains("--startup", StringComparer.OrdinalIgnoreCase);
        // Create the event first so a second launch can signal before the owner has a window.
        activation = new EventWaitHandle(false, EventResetMode.AutoReset, name + ".Activate");
        var candidate = new Mutex(false, name);
        if (!TryAcquire(candidate))
        {
            if (!startInTray)
            {
                activation.Set();
            }
            candidate.Dispose();
            Shutdown();
            return;
        }
        instance = candidate;

        service = ImeSyncHost.Create(ImeSyncHost.DefaultStateDirectory());
        var window = new MainWindow(service);
        MainWindow = window;
        window.RequestUninstall = ShowUninstall;
        window.Closing += (_, args) =>
        {
            if (!exiting)
            {
                args.Cancel = true;
                window.HideToTray();
            }
        };
        tray = new TrayHost(window, ShowDictionaryManagement, ExitApplication, ShowUninstall);
        activationWait = ThreadPool.RegisterWaitForSingleObject(activation,
            (_, _) => Dispatcher.InvokeAsync(ShowDictionaryManagement), null, Timeout.Infinite, executeOnlyOnce: false);
        _ = window.InitializeAsync();
        // WPF と同じ UI スレッドのメッセージループに共通管理窓口を接続する。
        managementDispatcher = new System.Windows.Forms.Control();
        management = new KotorinToys.Integration.ManagementEndpoint("ime-dic-sync", managementDispatcher,
            ShowDictionaryManagement, () =>
            {
                // 受理応答から実際の終了までに同期が始まった場合も中断しない。
                if (StopBlockReason() is null) ExitApplication();
            }, StopBlockReason);

        string? StopBlockReason() => exiting || Windows.OfType<Window>().Any(other => other != window && other.IsVisible)
            ? "別の画面を閉じてから終了してください。" : window.ManagementStopBlockReason();
        if (!startInTray)
        {
            ShowDictionaryManagement();
        }
    }

    private static bool TryAcquire(Mutex mutex)
    {
        try
        {
            return mutex.WaitOne(0);
        }
        catch (AbandonedMutexException)
        {
            return true;
        }
    }

    private void ShowDictionaryManagement()
    {
        if (exiting || MainWindow is not { } window)
        {
            return;
        }
        if (!window.IsVisible)
        {
            window.Show();
        }
        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }
        window.Activate();
    }

    private UninstallWindow? uninstallWindow;

    private void ShowUninstall()
    {
        if (exiting)
        {
            return;
        }
        if (uninstallWindow is { } open)
        {
            open.Activate();
            return;
        }
        var uninstaller = AppUninstaller.ForCurrentUser(runningInApp: true);
        uninstallWindow = new UninstallWindow(uninstaller.Plan, confirm =>
        {
            // Stop syncing and release the settings files before they are deleted.
            StopForUninstall();
            return uninstaller.Apply(confirm);
        });
        uninstallWindow.Closed += (_, _) => uninstallWindow = null;
        uninstallWindow.Finished += (_, _) => ExitApplication();
        uninstallWindow.Show();
        uninstallWindow.Activate();
    }

    private void StopForUninstall()
    {
        exiting = true;
        // Closing the window stops its auto-sync timer. The app exits when the uninstall window reports Finished.
        MainWindow?.Close();
        activationWait?.Unregister(null);
        activationWait = null;
        tray?.Dispose();
        tray = null;
        service?.Dispose();
        service = null;
    }

    private void ExitApplication()
    {
        exiting = true;
        Shutdown();
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        if (!e.Cancel)
        {
            exiting = true;
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        exiting = true;
        activationWait?.Unregister(null);
        management?.Dispose();
        managementDispatcher?.Dispose();
        activation?.Dispose();
        tray?.Dispose();
        service?.Dispose();
        instance?.ReleaseMutex();
        instance?.Dispose();
        base.OnExit(e);
    }
}
