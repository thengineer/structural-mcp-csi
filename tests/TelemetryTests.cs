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

    private static TelemetryService NewService(HttpClient client, string? enabled = null)
    {
        var options = new TelemetryOptions(enabled, "phc_test", null);
        return new(options, new PostHogClient(client, options), NullLogger<TelemetryService>.Instance);
    }

    private static JsonElement[] Events(CaptureHandler handler) => handler.Bodies.SelectMany(body =>
    {
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("batch").EnumerateArray().Select(e => e.Clone()).ToArray();
    }).ToArray();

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
            await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => telemetry.SubmitFeedbackAsync(requestId, "goal", "gap", "outcome", null, false, default));
            await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => telemetry.SubmitFeedbackAsync(requestId, "goal", "gap", "192.0.2.1", null, true, default));
            await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => telemetry.SubmitFeedbackAsync(requestId, "goal", "gap", "2001:db8::1", null, true, default));
            await telemetry.SubmitFeedbackAsync(requestId, "generic goal", "gap", "outcome", "example", true, default);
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
                ? common.Concat(["tool_name", "duration_ms", "outcome"])
                : common.Concat(["request_id", "goal", "gap", "needed_outcome", "example"]);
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
    public async Task DisabledTelemetryMakesNoRequestsAndRejectsCloudFeedback()
    {
        using var handler = new CaptureHandler();
        using var client = new HttpClient(handler);
        using var telemetry = NewService(client, "false");
        await telemetry.StartAsync(default);
        telemetry.RecordToolCall("list_sessions", 1, ToolOutcome.Success);
        await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => telemetry.SubmitFeedbackAsync(Guid.NewGuid(), "goal", "gap", "outcome", null, true, default));
        await telemetry.StopAsync(default);
        Assert.Empty(handler.Bodies);
    }

    [Fact]
    public async Task FeedbackRequiresConsentAndConfirmedDelivery()
    {
        using var handler = new CaptureHandler { Fail = true };
        using var client = new HttpClient(handler);
        using var telemetry = NewService(client);
        var id = Guid.NewGuid();
        await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => telemetry.SubmitFeedbackAsync(id, "goal", "gap", "outcome", null, false, default));
        Assert.Empty(handler.Bodies);
        var failure = await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => telemetry.SubmitFeedbackAsync(id, "goal", "gap", "outcome", null, true, default));
        Assert.Contains("delivery was not confirmed", failure.Message);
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
