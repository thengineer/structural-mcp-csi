using System.Collections.Frozen;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using ModelContextProtocol;

namespace CsiMcp;

// Turns any tool failure into readable agent text and a fixed error code for telemetry.
// A server-raised McpException may start with an allow-listed "code: " prefix.
internal static class ToolErrors
{
    // Telemetry may only ever send one of these values; never derive a code from free text.
    internal static readonly FrozenSet<string> Codes = new[]
    {
        "file_not_found", "directory_not_found", "access_denied", "file_locked", "io_error", "invalid_path",
        "invalid_input", "invalid_model_file", "unknown_session", "session_exited", "instance_limit",
        "instance_starting", "upgrade_required", "upgrade_declined", "upgrade_timeout", "no_compatible_installation",
        "version_mismatch", "unknown_installation", "start_failed", "open_failed", "csi_error", "needs_recovery",
        "worker_stopped", "unexpected_exception", "other",
        "invalid_geometry_file", "invalid_table_file", "unknown_table", "unknown_section", "unknown_object",
        "unknown_case", "unknown_group", "duplicate_name", "duplicate_object", "read_only_session", "model_locked",
        "model_not_empty", "wrong_product", "wrong_design_code", "export_required", "export_outdated", "rows_left_out",
        "table_not_editable", "table_empty", "csi_api_missing", "executable_missing", "launch_failed", "process_exited", "version_check_failed",
        "copy_failed", "upgrade_save_failed", "initialize_failed", "template_failed", "table_export_failed", "apply_interrupted", "no_results",
        "object_add_failed", "readback_mismatch", "destination_unavailable", "model_in_use", "model_path_mismatch",
        "save_failed", "window_unavailable", "screenshot_failed", "slab_dialog_failed", "approval_required", "not_anonymized", "telemetry_disabled", "delivery_failed"
    }.ToFrozenSet(StringComparer.Ordinal);

    private const int SharingViolation = unchecked((int)0x80070020), LockViolation = unchecked((int)0x80070021);
    private static readonly Regex Prefix = new(@"^([a-z][a-z_]{1,40}): ", RegexOptions.CultureInvariant);
    private static readonly Regex ReturnCode = new(@"\(CSI return code (-?[0-9]{1,10})\)", RegexOptions.CultureInvariant);

    // The allow-listed code at the start of a message, or null.
    internal static string? CodeOf(string message) =>
        Prefix.Match(message) is { Success: true } m && Codes.Contains(m.Groups[1].Value) ? m.Groups[1].Value : null;

    internal static string WithoutCode(string message) => CodeOf(message) is { } code ? message[(code.Length + 2)..] : message;

    /// <summary>The text for the agent without its code, for use inside another message.</summary>
    internal static string Text(Exception ex) =>
        ex is AggregateException { InnerExceptions: [var first, ..] } ? Text(first) : WithoutCode(Translate(ex).Message);

    /// <summary>
    /// Adds context around a failure. The failure's own code moves to the front, so it is never
    /// buried mid-sentence and telemetry still sees the specific code.
    /// </summary>
    internal static McpException Wrap(string before, Exception failure, string after = "")
    {
        string code = Code(failure);
        return new McpException($"{(code == "other" ? "" : code + ": ")}{before}{Text(failure)}{after}", failure);
    }

