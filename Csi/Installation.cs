using System.Text.RegularExpressions;
using System.Diagnostics;
using ModelContextProtocol;

namespace CsiMcp;

public sealed record InstallationInfo(string InstallationId, string Product, string? ProductVersion, string? ExecutableVersion);

internal sealed record Installation(string Id, string Root, string Product, string Extension, Version? ExecutableVersion = null)
{
    public string Executable => Path.Combine(Root, Product + ".exe");
    public string CatalogPath => Path.Combine(Root, "Table and Field Keys.xml");

    private static string BasePath => Environment.GetEnvironmentVariable("CSI_INSTALLATIONS_ROOT")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Computers and Structures");

    internal static IEnumerable<Installation> Discover()
    {
        string root = BasePath;
        if (!Directory.Exists(root)) yield break;
        foreach (string dir in Directory.EnumerateDirectories(root).Order(StringComparer.OrdinalIgnoreCase))
        {
            var match = Regex.Match(Path.GetFileName(dir), @"^(SAP2000|ETABS|SAFE|CSiBridge)\s+(\d+(?:\.\d+)*)$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (!match.Success) continue;
            string product = match.Groups[1].Value;
            string extension = product.ToUpperInvariant() switch
            {
                "SAP2000" => ".sdb",
                "CSIBRIDGE" => ".bdb",
                "ETABS" => ".edb",
                _ => ".fdb"
            };
            var installation = new Installation(product.ToLowerInvariant() + "-" + match.Groups[2].Value, dir, product, extension);
            yield return installation with { ExecutableVersion = ReadVersion(installation.Executable) };
        }
    }

    private static Version? ReadVersion(string exe)
    {
        if (!File.Exists(exe)) return null;
        var info = FileVersionInfo.GetVersionInfo(exe);
        if (!Version.TryParse(info.ProductVersion, out var release) || release.Build < 0) return null;
        // Some products put the Windows build only in FileVersion. Use it only for
        // the same product release and only compare it when the model records a build.
        if (release.Revision < 0 && Version.TryParse(info.FileVersion, out var full) &&
            full.Revision >= 0 && release.ToString(3) == full.ToString(3)) return full;
        return release;
    }

    public static InstallationInfo[] List() => Discover().Where(i => File.Exists(i.Executable))
        .Select(i => new InstallationInfo(i.Id, i.Product, i.ExecutableVersion?.ToString(3), i.ExecutableVersion?.ToString())).ToArray();

    public static Installation Resolve(string id)
    {
        return ToolCall.Uses(Resolve(id, Discover().ToArray()));
    }

    internal static Installation Resolve(string id, Installation[] available)
    {
        // Keep catalog-only directories usable for metadata when CSI itself is absent.
        var matches = available.Where(i => StringComparer.OrdinalIgnoreCase.Equals(i.Id, id)).ToArray();
        if (matches.Length == 0)
        {
            // Older catalogs used a major-only ID even for a versioned directory.
            matches = available.Where(i => i.Id.StartsWith(id + ".", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length > 1) throw new McpException($"unknown_installation: Ambiguous installation '{id}'. Choose {string.Join(", ", matches.Select(i => i.Id))}.");
        }
        return matches.FirstOrDefault(i => File.Exists(i.Executable)) ?? matches.FirstOrDefault()
            ?? throw new McpException($"unknown_installation: Unknown installation '{id}'. Found in {BasePath}: {string.Join(", ", available.Select(i => i.Id))}.");
    }
}
