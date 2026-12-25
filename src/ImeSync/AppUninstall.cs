using System.IO;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace ImeSync;

internal sealed record UninstallPlan(bool StartupRegistered, string? StartupPath, IReadOnlyList<string> Credentials,
    IReadOnlyList<string> Folders, IReadOnlyList<string> Blockers, IReadOnlyList<string> Kept, string Confirm)
{
    public bool CanApply => Blockers.Count == 0 && (StartupRegistered || Credentials.Count > 0 || Folders.Count > 0);
}

/// <summary>
/// Removes what ImeDicSync leaves on a PC besides its own folder: the sign-in start entry, its Windows credentials
/// and its settings folders. Both IMEs' dictionaries and words are never touched.
/// </summary>
internal sealed class AppUninstaller(string stateDirectory, IStartupRegistration startup,
    Func<IReadOnlyList<string>> listCredentials, Action<string> deleteCredential, Func<bool> otherInstanceRunning)
{
    // Files the app writes at the top of its state folder. A folder with none of these is not deleted.
    private static readonly string[] KnownEntries =
        ["local-sync.sqlite3", "cloud-sync.json", "microsoft-dictionaries", "microsoft-dictionaries.json", "Google",
            "DictionaryBackups", "PendingEdits", GoogleWriteApproval.FileName, UserPreferencesStore.FileName,
            ExternalImeStore.FileName, ExternalImeStore.FolderName];

    public static AppUninstaller ForCurrentUser(bool runningInApp) => new(AppInfo.DefaultStateDirectory(),
        new StartupRegistration(AppContext.BaseDirectory), CloudCredentialStore.ListAppTargets, CloudCredentialStore.DeleteTarget,
        () => !runningInApp && AppInstanceRunning());

    public UninstallPlan Plan()
    {
        var blockers = new List<string>();
        if (otherInstanceRunning())
        {
            blockers.Add("ImeDicSyncが起動しています。トレイのメニューから終了してから実行してください。");
        }

        string state = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stateDirectory));
        var folders = new List<string>();
        if (Directory.Exists(state))
        {
            if (IsOwnedFolder(state))
            {
                folders.Add(state);
            }
            else
            {
                blockers.Add($"設定フォルダー（{state}）にImeDicSyncのファイルが見つからないため、削除しません。");
            }
            int managed = ManagedDictionaryCount(state);
            if (managed > 0)
            {
                blockers.Add($"アプリで作成したMicrosoft IME辞書が{managed}件、設定フォルダーにあります。" +
                    "「辞書を書き出す」で保存するか、辞書を削除してから実行してください。");
            }
        }
        string recovery = state + "-recovery";
        if (Directory.Exists(recovery))
        {
            folders.Add(recovery);
        }

        var status = startup.GetStatus();
        if (status.Enabled && !status.MatchesCurrentInstallation)
            blockers.Add("別の配置の自動起動を先に確認してください。");
        var credentials = listCredentials().Order(StringComparer.Ordinal).ToArray();
        string[] kept =
        [
            "Microsoft IMEとGoogle日本語入力の辞書と単語",
            "Microsoft IMEの変換候補に反映済みの語（既定のユーザー辞書に残ります）",
            "同期先（GitHub・OneDrive・Google Drive）にある同期データ",
            "ImeDicSync.exeのあるフォルダー（手動で削除してください）"
        ];
        string confirm = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { status.Enabled, status.ExecutablePath, credentials, folders })))[..8];
        return new UninstallPlan(status.Enabled, status.ExecutablePath, credentials, folders, blockers, kept, confirm);
    }

    public UninstallPlan Apply(string confirm)
    {
        var plan = Plan();
        if (plan.Blockers.Count > 0)
        {
            throw new InvalidOperationException(plan.Blockers[0]);
        }
        if (plan.Confirm != confirm)
        {
            throw new InvalidOperationException("削除する内容が確認後に変わりました。もう一度内容を確認してください。");
        }
        if (plan.StartupRegistered)
        {
            startup.SetEnabled(false);
        }
        foreach (string credential in plan.Credentials)
        {
            deleteCredential(credential);
        }
        foreach (string folder in plan.Folders)
        {
            Directory.Delete(folder, recursive: true);
        }
        return Plan();
    }

    private static bool IsOwnedFolder(string path)
    {
        var info = new DirectoryInfo(path);
        string? root = Path.GetPathRoot(path);
        string profile = Path.TrimEndingDirectorySeparator(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0 ||
            string.Equals(path, Path.TrimEndingDirectorySeparator(root ?? ""), StringComparison.OrdinalIgnoreCase) ||
            string.Equals(path, profile, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var entries = info.EnumerateFileSystemInfos().Select(entry => entry.Name).ToArray();
        return entries.Length == 0 || entries.Any(name => KnownEntries.Contains(name, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>Dictionaries the app created: native .dic files and entries in the management file (older builds kept words there).</summary>
    private static int ManagedDictionaryCount(string state)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string directory = Path.Combine(state, "microsoft-dictionaries");
        if (Directory.Exists(directory))
        {
            ids.UnionWith(Directory.EnumerateFiles(directory, "*.dic")
                .Where(path => !Path.GetFileName(path).StartsWith('.') && !path.EndsWith(".incoming.dic", StringComparison.OrdinalIgnoreCase))
                .Select(Path.GetFileNameWithoutExtension).OfType<string>());
        }
        string catalog = Path.Combine(state, "microsoft-dictionaries.json");
        if (File.Exists(catalog))
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllBytes(catalog));
                if (document.RootElement.TryGetProperty("Dictionaries", out var entries) && entries.ValueKind == JsonValueKind.Array)
                {
                    ids.UnionWith(entries.EnumerateArray().Select(entry =>
                        entry.TryGetProperty("Id", out var id) ? id.GetString() : null).OfType<string>());
                }
            }
            catch (JsonException)
            {
                ids.Add("unreadable-catalog");
            }
        }
        return ids.Count;
    }

    private static bool AppInstanceRunning()
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!Mutex.TryOpenExisting($@"Local\ImeSync-{identity.User!.Value}", out var mutex))
        {
            return false;
        }
        mutex.Dispose();
        return true;
    }
}
