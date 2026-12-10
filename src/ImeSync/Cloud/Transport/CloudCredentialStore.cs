using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

namespace ImeSync;

internal static class CloudCredentialStore
{
    private const uint GenericType = 1;
    private const uint LocalMachinePersistence = 2;
    private const int NotFound = 1168;
    private const int MaximumBlobBytes = 2560;

    /// <summary>Every Windows credential this app writes starts with this prefix.</summary>
    internal const string AppPrefix = "ImeSync:";
    private const string CipherPrefix = "ImeSync:Cipher:";

    public static string? Read(string connectionId) => ReadTarget(Target(connectionId));

    public static void Write(string connectionId, string secret) => WriteTarget(Target(connectionId), secret);

    /// <summary>The derived sync encryption key for a connection, or null when this PC has none.</summary>
    public static byte[]? ReadCipherKey(string connectionId)
    {
        string? value = ReadTarget(CipherPrefix + CheckId(connectionId));
        var key = new byte[CloudPayloadCodec.KeySize + 3];
        return value is null ? null
            : Convert.TryFromBase64String(value, key, out int written) && written == CloudPayloadCodec.KeySize
                ? key[..written]
                : throw new InvalidDataException("保存された暗号化の鍵を読み込めません。");
    }

    public static void WriteCipherKey(string connectionId, byte[] key) =>
        WriteTarget(CipherPrefix + CheckId(connectionId), Convert.ToBase64String(key));

    /// <summary>Names of all credentials that belong to this app.</summary>
    public static IReadOnlyList<string> ListAppTargets()
    {
        if (!CredEnumerate(AppPrefix + "*", 0, out int count, out nint list))
        {
            int error = Marshal.GetLastWin32Error();
            return error == NotFound
                ? []
                : throw new IOException("Windows資格情報の一覧を取得できません。", new Win32Exception(error));
        }
        try
        {
            var names = new List<string>();
            for (int index = 0; index < count; index++)
            {
                var credential = Marshal.PtrToStructure<Credential>(Marshal.ReadIntPtr(list, index * IntPtr.Size));
                if (credential.Type == GenericType && credential.TargetName is { } name &&
                    name.StartsWith(AppPrefix, StringComparison.Ordinal))
                {
                    names.Add(name);
                }
            }
            return names;
        }
        finally
        {
            CredFree(list);
        }
    }

    public static void DeleteTarget(string target)
    {
        if (!target.StartsWith(AppPrefix, StringComparison.Ordinal))
        {
            throw new ArgumentException("ImeDicSync以外の資格情報は削除できません。", nameof(target));
        }
        if (!CredDelete(target, GenericType, 0) && Marshal.GetLastWin32Error() is int error && error != NotFound)
        {
            throw new IOException("Windows資格情報を削除できません。", new Win32Exception(error));
        }
    }

    private static string? ReadTarget(string target)
    {
        if (!CredRead(target, GenericType, 0, out nint pointer))
        {
            int error = Marshal.GetLastWin32Error();
            return error == NotFound
                ? null
                : throw new IOException("Windows資格情報から保存済みの認証情報を取得できません。", new Win32Exception(error));
        }
        try
        {
            var credential = Marshal.PtrToStructure<Credential>(pointer);
            uint length = credential.BlobSize;
            if (length is 0 or > MaximumBlobBytes || length % sizeof(char) != 0 || credential.Blob == 0)
            {
                throw new InvalidDataException("Windows資格情報に保存された認証情報を読み込めません。");
            }
            return Marshal.PtrToStringUni(credential.Blob, (int)length / sizeof(char));
        }
        finally
        {
            CredFree(pointer);
        }
    }

    private static void WriteTarget(string target, string secret)
    {
        if (string.IsNullOrWhiteSpace(secret) || secret.Length > MaximumBlobBytes / sizeof(char) || secret.Contains('\0'))
        {
            throw new ArgumentException("保存する認証情報の形式を確認してください。", nameof(secret));
        }

        nint buffer = Marshal.StringToCoTaskMemUni(secret);
        try
        {
            var credential = new Credential
            {
                Type = GenericType,
                TargetName = target,
                BlobSize = (uint)(secret.Length * sizeof(char)),
                Blob = buffer,
                Persist = LocalMachinePersistence,
                UserName = "ImeSync"
            };
            if (!CredWrite(in credential, 0))
            {
                throw new IOException("認証情報をWindows資格情報に保存できません。", new Win32Exception(Marshal.GetLastWin32Error()));
            }
        }
        finally
        {
            Marshal.ZeroFreeCoTaskMemUnicode(buffer);
        }
    }

    private static string Target(string connectionId) => "ImeSync:GitHub:" + CheckId(connectionId);

    private static string CheckId(string connectionId)
    {
        if (string.IsNullOrWhiteSpace(connectionId) || connectionId.Length > 128 || connectionId.Any(char.IsControl))
        {
            throw new ArgumentException("接続先の識別子が無効です。", nameof(connectionId));
        }
        return connectionId;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint Flags;
        public uint Type;
        public string? TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint BlobSize;
        public nint Blob;
        public uint Persist;
        public uint AttributeCount;
        public nint Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [DllImport("Advapi32.dll", EntryPoint = "CredReadW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredRead(string target, uint type, uint flags, out nint credential);

    [DllImport("Advapi32.dll", EntryPoint = "CredWriteW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWrite(in Credential credential, uint flags);

    [DllImport("Advapi32.dll", ExactSpelling = true)]
    private static extern void CredFree(nint pointer);

    [DllImport("Advapi32.dll", EntryPoint = "CredEnumerateW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredEnumerate(string filter, uint flags, out int count, out nint credentials);

    [DllImport("Advapi32.dll", EntryPoint = "CredDeleteW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDelete(string target, uint type, uint flags);
}
