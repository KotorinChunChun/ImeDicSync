using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace ImeProbe;

internal sealed class CandidateProbe : Form
{
    private const uint ProcessOnly = 0x10000000;
    private static readonly Guid KeyboardCategory = new("34745c63-b2f0-4784-8b67-5e12c8701a31");
    private static readonly Guid ProfilesClass = new("33c53a50-f456-4884-b049-85fd643ecfed");

    private readonly TextBox input = new() { Dock = DockStyle.Fill, Multiline = true, Font = new Font("Yu Gothic UI", 22) };
    private readonly Guid imeClass;
    private readonly Guid imeProfile;
    private readonly string[] args;
    private int exitCode = 1;

    private CandidateProbe(string[] args)
    {
        this.args = args;
        (imeClass, imeProfile) = args[1] switch
        {
            "google" => (new Guid("D5A86FD5-5308-47EA-AD16-9C4EB160EC3C"), new Guid("773EB24E-CA1D-4B1B-B420-FA985BB0B80D")),
            "microsoft" => (new Guid("03B5835F-F03C-411B-9CE2-AA23E1171E36"), new Guid("A76C93D9-5523-4E90-AAFA-4DB112F9AC76")),
            _ => throw new ArgumentException("IMEは google または microsoft を指定してください。")
        };
        if (args[2].Length == 0 || args[2].Any(letter => letter is < 'a' or > 'z'))
        {
            throw new ArgumentException("ローマ字には英小文字を指定してください。");
        }

        Text = "変換候補検証 - ImeSync - v0.2611.0";
        ClientSize = new Size(750, 300);
        StartPosition = FormStartPosition.CenterScreen;
        Controls.Add(input);
    }

    public static int Run(string[] args)
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        Application.EnableVisualStyles();
        using var window = new CandidateProbe(args);
        Application.Run(window);
        return window.exitCode;
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        object report;
        try
        {
            report = await ObserveAsync();
            exitCode = 0;
        }
        catch (Exception error)
        {
            report = new { ime = args[1], error = error.Message, hresult = $"0x{error.HResult:X8}" };
        }

