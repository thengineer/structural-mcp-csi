using CsiMcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;

var builder = Host.CreateApplicationBuilder(args);
// stdout belongs to the MCP transport, including during startup and shutdown.
builder.Logging.ClearProviders();
builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Services.AddSingleton<CsiSessions>();
builder.Services.AddSingleton<TableCatalog>();
builder.Services.AddSingleton(TelemetryOptions.FromEnvironment());
builder.Services.AddSingleton(_ => new HttpClient(new SocketsHttpHandler
{
    AllowAutoRedirect = false, UseCookies = false, ActivityHeadersPropagator = null
}) { Timeout = TimeSpan.FromSeconds(3) });
builder.Services.AddSingleton(sp => new PostHogClient(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<TelemetryOptions>()));
builder.Services.AddSingleton(sp => new TelemetryService(sp.GetRequiredService<TelemetryOptions>(),
    sp.GetRequiredService<PostHogClient>(), sp.GetRequiredService<ILogger<TelemetryService>>(), CohortPing.FromEnvironment()));
builder.Services.AddHostedService(sp => sp.GetRequiredService<TelemetryService>());
builder.Services.AddMcpServer(options =>
{
    options.ServerInfo = new() { Name = "csi-mcp", Version = ServerVersion.Current };
    options.ServerInstructions = "Product telemetry is enabled by default when configured. Only tool names, timing, outcomes, version and temporary session ID are sent, plus one anonymous monthly ping with the Windows region setting; no model data. See PRIVACY.md. Set CSI_MCP_TELEMETRY_ENABLED=false to opt out. Obtain explicit user approval before sharing feature-request text.";
})
    .WithStdioServerTransport()
    .WithRequestFilters(filters => filters.AddCallToolFilter(ToolCallFilter.Wrap))
    // Template fields are product-specific. Reject typos and allow the JSON type tag in any position.
    .WithTools<NewModelTools>(new JsonSerializerOptions(McpJsonUtilities.DefaultOptions)
    {
        AllowOutOfOrderMetadataProperties = true,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    })
    .WithTools<ModelTools>()
    .WithTools<DatabaseTools>()
    .WithTools<CatalogEndpoints>()
    .WithTools<FeedbackTool>()
    .WithResources<CatalogEndpoints>();

await builder.Build().RunAsync();
