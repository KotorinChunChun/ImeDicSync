using System.IO;
using System.Runtime.InteropServices;

namespace ImeSync;

internal sealed record MicrosoftReadIssue(string Stage, string? HResult);
internal sealed record MicrosoftDictionaryDiagnostics(string AppVersion, string WindowsVersion, string Architecture,
    string ToolStatus, string Outcome, int ReadableDictionaries, IReadOnlyList<MicrosoftReadIssue> Issues);

internal sealed partial class LocalDictionaryService
{
    public Task<MicrosoftDictionaryDiagnostics> GetMicrosoftDiagnosticsAsync() => Run(() =>
    {
        // Use the service's STA thread even when the sync settings need repair.
        var provider = providers[ImeKind.Microsoft];
        var issues = new List<MicrosoftReadIssue>();
        int count;
        try
        {
            if (provider is IDictionarySnapshotProvider reader)
            {
                var snapshot = reader.ReadSnapshot();
                count = snapshot.Dictionaries.Count;
                foreach (var failure in snapshot.Failures)
                    issues.Add(new(failure.Id.Value == "default" ? "default-dictionary" : "additional-dictionary",
                        failure.ErrorCode is int code ? $"0x{code:X8}" : null));
            }
            else count = provider.Read().Count;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            count = 0;
            issues.Add(new("dictionary-list", $"0x{error.GetBaseException().HResult:X8}"));
        }
        string outcome = issues.Count == 0 ? "ok" : count == 0 ? "read-error" : "partial";
        return new MicrosoftDictionaryDiagnostics(AppInfo.Version, Environment.OSVersion.Version.ToString(),
            RuntimeInformation.ProcessArchitecture.ToString(), File.Exists(MicrosoftDictionaryTool.Executable) ? "found" : "missing",
            outcome, count, issues);
    }, diagnosticsOnly: true);
}
