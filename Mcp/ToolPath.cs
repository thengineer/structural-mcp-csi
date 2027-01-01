using ModelContextProtocol;

namespace CsiMcp;

internal static class ToolPath
{
    /// <summary>A relative path would be resolved against the server's own working folder, which a client does not know.</summary>
    internal static string Absolute(string? path, string what)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new McpException($"invalid_path: Supply the absolute path of the {what}.");
        if (!Path.IsPathFullyQualified(path))
            throw new McpException($"invalid_path: '{path}' is not an absolute path. Supply the full path of the {what}, starting with the drive or the server name.");
        return Path.GetFullPath(path);
    }
}
