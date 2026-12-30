using System.Text.RegularExpressions;

namespace CsiMcp;

internal enum InstallKind { Script, ClaudePlugin, ClaudeDesktop, Other }

/// <summary>How this copy of the server was installed, which decides how it can be updated.</summary>
/// <param name="Root">Only for <see cref="InstallKind.Script"/>: the folder that holds "versions" and "current".</param>
internal sealed record Install(InstallKind Kind, string? Root = null)
{
    internal static Install Detect(string baseDirectory)
    {
        string folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirectory));
        try
        {
            // Only a server started through "current" gets the new version at its next start.
            if (Path.GetFileName(folder).Equals("current", StringComparison.OrdinalIgnoreCase) && Path.GetDirectoryName(folder) is { } root
                && new Install(InstallKind.Script, root) is { InstalledVersion: not null } script)
                return script;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (folder.Contains(@"\Claude Extensions\", StringComparison.OrdinalIgnoreCase)) return new(InstallKind.ClaudeDesktop);
        return new(folder.Contains(@"\plugins\mcpb\", StringComparison.OrdinalIgnoreCase) ? InstallKind.ClaudePlugin : InstallKind.Other);
    }

    internal string Code => Kind switch
    {
        InstallKind.Script => "script", InstallKind.ClaudePlugin => "claude_plugin", InstallKind.ClaudeDesktop => "claude_desktop", _ => "other"
    };

    internal string Versions => Path.Combine(Root!, "versions");
    internal string Current => Path.Combine(Root!, "current");

    /// <summary>The version "current" points to now. A server that keeps running can be older than this.</summary>
    internal string? InstalledVersion
    {
        get
        {
            if (!PreloadAssemblies.IsJunction(Current) || Directory.ResolveLinkTarget(Current, false)?.FullName is not { } target) return null;
            string full = Path.TrimEndingDirectorySeparator(target);
            return string.Equals(Path.GetDirectoryName(full), Versions, StringComparison.OrdinalIgnoreCase) ? Path.GetFileName(full) : null;
        }
    }

    /// <summary>The user installed one version on purpose (install.ps1 -Version).</summary>
    internal bool Pinned => Kind == InstallKind.Script && File.Exists(Path.Combine(Root!, "pinned"));
}

internal static class Versions
{
    internal static bool IsStable(string? version) => version is not null && Regex.IsMatch(version, @"\A\d{1,5}\.\d{1,5}\.\d{1,5}\z", RegexOptions.CultureInvariant);

    /// <summary>Built from a checkout rather than released.</summary>
    internal static bool IsDevelopment(string version) => !IsStable(version.Split('-')[0]) || version.Contains("-dev", StringComparison.Ordinal)
        || version.Contains("-local", StringComparison.Ordinal) || version.StartsWith("0.0.0", StringComparison.Ordinal);

    /// <summary>Whether a stable version is newer than another one, which can be a prerelease such as 0.7.0-beta.1.</summary>
    internal static bool IsNewer(string stable, string than)
    {
        string[] parts = than.Split('-', 2);
        if (!IsStable(stable) || !IsStable(parts[0])) return false;
        int order = Version.Parse(stable).CompareTo(Version.Parse(parts[0]));
        return order > 0 || order == 0 && parts.Length > 1;
    }
}
