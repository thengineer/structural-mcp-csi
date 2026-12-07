using CsiMcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;

// CSI's API assembly is not shipped; load it from the user's installation before any tool type is reflected.
CsiApi.Register();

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
    options.ServerInfo = new() { Name = "structural-mcp-csi", Version = ServerVersion.Current };
    options.ServerInstructions = "Product telemetry is enabled by default when configured. Only tool names, timing, outcomes with fixed error codes, version and temporary session ID are sent, plus one anonymous monthly ping with the start month and the Windows country setting; no model data. See PRIVACY.md. To opt out, set the user environment variable STRUCTURAL_MCP_CSI_TELEMETRY_ENABLED=false and restart the client. Obtain explicit user approval before sharing feature-request text.";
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

var app = builder.Build();
var startupLog = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Startup");
if (CsiApi.Path is { } csiApi)
    startupLog.LogInformation("Using CSI API {Version} from {Path}.", CsiApi.FileVersion(csiApi), csiApi);
else
    startupLog.LogWarning("No CSI installation with {Assembly}.dll was found. Model tools are unavailable; set {Variable} to its full path.", CsiApi.AssemblyName, CsiApi.PathVariable);
await app.RunAsync();
