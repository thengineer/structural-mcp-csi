using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace CsiMcp.Tests;

public class TelemetryTests
{
    private sealed class CaptureHandler : HttpMessageHandler
    {
        internal ConcurrentQueue<string> Bodies { get; } = new();
        internal bool Fail { get; init; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("https://eu.i.posthog.com/batch/", request.RequestUri!.AbsoluteUri);
            Bodies.Enqueue(await request.Content!.ReadAsStringAsync(cancellationToken));
            if (Fail) throw new HttpRequestException("synthetic failure");
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private static TelemetryService NewService(HttpClient client, string? enabled = null, CohortPing? cohort = null, string? tag = null)
    {
        var options = new TelemetryOptions(enabled, "phc_test", null, tag);
        return new(options, new PostHogClient(client, options), NullLogger<TelemetryService>.Instance, cohort);
    }

    private static JsonElement[] Events(CaptureHandler handler) => handler.Bodies.SelectMany(body =>
    {
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("batch").EnumerateArray().Select(e => e.Clone()).ToArray();
    }).ToArray();

    private static ProblemReport Report(string log = "none") => new("Test client", ProblemCategory.NoEffect, "context", "problem", log);

    [Theory]
    [InlineData("true", "false", false)]   // MCPB host passes its default; the user's opt-out wins
    [InlineData("true", null, true)]
    [InlineData("false", "true", false)]   // the client's opt-out still applies
    [InlineData(null, "false", false)]
    [InlineData(null, "true", true)]
    [InlineData("true", "garbage", false)] // unrecognized settings fail closed
    public void UserLevelOptOutWins(string? process, string? user, bool expected) =>
        Assert.Equal(expected, new TelemetryOptions(TelemetryOptions.OptOutWins(process, user), "phc_test", null).Enabled);

    [Theory]
    [InlineData(null, "phc_test", null, true)]
    [InlineData("false", "phc_test", null, false)]
    [InlineData("garbage", "phc_test", null, false)]
    [InlineData(null, null, null, false)]
    [InlineData(null, "phx_admin", null, false)]
    [InlineData(null, "phc_test", "https://us.i.posthog.com", false)]
    public void OptionsAreOptOutAndRequireEuIngestionConfiguration(string? enabled, string? key, string? host, bool expected) =>
        Assert.Equal(expected, new TelemetryOptions(enabled, key, host).Enabled);

    [Fact]
    public async Task PayloadsHaveOnlyApprovedFieldsAndEphemeralSessionIdentity()
    {
        using var handler = new CaptureHandler();
        using var client = new HttpClient(handler);
        var requestId = Guid.NewGuid();
        using (var telemetry = NewService(client))
        {
            await telemetry.StartAsync(default);
            telemetry.RecordToolCall("list_sessions", 25.25, ToolOutcome.Success);
            telemetry.RecordToolCall("run_analysis", 50, ToolOutcome.Error);
            telemetry.RecordToolCall("close_model", 2, ToolOutcome.Cancelled);
            await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => telemetry.SubmitReportAsync(requestId, Report(), false, default));
            await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => telemetry.SubmitReportAsync(requestId, Report("192.0.2.1"), true, default));
            await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => telemetry.SubmitReportAsync(requestId, Report("2001:db8::1"), true, default));
            await telemetry.SubmitReportAsync(requestId, Report(), true, default);
            await telemetry.StopAsync(default);
        }
        var events = Events(handler);
        Assert.Equal(4, events.Length);
        string[] common = ["server_name", "server_version", "distinct_id", "$geoip_disable", "$process_person_profile"];
        foreach (var e in events)
        {
            var props = e.GetProperty("properties");
            Assert.Equal("csi", props.GetProperty("server_name").GetString());
            Assert.True(props.GetProperty("$geoip_disable").GetBoolean());
            Assert.False(props.GetProperty("$process_person_profile").GetBoolean());
            Assert.Equal(ServerVersion.Current, props.GetProperty("server_version").GetString());
            Assert.True(Guid.TryParse(props.GetProperty("distinct_id").GetString(), out _));
            var expect = e.GetProperty("event").GetString() == "mcp_tool_call"
                ? common.Concat(["tool_name", "duration_ms", "outcome"]).Concat(props.GetProperty("outcome").GetString() == "error" ? ["error_code"] : [])
                : common.Concat(["report_id", "client", "program", "category", "context", "problem", "error_log"]);
            Assert.Equal(expect.Order(), props.EnumerateObject().Select(p => p.Name).Order());
        }
        var ids = events.Select(e => e.GetProperty("properties").GetProperty("distinct_id").GetString()).Distinct().ToArray();
        Assert.Single(ids);
        Assert.Equal(new[] { "success", "error", "cancelled" }, events.Where(e => e.GetProperty("event").GetString() == "mcp_tool_call").Select(e => e.GetProperty("properties").GetProperty("outcome").GetString()));
        using var next = NewService(client);
        await next.StartAsync(default);
        next.RecordToolCall("list_sessions", 1, ToolOutcome.Success);
        await next.StopAsync(default);
        Assert.NotEqual(ids[0], Events(handler)[^1].GetProperty("properties").GetProperty("distinct_id").GetString());
    }

    [Fact]
    public async Task HowTheReportQuestionEndedIsSentOnlyInFixedWords()
    {
        using var handler = new CaptureHandler();
        using var client = new HttpClient(handler);
        using var telemetry = NewService(client);
        await telemetry.StartAsync(default);
        string[] outcomes = ["form_approved", "form_declined", "form_dismissed", "form_auto_refused", "form_timed_out", "chat_asked", "chat_approved"];
        foreach (string outcome in outcomes.Append("private words"))
            telemetry.RecordToolCall("report_problem", 1, ToolOutcome.Success, call: new ToolCall("report_problem") { Facts = new(outcome) });
        telemetry.RecordToolCall("report_problem", 1, ToolOutcome.Success, call: new ToolCall("report_problem") { Facts = new("form_declined"), ReportCategory = ProblemCategory.HowToUnclear });
        telemetry.RecordToolCall("report_problem", 1, ToolOutcome.Success, call: new ToolCall("report_problem") { ReportCategory = (ProblemCategory)99 });
        await telemetry.SubmitReportAsync(Guid.NewGuid(), Report(), true, default);
        await telemetry.StopAsync(default);
        var events = Events(handler).Select(e => e.GetProperty("properties")).ToArray();
        Assert.Equal("how_to_unclear", Assert.Single(events, e => e.TryGetProperty("report_category", out _)).GetProperty("report_category").GetString());
        Assert.Equal(outcomes.Append("form_declined").Order(),
            events.Where(e => e.TryGetProperty("result", out _)).Select(e => e.GetProperty("result").GetString()!).Order());
        Assert.DoesNotContain("private words", string.Join("", handler.Bodies));
        Assert.Equal("no_effect", Assert.Single(events, e => e.TryGetProperty("report_id", out _)).GetProperty("category").GetString());
    }

    [Fact]
    public async Task DisabledTelemetrySendsOnlyReportsTheUserApproved()
    {
        using var handler = new CaptureHandler();
        using var client = new HttpClient(handler);
        using var telemetry = NewService(client, "false");
        await telemetry.StartAsync(default);
        telemetry.RecordToolCall("list_sessions", 1, ToolOutcome.Success);
        await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => telemetry.SubmitReportAsync(Guid.NewGuid(), Report(), false, default));
        Assert.Empty(handler.Bodies);
        // The user approves each report, so an opt-out from usage data does not block it.
        var id = Guid.NewGuid();
        await telemetry.SubmitReportAsync(id, Report(), true, default);
        await telemetry.StopAsync(default);
        var sent = Assert.Single(Events(handler));
        Assert.Equal("mcp_problem_report", sent.GetProperty("event").GetString());
        Assert.Equal(id.ToString(), sent.GetProperty("properties").GetProperty("distinct_id").GetString());
    }

    [Fact]
    public async Task ReportRequiresConsentAndConfirmedDelivery()
    {
        using var handler = new CaptureHandler { Fail = true };
        using var client = new HttpClient(handler);
        using var telemetry = NewService(client);
        var id = Guid.NewGuid();
        await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => telemetry.SubmitReportAsync(id, Report(), false, default));
        Assert.Empty(handler.Bodies);
        var failure = await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => telemetry.SubmitReportAsync(id, Report(), true, default));
        Assert.Contains("was not confirmed", failure.Message);
        Assert.Single(handler.Bodies);
    }

    [Fact]
    public async Task FilterPreservesResultsAndErrorsAndNeverIncludesArgumentsOrResponses()
    {
        using var handler = new CaptureHandler();
        using var client = new HttpClient(handler);
        using var telemetry = NewService(client);
        await using var services = new ServiceCollection().AddSingleton(telemetry).BuildServiceProvider();
        await using var server = McpServer.Create(new StreamServerTransport(Stream.Null, Stream.Null), new(), serviceProvider: services);
        var context = new RequestContext<CallToolRequestParams>(server, new JsonRpcRequest { Method = "tools/call", Id = new(1) }, new() { Name = "secret-unknown-tool" })
        {
            Services = services,
            MatchedPrimitive = McpServerTool.Create(() => "never send this response", new() { Name = "test_tool" })
        };
        await telemetry.StartAsync(default);
        var expected = new CallToolResult { Content = [new TextContentBlock { Text = "private-result" }] };
        Assert.Same(expected, await ToolCallFilter.Wrap((_, _) => ValueTask.FromResult(expected))(context, default));
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await ToolCallFilter.Wrap((_, _) => throw new OperationCanceledException("private-cancellation"))(context, default));
        context.MatchedPrimitive = null;
        var error = new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = "private-error" }] };
        Assert.Same(error, await ToolCallFilter.Wrap((_, _) => ValueTask.FromResult(error))(context, default));
        await telemetry.StopAsync(default);
        var events = Events(handler);
        Assert.Equal(3, events.Length);
        Assert.Equal(new[] { "success", "cancelled", "error" }, events.Select(e => e.GetProperty("properties").GetProperty("outcome").GetString()));
        Assert.Equal(new[] { "test_tool", "test_tool", "unknown_tool" }, events.Select(e => e.GetProperty("properties").GetProperty("tool_name").GetString()));
        Assert.DoesNotContain("private-", string.Join("", handler.Bodies));
        Assert.DoesNotContain("secret-unknown-tool", string.Join("", handler.Bodies));
    }

    private static async Task RunSession(HttpClient client, CohortPing cohort, int toolCalls = 3, string? enabled = null, string? tag = null)
    {
        using var telemetry = NewService(client, enabled, cohort, tag);
        await telemetry.StartAsync(default);
        for (int i = 0; i < toolCalls; i++) telemetry.RecordToolCall("list_sessions", 1, ToolOutcome.Success);
        await telemetry.StopAsync(default);
    }

    private static string TempMarker() => Path.Combine(Path.GetTempPath(), "structural-mcp-csi-tests", Guid.NewGuid().ToString("N"), "cohort-ping");

    [Fact]
    public async Task CohortPingIsSentOncePerMonthWithoutAnyIdentifier()
    {
        using var handler = new CaptureHandler();
        using var client = new HttpClient(handler);
        string marker = TempMarker();
        var now = new DateTimeOffset(2026, 11, 17, 13, 45, 0, TimeSpan.Zero);
        // Separate instances share only the marker file, like successive server processes.
        await RunSession(client, new CohortPing(marker, () => now, () => "de"));
        await RunSession(client, new CohortPing(marker, () => now.AddDays(10), () => "DE"));
        now = now.AddMonths(1);
        await RunSession(client, new CohortPing(marker, () => now, () => "US"));

        var pings = Events(handler).Where(e => e.GetProperty("event").GetString() == CohortPing.EventName).ToArray();
        Assert.Equal(2, pings.Length);
        Assert.Equal("2026-12\n2026-11", File.ReadAllText(marker));
        var first = pings[0];
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero), first.GetProperty("timestamp").GetDateTimeOffset());
        var props = first.GetProperty("properties");
        Assert.Equal(new[] { "$geoip_disable", "$process_person_profile", "cohort", "country", "distinct_id", "month", "server_name", "server_version" },
            props.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal("cohort", props.GetProperty("distinct_id").GetString());
        Assert.Equal("2026-11", props.GetProperty("month").GetString());
        Assert.Equal("DE", props.GetProperty("country").GetString());
        Assert.True(props.GetProperty("$geoip_disable").GetBoolean());
        Assert.False(props.GetProperty("$process_person_profile").GetBoolean());
        Assert.Equal("2026-11", props.GetProperty("cohort").GetString());
        Assert.Equal("US", pings[1].GetProperty("properties").GetProperty("country").GetString());
        // The cohort stays the month the install first reported.
        Assert.Equal("2026-12", pings[1].GetProperty("properties").GetProperty("month").GetString());
        Assert.Equal("2026-11", pings[1].GetProperty("properties").GetProperty("cohort").GetString());
        // Never batched together with session-identified tool events.
        foreach (string body in handler.Bodies.Where(b => b.Contains(CohortPing.EventName)))
            Assert.DoesNotContain("mcp_tool_call", body);
    }

    [Fact]
    public async Task FailedCohortPingIsRetriedAndNotMarked()
    {
        string marker = TempMarker();
        var now = new DateTimeOffset(2026, 11, 2, 0, 0, 0, TimeSpan.Zero);
        using (var failing = new CaptureHandler { Fail = true })
        using (var client = new HttpClient(failing))
            await RunSession(client, new CohortPing(marker, () => now, () => "US"), toolCalls: 1);
        Assert.Equal("", File.ReadAllText(marker));
        using var handler = new CaptureHandler();
        using var ok = new HttpClient(handler);
        await RunSession(ok, new CohortPing(marker, () => now, () => "US"), toolCalls: 1);
        Assert.Single(Events(handler), e => e.GetProperty("event").GetString() == CohortPing.EventName);
        Assert.Equal("2026-11\n2026-11", File.ReadAllText(marker));
    }

    [Theory]
    [InlineData("2026-10", "2026-10")]            // marker from before cohorts: its month is the closest known start
    [InlineData("2026-10\n2026-07", "2026-07")]
    [InlineData("garbage", "2027-05")]             // unreadable marker: start a new cohort
    public async Task CohortComesFromTheMarker(string markerText, string expectedCohort)
    {
        string marker = TempMarker();
        Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
        File.WriteAllText(marker, markerText);
        using var handler = new CaptureHandler();
        using var client = new HttpClient(handler);
        await RunSession(client, new CohortPing(marker, () => new DateTimeOffset(2027, 5, 3, 0, 0, 0, TimeSpan.Zero), () => "US"), toolCalls: 1);
        var ping = Assert.Single(Events(handler), e => e.GetProperty("event").GetString() == CohortPing.EventName);
        Assert.Equal(expectedCohort, ping.GetProperty("properties").GetProperty("cohort").GetString());
        Assert.Equal($"2027-05\n{expectedCohort}", File.ReadAllText(marker));
    }

    [Fact]
    public async Task OptedOutTelemetrySendsNoCohortPingAndWritesNoMarker()
    {
        using var handler = new CaptureHandler();
        using var client = new HttpClient(handler);
        string marker = TempMarker();
        await RunSession(client, new CohortPing(marker, () => DateTimeOffset.UtcNow, () => "US"), enabled: "false");
        Assert.Empty(handler.Bodies);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task LockedMarkerSkipsTheAttempt()
    {
        using var handler = new CaptureHandler();
        using var client = new HttpClient(handler);
        string marker = TempMarker();
        Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
        using (new FileStream(marker, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            await RunSession(client, new CohortPing(marker, () => DateTimeOffset.UtcNow, () => "US"), toolCalls: 1);
        Assert.DoesNotContain(Events(handler), e => e.GetProperty("event").GetString() == CohortPing.EventName);
    }

    [Theory]
    [InlineData("us", "US")]
    [InlineData("IV", "ZZ")]
    [InlineData(null, "ZZ")]
    [InlineData("", "ZZ")]
    [InlineData("USA", "ZZ")]
    [InlineData("1A", "ZZ")]
    public void CountryIsNormalizedToIsoAlpha2(string? input, string expected) =>
        Assert.Equal(expected, CohortPing.NormalizeCountry(input));

    private static async Task<JsonElement[]> TaggedSessionEvents(string? tag)
    {
        using var handler = new CaptureHandler();
        using var client = new HttpClient(handler);
        using (var telemetry = NewService(client, tag: tag))
        {
            await telemetry.StartAsync(default);
            telemetry.RecordToolCall("list_sessions", 1, ToolOutcome.Success);
            await telemetry.SubmitReportAsync(Guid.NewGuid(), Report(), true, default);
            await telemetry.StopAsync(default);
        }
        return Events(handler);
    }

    [Theory]
    [InlineData("tester")]
    [InlineData("jakob-test_01")]
    [InlineData("abcdefghijklmnopqrstuvwxyz012345")] // 32 characters
    public async Task ValidTagIsSentWithToolCallsAndProblemReports(string tag)
    {
        var events = await TaggedSessionEvents(tag);
        Assert.Equal(new[] { "mcp_problem_report", "mcp_tool_call" }, events.Select(e => e.GetProperty("event").GetString()).Order());
        foreach (var e in events)
        {
            var props = e.GetProperty("properties");
            Assert.Equal(tag, props.GetProperty("tag").GetString());
            // The tag never replaces the random per-run ID.
            Assert.True(Guid.TryParse(props.GetProperty("distinct_id").GetString(), out _));
        }
        Assert.Single(events.Select(e => e.GetProperty("properties").GetProperty("distinct_id").GetString()).Distinct());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Jakob")]
    [InlineData("a b")]
    [InlineData(" tester")]
    [InlineData("tester\n")]
    [InlineData("me@example.com")]
    [InlineData("abcdefghijklmnopqrstuvwxyz0123456")] // 33 characters
    [InlineData("ghp_A1b2C3d4E5f6G7h8")]
    [InlineData("tester\u0131")] // non-ASCII lowercase letter
    public async Task InvalidTagIsNeverSent(string? tag)
    {
        Assert.Null(new TelemetryOptions(null, "phc_test", null, tag).Tag);
        var events = await TaggedSessionEvents(tag);
        Assert.Equal(2, events.Length);
        foreach (var e in events)
        {
            Assert.False(e.GetProperty("properties").TryGetProperty("tag", out _));
            Assert.True(Guid.TryParse(e.GetProperty("properties").GetProperty("distinct_id").GetString(), out _));
        }
        if (!string.IsNullOrEmpty(tag))
        {
            // Not even a trimmed, lowercased or truncated form is sent.
            string raw = JsonSerializer.Serialize(events);
            string probe = tag.Trim();
            Assert.DoesNotContain(probe[..Math.Min(probe.Length, 6)], raw, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData("tester", true)]
    [InlineData("Jakob", false)]
    [InlineData(null, false)]
    public async Task CohortPingSaysOnlyThatATagIsSet(string? tag, bool expectInternal)
    {
        using var handler = new CaptureHandler();
        using var client = new HttpClient(handler);
        await RunSession(client, new CohortPing(TempMarker(), () => new DateTimeOffset(2026, 11, 17, 0, 0, 0, TimeSpan.Zero), () => "US"), toolCalls: 1, tag: tag);
        var ping = Assert.Single(Events(handler), e => e.GetProperty("event").GetString() == CohortPing.EventName);
        var props = ping.GetProperty("properties");
        Assert.False(props.TryGetProperty("tag", out _));
        Assert.Equal("cohort", props.GetProperty("distinct_id").GetString());
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero), ping.GetProperty("timestamp").GetDateTimeOffset());
        string[] expected = ["$geoip_disable", "$process_person_profile", "cohort", "country", "distinct_id", "month", "server_name", "server_version"];
        Assert.Equal((expectInternal ? expected.Append("internal") : expected).Order(StringComparer.Ordinal),
            props.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        if (expectInternal) Assert.True(props.GetProperty("internal").GetBoolean());
        foreach (string body in handler.Bodies.Where(b => b.Contains(CohortPing.EventName)))
            Assert.DoesNotContain("tester", body);
    }

    [Fact]
    public async Task NetworkFailuresDoNotEscapeShutdown()
    {
        using var handler = new CaptureHandler { Fail = true };
        using var client = new HttpClient(handler);
        using var telemetry = NewService(client);
        await telemetry.StartAsync(default);
        telemetry.RecordToolCall("list_sessions", 20, ToolOutcome.Success);
        await telemetry.StopAsync(default);
        Assert.Single(handler.Bodies);
    }
}
