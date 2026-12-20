using System.IO;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Win32;

namespace ImeSync;

internal sealed record StartupStatus(bool Enabled, string? ExecutablePath, bool MatchesCurrentInstallation,
    bool CanChange = true, string Detail = "");

internal interface IStartupRegistration
{
    StartupStatus GetStatus();
    StartupStatus SetEnabled(bool enabled);
}

internal sealed class StartupRegistration : IStartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "ImeSync";
    private readonly string executablePath;
    private readonly string? helper;
    internal static bool Managed => File.Exists(Path.Combine(AppContext.BaseDirectory, "tool.json")) ||
        File.Exists(Path.Combine(AppContext.BaseDirectory, "unins000.exe"));
    private readonly Func<string?> readRegistration;
    private readonly Action<string?> writeRegistration;

    public StartupRegistration(string applicationDirectory)
        : this(applicationDirectory, ReadRunValue, RemoveLegacyEntry)
    {
        if (Managed) helper = Path.Combine(applicationDirectory, "maintenance", "KotorinToys.Maintenance.exe");
    }

    internal StartupRegistration(string applicationDirectory, Func<string?> readRegistration, Action<string?> writeRegistration)
    {
        executablePath = Path.GetFullPath(Path.Combine(applicationDirectory, "ImeDicSync.exe"));
        this.readRegistration = readRegistration;
        this.writeRegistration = writeRegistration;
    }

    public StartupStatus GetStatus()
    {
        string? command = readRegistration();
        if (helper != null)
        {
            var state = InvokeMaintenance("startup-status");
            if (!string.IsNullOrWhiteSpace(command) && !state.Enabled)
                return state with { CanChange = false, Detail = "旧版でサインイン時の起動を解除してください。" };
            return state;
        }
        if (string.IsNullOrWhiteSpace(command))
        {
            return new StartupStatus(false, null, false, false, "自動起動の新規設定には管理用セットアップが必要です。");
        }

        string? registeredPath = ReadExecutablePath(command.TrimStart());
        bool own = string.Equals(command, $"\"{executablePath}\" --tray", StringComparison.OrdinalIgnoreCase);
        return new StartupStatus(true, registeredPath, own, own,
            own ? "旧版の自動起動を解除できます。" : "別の配置の自動起動は変更できません。");
    }

    public StartupStatus SetEnabled(bool enabled)
    {
        if (enabled && !File.Exists(executablePath))
        {
            throw new FileNotFoundException("同じフォルダーにImeDicSync.exeが見つかりません。", executablePath);
        }
        var current = GetStatus();
        if (!current.CanChange) throw new IOException(current.Detail);
        if (helper != null) return InvokeMaintenance(enabled ? "startup-enable" : "startup-disable");
        if (enabled) throw new IOException("管理用セットアップから導入してください。");
        writeRegistration(null);
        return GetStatus();
    }

    private static string? ReadExecutablePath(string command)
    {
        int end;
        int start;
        if (command.StartsWith('"'))
        {
            start = 1;
            end = command.IndexOf('"', start);
            if (end < 0 || (end + 1 < command.Length && !char.IsWhiteSpace(command[end + 1])))
            {
                return null;
            }
        }
        else
        {
            start = 0;
            end = command.IndexOfAny([' ', '\t']);
            if (end < 0)
            {
                end = command.Length;
            }
        }

        string path = command[start..end];
        try
        {
            return Path.IsPathFullyQualified(path) ? Path.GetFullPath(path) : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static string? ReadRunValue()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName) as string;
    }

    private static void RemoveLegacyEntry(string? unused)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        string expected = $"\"{Path.Combine(AppContext.BaseDirectory, "ImeDicSync.exe")}\" --tray";
        if (!string.Equals(key?.GetValue(ValueName) as string, expected, StringComparison.OrdinalIgnoreCase))
            throw new IOException("旧版の自動起動が変更されました。");
        key!.DeleteValue(ValueName);
    }

    private sealed record MaintenanceState(bool Enabled, bool CanChange, string Detail);

    private StartupStatus InvokeMaintenance(string operation)
    {
        try
        {
            var start = new ProcessStartInfo(helper!)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8,
                ArgumentList = { "--product", AppInfo.Name, "--root", AppContext.BaseDirectory, "--operation", operation }
            };
            using var process = Process.Start(start) ?? throw new IOException("保守補助を起動できません。");
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(10000)) throw new IOException("自動起動の確認がタイムアウトしました。設定を再確認してください。");
            if (process.ExitCode != 0) throw new IOException(error.GetAwaiter().GetResult().Trim());
            var state = JsonSerializer.Deserialize<MaintenanceState>(output.GetAwaiter().GetResult())
                ?? throw new IOException("自動起動の状態が不明です。");
            return new StartupStatus(state.Enabled, state.Enabled ? executablePath : null, state.Enabled, state.CanChange, state.Detail);
        }
        catch (Exception ex) when (ex is JsonException or System.ComponentModel.Win32Exception)
        {
            throw new IOException("自動起動の保守補助を確認してください。", ex);
        }
    }
}
