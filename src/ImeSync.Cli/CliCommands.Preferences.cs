namespace ImeSync;

internal sealed partial class CliCommands
{
    private async Task<object> PreferencesAsync(string[] args)
    {
        var (command, remaining) = Subcommand(args);
        var options = new CliArguments(remaining, ["local-seconds", "cloud-seconds", "include-existing", "notify", "backup-generations", "shortcut", "selection-shortcut"]);
        options.RequireCount(0);
        var current = await service.GetUserPreferencesAsync();
        if (command == "show") return current;
        if (command != "set") throw new CliUsageException("preferences show または preferences set を指定してください。");
        int Number(string name, int currentValue) => options.Get(name) is not { } text ? currentValue :
            int.TryParse(text, out var value) ? value : throw new CliUsageException($"--{name} に整数を指定してください。");
        bool Flag(string name, bool currentValue) => options.Get(name) is not { } text ? currentValue :
            bool.TryParse(text, out var value) ? value : throw new CliUsageException($"--{name} に true または false を指定してください。");
        QuickRegistrationShortcut Shortcut(string name, QuickRegistrationShortcut currentValue) => options.Get(name) switch
        {
            null => currentValue,
            "off" => QuickRegistrationShortcut.Disabled,
            "ctrl-alt-j" => QuickRegistrationShortcut.ControlAltJ,
            "ctrl-alt-k" => QuickRegistrationShortcut.ControlAltK,
            "ctrl-alt-h" => QuickRegistrationShortcut.ControlAltH,
            "ctrl-alt-u" => QuickRegistrationShortcut.ControlAltU,
            _ => throw new CliUsageException($"--{name} に off、ctrl-alt-j、ctrl-alt-k、ctrl-alt-h、ctrl-alt-u を指定してください。")
        };
        return await service.UpdateUserPreferencesAsync(Number("local-seconds", current.LocalIntervalSeconds),
            Number("cloud-seconds", current.CloudIntervalSeconds), Flag("include-existing", current.IncludeExistingWords),
            Flag("notify", current.NotifyProblems), Number("backup-generations", current.BackupGenerations),
            Shortcut("shortcut", current.Shortcut), Shortcut("selection-shortcut", current.SelectionShortcut));
    }
}
