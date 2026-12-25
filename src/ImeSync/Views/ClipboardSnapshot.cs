using System.Runtime.InteropServices;
using System.Text;

namespace ImeSync;

/// <summary>Copies the clipboard contents byte for byte so that they can be put back after a copy command.</summary>
internal sealed class ClipboardSnapshot
{
    private const uint UnicodeText = 13;
    private const long MaxBytes = 64L * 1024 * 1024;
    // These formats are tied to the application that placed them and are not plain memory blocks.
    private static readonly HashSet<string> OwnerBound = new(StringComparer.OrdinalIgnoreCase)
    {
        "DataObject", "Ole Private Data", "Embed Source", "Embedded Object", "Object Descriptor", "Link Source",
        "Link Source Descriptor", "Native", "OwnerLink", "ObjectLink", "FileContents"
    };

    private readonly List<(uint Format, byte[] Data)> items = [];

    public static uint SequenceNumber => GetClipboardSequenceNumber();

    /// <summary>Returns null if the contents cannot be saved completely enough to restore them.</summary>
    public static ClipboardSnapshot? Take(nint owner) => Open(owner, () =>
    {
        var result = new ClipboardSnapshot();
        long total = 0;
        int formats = 0;
        for (uint format = EnumClipboardFormats(0); format != 0; format = EnumClipboardFormats(format))
        {
            formats++;
            if (!IsMemoryBlock(format) || Bytes(format) is not { } data) continue;
            if ((total += data.Length) > MaxBytes) return null;
            result.items.Add((format, data));
        }
        return formats > 0 && result.items.Count == 0 ? null : result;
    });

    public static string? ReadText(nint owner) => Open(owner, () =>
    {
        if (Bytes(UnicodeText) is not { } data) return null;
        var text = Encoding.Unicode.GetString(data);
        int end = text.IndexOf('\0');
        return end < 0 ? text : text[..end];
    });

    /// <summary>Editors copy the whole line when nothing is selected, and mark the clipboard contents accordingly.</summary>
    public static bool CopiedWithoutSelection(nint owner) => Open(owner, () =>
    {
        if (IsClipboardFormatAvailable(RegisterClipboardFormatW("VisualStudioEditorOperationsLineCutCopyClipboardTag"))) return "1";
        return Bytes(RegisterClipboardFormatW("Chromium Web Custom MIME Data Format")) is { } data &&
            data.AsSpan().IndexOf(Encoding.Unicode.GetBytes("\"isFromEmptySelection\":true")) >= 0 ? "1" : null;
    }) is not null;

    public bool Restore(nint owner) => Open(owner, () =>
    {
        if (!EmptyClipboard()) return null;
        foreach (var (format, data) in items) Put(format, data);
        if (items.Count > 0)
        {
            // Restoring is not a new copy by the user, so keep it out of the clipboard history.
            Put(RegisterClipboardFormatW("ExcludeClipboardContentFromMonitorProcessing"), new byte[4]);
            Put(RegisterClipboardFormatW("CanIncludeInClipboardHistory"), new byte[4]);
            Put(RegisterClipboardFormatW("CanUploadToCloudClipboard"), new byte[4]);
        }
        return "1";
    }) is not null;

    private static T? Open<T>(nint owner, Func<T?> action) where T : class
    {
        for (int attempt = 0; attempt < 20; attempt++)
        {
            if (OpenClipboard(owner))
            {
                try { return action(); }
                finally { CloseClipboard(); }
            }
            Thread.Sleep(25);
        }
        return null;
    }

    private static bool IsMemoryBlock(uint format)
    {
        if (format is 2 or 3 or 9 or 14 or (>= 0x80 and <= 0x8E) or (>= 0x200 and <= 0x3FF)) return false;
        if (format < 0xC000) return true;
        var name = new StringBuilder(256);
        return GetClipboardFormatNameW(format, name, name.Capacity) == 0 || !OwnerBound.Contains(name.ToString());
    }

    private static byte[]? Bytes(uint format)
    {
        nint handle = GetClipboardData(format);
        if (handle == 0) return null;
        nuint size = GlobalSize(handle);
        if (size == 0 || size > (nuint)MaxBytes) return null;
        nint pointer = GlobalLock(handle);
        if (pointer == 0) return null;
        try
        {
            var data = new byte[(int)size];
            Marshal.Copy(pointer, data, 0, data.Length);
            return data;
        }
        finally { GlobalUnlock(handle); }
    }

    private static void Put(uint format, byte[] data)
    {
        nint handle = GlobalAlloc(0x0002, (nuint)data.Length);
        if (handle == 0) return;
        nint pointer = GlobalLock(handle);
        if (pointer != 0)
        {
            Marshal.Copy(data, 0, pointer, data.Length);
            GlobalUnlock(handle);
            // The system owns the block once this succeeds.
            if (SetClipboardData(format, handle) != 0) return;
        }
        GlobalFree(handle);
    }

    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool OpenClipboard(nint owner);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll")] private static extern uint EnumClipboardFormats(uint format);
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern nint GetClipboardData(uint format);
    [DllImport("user32.dll")] private static extern nint SetClipboardData(uint format, nint memory);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormatW(string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClipboardFormatNameW(uint format, StringBuilder name, int length);
    [DllImport("kernel32.dll")] private static extern nint GlobalAlloc(uint flags, nuint size);
    [DllImport("kernel32.dll")] private static extern nint GlobalFree(nint memory);
    [DllImport("kernel32.dll")] private static extern nuint GlobalSize(nint memory);
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint memory);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GlobalUnlock(nint memory);
}
