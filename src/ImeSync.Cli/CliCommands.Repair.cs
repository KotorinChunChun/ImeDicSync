namespace ImeSync;

internal sealed partial class CliCommands
{
    private async Task<object> RepairAsync(string[] args)
    {
        var (command, remaining) = Subcommand(args);
        if (command is "list" or "backup")
        {
            new CliArguments(remaining).RequireCount(0);
            if (command == "list")
                return new { backups = await service.ListSettingsBackupsAsync() };
            return new { backup = await service.BackupSettingsAsync() };
        }
        if (command is not ("reset" or "restore"))
            throw new CliUsageException("repair では backup、list、reset、restore を指定してください。");

        var options = new CliArguments(remaining, ["confirm"]);
        bool restore = command == "restore";
        options.RequireCount(restore ? 1 : 0);
        string? backupId = restore ? options[0] : null;
        var expected = options.Get("confirm");
        if (expected is null)
        {
            var confirmation = await service.GetSettingsRepairConfirmationAsync(backupId);
            var backup = restore
                ? (await service.ListSettingsBackupsAsync()).Single(item => item.Id == backupId)
                : null;
            return new { applied = false, action = command, backup,
                effect = restore ? "現在の同期設定を退避し、選んだ世代のPC内同期設定と接続先を復元します。"
                    : "現在の管理ファイルを退避して初期化し、PC内同期とPC間同期を停止します。",
                preserved = new[] { "両IMEの辞書と登録語", "辞書の世代バックアップ", "設定バックアップ", "Windows資格情報" },
                confirmation };
        }
        var result = restore
            ? await service.RestoreSettingsAsync(backupId!, expected)
            : await service.ResetSettingsAsync(expected);
        return new { applied = true, action = command, result.ArchiveDirectory, result.BackupId };
    }
}
