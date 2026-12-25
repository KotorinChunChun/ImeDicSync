using System.IO;
using System.Text.Json;

namespace ImeSync;

internal enum QuickRegistrationShortcut { Disabled, ControlAltJ, ControlAltK, ControlAltH, ControlAltU }

internal sealed record UserPreferences
{
    public int LocalIntervalSeconds { get; init; } = 15;
    public int CloudIntervalSeconds { get; init; } = 60;
    public bool IncludeExistingWords { get; init; } = true;
    public bool NotifyProblems { get; init; } = true;
    public int BackupGenerations { get; init; }
    public QuickRegistrationShortcut Shortcut { get; init; }
    /// <summary>Registers the words selected in the foreground application.</summary>
    public QuickRegistrationShortcut SelectionShortcut { get; init; }
    public DictionaryId? LastRegistrationDictionary { get; init; }

    public void Validate()
    {
        if (LocalIntervalSeconds is < 5 or > 3600 || CloudIntervalSeconds < Math.Max(30, LocalIntervalSeconds) ||
            CloudIntervalSeconds > 3600 || BackupGenerations is < 0 or > 1000 || !Enum.IsDefined(Shortcut) || !Enum.IsDefined(SelectionShortcut))
            throw new ArgumentException("確認間隔とバックアップの設定値を確認してください。");
        if (Shortcut != QuickRegistrationShortcut.Disabled && Shortcut == SelectionShortcut)
            throw new ArgumentException("2つのショートカットには別のキーを選択してください。");
    }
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
        var result = JsonSerializer.Deserialize<UserPreferences>(stream) is { DeviceAliases: not null } saved
            ? saved : throw new InvalidDataException("アプリ設定の形式を確認できません。");
        try { result.Validate(); }
        catch (ArgumentException error) { throw new InvalidDataException(error.Message, error); }
        return result;
    }

    public void Save(UserPreferences preferences)
    {
        preferences.Validate();
        Directory.CreateDirectory(directory);
        AtomicFile.Write(PathName, stream => JsonSerializer.Serialize(stream, preferences));
    }
}
