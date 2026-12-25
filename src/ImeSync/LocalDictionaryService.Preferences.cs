namespace ImeSync;

internal sealed partial class LocalDictionaryService
{
    private readonly UserPreferencesStore preferences;

    public Task<string> GetCurrentDeviceIdAsync() => Run(cloud.ReceiptDevice);
    public Task<UserPreferences> GetUserPreferencesAsync() => Run(() =>
    {
        var current = preferences.Read();
        cloud.SetPollInterval(current.CloudIntervalSeconds);
        return current;
    });

    public Task<UserPreferences> UpdateUserPreferencesAsync(int localSeconds, int cloudSeconds, bool includeExisting,
        bool notifyProblems, int backupGenerations, QuickRegistrationShortcut shortcut,
        QuickRegistrationShortcut selectionShortcut) => Run(() =>
    {
        var current = preferences.Read() with { LocalIntervalSeconds = localSeconds, CloudIntervalSeconds = cloudSeconds,
            IncludeExistingWords = includeExisting, NotifyProblems = notifyProblems, BackupGenerations = backupGenerations, Shortcut = shortcut,
            SelectionShortcut = selectionShortcut };
        preferences.Save(current);
        cloud.SetPollInterval(cloudSeconds);
        return current;
    });

    public Task RememberRegistrationDictionaryAsync(DictionaryId dictionary) => Run(() =>
    {
        var current = preferences.Read();
        if (current.LastRegistrationDictionary != dictionary)
            preferences.Save(current with { LastRegistrationDictionary = dictionary });
        return true;
    });

    public Task<UserPreferences> SetDeviceAliasAsync(string id, string? name) => Run(() =>
    {
        if (id.Length != 32 || !CloudMetadataFiles.IsKey(id))
            throw new ArgumentException("32文字のPC識別子を指定してください。");
        name = name?.Trim();
        if (name is { Length: > 48 } || name?.Any(char.IsControl) == true)
            throw new ArgumentException("表示名は48文字以内で指定してください。");
        var current = preferences.Read();
        if (string.IsNullOrEmpty(name)) current.DeviceAliases.Remove(id);
        else current.DeviceAliases[id] = name;
        preferences.Save(current);
        return current;
    });
}
