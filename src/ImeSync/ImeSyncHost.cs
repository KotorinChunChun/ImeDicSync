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
            openMicrosoftTool: MicrosoftDictionaryTool.Open);
    }
}
