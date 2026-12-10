namespace ImeSync;

internal sealed partial class CliCommands
{
    private async Task<object> HoldAsync(string[] args)
    {
        var options = new CliArguments(args, ["open-tool"], ["recheck"]);
        options.RequireCount(0, 1);
        bool open = options.Get("open-tool") is { };
        bool recheck = options.Has("recheck");
        if (options.Values.Count == 0)
        {
            if (open || recheck) throw new CliUsageException("対象の辞書IDを指定してください。");
            return new { held = (await service.GetDictionaryHoldsAsync()).Select(HoldDetails).ToArray() };
        }
        if (open && recheck) throw new CliUsageException("--open-tool と --recheck は個別に指定してください。");

        var id = Dictionary(options[0]);
        if (options.Get("open-tool") is { } tool)
        {
            var target = tool.Contains(':') ? Dictionary(tool) : null;
            var result = await service.OpenDictionaryHoldToolAsync(id, target?.Ime ?? Ime(tool), target);
            return new { dictionary = Key(result.Dictionary), result.MicrosoftDictionaryPath };
        }
        if (recheck)
        {
            var result = await service.RecheckDictionaryHoldAsync(id);
            return new { hold = HoldDetails(result.Hold), result.Messages };
        }
        return HoldDetails(await service.GetDictionaryHoldAsync(id));
    }

    private static object HoldDetails(DictionaryHoldView hold) => new
    {
        dictionary = Key(hold.Dictionary),
        hold.Name,
        hold.IsHeld,
        issues = hold.Issues.Select(issue => new { dictionary = Key(issue.Dictionary), issue.Name, issue.Code, issue.Reason }).ToArray()
    };

    private async Task<object> ExportAsync(string[] args)
    {
        var options = new CliArguments(args, ["confirm"]);
        options.RequireCount(3);
        var id = Dictionary(options[0]);
        var format = Ime(options[1]);
        var confirmation = options.Get("confirm");
        var preview = confirmation is null
            ? await service.PreviewDictionaryExportAsync(id, format, options[2])
            : await service.ExportDictionaryAsync(id, format, options[2], confirmation);
        return new
        {
            applied = confirmation is not null,
            dictionary = Key(preview.Dictionary),
            preview.DictionaryName,
            format = ImeName(preview.Format),
            preview.OutputPath,
            preview.OutputCount,
            preview.SkippedCount,
            preview.Issues,
            preview.CanSave,
            preview.Confirmation,
            preview.ExpiresAt
        };
    }
}
