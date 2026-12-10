namespace ImeSync;

internal static class UninstallChecks
{
    public static void RemovesOnlyAppLeftovers()
    {
        var root = Directory.CreateTempSubdirectory("imesync-uninstall-");
        try
        {
            // Settings folder, its recovery folder, a sign-in entry and two credentials.
            string state = Path.Combine(root.FullName, "ImeSync");
            Directory.CreateDirectory(Path.Combine(state, "DictionaryBackups"));
            File.WriteAllBytes(Path.Combine(state, "local-sync.sqlite3"), [1]);
            Directory.CreateDirectory(state + "-recovery");
            string? run = "\"" + Path.Combine(root.FullName, "ImeDicSync.exe") + "\" --tray";
            var startup = new StartupRegistration(root.FullName, () => run, value => run = value);
            var credentials = new List<string> { "ImeSync:GitHub:connection", "ImeSync:Cipher:connection" };
            bool running = false;
            var uninstaller = new AppUninstaller(state, startup, () => credentials.ToArray(),
                target => credentials.Remove(target), () => running);

            var plan = uninstaller.Plan();
            Require(plan is { CanApply: true, StartupRegistered: true, Credentials.Count: 2, Folders.Count: 2 } &&
                plan.Kept.Any(item => item.Contains("辞書と単語", StringComparison.Ordinal)),
                "削除対象の一覧、または辞書を残す旨の表示が正しくありません。");

            running = true;
            Require(uninstaller.Plan().Blockers.Count == 1, "起動中のImeDicSyncがあるのに削除を許可しました。");
            running = false;

            string managed = Path.Combine(state, "microsoft-dictionaries");
            Directory.CreateDirectory(managed);
            File.WriteAllBytes(Path.Combine(managed, "imesync-00000000000000000000000000000001.dic"), [1]);
            Require(uninstaller.Plan() is { CanApply: false, Blockers.Count: 1 }, "アプリ管理の辞書が残っているのに削除を許可しました。");
            Throws(() => uninstaller.Apply(plan.Confirm), "アプリ管理の辞書が残っているのに削除しました。");
            Require(Directory.Exists(state) && run is not null && credentials.Count == 2, "拒否したのに一部を削除しました。");
            Directory.Delete(managed, recursive: true);

            Throws(() => uninstaller.Apply("00000000"), "確認値が違うのに削除しました。");
            var after = uninstaller.Apply(uninstaller.Plan().Confirm);
            Require(!Directory.Exists(state) && !Directory.Exists(state + "-recovery") && run is null && credentials.Count == 0 &&
                after is { CanApply: false, Folders.Count: 0 }, "削除後に設定・資格情報・自動起動のいずれかが残りました。");

            // A folder that does not look like ours is never deleted.
            string foreign = Path.Combine(root.FullName, "Other");
            Directory.CreateDirectory(foreign);
            File.WriteAllText(Path.Combine(foreign, "notes.txt"), "keep");
            var other = new AppUninstaller(foreign, startup, () => [], _ => { }, () => false).Plan();
            Require(other is { CanApply: false, Folders.Count: 0, Blockers.Count: 1 } && File.Exists(Path.Combine(foreign, "notes.txt")),
                "ImeDicSyncのファイルが無いフォルダーを削除対象にしました。");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static void Throws(Action action, string message)
    {
        try
        {
            action();
        }
        catch (InvalidOperationException)
        {
            return;
        }
        throw new InvalidOperationException(message);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
