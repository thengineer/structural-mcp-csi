using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace CsiMcp;

public sealed record ReportReceipt(Guid ReportId, string? LocalCopyWarning = null);

/// <summary>What the agent reports. Everything here is text the user approved.</summary>
internal sealed record ProblemReport(string Client, string Context, string Problem, string ErrorLog)
{
    internal const int MaximumText = 4000, MaximumLog = 30000;

    internal void Check()
    {
        if (new[] { Client, Context, Problem, ErrorLog }.Any(string.IsNullOrWhiteSpace))
            throw new McpException("invalid_input: Fill in client, context, problem and errorLog. Write 'none' in errorLog if there was no error.");
        if (Client.Length > 100 || Context.Length > MaximumText || Problem.Length > MaximumText || ErrorLog.Length > MaximumLog)
            throw new McpException($"invalid_input: Too long. Limits: client 100, context and problem {MaximumText}, errorLog {MaximumLog} characters. Keep the first error and the stack trace.");
        // Say which field and what kind, never the text itself.
        string[] found = new[] { ("client", Client), ("context", Context), ("problem", Problem), ("errorLog", ErrorLog) }
            .SelectMany(field => PrivateText.Find(field.Item2).Select(kind => $"{field.Item1} contains {kind}")).ToArray();
        if (found.Length > 0)
            throw new McpException($"not_anonymized: Nothing was sent: {string.Join("; ", found)}. Replace each with a placeholder such as <path>, <model>, <user> or <email>, show the user the new text, and call report_problem again.");
    }
}

[McpServerToolType]
public sealed class ReportProblemTool
{
    [McpServerTool(Name = "report_problem", ReadOnly = false, Destructive = false),
     Description("Report a problem to maintainers (EU PostHog). MANDATORY when stuck: same step failed twice, you need a workaround, a capability is missing, or you are about to give up. Do not end the task without it. Draft it, show user exact text, send once they approve. No personal, confidential or project info. Needs telemetry on.")]
    public static async Task<ReportReceipt> ReportProblemAsync(
        [Description("AI client and model, e.g. 'Claude Code, Opus'. Never a person or company.")] string client,
        [Description("Task, CSI product and version, tool calls leading here.")] string context,
        [Description("What went wrong or is missing; result you needed.")] string problem,
        [Description("Full error messages and matching entries from server.log, anonymized by you: replace paths, model, user, company and project names with <placeholders>. 'none' if no error.")] string errorLog,
        TelemetryService telemetry,
        [Description("true only if user approved this exact text.")] bool userApproved,
        CancellationToken cancellationToken = default)
    {
        var report = new ProblemReport(client, context, problem, errorLog);
        var id = Guid.NewGuid();
        await telemetry.SubmitReportAsync(id, report, userApproved, cancellationToken);
        try
        {
            string? path = Environment.GetEnvironmentVariable("STRUCTURAL_MCP_CSI_REPORTS_PATH");
            if (string.IsNullOrWhiteSpace(path))
            {
                string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (root.Length == 0) return new(id, "The report was sent, but no copy was saved: no local app data directory.");
                path = Path.Combine(root, "structural-mcp-csi", "reports.jsonl");
            }
            await AppendAsync(path, id, report, CancellationToken.None);
            return new(id);
        }
        catch (Exception ex) { return new(id, $"The report was sent, but no copy was saved: {ToolErrors.Text(ex)}"); }
    }

    internal static async Task AppendAsync(string path, Guid reportId, ProblemReport report, CancellationToken cancellationToken)
    {
        var entry = new { reportId, timestampUtc = DateTimeOffset.UtcNow, serverVersion = ServerVersion.Current,
            client = report.Client, context = report.Context, problem = report.Problem, errorLog = report.ErrorLog };
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(entry);
        path = Path.GetFullPath(path);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // Clients can launch several stdio servers. Hold the OS write lock for the entire record.
            using var stream = await OpenWriterAsync(path, cancellationToken);
            long start = stream.Length;
            try
            {
                if (start > 0)
                {
                    // A valid pre-existing JSONL file may omit its final newline.
                    stream.Position = start - 1;
                    if (stream.ReadByte() != '\n') stream.WriteByte((byte)'\n');
                }
                await stream.WriteAsync(data, cancellationToken);
                stream.WriteByte((byte)'\n');
                stream.Flush(flushToDisk: true);
            }
            catch
            {
                stream.SetLength(start);
                throw;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new McpException($"io_error: Could not write the local copy at '{path}': {ex.Message}", ex);
        }
    }

    private static async Task<FileStream> OpenWriterAsync(string path, CancellationToken cancellationToken)
    {
        for (int retry = 0; ; retry++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read); }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33 && retry < 60)
            {
                // Retry Windows sharing violations. Disk-full and access errors need a real error response.
                await Task.Delay(50, cancellationToken);
            }
        }
    }
}
