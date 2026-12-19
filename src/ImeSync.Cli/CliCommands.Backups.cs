namespace ImeSync;

internal sealed partial class CliCommands
{
    private async Task<object> BackupsAsync(string[] args)
    {
        var (command, remaining) = Subcommand(args);
        if (command == "cleanup")
        {
            var cleanupOptions = new CliArguments(remaining, ["confirm"]);
            cleanupOptions.RequireCount(1);
            if (!int.TryParse(cleanupOptions[0], out int keep))
                throw new CliUsageException("残す単語編集バックアップの世代数を指定してください。");
            if (cleanupOptions.Get("confirm") is { } fingerprint)
                return new { removed = await service.CleanupDictionaryBackupsAsync(keep, fingerprint) };
            var pending = await service.PreviewDictionaryBackupCleanupAsync(keep);
            return new { pending.Candidates, confirmation = pending.Fingerprint };
        }
        var options = new CliArguments(remaining);
        if (command == "list")
        {
            options.RequireCount(0, 1);
            var dictionary = options.Values.Count == 1 ? Dictionary(options[0]) : null;
            var generations = await service.ListDictionaryBackupsAsync(dictionary);
            return new { generations = generations.Select(item => new
            {
                item.Id, item.SavedAt, item.Reason, dictionary = Key(item.Dictionary), item.Name, item.WordCount
            }) };
        }
        if (command is not ("diff" or "restore"))
        {
            throw new CliUsageException("backups では list、diff、restore、cleanup を指定してください。");
        }

        options.RequireCount(command == "diff" ? 2 : 3, command == "diff" ? 2 : int.MaxValue);
        if (!Guid.TryParse(options[0], out var generation))
        {
            throw new CliUsageException("backups list に表示された世代IDを指定してください。");
        }
        var target = Dictionary(options[1]);
        if (command == "diff")
        {
            var preview = await service.PreviewDictionaryRestoreAsync(generation, target);
            return new { generation, target = Key(target), preview.Differences };
        }

        var selected = options.Values.Skip(2).ToArray();
        var result = await service.RestoreDictionaryBackupAsync(generation, target, selected);
        return new { generation, target = Key(target), requested = selected.Length, result.Restored,
            summary = DictionarySummary(result.State, null) };
    }
}
