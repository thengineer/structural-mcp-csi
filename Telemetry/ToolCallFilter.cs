using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace CsiMcp;

internal static class ToolCallFilter
{
    // Every tool call passes here, and the SDK catches tool exceptions outside this filter.
    // It shows the agent only "An error occurred" for non-McpExceptions, so translate them here.
    internal static McpRequestHandler<CallToolRequestParams, CallToolResult> Wrap(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) => async (context, token) =>
    {
        var telemetry = context.Services?.GetService<TelemetryService>();
        // Never transmit an arbitrary client-provided name, which might itself contain private data.
        string name = (context.MatchedPrimitive as McpServerTool)?.ProtocolTool.Name ?? "unknown_tool";
        long start = Stopwatch.GetTimestamp();
        ToolOutcome outcome = ToolOutcome.Error;
        string errorCode = "other";
        int? csiReturnCode = null;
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
        catch (Exception ex)
        {
            errorCode = ToolErrors.Code(ex);
            csiReturnCode = ToolErrors.CsiReturnCode(ex);
            var readable = ToolErrors.Translate(ex);
            if (ReferenceEquals(readable, ex)) throw;
            throw readable;
        }
        finally
        {
            if (telemetry?.Enabled == true)
                telemetry.RecordToolCall(name, Stopwatch.GetElapsedTime(start).TotalMilliseconds, outcome, errorCode, csiReturnCode);
        }
    };
}
