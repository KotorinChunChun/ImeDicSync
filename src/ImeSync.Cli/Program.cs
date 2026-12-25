using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace ImeSync;

internal static class Program
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static async Task<int> Main(string[] args)
    {
        if (args.FirstOrDefault() == MicrosoftCopyCheck.WorkerArgument)
            return MicrosoftCopyCheck.RunWorker(args);
        Console.OutputEncoding = new UTF8Encoding(false);
        Console.InputEncoding = new UTF8Encoding(false);
        if (args.Length == 0 || args is ["help" or "-h" or "--help"])
        {
            Console.WriteLine($"{AppInfo.Name} CLI v{AppInfo.Version}");
            Console.WriteLine();
            Console.WriteLine(Usage);
            return 0;
        }

        try
        {
            object result;
            if (args[0] == "diagnostics")
            {
                result = await DiagnoseAsync(args[1..]);
            }
            else if (args[0] == "uninstall")
            {
                // Handled before ImeSyncHost.Create, which would recreate the settings folder.
                result = Uninstall(args[1..]);
            }
            else
            {
                using var service = ImeSyncHost.Create(ImeSyncHost.DefaultStateDirectory());
                result = await new CliCommands(service, Console.In, Console.IsInputRedirected).ExecuteAsync(args);
            }
            Console.WriteLine(JsonSerializer.Serialize(new { success = true, result }, Json));
            return 0;
        }
        catch (CliUsageException error)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { success = false, error = error.Message, code = "usage" }, Json));
            return 2;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { success = false, error = error.Message, code = "operation" }, Json));
            return 1;
        }
    }

    private static object Uninstall(string[] args)
    {
        var options = new CliArguments(args, ["confirm"]);
        options.RequireCount(0);
        if (StartupRegistration.Managed)
            throw new CliUsageException("管理版は KotorinToys または Windows のインストールされているアプリから削除してください。");
        var uninstaller = AppUninstaller.ForCurrentUser(runningInApp: false);
        if (options.Get("confirm") is not { } confirm)
        {
            var plan = uninstaller.Plan();
            return new
            {
                plan.StartupRegistered, plan.StartupPath, plan.Credentials, plan.Folders, plan.Blockers, plan.Kept,
                applied = false, confirm = plan.CanApply ? plan.Confirm : null,
                next = plan.CanApply ? "削除するには --confirm に表示した確認値を指定してください。"
                    : plan.Blockers.Count > 0 ? "削除できない理由を解消してから再実行してください。" : "削除する項目はありません。"
            };
        }
        var after = uninstaller.Apply(confirm);
        return new { applied = true, remaining = new { after.StartupRegistered, after.Credentials, after.Folders } };
    }

    private static async Task<object> DiagnoseAsync(string[] args)
    {
        var options = new CliArguments(args);
        options.RequireCount(1);
        if (options[0] == "google") return GoogleDictionaryProvider.Diagnose();
        if (options[0] != "microsoft")
            throw new CliUsageException("診断対象には microsoft または google を指定してください。");
        using var service = ImeSyncHost.Create(ImeSyncHost.DefaultStateDirectory());
        return await service.GetMicrosoftDiagnosticsAsync();
    }

    private const string Usage = """
        status
        diagnostics <microsoft|google>
        dictionaries [microsoft|google]

        dictionaries create <microsoft|google> <辞書名> [--single]
        dictionaries import <書き出し元IME> <テキスト> <取込先IME> (--into <辞書ID> | --name <辞書名>) [--sync] [--confirm <確認値>]
        dictionaries copy <元辞書ID> <先辞書ID> [--words <単語ID,...>] [--confirm <確認値> [--keep <差分ID=候補ID,...>]]
        dictionaries move <元辞書ID> <先辞書ID> [--words <単語ID,...>] [--confirm <確認値> [--keep <差分ID=候補ID,...>]]
        dictionaries copy-dic <MS辞書ファイル> <辞書名> [--google <辞書ID>] [--include-existing] [--confirm <確認値>]
        dictionaries path <Microsoft辞書ID>
        dictionaries delete <辞書ID> [--only] [--confirm <確認値>]
        dictionaries hold [<辞書ID> [--open-tool <microsoft|google|辞書ID> | --recheck]]
        dictionaries export <辞書ID> <microsoft|google> <出力先.txt> [--confirm <確認値>]
        backups cleanup <残す単語編集の世代数> [--confirm <確認値>]
        backups list [<辞書ID>]
        backups diff <世代ID> <復元先辞書ID>
        backups restore <世代ID> <復元先辞書ID> <差分ID> [<差分ID> ...]
        repair backup
        repair list
        repair reset [--confirm <確認値>]
        repair restore <設定バックアップID> [--confirm <確認値>]

        parts <microsoft|google>

        words list <辞書ID> [--search <文字列>]
        words search <文字列>
        preferences show
        preferences set [--local-seconds <秒>] [--cloud-seconds <秒>] [--include-existing <true|false>]
                        [--notify <true|false>] [--backup-generations <世代数>] [--shortcut <キー>] [--selection-shortcut <キー>]
                        キー: off、ctrl-alt-j、ctrl-alt-k、ctrl-alt-h、ctrl-alt-u
        external list
        external connect <atok|mozc|corvusskk> <辞書ID> [--target <接続先の辞書名>] [--allow-version <版>] [--confirm <確認値>]
        external sync <atok|mozc|corvusskk> [--deletions <delete|return>]
        external done atok
        external disconnect <atok|mozc|corvusskk>
        words batch <辞書ID> <単語ID,...> [--delete | --pos <品詞>] [--confirm <確認値>]
        sync include-held <辞書ID> <相手辞書ID> [--confirm <確認値>]
        words add <辞書ID> <よみ> <単語> <品詞コード> [--comment <文字列>] [--variant <属性>]
        words edit <辞書ID> <現在のよみ> <現在の単語> <現在の品詞コード>
            [--match-variant <現在の属性>] [--reading <変更後のよみ>] [--surface <変更後の単語>]
            [--pos <変更後の品詞コード>] [--comment <文字列>] [--variant <属性>]
        words delete <辞書ID> <よみ> <単語> <品詞コード> [--match-variant <属性>]

        sync list
        sync candidates <起点の辞書ID>
        sync select-preview <起点の辞書ID> <新しい相手の辞書ID> [--replace <旧相手の辞書ID>] [--include-existing]
        sync select <起点の辞書ID> <新しい相手の辞書ID> [--replace <旧相手の辞書ID>] [--include-existing]
        sync preview <Google辞書ID> <Microsoft辞書ID> [--include-existing]
        sync set <Google辞書ID> <Microsoft辞書ID> [--include-existing]

        sync replace-preview <現在のGoogle辞書ID> <新しいGoogle辞書ID> <Microsoft辞書ID> [--include-existing]
        sync replace <現在のGoogle辞書ID> <新しいGoogle辞書ID> <Microsoft辞書ID> [--include-existing]
        sync new-google-preview <辞書名> [--include-existing]
        sync new-google <辞書名> [--include-existing]
        sync new-peer-preview <起点の辞書ID> <新しい辞書名> [--replace <現在の相手の辞書ID>] [--include-existing]
        sync new-peer <起点の辞書ID> <新しい辞書名> [--replace <現在の相手の辞書ID>] [--include-existing]
        sync same-name-preview <起点の辞書ID> [--replace <現在の相手の辞書ID>] [--include-existing]
        sync same-name <起点の辞書ID> [--replace <現在の相手の辞書ID>] [--include-existing]
        sync remove <起点の辞書ID> <現在の相手の辞書ID>
        sync remove <Google辞書ID>
        sync conflicts
        sync resolve <競合ID> <microsoft|google>
        sync pending
        sync route <保留語ID> <Google辞書ID>
        sync default <Microsoft辞書ID> [Google辞書ID]

        sync [--local]

        cloud status
        cloud connections
        cloud github login
        cloud github install-url
        cloud github repositories
        cloud github select <所有者/リポジトリ>
        cloud github create [リポジトリ名]
        cloud connect github <所有者/リポジトリ> [--branch <ブランチ>] [--token-stdin]
        cloud connect onedrive|google-drive <同期フォルダー>
        cloud activate <接続ID>
        cloud encryption [enable|unlock]
        cloud pause
        cloud resume [--include-changes [--confirm <確認値>]]
        cloud device-id
        cloud device-name <PC識別子> [--name <表示名>]
        cloud stop
        cloud link <辞書ID> <同期名> [--include-existing]
        cloud unlink <辞書ID>
        cloud join list
        cloud join preview <同期名> (--into <辞書ID> [--include-existing] | --ime <microsoft|google> --name <辞書名>)
        cloud join apply <同期名> (--into <辞書ID> [--include-existing] | --ime <microsoft|google> --name <辞書名>) --confirm <確認値>
        cloud word-status <辞書ID> <よみ> <単語> <品詞コード> [--match-variant <属性>]
        cloud conflicts [--show-words]
        cloud resolve <同期名> <単語ID> <版ID>

        uninstall [--confirm <確認値>]

        google version
        google approve-version [--confirm <版>]

        startup status|enable|disable
        tool open <microsoft|google>
        help

        辞書IDは「dictionaries」、品詞コードは「parts」で確認します。
        dictionaries create は既定で両IMEに作成します。import と delete は確認値を指定するまで実行しません。
        cloud github create のリポジトリ名の既定値は ImeDictionary です。
        GitHubのトークンは環境変数 IMESYNC_GITHUB_TOKEN または --token-stdin で渡します。
        cloud encryption enable|unlock のパスフレーズは標準入力から1行で渡します。
        uninstall は自動起動の登録、Windows資格情報、設定フォルダーを削除します。両IMEの辞書は削除しません。
        startup enable で、このWindowsユーザーのサインイン時に通知領域へ常駐します。
        応答はJSON、終了コードは成功0、処理エラー1、書式エラー2です。

        例
          ImeDicSync.Cli.exe sync list
          ImeDicSync.Cli.exe words list microsoft:default --search てすと
        """;
}
