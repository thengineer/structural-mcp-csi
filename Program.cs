using CsiMcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using System.Text.Json;
using System.Text.Json.Serialization;

var builder = Host.CreateApplicationBuilder(args);
// stdout belongs to the MCP transport, including during startup and shutdown.
builder.Logging.ClearProviders();
builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Services.AddSingleton<CsiSessions>();
builder.Services.AddSingleton<TableCatalog>();
builder.Services.AddMcpServer(options => options.ServerInfo = new()
    { Name = "csi-mcp", Version = ServerVersion.Current })
    .WithStdioServerTransport()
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
