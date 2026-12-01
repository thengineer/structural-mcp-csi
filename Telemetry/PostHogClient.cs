using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace CsiMcp;

// Only the explicit properties created by TelemetryService enter this wire format.
internal sealed record TelemetryEvent(
    [property: JsonPropertyName("event")] string Name,
    [property: JsonPropertyName("timestamp")] DateTimeOffset Timestamp,
    [property: JsonPropertyName("properties")] Dictionary<string, object> Properties);

internal sealed class PostHogClient(HttpClient http, TelemetryOptions options)
{
    internal async Task SendAsync(IReadOnlyList<TelemetryEvent> events, CancellationToken cancellationToken)
    {
        using var response = await http.PostAsJsonAsync(options.Endpoint,
            new { api_key = options.ProjectKey, batch = events }, cancellationToken);
        response.EnsureSuccessStatusCode();
    }
}
