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
        "worker_stopped", "unexpected_exception", "other"
    }.ToFrozenSet(StringComparer.Ordinal);

    private const int SharingViolation = unchecked((int)0x80070020), LockViolation = unchecked((int)0x80070021);
    private static readonly Regex Prefix = new(@"^([a-z][a-z_]{1,40}): ", RegexOptions.CultureInvariant);
    private static readonly Regex ReturnCode = new(@"\(CSI return code (-?[0-9]{1,10})\)", RegexOptions.CultureInvariant);

    // The allow-listed code at the start of a message, or null.
    internal static string? CodeOf(string message) =>
        Prefix.Match(message) is { Success: true } m && Codes.Contains(m.Groups[1].Value) ? m.Groups[1].Value : null;

    internal static string WithoutCode(string message) => CodeOf(message) is { } code ? message[(code.Length + 2)..] : message;

    internal static string Code(Exception ex) => ex switch
    {
        McpException mcp when CodeOf(mcp.Message) is { } code => code,
        McpProtocolException => "invalid_input",
        McpException mcp when ReturnCode.IsMatch(mcp.Message) => "csi_error",
        McpException { InnerException: { } inner } when Code(inner) is not ("unexpected_exception" or "other") and var code => code,
        McpException => "other",
        AggregateException { InnerExceptions: [var first, ..] } => Code(first),
        CsiWorkerStoppedException => "worker_stopped",
        ObjectDisposedException { ObjectName: var name } when name == typeof(StaDispatcher).FullName => "worker_stopped",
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

    private static string Describe(Exception ex) => Code(ex) switch
    {
        "worker_stopped" => "The CSI worker stopped. Restart the structural-mcp-csi server (restart the AI client); reopen models afterwards.",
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
