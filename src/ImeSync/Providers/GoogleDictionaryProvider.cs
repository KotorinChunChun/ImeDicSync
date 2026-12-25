using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace ImeSync;

/// <summary>Names and folders that differ between the builds of Mozc.</summary>
internal sealed record MozcProduct(string DataFolder, string ToolName, string? TestedVersion)
{
    public static MozcProduct Google { get; } = new(Path.Combine("Google", "Google Japanese Input"), "GoogleIMEJaTool", "3.35.6350.0");
    public static MozcProduct Mozc { get; } = new("Mozc", "mozc_tool", "3.35.6354.100");
}

internal sealed class GoogleDictionaryProvider : IDictionaryProvider, IDictionaryLifecycleProvider, IStandaloneDictionaryRemovalProvider
{
    // Values are the consecutive PosType enum codes in Mozc user_dictionary_storage.proto.
    internal static IReadOnlyList<PartOfSpeech> Positions { get; } = new[]
    {
        "品詞なし", "名詞", "短縮よみ", "サジェストのみ", "固有名詞", "人名", "姓", "名", "組織", "地名",
        "名詞サ変", "名詞形動", "数", "アルファベット", "記号", "顔文字", "副詞", "連体詞", "接続詞", "感動詞",
        "接頭語", "助数詞", "接尾一般", "接尾人名", "接尾地名", "動詞ワ行五段", "動詞カ行五段", "動詞サ行五段",
        "動詞タ行五段", "動詞ナ行五段", "動詞マ行五段", "動詞ラ行五段", "動詞ガ行五段", "動詞バ行五段",
        "動詞ハ行四段", "動詞一段", "動詞カ変", "動詞サ変", "動詞ザ変", "動詞ラ変", "形容詞", "終助詞",
        "句読点", "独立語", "抑制単語"
    }.Select((name, index) => new PartOfSpeech((uint)index, name)).ToArray();

    private readonly bool isolated;
    private readonly string database;
    private readonly string recoveryDirectory;
    private readonly string marker;
    private readonly string mutexName;
    private readonly string stateDirectory;
    private readonly MozcProduct product;
    private const int MaxReadBytes = 512 * 1024 * 1024;

    public ImeKind Kind => ImeKind.Google;
    public IReadOnlyList<PartOfSpeech> GetPartsOfSpeech() => Positions;

