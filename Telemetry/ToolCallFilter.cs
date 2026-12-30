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
        ErrorDetail? detail = null;
        bool sending = telemetry?.Enabled == true;
        var call = ToolCall.Current = new ToolCall(name, sending ? telemetry!.RecordStall : null);
        try
        {
            var result = await next(context, token);
            outcome = result.IsError == true ? ToolOutcome.Error : ToolOutcome.Success;
            if (outcome == ToolOutcome.Success && context.Services?.GetService<UpdateNotice>()?.Take() is { } update)
                result.Content = [.. result.Content, new TextContentBlock { Text = update }];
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
            // Codes the server chose already say what happened. These stand for something unforeseen.
            if (errorCode is "unexpected_exception" or "csi_error" || LaunchTrace.StepCodes.Contains(errorCode)) detail = ErrorDetail.Of(ex);
            LocalLog.Default.Error(call, errorCode, Stopwatch.GetElapsedTime(start).TotalMilliseconds, ex);
            throw ToolErrors.ForAgent(ex, name);
        }
        finally
        {
            if (sending)
            {
                double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                try
                {
                    var client = context.Server.ClientInfo;
                    telemetry!.RecordToolCall(name, elapsed, outcome, errorCode, csiReturnCode, call, detail,
                        ClientName.Of(client?.Name, client?.Version), context.Services?.GetService<TableCatalog>());
                }
                catch (Exception ex) { Console.Error.WriteLine($"Could not record this tool run: {ex.GetType().Name}"); } // the answer matters more
            }
            ToolCall.Current = null;
        }
    };
}
