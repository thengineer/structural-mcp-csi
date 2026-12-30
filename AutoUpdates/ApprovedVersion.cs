using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CsiMcp;

/// <summary>
/// The version the maintainer approved for existing installations (scripts/approve-update.ps1). It is signed
/// with a key that is not on GitHub, so whoever can publish a release there still cannot update anyone.
/// </summary>
internal sealed record ApprovedVersion(string Version, string ZipSha256, DateTimeOffset ApprovedAt)
{
    internal const string Product = "structural-mcp-csi";

    /// <summary>Null unless one of the keys signed exactly this content and it is for this program.</summary>
    internal static ApprovedVersion? Read(byte[] file, IReadOnlyList<string> publicKeys)
    {
        try
        {
            using var envelope = JsonDocument.Parse(file);
            byte[] payload = envelope.RootElement.GetProperty("payload").GetBytesFromBase64();
            byte[] signature = envelope.RootElement.GetProperty("signature").GetBytesFromBase64();
            if (!publicKeys.Any(key => IsSignedBy(key, payload, signature))) return null;
            using var content = JsonDocument.Parse(payload);
            string? Text(string name) => content.RootElement.GetProperty(name).GetString();
            if (Text("product") != Product || Text("version") is not { } version || !Versions.IsStable(version)) return null;
            if (Text("zipSha256") is not { } hash || !Regex.IsMatch(hash, @"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant)) return null;
            return new(version, hash, content.RootElement.GetProperty("approvedAt").GetDateTimeOffset());
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or FormatException or InvalidOperationException or CryptographicException) { return null; }
    }

    private static bool IsSignedBy(string publicKey, byte[] payload, byte[] signature)
    {
        using var key = ECDsa.Create();
        key.ImportFromPem(publicKey);
        return key.VerifyData(payload, signature, HashAlgorithmName.SHA256);
    }

    /// <summary>The main key and the spare one, from AutoUpdates/public-keys.pem. Empty until they are created.</summary>
    internal static IReadOnlyList<string> PublicKeys { get; } = ReadKeys();

    private static string[] ReadKeys()
    {
        using var stream = typeof(ApprovedVersion).Assembly.GetManifestResourceStream("CsiMcp.UpdateKeys");
        if (stream is null) return [];
        using var reader = new StreamReader(stream);
        return SplitKeys(reader.ReadToEnd());
    }

    internal static string[] SplitKeys(string pem) =>
        [.. Regex.Matches(pem, "-----BEGIN PUBLIC KEY-----.+?-----END PUBLIC KEY-----", RegexOptions.Singleline).Select(match => match.Value)];
}