    internal GoogleDictionaryProvider(string stateDirectory, string? databasePath = null, MozcProduct? product = null)
    {
        this.product = product ?? MozcProduct.Google;
        isolated = databasePath is not null;
        this.stateDirectory = Path.GetFullPath(stateDirectory);
        database = ResolveDatabasePath(databasePath, this.product);
        string pathHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(database.ToUpperInvariant())));
        recoveryDirectory = Path.Combine(Path.GetFullPath(stateDirectory), "Google", pathHash);
        marker = Path.Combine(recoveryDirectory, "reload.pending");
        mutexName = @"Local\ImeSync.Google." + pathHash;
    }

    private static string ResolveDatabasePath(string? databasePath, MozcProduct product) =>
        Path.GetFullPath(databasePath ?? Path.Combine(LocalAppDataLow(), product.DataFolder, "user_dictionary.db"));

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(in Guid id, uint flags, nint token, out nint path);

    private static string LocalAppDataLow()
    {
        Guid id = new("A520A1A4-1780-4FF6-BD18-167343C5AF16");
        int result = SHGetKnownFolderPath(in id, 0, 0, out var path);
        try
        {
            Marshal.ThrowExceptionForHR(result);
            return Marshal.PtrToStringUni(path) ?? throw new DirectoryNotFoundException("LocalAppDataLowが見つかりません。");
        }
        finally { Marshal.FreeCoTaskMem(path); }
    }

    internal bool HasPendingReload => File.Exists(marker);

    public IReadOnlyList<ImeDictionary> Read()
    {
        try
        {
            byte[] contents = ReadDatabase();
            // Google writes the empty protobuf after removing the final user dictionary.
            // A missing dictionary ID still blocks synchronization for an existing link.
            return contents.Length == 0 ? [] : new GoogleDictionaryImage(contents).Snapshot();
        }
        catch (FileNotFoundException) { return Array.Empty<ImeDictionary>(); }
        catch (DirectoryNotFoundException) { return Array.Empty<ImeDictionary>(); }
    }

    internal static GoogleDictionaryDiagnostics Diagnose(string? databasePath = null, string? stateDirectory = null)
    {
        string? approved = GoogleWriteApproval.Read(stateDirectory ?? AppInfo.DefaultStateDirectory());
        var (toolStatus, toolVersion, canWrite) = DiagnoseTool(approved);
        var report = new GoogleDictionaryDiagnostics(
            AppInfo.Version,
            Environment.OSVersion.Version.ToString(), RuntimeInformation.OSArchitecture.ToString(),
            toolStatus, toolVersion, canWrite) { GoogleApprovedVersion = approved };
        string path;
        try
        {
            path = ResolveDatabasePath(databasePath, MozcProduct.Google);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or ExternalException or NotSupportedException)
        {
            return report with { Outcome = "path-error", Stage = "path", Reason = "database-path-unavailable" };
        }

        long? databaseBytes = null;
        try
        {
            byte[] data = ReadDatabase(path, out databaseBytes);
            if (data.Length == 0)
                return report with { Outcome = "empty", DatabaseBytes = 0 };
            var image = new GoogleDictionaryImage(data);
            report = report with { DatabaseBytes = databaseBytes };
            return image.FirstExcludedEntry is { } issue
                ? (report with { Outcome = "partial", ExcludedEntryCount = image.ExcludedEntryCount }).WithIssue(issue)
                : report;
        }
        catch (FileNotFoundException)
        {
            return report with { Outcome = "missing", Stage = "read", Reason = "database-not-found" };
        }
        catch (DirectoryNotFoundException)
        {
            return report with { Outcome = "missing", Stage = "read", Reason = "database-folder-not-found" };
        }
        catch (InvalidDataException) when (databaseBytes > MaxReadBytes)
        {
            return report with
            {
                Outcome = "size-limit", DatabaseBytes = databaseBytes, Stage = "read", Reason = "database-too-large"
            };
        }
        catch (InvalidDataException error)
        {
            var issue = error.Data[typeof(GoogleDictionaryFormatIssue)] as GoogleDictionaryFormatIssue;
            return (report with
            {
                Outcome = issue?.Stage == "read" ? "read-error" : "format-error", DatabaseBytes = databaseBytes,
            }).WithIssue(issue);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            string reason = error switch
            {
                UnauthorizedAccessException => "access-denied",
                EndOfStreamException => "unexpected-end-of-file",
                _ when (error.HResult & 0xffff) is 32 or 33 => "sharing-violation",
                _ => "io-error"
            };
            return report with
            {
                Outcome = "read-error", DatabaseBytes = databaseBytes, Stage = "read", Reason = reason,
                HResult = $"0x{error.HResult:X8}"
            };
        }
    }

    private static (string Status, string? Version, bool? WriteSupported) DiagnoseTool(string? approved)
    {
        try
        {
            var version = FileVersionInfo.GetVersionInfo(FindToolPath(MozcProduct.Google));
            string numericVersion = FormattableString.Invariant(
                $"{version.FileMajorPart}.{version.FileMinorPart}.{version.FileBuildPart}.{version.FilePrivatePart}");
            return ("found", numericVersion, version.FileVersion == MozcProduct.Google.TestedVersion ||
                (approved is not null && version.FileVersion == approved));
        }
        catch (FileNotFoundException) { return ("missing", null, null); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or System.ComponentModel.Win32Exception)
        {
            return ("unavailable", null, null);
        }
    }

    internal void OpenTool()
    {
        EnsureToolClosed();
        using var process = Process.Start(StartInfo(FindToolPath()))
            ?? throw new IOException("Google辞書ツールを起動できません。");
    }

    private byte[] ReadDatabase() => ReadDatabase(database, out _);

    private static byte[] ReadDatabase(string path, out long? length)
    {
        length = null;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        length = stream.Length;
        if (length > MaxReadBytes) throw new InvalidDataException("Google辞書の読み込み上限を超えています。");
        byte[] data = new byte[(int)length.Value];
        stream.ReadExactly(data);
        if (stream.ReadByte() >= 0)
            throw default(GoogleDictionaryFormatLocation).Corrupt("file-grew-during-read", data.Length, stage: "read");
        return data;
    }

    public void Apply(DictionaryId id, IReadOnlyList<WordChange> changes, string? expectedIdentity = null)
    {
        ulong value = ParseId(id);
        if (expectedIdentity is not null && expectedIdentity != id.Value)
            throw new InvalidOperationException("Googleユーザー辞書が切り替わりました。");
        UpdateStorage(image => image.Apply(value, changes));
    }

    public void EnsureDictionary(DictionaryId id, string name)
    {
        ulong value = ParseId(id);
        UpdateStorage(image => image.EnsureDictionary(value, name), allowEmpty: true, createDatabase: true);
    }

    public void DeleteDictionary(DictionaryId id)
    {
        ulong value = ParseId(id);
        UpdateStorage(image => image.DeleteDictionary(value), allowEmpty: true);
    }

    public bool CanRemoveStandaloneDictionary(DictionaryId id) => id.Ime == Kind &&
        ulong.TryParse(id.Value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong value) && value != 0;

    public void RemoveStandaloneDictionary(DictionaryId id, Guid operationId) => DeleteDictionary(id);

    private ulong ParseId(DictionaryId id)
    {
        if (id.Ime != Kind || !ulong.TryParse(id.Value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong value) || value == 0)
            throw new ArgumentException("Google辞書IDが正しくありません。", nameof(id));
        return value;
    }

    private void UpdateStorage(Func<GoogleDictionaryImage, byte[]?> update, bool allowEmpty = false, bool createDatabase = false)
    {
        UnderGate(() =>
        {
            if (!isolated)
            {
                EnsureToolClosed();
                WritableToolPath();
            }
            if (createDatabase)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(database)!);
            }
            // Mozc ProcessMutex opens <profile>/<basename>.lock with write access,
            // FILE_SHARE_READ and FILE_FLAG_DELETE_ON_CLOSE. Competing writers are rejected.
            using var storageLock = OpenStorageLock(allowEmpty && !createDatabase);
            if (storageLock is null) return;
            if (!isolated) EnsureToolClosed();
            byte[]? original = ReadDatabaseIfPresent();
            if (!allowEmpty && original is null) throw new FileNotFoundException("Google辞書のDBが見つかりません。", database);
            if (!allowEmpty && original!.Length == 0)
                throw default(GoogleDictionaryFormatLocation).Corrupt("empty-database", stage: "read");
            byte[]? updated = update(new GoogleDictionaryImage(original ?? []));
            if (updated is null) return;
            if (updated.Length > 256L * 1024 * 1024)
                throw new IOException("変更後のGoogle辞書が変換器の読み込み上限を超えています。");
            EnsureRecoveryDirectory();
            if (original is not null)
            {
                AtomicFile.Write(Path.Combine(recoveryDirectory, "previous.db"),
                    stream => stream.Write(original), verify: stream => VerifyBackup(stream, original));
            }
            // A crash between these two writes may cause an extra reload. The
            // reverse order could leave a changed dictionary unapplied indefinitely.
            if (!HasPendingReload) WriteAtomic(marker, [1]);
            byte[]? current = ReadDatabaseIfPresent();
            if (original is null ? current is not null : current is null || !current.AsSpan().SequenceEqual(original))
                throw new IOException("保存中にGoogle辞書が変更されました。再読込してください。");
            WriteAtomic(database, updated, replaceExisting: original is not null, overwrite: false);
            byte[] verified = ReadDatabase();
            if (!verified.AsSpan().SequenceEqual(updated)) throw new IOException("Google辞書の保存結果が一致しません。");
            _ = new GoogleDictionaryImage(verified);
        });
    }

    internal static void VerifyBackup(Stream backup, ReadOnlySpan<byte> original)
    {
        const string mismatch = "Google辞書のバックアップが元の内容と一致しないため、保存を中止しました。";
        if (backup.Length != original.Length) throw new IOException(mismatch);
        Span<byte> buffer = stackalloc byte[8192];
        while (!original.IsEmpty)
        {
            var block = buffer[..Math.Min(buffer.Length, original.Length)];
            backup.ReadExactly(block);
            if (!block.SequenceEqual(original[..block.Length])) throw new IOException(mismatch);
            original = original[block.Length..];
        }
    }

    private byte[]? ReadDatabaseIfPresent()
    {
        try { return ReadDatabase(); }
        catch (FileNotFoundException) { return null; }
    }

    private FileStream? OpenStorageLock(bool allowMissingDirectory)
    {
        try { return new FileStream(database + ".lock", FileMode.OpenOrCreate, FileAccess.Write,
            FileShare.Read, 1, FileOptions.DeleteOnClose); }
        catch (DirectoryNotFoundException) when (allowMissingDirectory) { return null; }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33)
        {
            throw new IOException("Google辞書が使用中です。辞書ツールを閉じてから再試行してください。", ex);
        }
    }

    private void EnsureRecoveryDirectory()
    {
        var directory = new DirectoryInfo(recoveryDirectory);
        if (directory.Exists) return;
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User ?? throw new UnauthorizedAccessException("Windowsユーザーを確認できません。");
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        foreach (var principal in new[] { sid, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) })
            security.AddAccessRule(new FileSystemAccessRule(principal, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        directory.Parent!.Create();
        directory.Create(security);
    }

    private static void WriteAtomic(string target, byte[] data, bool replaceExisting = false, bool overwrite = true) =>
        AtomicFile.WriteAllBytes(target, data, replaceExisting, overwrite);

    private void UnderGate(Action action)
    {
        using var mutex = new Mutex(false, mutexName);
        bool acquired;
        try { acquired = mutex.WaitOne(0); }
        catch (AbandonedMutexException) { acquired = true; }
        if (!acquired) throw new IOException("Google辞書への別の操作を処理中です。");
        try { action(); }
        finally { mutex.ReleaseMutex(); }
    }

    internal void Reload()
    {
        UnderGate(() =>
        {
            if (!HasPendingReload) return;
            if (isolated) throw new InvalidOperationException("隔離辞書では製品の辞書ツールを起動できません。");
            EnsureToolClosed();
            using var process = Process.Start(StartInfo(WritableToolPath()))
                ?? throw new IOException("Google辞書ツールを起動できません。");
            var timeout = Stopwatch.StartNew();
            bool ready = process.WaitForInputIdle(5000);
            while (ready && timeout.ElapsedMilliseconds < 10000)
            {
                process.Refresh();
                if (process.HasExited) throw new IOException("Google辞書ツールが表示前に終了しました。");
                if (process.MainWindowHandle != IntPtr.Zero)
                {
                    if (!process.CloseMainWindow() || !process.WaitForExit(10000) || process.ExitCode != 0)
                        throw new IOException("Google辞書ツールの通常終了を確認できません。");
                    File.Delete(marker);
                    return;
                }
                Thread.Sleep(100);
            }
            throw new IOException("Google辞書ツールの初期表示を確認できません。");
        });
    }

    private static ProcessStartInfo StartInfo(string toolPath)
    {
        var start = new ProcessStartInfo(toolPath) { UseShellExecute = false };
        start.ArgumentList.Add("--mode=dictionary_tool");
        return start;
    }

    internal GoogleToolState GetToolState()
    {
        string path;
        try
        {
            path = FindToolPath();
        }
        catch (FileNotFoundException)
        {
            return new GoogleToolState(false, null, false, false);
        }
        string? version = FileVersionInfo.GetVersionInfo(path).FileVersion;
        return new GoogleToolState(true, version, version is not null && version == product.TestedVersion,
            version is not null && version == GoogleWriteApproval.Read(stateDirectory));
    }

    /// <summary>Allows writing with the installed version. The caller passes the version the user saw.</summary>
    internal GoogleToolState ApproveInstalledVersion(string version)
    {
        var current = GetToolState();
        if (!current.Found || current.Version is null)
        {
            throw new FileNotFoundException("Google日本語入力の辞書ツールが見つかりません。");
        }
        if (current.Version != version)
        {
            throw new InvalidOperationException($"インストールされているGoogle日本語入力の版（{current.Version}）が、確認した版と異なります。");
        }
        if (!current.Tested)
        {
            GoogleWriteApproval.Write(stateDirectory, version);
        }
        return GetToolState();
    }

    private string WritableToolPath()
    {
        string path = FindToolPath();
        string? version = FileVersionInfo.GetVersionInfo(path).FileVersion;
        if (version != product.TestedVersion && (version is null || version != GoogleWriteApproval.Read(stateDirectory)))
        {
            throw new NotSupportedException(
                $"Google日本語入力 {version} では、辞書の書き込みと反映をまだ確認していません。辞書管理の「詳細」から、この版での書き込みを許可できます。");
        }
        return path;
    }

    private string FindToolPath() => FindToolPath(product);

    private static string FindToolPath(MozcProduct product)
    {
        foreach (var folder in new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles })
        {
            string root = Environment.GetFolderPath(folder);
            if (root.Length == 0) continue;
            string path = Path.Combine(root, product.DataFolder, product.ToolName + ".exe");
            if (!File.Exists(path)) continue;
            return path;
        }
        throw new FileNotFoundException("Google日本語入力の辞書ツールが見つかりません。");
    }

    private void EnsureToolClosed()
    {
        using var current = Process.GetCurrentProcess();
        var processes = Process.GetProcessesByName(product.ToolName);
        try
        {
            if (processes.Any(process => !process.HasExited && process.SessionId == current.SessionId))
                throw new IOException("Google辞書ツールを使用中です。閉じた後で再試行します。");
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }
}
