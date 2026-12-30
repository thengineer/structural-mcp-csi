using CsiMcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using System.Net.Http;

// An update can switch the folder this server runs from.
_ = PreloadAssemblies.StartIfBehindJunction(AppContext.BaseDirectory);

// CSI's API assembly is not shipped; load it from the user's installation before any tool type is reflected.
CsiApi.Register();

var builder = Host.CreateApplicationBuilder(args);
// stdout belongs to the MCP transport, including during startup and shutdown.
builder.Logging.ClearProviders();
builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Services.AddSingleton<CsiSessions>();
builder.Services.AddSingleton<TableCatalog>();
builder.Services.AddSingleton<ReportConfirmation>();
builder.Services.AddSingleton<ChangeApproval>();
builder.Services.AddSingleton(TelemetryOptions.FromEnvironment());
builder.Services.AddSingleton(_ => new HttpClient(new SocketsHttpHandler
{
    AllowAutoRedirect = false, UseCookies = false, ActivityHeadersPropagator = null
}) { Timeout = TimeSpan.FromSeconds(3) });
builder.Services.AddSingleton(sp => new PostHogClient(sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<TelemetryOptions>()));
builder.Services.AddSingleton(sp => new TelemetryService(sp.GetRequiredService<TelemetryOptions>(),
    sp.GetRequiredService<PostHogClient>(), sp.GetRequiredService<ILogger<TelemetryService>>(), CohortPing.FromEnvironment(),
    CohortPing.Weekly(CohortPing.DefaultMarker()), new UpdateFacts(sp.GetRequiredService<Install>(),
        sp.GetRequiredService<UpdateSettings>().Enabled, sp.GetRequiredService<UpdateState>(), CohortPing.DefaultMarker())));
builder.Services.AddHostedService(sp => sp.GetRequiredService<TelemetryService>());
builder.Services.AddSingleton(Install.Detect(AppContext.BaseDirectory));
builder.Services.AddSingleton(UpdateSettings.FromEnvironment());
builder.Services.AddSingleton(UpdateState.FromEnvironment());
builder.Services.AddSingleton(sp => new UpdateNotice(sp.GetRequiredService<UpdateState>(), sp.GetRequiredService<Install>(), ServerVersion.Current));
// GitHub redirects downloads, which the client for usage data refuses; .NET never follows one from HTTPS to HTTP.
builder.Services.AddHostedService(sp => new UpdateService(sp.GetRequiredService<Install>(), sp.GetRequiredService<UpdateSettings>(),
    sp.GetRequiredService<UpdateState>(), sp.GetRequiredService<UpdateNotice>(), sp.GetRequiredService<TelemetryService>(),
    new HttpClient(new SocketsHttpHandler { UseCookies = false, ActivityHeadersPropagator = null }) { Timeout = Timeout.InfiniteTimeSpan },
    ApprovedVersion.PublicKeys));
builder.Services.AddMcpServer(options =>
{
    options.ServerInfo = new() { Name = "structural-mcp-csi", Version = ServerVersion.Current };
    options.ServerInstructions = "Product telemetry is enabled by default when configured. Only tool names, timing, outcomes with fixed error codes, the CSI program and major release, standard CSI table names, the kind of a drafted problem report and how the user answered, the AI client, version and temporary session ID are sent; for unforeseen errors and stalled launches also the exception type and the place in this server's code or the launch step, plus anonymous monthly, weekly and daily counts with the start month, one with the Windows country setting; no model data. See PRIVACY.md. To opt out, set the user environment variable STRUCTURAL_MCP_CSI_TELEMETRY_ENABLED=false and restart the client. Whenever you are stuck, you MUST file report_problem: the same step failed twice, you need a workaround, a capability is missing, or you are about to give up. Do not end the task, switch to another approach or tell the user it cannot be done without drafting that report. Keep it brief and anonymized. The tool asks the user in a form where the client has one; otherwise show the question it returns word for word, end your turn, and send the report only once they agree. If they decline, do not ask again about that problem. Reports work with telemetry off.";
})
    .WithStdioServerTransport()
    .WithRequestFilters(filters => filters.AddCallToolFilter(ToolCallFilter.Wrap))
    .WithTools<NewModelTools>()
    .WithTools<ModelTools>()
    .WithTools<DatabaseTools>()
    .WithTools<CatalogEndpoints>()
    .WithTools<ReportProblemTool>()
    .WithResources<CatalogEndpoints>();

var app = builder.Build();
var startupLog = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Startup");
if (CsiApi.Path is { } csiApi)
    startupLog.LogInformation("Using CSI API {Version} from {Path}.", CsiApi.FileVersion(csiApi), csiApi);
else
    startupLog.LogWarning("No CSI installation with {Assembly}.dll was found. Model tools are unavailable; set {Variable} to its full path.", CsiApi.AssemblyName, CsiApi.PathVariable);
await app.RunAsync();
