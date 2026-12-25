using System.IO;

namespace ImeSync;

internal static class ImeSyncHost
{
    public static string DefaultStateDirectory() => AppInfo.DefaultStateDirectory();

    public static LocalDictionaryService Create(string directory)
    {
        var google = new GoogleDictionaryProvider(directory);
        return new LocalDictionaryService(directory, new MicrosoftDictionaryProvider(directory), google,
            () => google.HasPendingReload, google.Reload, google.OpenTool,
            openMicrosoftTool: MicrosoftDictionaryTool.Open, externalImes: ExternalImes(directory));
    }

    private static IReadOnlyList<IExternalIme> ExternalImes(string directory)
    {
        string folder = Path.Combine(directory, ExternalImeStore.FolderName);
        return [new AtokWordFiles(Path.Combine(folder, "ATOK")), new MozcDictionary(folder), new SkkUserDictionary(folder)];
    }
}
