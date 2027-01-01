using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace CsiMcp.Tests;

public sealed class CallFactsTests : IDisposable
{
    private sealed class CaptureHandler : HttpMessageHandler
    {
        internal ConcurrentQueue<string> Bodies { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Enqueue(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("structural-mcp-csi-tests-");
    private readonly Installation _etabs;

    public CallFactsTests()
    {
        _etabs = new("etabs-23", _folder.FullName, "ETABS", ".edb", new Version(23, 3, 2));
        File.WriteAllText(_etabs.CatalogPath, """
            <catalog xmlns="urn:csi"><table><tkey>Joint Reactions</tkey><tname>Reactions</tname></table>
            <table><tkey>Story Forces</tkey></table><table><tkey>Load Case Definitions</tkey></table></catalog>
            """);
    }

    public void Dispose() => _folder.Delete(true);

    private static AnalysisRunResult Analysis(string outcome) => new(0, outcome, true, true, "", [], [], null, [], null);

    [Theory]
    [InlineData("Completed", "completed")]
    [InlineData("CompletedWithDiagnostics", "completed_with_diagnostics")]
    [InlineData("CompletedWithApiError", "completed_with_api_error")]
    [InlineData("Incomplete", "incomplete")]
    [InlineData("Unverified", "unverified")]
    public void AnalysisOutcomeIsSentInFixedWords(string outcome, string expected) =>
        Assert.Equal(expected, CallFacts.Of(Analysis(outcome))!.Result);

    [Theory]
    [InlineData(0, 0, false, false, "verified")]
    [InlineData(0, 0, false, true, "csi_differences")]
    [InlineData(0, 0, true, true, "not_verified")]
    [InlineData(0, 2, true, true, "csi_errors")]
    [InlineData(1, 0, false, false, "csi_errors")]
    [InlineData(0, 0, true, true, "edits_not_applied", "Story Forces")]
    [InlineData(0, 0, true, true, "not_verified", "Joint Reactions")]
    [InlineData(0, 0, true, true, "not_verified", "Story Forces", true)]
    [InlineData(0, 2, true, true, "csi_errors", "Story Forces")]
    public void TheWorstImportOutcomeWins(int code, int errors, bool unverified, bool differences, string expected, string? ignoredIn = null, bool mismatch = false)
    {
        var facts = CallFacts.Of(new TableApplyResult(code, 0, errors, 0, 0, @"C:\log", [], unverified ? ["Story Forces"] : [],
            TablesWithDifferences: differences ? [new("Joint Reactions", [], ["row"])] : null,
            Mismatches: mismatch ? [new("Story Forces", 1, [])] : null,
            EditsNotApplied: ignoredIn is null ? null : [new(ignoredIn, 1, [])]))!;
        Assert.Equal(expected, facts.Result);
        Assert.False(facts.CsiWarnings);
    }

    [Theory]
    [InlineData(new[] { 3, 1 }, "rows")]
    [InlineData(new[] { 3, 0 }, "some_empty")]
    [InlineData(new[] { 0, 0 }, "all_empty")]
    public void ExportsWithoutRowsAreVisible(int[] rows, string expected) =>
        Assert.Equal(expected, CallFacts.Of(rows.Select(n => new TableExport("t", "p", n)).ToArray())!.Result);

    [Theory]
    [InlineData("Completed", "Unavailable", "completed", "steel:completed concrete:unavailable")]
    [InlineData("Started", "NoResults", "completed", "steel:started concrete:no_results")]
    [InlineData("NoResults", "NotApplicable", "no_results", "steel:no_results concrete:not_applicable")]
    [InlineData("Completed", "Failed", "failed", "steel:completed concrete:failed")]
    [InlineData("UnavailableOrFailed", "Skipped", "failed", "steel:unavailable_or_failed concrete:skipped")]
    public void DesignOutcomesUseOnlyFixedWords(string steel, string concrete, string expected, string entries)
    {
        var facts = CallFacts.Of(new DesignOutcome[] { new("Steel", steel, 0, "private"), new("concrete", concrete, 0, null) })!;
        Assert.Equal(expected, facts.Result);
        Assert.Equal(entries.Split(' '), facts.DesignResults!);
        // The type is what the client asked for, so it can be any text.
        Assert.Equal(["other:unavailable"], CallFacts.Of(new DesignOutcome[] { new("Jane's tower", "Unavailable", null, null) })!.DesignResults!);
    }

    [Theory]
    [InlineData("claude-code", "2.1.14", "claude-code", "2.1.14")]
    [InlineData("claude-code", "2.1.14-beta.jane", "claude-code", "2.1.14")]
    [InlineData("claude-ai", "0.1.0", "claude-desktop", "0.1.0")]
    [InlineData("codex-mcp-client", "0.99.0", "codex", "0.99.0")]
    [InlineData("Visual Studio Code", "1.120.0", "vscode", "1.120.0")]
    [InlineData("cursor-vscode", @"C:\Users\jane", "cursor", null)]
    [InlineData("claude-code", "192.168.0.1.5", "claude-code", null)]
    [InlineData("jane.doe@example.com", "1.0", "other", null)]
    [InlineData("claude-code-for-jane", "1.0", "other", null)]
    public void OnlyListedClientsAreNamed(string name, string version, string expected, string? expectedVersion) =>
        Assert.Equal((expected, expectedVersion), ClientName.Of(name, version));

    [Fact]
    public void AClientWithoutANameIsLeftOut() => Assert.Null(ClientName.Of(null, "1.0"));

    private async Task<(JsonElement[] Events, string Raw)> Calls(bool enabled, TableCatalog catalog, params Func<CallToolResult>[] tools)
    {
        using var handler = new CaptureHandler();
        using var client = new HttpClient(handler);
        var options = new TelemetryOptions(enabled ? null : "false", "phc_test", null);
        using var telemetry = new TelemetryService(options, new PostHogClient(client, options), NullLogger<TelemetryService>.Instance);
        await using var services = new ServiceCollection().AddSingleton(telemetry).AddSingleton(catalog).BuildServiceProvider();
        await using var server = McpServer.Create(new StreamServerTransport(Stream.Null, Stream.Null), new(), serviceProvider: services);
        await telemetry.StartAsync(default);
        await Task.WhenAll(tools.Select(tool => Task.Run(async () =>
        {
            var context = new RequestContext<CallToolRequestParams>(server, new JsonRpcRequest { Method = "tools/call", Id = new(1) }, new() { Name = "t" })
            {
                Services = services,
                MatchedPrimitive = McpServerTool.Create(() => "", new() { Name = "read_database" })
            };
            try { await ToolCallFilter.Wrap(async (_, _) => { await Task.Yield(); return tool(); })(context, default); }
            catch (McpException) { }
        })));
        await telemetry.StopAsync(default);
        var events = handler.Bodies.SelectMany(body =>
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.GetProperty("batch").EnumerateArray().Select(e => e.GetProperty("properties").Clone()).ToArray();
        }).ToArray();
        return (events, string.Join("\n", handler.Bodies));
    }

    private static string[] Strings(JsonElement e, string name) => e.GetProperty(name).EnumerateArray().Select(x => x.GetString()!).ToArray();

    private Func<CallToolResult> Tool(string[] tables, CallFacts? facts = null, string? failsIn = null) => () =>
    {
        ToolCall.Uses(_etabs);
        ToolCall.Current!.Tables = tables;
        ToolCall.Current.Facts = facts;
        ToolCall.Current.ModelState = ModelIntegrity.Uncertain;
        ToolCall.WorksOn(failsIn);
        return failsIn is null ? new CallToolResult { Content = [] } : throw new McpException("unknown_table: private");
    };

    [Fact]
    public async Task OnlyTableNamesFromTheCatalogAreSent()
    {
        string[] requested = ["joint reactions", @"C:\Secret Tower\jane.edb", "jane@example.com", "Story Forces"];
        var (events, raw) = await Calls(true, new(),
            Tool(requested, new("not_verified", null, true, ["STORY FORCES", "Secret"], ["Joint Reactions"])));
        var e = Assert.Single(events);
        Assert.Equal(["Joint Reactions", "Story Forces"], Strings(e, "tables"));
        Assert.Equal(4, e.GetProperty("table_count").GetInt32());
        Assert.Equal(["Story Forces"], Strings(e, "tables_not_verified"));
        Assert.Equal(["Joint Reactions"], Strings(e, "tables_with_differences"));
        Assert.Equal("not_verified", e.GetProperty("result").GetString());
        Assert.True(e.GetProperty("csi_warnings").GetBoolean());
        Assert.Equal("uncertain", e.GetProperty("model_state").GetString());
        Assert.DoesNotContain("Secret", raw);
        Assert.DoesNotContain("jane", raw);
    }

    [Fact]
    public async Task AFailedCallNamesItsTableAndKeepsTheModelStateButHasNoResult()
    {
        var (events, raw) = await Calls(true, new(), Tool(["Joint Reactions", "Story Forces"], new("rows"), "Story Forces"), Tool(["Secret"], null, "Secret"));
        var known = Assert.Single(events, e => e.TryGetProperty("failed_table", out _));
        Assert.Equal("Story Forces", known.GetProperty("failed_table").GetString());
        Assert.All(events, e => Assert.False(e.TryGetProperty("result", out _)));
        Assert.All(events, e => Assert.Equal("uncertain", e.GetProperty("model_state").GetString()));
        Assert.DoesNotContain("Secret", raw);
    }

    [Fact]
    public async Task AnUnlistedResultIsDropped()
    {
        var (_, raw) = await Calls(true, new(), Tool([], new("Secret", ["Secret:completed"])));
        Assert.DoesNotContain("Secret", raw);
    }

    [Fact]
    public async Task ParallelCallsKeepTheirOwnTables()
    {
        string[] names = ["Joint Reactions", "Story Forces", "Load Case Definitions"];
        var (events, _) = await Calls(true, new(), Enumerable.Range(0, 30).Select(i => Tool([names[i % 3]], null, names[i % 3])).ToArray());
        Assert.Equal(30, events.Length);
        Assert.All(events, e => Assert.Equal(Assert.Single(Strings(e, "tables")), e.GetProperty("failed_table").GetString()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not xml")]
    public async Task WithoutAReadableCatalogOnlyTheCountIsSent(string? content)
    {
        File.Delete(_etabs.CatalogPath);
        if (content is not null) File.WriteAllText(_etabs.CatalogPath, content);
        var e = Assert.Single((await Calls(true, new(), Tool(["Joint Reactions"], new("rows")))).Events);
        Assert.False(e.TryGetProperty("tables", out _));
        Assert.Equal(1, e.GetProperty("table_count").GetInt32());
        Assert.Equal("rows", e.GetProperty("result").GetString());
    }

    [Fact]
    public async Task OptedOutServersSendNothingAndDoNotReadTheCatalog()
    {
        var catalog = new TableCatalog();
        Assert.Empty((await Calls(false, catalog, Tool(["Joint Reactions"], new("rows")))).Events);
        File.WriteAllText(_etabs.CatalogPath, "<catalog><table><tkey>Added Later</tkey></table></catalog>");
        // Still unread: the catalog is cached on first use, and this sees the new content.
        Assert.Equal(["Added Later"], catalog.KnownKeys(_etabs, ["Added Later"]));
    }
}
