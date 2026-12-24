using System.Diagnostics;
using System.Runtime.InteropServices;
using ModelContextProtocol;

namespace CsiMcp;

/// <summary>
/// Runs the steps of starting a CSI program and opening or creating a model. Each step is written to the
/// local log, and a failure gets the step's own code, so "it did not open" says where it stopped.
/// </summary>
internal sealed class LaunchTrace : IDisposable
{
    internal static readonly TimeSpan StallLimit = TimeSpan.FromSeconds(60);
    /// <summary>The only step names that telemetry may send.</summary>
    internal static readonly string[] StepNames =
        ["create_application", "start", "check_version", "copy", "open_file", "upgrade_save", "initialize", "template", "save", "check_path"];
    /// <summary>Codes that can stand for an exception the server did not raise itself.</summary>
    internal static readonly string[] StepCodes = ["launch_failed", "start_failed", "version_check_failed", "copy_failed", "open_failed",
        "upgrade_save_failed", "initialize_failed", "template_failed", "save_failed", "model_path_mismatch", "process_exited"];

    private readonly string _id = Guid.NewGuid().ToString("N")[..8];
    private readonly LocalLog _log;
    private readonly TimeSpan _limit;
    private readonly ToolCall? _call = ToolCall.Current;
    private readonly System.Threading.Timer _timer;
    private readonly object _gate = new();
    private string? _step;
    private long _started;
    private bool _reported;

    internal LaunchTrace(string description, LocalLog? log = null, TimeSpan? stallLimit = null)
    {
        _log = log ?? LocalLog.Default;
        _limit = stallLimit ?? StallLimit;
        _timer = new(_ => Stalled());
        Note(description);
    }

    internal string? LastStep { get; private set; }

    internal void Note(string text) => _log.Write($"LAUNCH {_id} {text}");

    internal void Step(string name, string code, string description, Action action) =>
        Step(name, code, description, () => { action(); return true; });

    internal T Step<T>(string name, string code, string description, Func<T> action)
    {
        long started = Stopwatch.GetTimestamp();
        LastStep = name;
        lock (_gate) { _step = name; _started = started; if (!_reported) _timer.Change(_limit, System.Threading.Timeout.InfiniteTimeSpan); }
        Note($"{name}: {description}");
        try
        {
            T result = action();
            Note($"{name}: done in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:0} ms");
            return result;
        }
        catch (OperationCanceledException) { Note($"{name}: cancelled"); throw; }
        catch (Exception ex)
        {
            Note($"{name}: FAILED after {Stopwatch.GetElapsedTime(started).TotalMilliseconds:0} ms{Environment.NewLine}{ex}");
            // A specific code, such as version_mismatch or file_locked, already says more than the step.
            if (ToolErrors.Code(ex) is not ("other" or "unexpected_exception" or "csi_error")) throw;
            string text = ex is McpException ? ToolErrors.Text(ex) : $"{description} failed. {ToolErrors.Text(ex)}";
            if (ex is ExternalException && !text.Contains("0x", StringComparison.Ordinal)) text += $" (0x{ex.HResult:X8})";
            throw new McpException($"{code}: {text}", ex);
        }
        finally { lock (_gate) { _step = null; _timer.Change(System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite); } }
    }

    // Runs on a timer thread because the CSI thread is the one that is stuck.
    private void Stalled()
    {
        string step;
        TimeSpan elapsed;
        lock (_gate)
        {
            if (_step is null || _reported) return;
            step = _step;
            elapsed = Stopwatch.GetElapsedTime(_started);
            // A timer callback can arrive just after the next step has begun.
            if (elapsed < _limit * 0.9) return;
            _reported = true;
        }
        Note($"{step}: still waiting after {elapsed.TotalSeconds:0} s. A CSI dialog or license message may be open.");
        _call?.Stalled(step, elapsed);
    }

    public void Dispose() => _timer.Dispose();
}
