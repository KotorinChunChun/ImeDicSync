namespace ImeSync;

internal sealed partial class LocalDictionaryService
{
    private readonly UserPreferencesStore preferences;

    public Task<string> GetCurrentDeviceIdAsync() => Run(cloud.ReceiptDevice);
    public Task<UserPreferences> GetUserPreferencesAsync() => Run(preferences.Read);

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
