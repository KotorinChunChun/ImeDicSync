namespace ImeSync;

internal sealed partial class CliCommands
{
    private async Task<object> ExternalAsync(string[] args)
    {
        var (command, remaining) = Subcommand(args);
        switch (command)
        {
            case "list":
                new CliArguments(remaining).RequireCount(0);
                return await ExternalViewAsync(null);
            case "connect":
            {
                var options = new CliArguments(remaining, ["target", "allow-version", "confirm"]);
                options.RequireCount(2);
                var kind = External(options[0]);
                var dictionary = Dictionary(options[1]);
                var preview = await service.PreviewExternalImeAsync(kind, dictionary, options.Get("target"));
                if (options.Get("confirm") is not { } expected)
                    return new { applied = false, preview, ime = await ExternalViewAsync(kind), confirmation = preview.Fingerprint };
                await service.ConnectExternalImeAsync(kind, dictionary, options.Get("target"), options.Get("allow-version"), expected);
                return new { applied = true, ime = await ExternalViewAsync(kind) };
            }
            case "sync":
            {
                var options = new CliArguments(remaining, ["deletions"]);
                options.RequireCount(1);
                var kind = External(options[0]);
                await service.SyncExternalImeAsync(kind, options.Get("deletions") switch
                {
                    null => ExternalDeletionDecision.Hold,
                    "delete" => ExternalDeletionDecision.DeleteFromDictionary,
                    "return" => ExternalDeletionDecision.ReturnToIme,
                    _ => throw new CliUsageException("--deletions に delete または return を指定してください。")
                });
                return await ExternalViewAsync(kind);
            }
            case "done":
            case "disconnect":
            {
                var options = new CliArguments(remaining);
                options.RequireCount(1);
                var kind = External(options[0]);
                if (command == "done") await service.ConfirmExternalHandoverAsync(kind);
                else await service.DisconnectExternalImeAsync(kind);
                return await ExternalViewAsync(kind);
            }
            default:
                throw new CliUsageException("external では list、connect、sync、done、disconnect を指定してください。");
        }
    }

    private async Task<object> ExternalViewAsync(ExternalImeKind? only) => (await service.GetExternalImesAsync())
        .Where(item => only is null || item.Kind == only).Select(item => new
        {
            ime = item.Kind.ToString().ToLowerInvariant(), item.Name, item.Status.Installed, item.Status.Version, item.Status.NeedsApproval,
            files = item.Kind == ExternalImeKind.Atok && service.AtokFiles is { } files
                ? new { exported = files.ExportedPath, add = files.AddPath, remove = files.RemovePath } : null,
            link = item.Link is not { } link ? null : new
            {
                dictionary = Key(link.Dictionary), link.Target, common = link.Base.Count, link.PendingAdd, link.PendingRemove,
                held = link.Held.Select(word => new { word.Reading, word.Surface }), link.Unsupported, link.Problem, link.ChangedAt
            }
        }).ToArray();

    private static ExternalImeKind External(string value) => value.ToLowerInvariant() switch
    {
        "atok" => ExternalImeKind.Atok,
        "mozc" => ExternalImeKind.Mozc,
        "corvusskk" => ExternalImeKind.CorvusSkk,
        _ => throw new CliUsageException("IMEには atok、mozc、corvusskk を指定してください。")
    };
}
