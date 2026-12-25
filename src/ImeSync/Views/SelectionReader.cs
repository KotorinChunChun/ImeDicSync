using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace ImeSync;

/// <summary>Reads the text selected in the foreground application.</summary>
internal static class SelectionReader
{
    private const int MaxCharacters = 200_000;
    private static readonly int[] Modifiers = [0x10, 0x11, 0x12, 0x5B, 0x5C];

    public static async Task<string?> ReadAsync(nint clipboardOwner)
    {
        nint target = GetForegroundWindow();
        if (target == 0) return null;
        var automation = Task.Run(FromAutomation);
        if (await Task.WhenAny(automation, Task.Delay(1500)) == automation)
        {
            var (text, password) = await automation;
            if (password) return null;
            if (!string.IsNullOrWhiteSpace(text)) return text;
        }
        return await FromCopyAsync(target, clipboardOwner);
    }

    private static (string? Text, bool Password) FromAutomation()
    {
        try
        {
            var element = AutomationElement.FocusedElement;
            if (element is null) return default;
            if (element.Current.IsPassword) return (null, true);
            int process = element.Current.ProcessId;
            for (int depth = 0; element is not null && depth < 5 && element.Current.ProcessId == process; depth++)
            {
                if (element.TryGetCurrentPattern(TextPattern.Pattern, out var pattern))
                {
                    var text = string.Join('\n', ((TextPattern)pattern).GetSelection().Select(range => range.GetText(MaxCharacters)));
                    if (!string.IsNullOrWhiteSpace(text)) return (text, false);
                }
                element = TreeWalker.ControlViewWalker.GetParent(element);
            }
        }
        // Providers in other applications can fail in many ways; the copy command is tried next.
        catch (Exception error) when (error is not OutOfMemoryException) { }
        return default;
    }

    private static async Task<string?> FromCopyAsync(nint target, nint owner)
    {
        // The shortcut keys are still down at this point and would change the meaning of the copy command.
        var waiting = Stopwatch.StartNew();
        while (Modifiers.Any(key => (GetAsyncKeyState(key) & 0x8000) != 0))
        {
            if (waiting.ElapsedMilliseconds > 3000) return null;
            await Task.Delay(20);
        }
        var saved = await Task.Run(() => ClipboardSnapshot.Take(owner));
        if (saved is null || GetForegroundWindow() != target) return null;

        uint before = ClipboardSnapshot.SequenceNumber;
        // Ctrl+C would interrupt a program running in a terminal when nothing is selected there.
        if (!SendCopy()) return null;
        waiting.Restart();
        while (ClipboardSnapshot.SequenceNumber == before)
        {
            if (waiting.ElapsedMilliseconds > 1200) return null;
            await Task.Delay(20);
        }
        try
        {
            string? text = null;
            waiting.Restart();
            while (text is null && waiting.ElapsedMilliseconds < 1000)
            {
                await Task.Delay(40);
                text = await Task.Run(() => ClipboardSnapshot.ReadText(owner));
            }
            return text is null || await Task.Run(() => ClipboardSnapshot.CopiedWithoutSelection(owner)) ? null : text;
        }
        finally { await Task.Run(() => saved.Restore(owner)); }
    }

    private static bool SendCopy()
    {
        Input[] inputs = [Key(0x11, 0), Key(0x2D, 1), Key(0x2D, 3), Key(0x11, 2)];
        return SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>()) == inputs.Length;
    }

    private static Input Key(ushort key, uint flags) => new() { Type = 1, Key = key, Flags = flags };

    // The union is sized for MOUSEINPUT, its largest member on x64.
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct Input
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public ushort Key;
        [FieldOffset(12)] public uint Flags;
    }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern uint SendInput(uint count, [In] Input[] inputs, int size);
}
