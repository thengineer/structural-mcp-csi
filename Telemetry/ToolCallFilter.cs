using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace CsiMcp;

internal static class ToolCallFilter
{
    internal static McpRequestHandler<CallToolRequestParams, CallToolResult> Wrap(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) => async (context, token) =>
    {
        var telemetry = context.Services?.GetService<TelemetryService>();
        if (telemetry?.Enabled != true) return await next(context, token);

        // Never transmit an arbitrary client-provided name, which might itself contain private data.
        string name = (context.MatchedPrimitive as McpServerTool)?.ProtocolTool.Name ?? "unknown_tool";
        long start = Stopwatch.GetTimestamp();
        ToolOutcome outcome = ToolOutcome.Error;
        try
        {
            var result = await next(context, token);
            outcome = result.IsError == true ? ToolOutcome.Error : ToolOutcome.Success;
            return result;
        }
        catch (OperationCanceledException)
        {
            outcome = ToolOutcome.Cancelled;
            throw;
        }
        finally
        {
            telemetry.RecordToolCall(name, Stopwatch.GetElapsedTime(start).TotalMilliseconds, outcome);
        }
    };
}
