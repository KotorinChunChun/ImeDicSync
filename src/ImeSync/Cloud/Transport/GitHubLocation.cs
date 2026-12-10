using System.Text.RegularExpressions;

namespace ImeSync;

/// <summary>Single set of rules for the GitHub repository and branch a connection may use.</summary>
internal static class GitHubLocation
{
    private const string WebPrefix = "https://github.com/";
    private const string DefaultBranch = "main";

    /// <summary>Accepts "owner/repo" or a github.com URL and returns the canonical "owner/repo".</summary>
    public static string NormalizeRepository(string location)
    {
        location = location.Trim();
        if (location.StartsWith(WebPrefix, StringComparison.OrdinalIgnoreCase))
        {
            location = location[WebPrefix.Length..].TrimEnd('/');
        }
        if (!TrySplitRepository(location, out _, out _))
        {
            throw new ArgumentException("GitHubのリポジトリを所有者/リポジトリ名で指定してください。");
        }
        return location;
    }

    public static string NormalizeBranch(string branch)
    {
        branch = branch.Trim();
        if (branch.Length == 0)
        {
            return DefaultBranch;
        }
        if (!IsBranchName(branch))
        {
            throw new ArgumentException("GitHubの有効なブランチ名を指定してください。");
        }
        return branch;
    }

    public static bool TrySplitRepository(string location, out string owner, out string repository)
    {
        var segments = location.Split('/');
        owner = repository = "";
        if (segments.Length != 2 ||
            !Regex.IsMatch(segments[0], @"\A[A-Za-z0-9][A-Za-z0-9-]{0,38}\z", RegexOptions.CultureInvariant) ||
            !Regex.IsMatch(segments[1], @"\A[A-Za-z0-9_.-]{1,100}\z", RegexOptions.CultureInvariant) ||
            segments[1] is "." or "..")
        {
            return false;
        }
        (owner, repository) = (segments[0], segments[1]);
        return true;
    }

    public static bool IsBranchName(string value) =>
        Regex.IsMatch(value, @"\A[A-Za-z0-9][A-Za-z0-9._/-]{0,119}\z", RegexOptions.CultureInvariant) &&
        !value.Contains("..", StringComparison.Ordinal) &&
        value.Split('/').All(part => part.Length != 0 && !part.StartsWith('.') && !part.EndsWith('.') &&
            !part.EndsWith(".lock", StringComparison.Ordinal));
}
