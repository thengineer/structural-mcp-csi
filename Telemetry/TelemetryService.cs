using System.Threading.Channels;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CsiMcp;

public sealed class TelemetryService : IHostedService, IDisposable
{
    private const int BatchSize = 50;
    private readonly TelemetryOptions _options;
    private readonly PostHogClient _client;
    private readonly ILogger<TelemetryService> _logger;
    private readonly CohortPing? _cohort;
    private Task _cohortTask = Task.CompletedTask;
    private readonly Guid _sessionId = Guid.NewGuid();
    private readonly CancellationTokenSource _abort = new();
    private readonly Channel<TelemetryEvent> _queue = Channel.CreateBounded<TelemetryEvent>(new BoundedChannelOptions(1024)
    {
        SingleReader = true, FullMode = BoundedChannelFullMode.Wait
    });
    private Task? _worker;
    private int _disposed;
    private static readonly Action<ILogger, Exception?> Notice = LoggerMessage.Define(LogLevel.Information, new EventId(1, "TelemetryEnabled"),
        "structural-mcp-csi product telemetry is enabled. See PRIVACY.md; set STRUCTURAL_MCP_CSI_TELEMETRY_ENABLED=false to opt out.");
    private static readonly Action<ILogger, string, Exception?> SendFailed = LoggerMessage.Define<string>(LogLevel.Warning, new EventId(2, "TelemetrySendFailed"),
        "Product telemetry batch could not be delivered ({Reason}); CSI operations are unaffected.");

    internal TelemetryService(TelemetryOptions options, PostHogClient client, ILogger<TelemetryService> logger, CohortPing? cohort = null)
    {
        _options = options;
        _client = client;
        _logger = logger;
        _cohort = cohort;
    }

    public bool Enabled => _options.Enabled;

