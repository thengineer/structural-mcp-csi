using System.Text.Json;
using System.Text.RegularExpressions;

namespace CsiMcp;

internal sealed class TelemetryOptions
{
    internal const string DefaultHost = "https://eu.i.posthog.com";

    internal bool Enabled { get; }
    /// <summary>A valid destination is configured. Reports the user approves need only this, not telemetry.</summary>
    internal bool CanReport { get; }
    internal string? ProjectKey { get; }
    internal Uri Endpoint { get; }
    // Opt-in label so a developer or tester can find and exclude their own usage; null unless valid.
    internal string? Tag { get; }

    internal TelemetryOptions(string? enabled, string? key, string? host, string? tag = null)
    {
        Tag = ValidTag(tag);
        // A missing setting means opt-out telemetry; unrecognized settings fail closed.
        ProjectKey = key?.Trim();
        string configuredHost = string.IsNullOrWhiteSpace(host) ? DefaultHost : host.Trim().TrimEnd('/');
        Endpoint = new Uri(DefaultHost + "/batch/");
        // Keep this release on the confirmed EU ingestion endpoint, and never accept an admin key.
        CanReport = ProjectKey?.StartsWith("phc_", StringComparison.Ordinal) == true
            && string.Equals(configuredHost, DefaultHost, StringComparison.OrdinalIgnoreCase);
        Enabled = CanReport && (string.IsNullOrWhiteSpace(enabled) || bool.TryParse(enabled, out bool value) && value);
    }

    internal static TelemetryOptions FromEnvironment()
    {
        // Resolve configuration relative to the executable, not the client's working directory.
        string? key = null, host = null;
        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, "telemetry.local.json");
            if (File.Exists(path))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    key = ReadString(doc.RootElement, "STRUCTURAL_MCP_CSI_POSTHOG_KEY");
                    host = ReadString(doc.RootElement, "STRUCTURAL_MCP_CSI_POSTHOG_HOST");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        string? userSetting = null;
        try { userSetting = Environment.GetEnvironmentVariable(EnabledVariable, EnvironmentVariableTarget.User); }
        catch (System.Security.SecurityException) { }
        string? tag = Environment.GetEnvironmentVariable(TagVariable);
        if (tag is null)
        {
            // Like the opt-out, the tag can live in the Windows user environment when the client does not pass it.
            try { tag = Environment.GetEnvironmentVariable(TagVariable, EnvironmentVariableTarget.User); }
            catch (System.Security.SecurityException) { }
        }
        // The value is never echoed: it may be something the user did not mean to share.
        if (tag is not null && ValidTag(tag) is null)
            Console.Error.WriteLine($"{TagVariable} is ignored: use 1-32 characters of a-z, 0-9, _ or -.");
        return new(OptOutWins(Environment.GetEnvironmentVariable(EnabledVariable), userSetting),
            Environment.GetEnvironmentVariable("STRUCTURAL_MCP_CSI_POSTHOG_KEY") ?? key,
            Environment.GetEnvironmentVariable("STRUCTURAL_MCP_CSI_POSTHOG_HOST") ?? host,
            tag);
    }

    internal const string EnabledVariable = "STRUCTURAL_MCP_CSI_TELEMETRY_ENABLED";
    internal const string TagVariable = "STRUCTURAL_MCP_CSI_TELEMETRY_TAG";

    // Exact match only: anything else is dropped whole, never trimmed, lowercased or truncated.
    internal static string? ValidTag(string? tag) =>
        tag is not null && Regex.IsMatch(tag, @"\A[a-z0-9_-]{1,32}\z", RegexOptions.CultureInvariant) ? tag : null;

    // An opt-out in the Windows user environment wins over the value the client passes. Clients such as
    // MCPB hosts always pass their own setting (default on), which would otherwise hide the user's choice.
    internal static string? OptOutWins(string? process, string? user) =>
        !string.IsNullOrWhiteSpace(user) && !(bool.TryParse(user, out bool on) && on) ? user : process;

    private static string? ReadString(JsonElement config, string name) =>
        config.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
