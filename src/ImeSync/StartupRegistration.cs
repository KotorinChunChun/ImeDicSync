using System.IO;
using Microsoft.Win32;

namespace ImeSync;

internal sealed record StartupStatus(bool Enabled, string? ExecutablePath, bool MatchesCurrentInstallation);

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
    private readonly Func<string?> readRegistration;
    private readonly Action<string?> writeRegistration;

    public StartupRegistration(string applicationDirectory)
        : this(applicationDirectory, ReadRunValue, WriteRunValue)
    {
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
        if (string.IsNullOrWhiteSpace(command))
        {
            return new StartupStatus(false, null, false);
        }

        string? registeredPath = ReadExecutablePath(command.TrimStart());
        return new StartupStatus(true, registeredPath,
            string.Equals(registeredPath, executablePath, StringComparison.OrdinalIgnoreCase));
    }

    public StartupStatus SetEnabled(bool enabled)
    {
        if (enabled && !File.Exists(executablePath))
        {
            throw new FileNotFoundException("同じフォルダーにImeDicSync.exeが見つかりません。", executablePath);
        }
        writeRegistration(enabled ? $"\"{executablePath}\" --tray" : null);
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

    private static void WriteRunValue(string? command)
    {
        if (command is null)
        {
            using var existingKey = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            existingKey?.DeleteValue(ValueName, throwOnMissingValue: false);
            return;
        }
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        key.SetValue(ValueName, command, RegistryValueKind.String);
    }
}