    private Dictionary<string, object> CommonProperties()
    {
        var properties = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["server_name"] = "csi",
            ["server_version"] = ServerVersion.Current,
            ["distinct_id"] = _sessionId.ToString(),
            ["$geoip_disable"] = true,
            ["$process_person_profile"] = false
        };
        // Only a value the user opted in with, already validated; distinct_id stays the per-run ID.
        if (_options.Tag is { } tag) properties["tag"] = tag;
        return properties;
    }

    internal void RecordToolCall(string toolName, double durationMs, ToolOutcome outcome, string? errorCode = null, int? csiReturnCode = null,
        ToolCall? call = null, ErrorDetail? detail = null)
    {
        if (!Enabled) return;
        var properties = CommonProperties();
        properties["tool_name"] = toolName;
        properties["duration_ms"] = Math.Round(durationMs, 2);
        properties["outcome"] = outcome switch
        {
            ToolOutcome.Success => "success", ToolOutcome.Cancelled => "cancelled", _ => "error"
        };
        if (outcome == ToolOutcome.Error)
        {
            // Only a fixed code and an integer: error messages can contain paths and are never sent.
            properties["error_code"] = errorCode is not null && ToolErrors.Codes.TryGetValue(errorCode, out var code) ? code : "other";
            if (csiReturnCode is { } number) properties["csi_return_code"] = number;
            if (detail is not null)
            {
                properties["exception_type"] = detail.Type;
                if (detail.HResult is { } hresult) properties["hresult"] = hresult;
                if (detail.Location is { } location) properties["code_location"] = location;
            }
        }
        AddProgram(properties, call);
        _queue.Writer.TryWrite(new("mcp_tool_call", DateTimeOffset.UtcNow, properties));
        ReportCohort();
    }

    /// <summary>A launch step that is still running. The tool call itself is only recorded when it ends.</summary>
    internal void RecordStall(ToolCall call, string step, TimeSpan elapsed)
    {
        if (!Enabled || !LaunchTrace.StepNames.Contains(step)) return;
        var properties = CommonProperties();
        properties["tool_name"] = call.Tool;
        properties["step"] = step;
        properties["elapsed_s"] = (int)elapsed.TotalSeconds;
        AddProgram(properties, call);
        _queue.Writer.TryWrite(new("launch_stalled", DateTimeOffset.UtcNow, properties));
    }

    private static void AddProgram(Dictionary<string, object> properties, ToolCall? call)
    {
        if (call?.Program is not { } program) return;
        properties["product"] = program.Product;
        if (program.Release is { } release) properties["product_release"] = release;
    }

    // Sent as its own request, never batched with session events, so the two cannot be linked.
    private void ReportCohort()
    {
        if (_cohort is null || Volatile.Read(ref _disposed) != 0) return;
        try
        {
            var attempt = _cohort.TryReportAsync((e, token) => _client.SendAsync([e], token), _abort.Token, tagged: _options.Tag is not null);
            if (!attempt.IsCompleted) _cohortTask = attempt;
        }
        catch (ObjectDisposedException) { }
    }

    internal async Task SubmitFeedbackAsync(Guid requestId, string goal, string gap, string neededOutcome, string? example, bool approved, CancellationToken cancellationToken)
    {
        if (!approved) throw new ModelContextProtocol.McpException("approval_required: Explicit user approval of the exact feedback text is required before submission.");
        if (!Enabled) throw new ModelContextProtocol.McpException("telemetry_disabled: Feedback submission is disabled because telemetry is opted out or not configured.");
        if (string.IsNullOrWhiteSpace(goal) || string.IsNullOrWhiteSpace(gap) || string.IsNullOrWhiteSpace(neededOutcome) ||
            !CanShare(goal) || !CanShare(gap) || !CanShare(neededOutcome) || (example is not null && !CanShare(example)))
            throw new ModelContextProtocol.McpException("invalid_input: Feedback must contain nonempty required fields, at most 4000 characters per field, and no detected IP addresses.");
        var properties = CommonProperties();
        properties["request_id"] = requestId.ToString();
        properties["goal"] = goal;
        properties["gap"] = gap;
        properties["needed_outcome"] = neededOutcome;
        if (example is not null) properties["example"] = example;
        // Unlike best-effort usage metrics, feedback reports HTTP delivery acceptance.
        // Never silently fall back to a local-only submission.
        try { await _client.SendAsync([new("mcp_feature_request", DateTimeOffset.UtcNow, properties)], cancellationToken); }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or OperationCanceledException or IOException)
        {
            throw new ModelContextProtocol.McpException($"delivery_failed: Feedback delivery was not confirmed (request {requestId}). No local-only request was created.", ex);
        }
    }

    private static bool CanShare(string text)
    {
        if (text.Length > 4000) return false;
        // Additional defense; the user must still approve project-free feedback.
        foreach (Match match in Regex.Matches(text, @"[0-9a-fA-F:.%]+", RegexOptions.NonBacktracking))
        {
            string candidate = match.Value.Trim('.');
            if ((candidate.Count(c => c == '.') >= 3 || candidate.Count(c => c == ':') >= 2) &&
                IPAddress.TryParse(candidate, out _)) return false;
        }
        return true;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (Enabled)
        {
            Notice(_logger, null);
            _worker = RunAsync(_abort.Token);
        }
        return Task.CompletedTask;
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (await _queue.Reader.WaitToReadAsync(cancellationToken))
            {
                // Coalesce bursts without blocking the tool call. Shutdown drains this same queue.
                if (!_queue.Reader.Completion.IsCompleted)
                    await Task.Delay(250, cancellationToken);
                var batch = new List<TelemetryEvent>(BatchSize);
                while (batch.Count < BatchSize && _queue.Reader.TryRead(out var entry)) batch.Add(entry);
                if (batch.Count == 0) continue;
                try { await _client.SendAsync(batch, cancellationToken); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
                catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or OperationCanceledException or System.IO.IOException)
                {
                    // Do not log exceptions, response bodies, tokens or destinations.
                    string reason = ex is System.Net.Http.HttpRequestException httpError
                        ? httpError.StatusCode is { } status ? $"HTTP {(int)status}" : httpError.HttpRequestError.ToString()
                        : ex is OperationCanceledException ? "timeout" : "I/O failure";
                    SendFailed(_logger, reason, null);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _queue.Writer.TryComplete();
        if (_worker is null) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try { await Task.WhenAll(_worker, _cohortTask).WaitAsync(deadline.Token); }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { await _abort.CancelAsync(); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _queue.Writer.TryComplete();
        _abort.Cancel();
        _abort.Dispose();
    }
}

internal enum ToolOutcome { Success, Error, Cancelled }
