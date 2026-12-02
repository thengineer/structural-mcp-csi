using System.Diagnostics;
using System.Runtime.Loader;

namespace CsiMcp;

/// <summary>
/// Loads CSiAPIv1.dll from the user's own CSI installation. The server is built
/// against the API but does not redistribute CSI's assembly.
/// </summary>
internal static class CsiApi
{
    internal const string AssemblyName = "CSiAPIv1";
    internal const string PathVariable = "STRUCTURAL_MCP_CSI_API_PATH";

    private static readonly Lazy<string?> Located = new(() =>
        Locate(Environment.GetEnvironmentVariable(PathVariable), Installation.Discover().Select(i => i.Root)));

    /// <summary>Full path of the assembly in use, or null when no installation provides one.</summary>
    internal static string? Path => Located.Value;

    /// <summary>Call before any CSI API type is touched.</summary>
    internal static void Register() => AssemblyLoadContext.Default.Resolving += (context, name) =>
        name.Name == AssemblyName && Path is { } path ? context.LoadFromAssemblyPath(path) : null;

    /// <summary>
    /// An explicit path wins, with no fallback when it is wrong. Otherwise the installation with
    /// the newest API is used: all products share one assembly identity and newer APIs are supersets.
    /// </summary>
    internal static string? Locate(string? explicitPath, IEnumerable<string> installationRoots)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath)) return File.Exists(explicitPath) ? System.IO.Path.GetFullPath(explicitPath) : null;
        return installationRoots
            .Select(root => System.IO.Path.Combine(root, AssemblyName + ".dll"))
            .Where(File.Exists)
            .OrderByDescending(FileVersion)
            .FirstOrDefault();
    }

    internal static Version FileVersion(string path) =>
        Version.TryParse(FileVersionInfo.GetVersionInfo(path).FileVersion, out var version) ? version : new Version(0, 0);
}
