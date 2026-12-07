using System.Text;
using System.Text.RegularExpressions;
using ModelContextProtocol;

namespace CsiMcp;

public sealed record ModelFileVersion(string Product, Version SavedWithVersion)
{
    internal static ModelFileVersion Read(string path)
    {
        RequireFile(path);
        using var file = File.OpenRead(path);
        return Read(file, path);
    }

    // Name what is missing before any read or CSI launch.
    internal static void RequireFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new McpException("invalid_path: Supply the model file path.");
        if (File.Exists(path)) return;
        if (Directory.Exists(path)) throw new McpException($"invalid_path: '{path}' is a folder. Supply the model file path.");
        string? folder = Path.GetDirectoryName(Path.GetFullPath(path));
        if (folder is not null && !Directory.Exists(folder))
            throw new McpException($"directory_not_found: Model folder not found: '{folder}' (model '{path}').");
        throw new McpException($"file_not_found: Model file not found: '{path}'.");
    }

    internal static ModelFileVersion Read(Stream file, string path)
    {
        // The first three fields are 16-byte ASCII strings. The other number is a
        // format identifier and can lag the release by more than one major version.
        Span<byte> bytes = stackalloc byte[48];
        if (file.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false) != bytes.Length)
            throw new McpException($"invalid_model_file: Truncated CSI version header in '{path}'.");
        string label = Encoding.ASCII.GetString(bytes[..16]).TrimEnd(' ');
        var match = Regex.Match(label, @"^(SAP2000|ETABS|SAFE|CSiBridge)(?: 20[0-9]{2})?$", RegexOptions.IgnoreCase);
        string product = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".sdb" => "SAP2000", ".edb" => "ETABS", ".fdb" => "SAFE", ".bdb" => "CSiBridge",
            _ => throw new McpException($"invalid_model_file: Unrecognized native model extension in '{path}'.")
        };
        if (!match.Success || !product.Equals(match.Groups[1].Value, StringComparison.OrdinalIgnoreCase))
            throw new McpException($"invalid_model_file: Model header '{label}' does not identify the expected {product} product in '{path}'.");
        if (product == "CSiBridge")
            throw new McpException("invalid_model_file: The CSiBridge saved-version header layout is unverified. Automatic opening is unavailable.");

        string saved = Encoding.ASCII.GetString(product == "SAP2000" ? bytes[16..32] : bytes[32..48]).TrimEnd(' ');
        if (!Regex.IsMatch(saved, @"^[0-9]+(?:\.[0-9]+){2,3}$") || !Version.TryParse(saved, out var version))
            throw new McpException($"invalid_model_file: Unrecognized {product} saved-with version '{saved}' in '{path}'.");
        return new(product, version);
    }
}