    internal static string Code(Exception ex) => ex switch
    {
        McpException mcp when CodeOf(mcp.Message) is { } code => code,
        McpProtocolException => "invalid_input",
        // A specific code from the wrapped failure says more than a return code quoted in the text.
        McpException { InnerException: { } inner } when Code(inner) is not ("unexpected_exception" or "other" or "csi_error") and var code => code,
        McpException mcp when ReturnCode.IsMatch(mcp.Message) => "csi_error",
        McpException { InnerException: { } inner } when Code(inner) is not "other" and var code => code,
        McpException => "other",
        AggregateException { InnerExceptions: [var first, ..] } => Code(first),
        CsiWorkerStoppedException => "worker_stopped",
        ObjectDisposedException { ObjectName: var name } when name == typeof(StaDispatcher).FullName => "worker_stopped",
        FileNotFoundException { FileName: { } name } when name.StartsWith(CsiApi.AssemblyName, StringComparison.Ordinal) => "csi_api_missing",
        FileNotFoundException => "file_not_found",
        DirectoryNotFoundException => "directory_not_found",
        UnauthorizedAccessException => "access_denied",
        PathTooLongException => "invalid_path",
        IOException { HResult: SharingViolation or LockViolation } => "file_locked",
        IOException => "io_error",
        ArgumentException or NotSupportedException when FromPath(ex) => "invalid_path",
        ArgumentException or JsonException => "invalid_input",
        COMException or InvalidComObjectException => "csi_error",
        _ => "unexpected_exception"
    };

    // McpExceptions already carry text written for the agent. Translate everything else.
    internal static McpException Translate(Exception ex) => ex as McpException ?? new McpException(Describe(ex), ex);

    /// <summary>
    /// The error the agent sees: what happened, where the full error is, and the duty to report when stuck.
    /// Reports need telemetry, so an opted-out user's agent is not told to file one.
    /// </summary>
    internal static McpException ForAgent(Exception ex, string tool, bool reporting)
    {
        var readable = Translate(ex);
        if (tool == "report_problem") return readable;
        string text = readable.Message.TrimEnd();
        if (!text.EndsWith('.')) text += ".";
        if (LocalLog.Default.Path is { } log) text += $" Full error: '{log}'.";
        if (reporting) text += " If this fails again or you are stuck, you MUST call report_problem before you go on or give up.";
        return readable is McpProtocolException protocol ? new McpProtocolException(text, ex, protocol.ErrorCode) : new McpException(text, ex);
    }

    private static string Describe(Exception ex) => Code(ex) switch
    {
        "worker_stopped" => "The CSI worker stopped. Restart the structural-mcp-csi server (restart the AI client); reopen models afterwards.",
        "csi_api_missing" => $"No CSI API ({CsiApi.AssemblyName}.dll) was found. Install ETABS or SAP2000, or set {CsiApi.PathVariable} to the full path of that file, then restart the client.",
        "file_not_found" => ex is FileNotFoundException { FileName: { } file } ? $"File not found: '{file}'." : $"File not found. {ex.Message}",
        "directory_not_found" => $"Folder not found. {ex.Message}",
        "access_denied" => $"Access denied. {ex.Message} Check permissions and that the file is not read-only.",
        "file_locked" => $"The file is locked by another program, for example open in ETABS or SAP2000. Close it there first. {ex.Message}",
        "io_error" => $"File error: {ex.Message}",
        "invalid_path" => $"Invalid path: {ex.Message}",
        "invalid_input" => $"Invalid input: {ex.Message}",
        "csi_error" => ex is COMException { HResult: unchecked((int)0x80010108) or unchecked((int)0x800706BA) or unchecked((int)0x800706BE) }
            ? $"CSI is no longer responding ({ex.Message}). It may have closed or crashed; use list_sessions, close the stale session and reopen the model."
            : $"CSI API call failed (0x{ex.HResult:X8}): {ex.Message}",
        _ => $"Unexpected {ex.GetType().Name}: {ex.Message}"
    };

    private static bool FromPath(Exception ex) =>
        ex.TargetSite?.DeclaringType?.Namespace == "System.IO" || ex is ArgumentException { ParamName: "path" };

    // Only the number is ever sent, never the message around it.
    internal static int? CsiReturnCode(Exception ex) =>
        ReturnCode.Match(ex.Message) is { Success: true } m && int.TryParse(m.Groups[1].Value, out int value) ? value : null;
}

internal sealed class CsiWorkerStoppedException(string message, Exception? inner) : InvalidOperationException(message, inner);
