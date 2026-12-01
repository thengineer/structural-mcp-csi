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
    private readonly Guid _sessionId = Guid.NewGuid();
    private readonly CancellationTokenSource _abort = new();
    private readonly Channel<TelemetryEvent> _queue = Channel.CreateBounded<TelemetryEvent>(new BoundedChannelOptions(1024)
    {
        SingleReader = true, FullMode = BoundedChannelFullMode.Wait
    });
    private Task? _worker;
    private int _disposed;
    private static readonly Action<ILogger, Exception?> Notice = LoggerMessage.Define(LogLevel.Information, new EventId(1, "TelemetryEnabled"),
        "CSI-MCP product telemetry is enabled. See PRIVACY.md; set CSI_MCP_TELEMETRY_ENABLED=false to opt out.");
    private static readonly Action<ILogger, string, Exception?> SendFailed = LoggerMessage.Define<string>(LogLevel.Warning, new EventId(2, "TelemetrySendFailed"),
        "Product telemetry batch could not be delivered ({Reason}); CSI operations are unaffected.");

    internal TelemetryService(TelemetryOptions options, PostHogClient client, ILogger<TelemetryService> logger)
    {
        _options = options;
        _client = client;
        _logger = logger;
    }

    public bool Enabled => _options.Enabled;

    private Dictionary<string, object> CommonProperties() => new(StringComparer.Ordinal)
    {
        ["server_name"] = "csi",
        ["server_version"] = ServerVersion.Current,
        ["distinct_id"] = _sessionId.ToString(),
        ["$geoip_disable"] = true,
        ["$process_person_profile"] = false
    };

    internal void RecordToolCall(string toolName, double durationMs, ToolOutcome outcome)
    {
        if (!Enabled) return;
        var properties = CommonProperties();
        properties["tool_name"] = toolName;
        properties["duration_ms"] = Math.Round(durationMs, 2);
        properties["outcome"] = outcome switch
        {
            ToolOutcome.Success => "success", ToolOutcome.Cancelled => "cancelled", _ => "error"
        };
        _queue.Writer.TryWrite(new("mcp_tool_call", DateTimeOffset.UtcNow, properties));
    }

    internal bool RecordFeedback(Guid requestId, string goal, string gap, string neededOutcome, string? example, bool approved)
    {
        if (!Enabled || !approved || !CanShare(goal) || !CanShare(gap) || !CanShare(neededOutcome) ||
            (example is not null && !CanShare(example))) return false;
        var properties = CommonProperties();
        properties["request_id"] = requestId.ToString();
        properties["goal"] = goal;
        properties["gap"] = gap;
        properties["needed_outcome"] = neededOutcome;
        if (example is not null) properties["example"] = example;
        return _queue.Writer.TryWrite(new("mcp_feature_request", DateTimeOffset.UtcNow, properties));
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
        try { await _worker.WaitAsync(deadline.Token); }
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
