using System.IO;
using System.Text.Json;

namespace ImeSync;

/// <summary>State of the installed Google Japanese Input dictionary tool.</summary>
internal sealed record GoogleToolState(bool Found, string? Version, bool Tested, bool Approved)
{
    public bool WriteAllowed => Found && (Tested || Approved);

    public string Summary => !Found ? "Google日本語入力の辞書ツールが見つかりません。"
        : Tested ? $"Google日本語入力 {Version} は書き込みを確認済みの版です。"
        : Approved ? $"Google日本語入力 {Version} は、利用者の許可により書き込みを行います。"
        : $"Google日本語入力 {Version} は書き込みを確認していない版のため、Google辞書への書き込みを止めています。";
}

/// <summary>
/// The one Google Japanese Input version the user allowed writing to, besides the tested one.
/// A later update changes the file version, so writing stops again until the user allows it.
/// </summary>
internal static class GoogleWriteApproval
{
    internal const string FileName = "google-write-approval.json";

    public static string? Read(string stateDirectory)
    {
        string path = Path.Combine(stateDirectory, FileName);
        if (!File.Exists(path))
        {
            return null;
        }
        try
        {
            return JsonSerializer.Deserialize<Approval>(File.ReadAllBytes(path))?.Version is { Length: > 0 and <= 64 } version
                ? version : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static void Write(string stateDirectory, string version)
    {
        Directory.CreateDirectory(stateDirectory);
        AtomicFile.WriteAllBytes(Path.Combine(stateDirectory, FileName),
            JsonSerializer.SerializeToUtf8Bytes(new Approval(version, DateTimeOffset.UtcNow)));
    }

    private sealed record Approval(string Version, DateTimeOffset ApprovedAt);
}
