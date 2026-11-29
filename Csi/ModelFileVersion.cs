using System.Text;
using System.Text.RegularExpressions;
using ModelContextProtocol;

namespace CsiMcp;

public sealed record ModelFileVersion(string Product, Version SavedWithVersion)
{
    internal static ModelFileVersion Read(string path)
    {
        using var file = File.OpenRead(path);
        return Read(file, path);
    }

    internal static ModelFileVersion Read(Stream file, string path)
    {
        // The first three fields are 16-byte ASCII strings. The other number is a
        // format identifier and can lag the release by more than one major version.
        Span<byte> bytes = stackalloc byte[48];
        if (file.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false) != bytes.Length)
            throw new McpException($"Truncated CSI version header in '{path}'.");
        string label = Encoding.ASCII.GetString(bytes[..16]).TrimEnd(' ');
        var match = Regex.Match(label, @"^(SAP2000|ETABS|SAFE|CSiBridge)(?: 20[0-9]{2})?$", RegexOptions.IgnoreCase);
        string product = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".sdb" => "SAP2000", ".edb" => "ETABS", ".fdb" => "SAFE", ".bdb" => "CSiBridge",
            _ => throw new McpException($"Unrecognized native model extension in '{path}'.")
        };
        if (!match.Success || !product.Equals(match.Groups[1].Value, StringComparison.OrdinalIgnoreCase))
            throw new McpException($"Model header '{label}' does not identify the expected {product} product in '{path}'.");
        if (product == "CSiBridge")
            throw new McpException("The CSiBridge saved-version header layout is unverified. Automatic opening is unavailable.");

        string saved = Encoding.ASCII.GetString(product == "SAP2000" ? bytes[16..32] : bytes[32..48]).TrimEnd(' ');
        if (!Regex.IsMatch(saved, @"^[0-9]+(?:\.[0-9]+){2,3}$") || !Version.TryParse(saved, out var version))
            throw new McpException($"Unrecognized {product} saved-with version '{saved}' in '{path}'.");
        return new(product, version);
    }
}
