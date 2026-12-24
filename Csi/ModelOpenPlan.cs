using ModelContextProtocol;

namespace CsiMcp;

internal sealed record ModelOpenPlan(string Source, ModelFileVersion Header, Installation Installation, OpenMode Mode)
{
    internal Version Target => VersionForHeader(Installation.ExecutableVersion!, Header.SavedWithVersion);
    internal bool IsUpgrade => Target > Header.SavedWithVersion;

    private static Version VersionForHeader(Version installed, Version saved) =>
        saved.Revision < 0 ? new Version(installed.Major, installed.Minor, installed.Build) : installed;

    internal static ModelOpenPlan Prepare(string source, ModelFileVersion header, string? installationId,
        OpenMode mode, Installation[] installed)
    {
        if (!Enum.IsDefined(mode)) throw new McpException("invalid_input: Unknown open mode.");
        var saved = header.SavedWithVersion;
        var family = installed.Where(i => i.Product.Equals(header.Product, StringComparison.OrdinalIgnoreCase)).ToArray();
        var candidates = family.Where(i => i.ExecutableVersion is { } v && (saved.Revision < 0 || v.Revision >= 0))
            .OrderBy(i => i.ExecutableVersion).ThenBy(i => i.Id, StringComparer.OrdinalIgnoreCase).ToArray();
        // Prefer an exact release. If none is installed, offer the smallest forward upgrade.
        var nearest = candidates.FirstOrDefault(i => VersionForHeader(i.ExecutableVersion!, saved) >= saved);
        var selected = installationId is null ? nearest : Installation.Resolve(installationId, installed);
        if (selected is null)
            throw new McpException($"no_compatible_installation: No compatible {header.Product} installation for '{source}' saved with {saved}. " +
                $"Installed: {string.Join(", ", family.Select(i => $"{i.Id} ({i.ExecutableVersion?.ToString() ?? "unknown version"})"))}.");
        if (!family.Contains(selected))
            throw new McpException($"invalid_input: '{source}' is a {header.Product} model. '{selected.Id}' is {selected.Product}.");
        if (!candidates.Contains(selected))
            throw new McpException($"version_mismatch: Cannot verify the program version of '{selected.Id}' to the precision recorded in '{source}'.");
        var plan = new ModelOpenPlan(source, header, selected, mode);
        if (plan.Target < saved)
            throw new McpException($"version_mismatch: {selected.Id} {plan.Target} is older than the model's saved version {saved}." +
                (nearest == null ? $" Install {header.Product} {saved} or newer." : $" Retry with {nearest.Id} ({nearest.ExecutableVersion})."));
        return plan;
    }

    internal string SuggestedCopy => Path.Combine(Path.GetDirectoryName(Source)!,
        $"{Path.GetFileNameWithoutExtension(Source)}-{Header.Product}-{Target}{Path.GetExtension(Source)}");

    internal string UpgradeDestination(string choice, string? copyPath)
    {
        if (choice == "inPlace" && Mode == OpenMode.ReadWrite) return Source;
        if (choice != "copy") throw new McpException("invalid_input: Upgrade was not authorized for this open mode.");
        string path = string.IsNullOrWhiteSpace(copyPath) ? SuggestedCopy : copyPath;
        if (!Path.IsPathFullyQualified(path)) throw new McpException("invalid_path: Choose an absolute path for the upgrade copy.");
        path = Path.GetFullPath(path);
        if (!Installation.Extension.Equals(Path.GetExtension(path), StringComparison.OrdinalIgnoreCase) ||
            !Directory.Exists(Path.GetDirectoryName(path)) || Path.Exists(path) || StringComparer.OrdinalIgnoreCase.Equals(Source, path))
            throw new McpException($"destination_unavailable: Choose a new {Installation.Extension} file in an existing directory. '{path}' is unavailable.");
        return path;
    }

    internal void CheckHeader(ModelFileVersion current)
    {
        if (current != Header)
            throw new McpException($"version_mismatch: The model version changed since inspection of '{Source}'. Retry open_model.");
    }

    internal void CopyForUpgrade(string destination)
    {
        // Verify and copy through the same read handle. CreateNew protects an existing
        // destination even when two clients choose the same pathname concurrently.
        using var input = File.OpenRead(Source);
        CheckHeader(ModelFileVersion.Read(input, Source));
        input.Position = 0;
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try { input.CopyTo(output); output.Flush(); }
        catch
        {
            Cleanup.TryReport(output.Dispose, "Could not close failed upgrade copy");
            Cleanup.DeleteTemporaryFile(destination);
            throw;
        }
    }
}
