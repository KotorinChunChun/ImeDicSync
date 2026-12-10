using System.IO;
using System.Runtime.InteropServices;

// Resolve every P/Invoke target (winsqlite3, advapi32, ole32, shell32) from System32 only,
// so a same-named DLL placed next to the executable is never loaded.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace ImeSync;

internal static class AppInfo
{
    public const string Name = "ImeDicSync";

    // Kept from the former name ImeSync so existing settings, history and credentials keep working.
    private const string StateFolderName = "ImeSync";

    public static string Version { get; } = typeof(AppInfo).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    public static string WindowTitle(string window) => $"{window} - {Name} - v{Version}";

    public static string DefaultStateDirectory() =>
        Environment.GetEnvironmentVariable("IMESYNC_STATE_DIRECTORY")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), StateFolderName);
}
