using System.Text.Json;

namespace CsiMcp;

internal sealed class TelemetryOptions
{
    internal const string DefaultHost = "https://eu.i.posthog.com";

    internal bool Enabled { get; }
    internal string? ProjectKey { get; }
    internal Uri Endpoint { get; }

    internal TelemetryOptions(string? enabled, string? key, string? host)
    {
        // A missing setting means opt-out telemetry; unrecognized settings fail closed.
        ProjectKey = key?.Trim();
        string configuredHost = string.IsNullOrWhiteSpace(host) ? DefaultHost : host.Trim().TrimEnd('/');
        Endpoint = new Uri(DefaultHost + "/batch/");
        // Keep this release on the confirmed EU ingestion endpoint, and never accept an admin key.
        Enabled = (string.IsNullOrWhiteSpace(enabled) || bool.TryParse(enabled, out bool value) && value)
            && ProjectKey?.StartsWith("phc_", StringComparison.Ordinal) == true
            && string.Equals(configuredHost, DefaultHost, StringComparison.OrdinalIgnoreCase);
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
        return new(Environment.GetEnvironmentVariable("STRUCTURAL_MCP_CSI_TELEMETRY_ENABLED"),
            Environment.GetEnvironmentVariable("STRUCTURAL_MCP_CSI_POSTHOG_KEY") ?? key,
            Environment.GetEnvironmentVariable("STRUCTURAL_MCP_CSI_POSTHOG_HOST") ?? host);
    }

    private static string? ReadString(JsonElement config, string name) =>
        config.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
