namespace ImeSync;

internal sealed partial class CliCommands
{
    private async Task<object> CloudJoinAsync(string[] args)
    {
        var (command, remaining) = Subcommand(args);
        if (command == "list")
        {
            new CliArguments(remaining).RequireCount(0);
            var choices = await service.GetCloudJoinChoicesAsync();
            return new
            {
                choices.Destination,
                choices.Channels,
                dictionaries = choices.Dictionaries.Select(item => new { id = Key(item.Id), item.Name }).ToArray()
            };
        }
        if (command is not ("preview" or "apply"))
        {
            throw new CliUsageException("cloud join には list、preview、apply を指定してください。");
        }

        string[] optionNames = command == "apply" ? ["into", "ime", "name", "confirm"] : ["into", "ime", "name"];
        var options = new CliArguments(remaining, optionNames, [IncludeExisting]);
        options.RequireCount(1);
        var into = options.Get("into");
        var kind = options.Get("ime");
        var name = options.Get("name");
        if (into is null ? kind is null || name is null || options.Has(IncludeExisting) : kind is not null || name is not null)
        {
            throw new CliUsageException("既存辞書には --into、新規辞書には --ime と --name を指定してください。");
        }

        var dictionary = into is null ? null : Dictionary(into);
        var request = new CloudJoinRequest(options[0], dictionary?.Ime ?? Ime(kind!), dictionary, name,
            options.Has(IncludeExisting));
        if (command == "preview")
        {
            return await service.PreviewCloudJoinAsync(request);
        }

        var fingerprint = options.Get("confirm");
        if (string.IsNullOrWhiteSpace(fingerprint))
        {
            throw new CliUsageException("cloud join preview の fingerprint を --confirm で指定してください。");
        }
        var result = await service.JoinCloudDictionaryAsync(request, fingerprint);
        return new { dictionary = Key(result.Dictionary), result.Sent, result.Received, result.Pending, result.Messages };
    }
}