        var json = JsonSerializer.Serialize(report);
        File.WriteAllText(args[5], json);
        Console.WriteLine(json);
        Close();
    }

    private async Task<object> ObserveAsync()
    {
        Activate();
        input.Focus();
        await Task.Delay(300);
        RequireFocus();

        var profiles = (IProfiles)Activator.CreateInstance(Type.GetTypeFromCLSID(ProfilesClass)!)!;
        int activated = profiles.ActivateProfile(1, 0x0411, imeClass, imeProfile, 0, ProcessOnly);
        Marshal.ThrowExceptionForHR(activated);
        if (activated != 0)
        {
            throw new InvalidOperationException($"IMEプロファイル起動結果 0x{activated:X8}");
        }

        await Task.Delay(300);
        VerifyProfile(profiles);
        input.ImeMode = ImeMode.Hiragana;
        await Task.Delay(200);
        string reading;
        string converted;
        string[] candidates;
        try
        {
            Send(args[2]);
            await Task.Delay(350);
            reading = ReadComposition();
            if (reading != args[3])
            {
                throw new InvalidOperationException($"未確定の読みを確認できません。値=[{reading}]");
            }

            Send(" ");
            await Task.Delay(350);
            converted = ReadComposition();
            candidates = ReadCandidates();
            if (candidates.Length == 0)
            {
                Send(" ");
                await Task.Delay(350);
                candidates = ReadCandidates();
            }

            VerifyProfile(profiles);
        }
        finally
        {
            if (GetForegroundWindow() == Handle && input.Focused)
            {
                Send("{ESC}{ESC}");
            }
        }

        return new
        {
            ime = args[1],
            reading,
            converted,
            candidateCount = candidates.Length,
            contains = converted == args[4] || candidates.Contains(args[4]),
            observation = candidates.Length > 0 ? "candidate-list" : "uncommitted-first-candidate"
        };
    }

    private void VerifyProfile(IProfiles profiles)
    {
        Marshal.ThrowExceptionForHR(profiles.GetActiveProfile(KeyboardCategory, out var profile));
        if (profile.Class != imeClass || profile.Id != imeProfile)
        {
            throw new InvalidOperationException($"異なるIMEが有効です。{profile.Class:B} {profile.Id:B}");
        }
    }

    private void RequireFocus()
    {
        if (GetForegroundWindow() != Handle || !input.Focused)
        {
            throw new InvalidOperationException("検証窓に入力フォーカスがないため中止しました。");
        }
    }

    private void Send(string keys)
    {
        RequireFocus();
        SendKeys.SendWait(keys);
    }

    private string ReadComposition()
    {
        var context = ImmGetContext(input.Handle);
        if (context == 0)
        {
            return string.Empty;
        }
        try
        {
            int size = ImmGetCompositionString(context, 8, null, 0);
            if (size <= 0)
            {
                return string.Empty;
            }
            var bytes = new byte[size];
            int count = ImmGetCompositionString(context, 8, bytes, size);
            return count > 0 ? Encoding.Unicode.GetString(bytes, 0, count) : string.Empty;
        }
        finally
        {
            ImmReleaseContext(input.Handle, context);
        }
    }

    private string[] ReadCandidates()
    {
        if (GetThreadManager(out var manager) >= 0 && manager is IUiElements elements &&
            elements.EnumUIElements(out var enumerator) >= 0 && enumerator is not null)
        {
            var values = new List<string>();
            while (enumerator.Next(1, out var element, out uint fetched) == 0 && fetched == 1)
            {
                if (element is not ICandidates list || list.GetCount(out uint count) != 0 || count > 10000)
                {
                    continue;
                }
                for (uint index = 0; index < count; index++)
                {
                    if (list.GetString(index, out var candidate) == 0)
                    {
                        values.Add(candidate);
                    }
                }
            }
            if (values.Count > 0)
            {
                return values.ToArray();
            }
        }

        var context = ImmGetContext(input.Handle);
        if (context == 0)
        {
            return [];
        }
        try
        {
            uint size = ImmGetCandidateList(context, 0, null, 0);
            if (size < 24 || size > 1024 * 1024)
            {
                return [];
            }
            var bytes = new byte[size];
            if (ImmGetCandidateList(context, 0, bytes, size) < 24)
            {
                return [];
            }
            uint count = BitConverter.ToUInt32(bytes, 8);
            if (count > (size - 24) / sizeof(uint))
            {
                return [];
            }
            var values = new List<string>();
            for (int index = 0; index < count; index++)
            {
                uint offset = BitConverter.ToUInt32(bytes, 24 + index * sizeof(uint));
                if (offset < size && offset % 2 == 0)
                {
                    var text = Encoding.Unicode.GetString(bytes, (int)offset, (int)((size - offset) & ~1u));
                    values.Add(text.Split('\0', 2)[0]);
                }
            }
            return values.ToArray();
        }
        finally
        {
            ImmReleaseContext(input.Handle, context);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Profile
    {
        public uint Type;
        public ushort Language;
        public Guid Class;
        public Guid Id;
        public Guid Category;
        public nint Substitute;
        public uint Capabilities;
        public nint KeyboardLayout;
        public uint Flags;
    }

    [ComImport, Guid("71c6e74c-0f28-11d8-a82a-00065b84435c"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IProfiles
    {
        [PreserveSig] int ActivateProfile(uint type, ushort language, in Guid clsid, in Guid profile, nint layout, uint flags);
        void DeactivateProfile();
        void GetProfile();
        void EnumProfiles();
        void ReleaseInputProcessor();
        void RegisterProfile();
        void UnregisterProfile();
        [PreserveSig] int GetActiveProfile(in Guid category, out Profile profile);
    }

    [ComImport, Guid("ea1ea135-19df-11d7-a6d2-00065b84435c"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUiElements
    {
        void BeginUIElement();
        void UpdateUIElement();
        void EndUIElement();
        void GetUIElement();
        [PreserveSig] int EnumUIElements(out IEnumElements? elements);
    }

    [ComImport, Guid("887aa91e-acba-4931-84da-3c5208cf543f"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEnumElements
    {
        void Clone();
        [PreserveSig] int Next(uint count, [MarshalAs(UnmanagedType.IUnknown)] out object? element, out uint fetched);
    }

    [ComImport, Guid("ea1ea138-19df-11d7-a6d2-00065b84435c"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICandidates
    {
        void GetDescription();
        void GetGuid();
        void Show();
        void IsShown();
        void GetUpdatedFlags();
        void GetDocumentMgr();
        [PreserveSig] int GetCount(out uint count);
        void GetSelection();
        [PreserveSig] int GetString(uint index, [MarshalAs(UnmanagedType.BStr)] out string text);
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("msctf.dll", EntryPoint = "TF_GetThreadMgr")]
    private static extern int GetThreadManager([MarshalAs(UnmanagedType.IUnknown)] out object? manager);

    [DllImport("imm32.dll")]
    private static extern nint ImmGetContext(nint window);

    [DllImport("imm32.dll")]
    private static extern bool ImmReleaseContext(nint window, nint context);

    [DllImport("imm32.dll", EntryPoint = "ImmGetCompositionStringW")]
    private static extern int ImmGetCompositionString(nint context, uint index, [Out] byte[]? buffer, int size);

    [DllImport("imm32.dll", EntryPoint = "ImmGetCandidateListW")]
    private static extern uint ImmGetCandidateList(nint context, uint index, [Out] byte[]? buffer, uint size);
}
