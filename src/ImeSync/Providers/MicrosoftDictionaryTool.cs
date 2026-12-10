using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace ImeSync;

internal static class MicrosoftDictionaryTool
{
    internal static string Executable => Path.Combine(Environment.SystemDirectory, "IME", "IMEJP", "IMJPDCT.EXE");

    public static void Open()
    {
        string executable = Executable;
        if (!File.Exists(executable))
        {
            throw new FileNotFoundException("Microsoft IMEのユーザー辞書ツールが見つかりません。", executable);
        }

        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(executable)!
        };
        // -t opens the user dictionary list.
        startInfo.ArgumentList.Add("-t");
        try
        {
            using var process = Process.Start(startInfo)
                ?? throw new IOException("Microsoft IMEのユーザー辞書ツールを起動できませんでした。");
        }
        catch (Win32Exception ex)
        {
            throw new IOException($"Microsoft IMEのユーザー辞書ツールを起動できませんでした。{ex.Message}", ex);
        }
    }
}
