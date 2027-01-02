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
    private readonly CohortPing? _weekly;
    private readonly UpdateFacts? _updates;
    private Task _cohortTask = Task.CompletedTask;
    private readonly Guid _sessionId = Guid.NewGuid();
    private readonly CancellationTokenSource _abort = new();
    private readonly Channel<TelemetryEvent> _queue = Channel.CreateBounded<TelemetryEvent>(new BoundedChannelOptions(1024)
    {
        SingleReader = true, FullMode = BoundedChannelFullMode.Wait
    });
    private Task? _worker;
    private int _disposed;
    private int _reportingPeriods;
    private static readonly Action<ILogger, Exception?> Notice = LoggerMessage.Define(LogLevel.Information, new EventId(1, "TelemetryEnabled"),
        "structural-mcp-csi product telemetry is enabled. See PRIVACY.md; set STRUCTURAL_MCP_CSI_TELEMETRY_ENABLED=false to opt out.");
    private static readonly Action<ILogger, string, Exception?> SendFailed = LoggerMessage.Define<string>(LogLevel.Warning, new EventId(2, "TelemetrySendFailed"),
        "Product telemetry batch could not be delivered ({Reason}); CSI operations are unaffected.");

    internal TelemetryService(TelemetryOptions options, PostHogClient client, ILogger<TelemetryService> logger, CohortPing? cohort = null,
        CohortPing? weekly = null, UpdateFacts? updates = null)
    {
        _options = options;
        _client = client;
        _logger = logger;
        _cohort = cohort;
        _weekly = weekly;
        _updates = updates;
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
        ToolCall? call = null, ErrorDetail? detail = null, (string Name, string? Version)? client = null, TableCatalog? catalog = null)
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
        if (client is { } ai)
        {
            properties["client"] = ai.Name;
            if (ai.Version is { } number) properties["client_version"] = number;
        }
        if (call is not null) AddFacts(properties, call, outcome, catalog);
        if (_updates is { } updates)
        {
            properties["install_kind"] = updates.Install.Code;
            properties["updates"] = !updates.Enabled ? "off" : updates.Install.Pinned ? "pinned" : "on";
            if (updates.Enabled) updates.State.MarkUsed(); // for the daily count, which only runs with updates on
        }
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

    private const int MostTables = 20;

    private static void AddFacts(Dictionary<string, object> properties, ToolCall call, ToolOutcome outcome, TableCatalog? catalog)
    {
        if (call.ModelState is { } state)
            properties["model_state"] = state switch { ModelIntegrity.Ready => "ready", ModelIntegrity.Modified => "modified", ModelIntegrity.NeedsApproval => "needs_approval", _ => "uncertain" };
        if (ProblemCategories.All.FirstOrDefault(c => c.Category == call.ReportCategory) is { Code: { } kind }) properties["report_category"] = kind;
        var facts = outcome == ToolOutcome.Success ? call.Facts : null;
        if (facts is not null && CallFacts.Results.TryGetValue(facts.Result, out var result))
        {
            properties["result"] = result;
            if (facts.DesignResults is { Length: > 0 } designs) properties["design_results"] = designs;
            if (facts.CsiWarnings) properties["csi_warnings"] = true;
        }
        if (call.Tables is not { } requested) return;
        properties["table_count"] = requested.Length;
        // A client can write any text as a table key. Only names from CSI's own catalog leave the computer.
        if (catalog is null || call.Installation is not { } installation) return;
        void Add(string name, IEnumerable<string>? keys)
        {
            if (keys is not null && catalog.KnownKeys(installation, keys) is { Length: > 0 } known) properties[name] = known.Distinct().Take(MostTables).ToArray();
        }
        Add("tables", requested);
        Add("tables_not_verified", facts?.NotVerified);
        Add("tables_with_differences", facts?.WithDifferences);
        if (outcome == ToolOutcome.Error && call.Table is { } table && catalog.KnownKeys(installation, [table]) is [var failed])
            properties["failed_table"] = failed;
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
            var attempt = ReportPeriodsAsync(_abort.Token);
            if (!attempt.IsCompleted) _cohortTask = _cohortTask.IsCompleted ? attempt : Task.WhenAll(_cohortTask, attempt);
        }
        catch (ObjectDisposedException) { }
    }

    // One after the other: the weekly ping reports the start month that the monthly one has just stored.
    // Tools that run at the same time must not overtake it, so only one of them reports.
    private async Task ReportPeriodsAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _reportingPeriods, 1) != 0) return;
        try
        {
            foreach (var ping in new[] { _cohort, _weekly })
                if (ping is not null) await ping.TryReportAsync((e, token) => _client.SendAsync([e], token), cancellationToken, tagged: _options.Tag is not null);
        }
        finally { Volatile.Write(ref _reportingPeriods, 0); }
    }

    private static readonly System.Collections.Frozen.FrozenSet<string> UpdateSteps =
        System.Collections.Frozen.FrozenSet.ToFrozenSet(["check", "download", "checksum", "start", "switch"], StringComparer.Ordinal);

    /// <summary>An update of this installation: done, or the step it failed at. Never the reason, which can contain paths.</summary>
    internal void RecordUpdate(string from, string? to, string? failedStep)
    {
        if (!Enabled || failedStep is not null && !UpdateSteps.Contains(failedStep)) return;
        var properties = CommonProperties();
        properties["result"] = failedStep is null ? "updated" : "failed";
        if (failedStep is not null) properties["step"] = failedStep;
        // Folder names decide the installed version, so send only what looks like one.
        if (Versions.IsStable(from.Split('-')[0]) && from.Length <= 32) properties["from_version"] = from;
        if (Versions.IsStable(to)) properties["to_version"] = to!;
        if (_updates is { } updates) properties["install_kind"] = updates.Install.Code;
        _queue.Writer.TryWrite(new("server_update", DateTimeOffset.UtcNow, properties));
    }

    /// <summary>
    /// Counts installations per day and whether they are used, without any ID. Like the monthly ping it is a request
    /// of its own with a rounded time, so it cannot be linked to a run.
    /// </summary>
    internal async Task ReportCheckAsync(Install install, UpdateState state, DateTimeOffset now)
    {
        if (!Enabled || Volatile.Read(ref _disposed) != 0) return;
        try
        {
            bool used = File.Exists(state.ToolUsed);
            var properties = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["distinct_id"] = "update_check",
                ["server_name"] = "csi",
                ["server_version"] = ServerVersion.Current,
                ["install_kind"] = install.Code,
                ["cohort"] = _updates is { } updates ? CohortPing.CohortOf(updates.MonthlyMarker) : "unknown",
                ["used"] = used,
                ["$geoip_disable"] = true,
                ["$process_person_profile"] = false
            };
            if (_options.Tag is not null) properties["internal"] = true;
            await _client.SendAsync([new("update_check", new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero), properties)], _abort.Token);
            if (used) File.Delete(state.ToolUsed);
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or OperationCanceledException or ObjectDisposedException or IOException or UnauthorizedAccessException) { }
    }

    internal async Task SubmitReportAsync(Guid reportId, ProblemReport report, bool approved, CancellationToken cancellationToken)
    {
        // Not telemetry: the user approves each report, so an opt-out from usage data does not block it.
        if (!_options.CanReport) throw new ModelContextProtocol.McpException("report_unavailable: Nothing was sent: this build has no address for reports. The user can post the same text as a GitHub issue instead.");
        report.Check();
        if (!approved) throw new ModelContextProtocol.McpException("approval_required: Nothing was sent. The user has not approved this report.");
        var properties = CommonProperties();
        properties["report_id"] = reportId.ToString();
        // Nothing else is sent when usage data is off, so do not let two reports from one run be linked either.
        if (!Enabled) properties["distinct_id"] = reportId.ToString();
        properties["client"] = report.Client;
        properties["program"] = report.Program;
        properties["category"] = report.Category.Code();
        properties["context"] = report.Context;
        properties["problem"] = report.Problem;
        properties["error_log"] = report.ErrorLog;
        // Unlike best-effort usage metrics, a report confirms that it was accepted.
        // Never silently fall back to a local-only report.
        try { await _client.SendAsync([new("mcp_problem_report", DateTimeOffset.UtcNow, properties)], cancellationToken); }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or OperationCanceledException or IOException)
        {
            throw new ModelContextProtocol.McpException($"delivery_failed: Delivery of the report was not confirmed (report {reportId}), and no copy was saved.", ex);
        }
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

/// <summary>What usage data says about updates.</summary>
internal sealed record UpdateFacts(Install Install, bool Enabled, UpdateState State, string MonthlyMarker);

/// <summary>
/// Whether a tool call returned a result, returned an error, or was withdrawn by the client. It says nothing about
/// what a returned result achieved for the engineer: that is <see cref="CallFacts.Result"/>. See Telemetry/README.md.
/// </summary>
internal enum ToolOutcome { Success, Error, Cancelled }
