using System.IO;
using System.Text.Json;

namespace ImeSync;

internal sealed record UserPreferences
{
    public Dictionary<string, string> DeviceAliases { get; init; } = new(StringComparer.Ordinal);
}

internal sealed class UserPreferencesStore(string directory)
{
    public const string FileName = "user-preferences.json";
    private string PathName => Path.Combine(directory, FileName);

    public UserPreferences Read()
    {
        if (!File.Exists(PathName)) return new();
        using var stream = File.OpenRead(PathName);
        return JsonSerializer.Deserialize<UserPreferences>(stream) is { DeviceAliases: not null } result
            ? result : throw new InvalidDataException("アプリ設定の形式を確認できません。");
    }

    public void Save(UserPreferences preferences)
    {
        Directory.CreateDirectory(directory);
        AtomicFile.Write(PathName, stream => JsonSerializer.Serialize(stream, preferences));
    }
}
