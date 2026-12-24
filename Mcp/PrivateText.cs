using System.Net;
using System.Text.RegularExpressions;

namespace CsiMcp;

/// <summary>
/// Finds text that must not leave the computer. A second line of defense: it cannot recognize a
/// project or company name, so the agent anonymizes and the user approves first.
/// </summary>
internal static class PrivateText
{
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking;
    private static readonly Regex DrivePath = new(@"(^|[^a-z])[a-z]:[\\/]", Options);
    private static readonly Regex SharedPath = new(@"\\\\[a-z0-9]|/(users|home)/[a-z0-9]", Options);
    private static readonly Regex ModelFile = new(@"[^\s<>*'""]\.(edb|sdb|fdb|bdb|e2k|s2k|\$et|\$2k)($|[^a-z0-9])", Options);
    private static readonly Regex Email = new(@"[a-z0-9._%+-]+@[a-z0-9-]+\.[a-z]", Options);
    private static readonly Regex Token = new(@"(ghp|gho|ghs|github_pat|phc|phx|sk|xoxb|xoxp)[_-][a-z0-9_-]{16}", Options);
    private static readonly string[] CommonNames = ["user", "admin", "administrator", "owner", "guest", "test", "default"];

    internal static IEnumerable<string> Find(string text) => Find(text, Environment.UserName, Environment.MachineName);

    internal static IEnumerable<string> Find(string text, string user, string machine)
    {
        if (DrivePath.IsMatch(text) || SharedPath.IsMatch(text)) yield return "a file path";
        if (ModelFile.IsMatch(text)) yield return "a model file name";
        if (Email.IsMatch(text)) yield return "an email address";
        if (Token.IsMatch(text)) yield return "an access token";
        if (HasAddress(text)) yield return "an IP address";
        if (HasName(text, user)) yield return "the Windows user name";
        if (HasName(text, machine)) yield return "the computer name";
    }

    // Short or generic account names are ordinary words, and would block honest reports.
    private static bool HasName(string text, string name) => name.Length >= 3 &&
        !CommonNames.Contains(name, StringComparer.OrdinalIgnoreCase) &&
        new Regex($@"(^|[^\p{{L}}\p{{N}}]){Regex.Escape(name)}($|[^\p{{L}}\p{{N}}])", Options).IsMatch(text);

    private static bool HasAddress(string text)
    {
        foreach (Match match in Regex.Matches(text, @"\d{1,3}(\.\d{1,3}){3}", RegexOptions.NonBacktracking))
            if (IPAddress.TryParse(match.Value, out _) && !IsVersion(match.Value)) return true;
        foreach (Match match in Regex.Matches(text, @"[0-9a-fA-F]*:[0-9a-fA-F:.%]*:[0-9a-fA-F:.%]*", RegexOptions.NonBacktracking))
            // C++ and C# write "::" too; an address also has a digit.
            if (match.Value.Any(char.IsAsciiDigit) && IPAddress.TryParse(match.Value.Trim('.'), out _)) return true;
        return false;
    }

    // "27.1.0.0" is a CSI version far more often than an address.
    private static bool IsVersion(string text) => Version.TryParse(text, out var version) &&
        version.Major is >= 1 and <= 40 && version.Minor <= 9 && version.Build <= 9;
}
