using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace CsiMcp;

/// <param name="ShowUser">The question to show the user, word for word, before anything is sent.</param>
public sealed record ReportReceipt(bool Sent, Guid? ReportId = null, string? ShowUser = null, string? NextStep = null, string? LocalCopyWarning = null);

/// <summary>What the agent reports. Everything here is text the user approved.</summary>
internal sealed record ProblemReport(string Client, ProblemCategory Category, string Context, string Problem, string ErrorLog)
{
    internal const int MaximumText = 300, MaximumLog = 3000;

    /// <summary>CSI program and exact version. Filled in by the server, never by the agent.</summary>
    internal string Program { get; init; } = "none";

    private const string
        Question = "I got stuck. Please approve this report to the maintainer of structural-mcp-csi, so it can be fixed.",
        Added = "Verify that no confidential info is sent. Only the version, the time and random IDs are added; your model and files are not sent. Data is stored in GDPR compliance with PostHog in the EU.";

    /// <summary>What the user sees in the chat before deciding: why it helps, everything that is sent, and that "no" is fine.</summary>
    internal string AskUser() => $"""
        **{Question}**

        {Quote("AI assistant", Client)}
        >
        {Quote("Program", Program)}
        >
        {Quote("Kind of problem", Category.Label())}
        >
        {Quote("What I was doing", Context)}
        >
        {Quote("Details", Problem)}
        >
        {Quote("Error log", ErrorLog)}

        {Added}

        **Send it?** Reply "yes", "no", or tell me what to change.
        """;

    /// <summary>The same in plain text for a form. The form's own fields show the category and, if it can be changed, the problem.</summary>
    internal string FormText(bool withProblem) => $"""
        {Question}

        AI assistant: {Client.Trim()}
        Program: {Program}

        What I was doing: {Context.Trim()}
        {(withProblem ? $"\nDetails: {Problem.Trim()}\n" : "")}
        Error log: {ErrorLog.Trim()}

        {Added}
        """;

    private static string Quote(string title, string text) =>
        $"> **{title}:** {text.Trim().ReplaceLineEndings("\n> ")}";

    internal void Check()
    {
        _ = Category.Code(); // refuses a value outside the list
        (string Name, string Text, int Limit)[] fields =
            [("client", Client, 100), ("context", Context, MaximumText), ("problem", Problem, MaximumText), ("errorLog", ErrorLog, MaximumLog)];
        if (fields.Any(f => string.IsNullOrWhiteSpace(f.Text)))
            throw new McpException("invalid_input: Fill in client, context, problem and errorLog. Write 'none' in errorLog if there was no error.");
        string[] tooLong = fields.Where(f => f.Text.Length > f.Limit).Select(f => $"{f.Name} has {f.Text.Length} of {f.Limit} characters").ToArray();
        if (tooLong.Length > 0)
            throw new McpException($"invalid_input: Too long: {string.Join("; ", tooLong)}. Be brief: facts only. In errorLog keep the first error and the lines that explain it.");
        // Say which field and what kind, never the text itself.
        string[] found = fields.SelectMany(f => PrivateText.Find(f.Text).Select(kind => $"{f.Name} contains {kind}")).ToArray();
        if (found.Length > 0)
            throw new McpException($"not_anonymized: Nothing was sent: {string.Join("; ", found)}. Replace each with a placeholder such as <path>, <model>, <user> or <email>, and call report_problem again with the new text.");
    }
}

[McpServerToolType]
public sealed class ReportProblemTool
{
    private const string
        AskInChat = "Not finished: the user has not seen this. Show showUser word for word now and end your turn. If you cannot talk to the user, return it word for word to the agent that called you, marked as unanswered. " +
            "Yes: call again with the same text and userApproved=true. Changes: call again with the new text and userApproved=false. No: do not ask again about this problem; carry on with the task.",
        UserSaidNo = "Nothing was sent: the user decided against it. Do not ask again about this problem; carry on with the task.";

    [McpServerTool(Name = "report_problem", ReadOnly = false, Destructive = false),
     Description("Report a problem to maintainers. MANDATORY when stuck: same step failed twice, you need a workaround, a capability is missing, or you are about to give up. Do not end the task without it. Works with telemetry off. Be brief: facts, no fluff. Call with userApproved=false: the user is asked in a form, or you get the question to show word for word.")]
    public static async Task<ReportReceipt> ReportProblemAsync(
        [Description("AI client and model, e.g. 'Claude Code, Opus'. Never a person or company.")] string client,
        [Description("Kind of problem; do not repeat it in problem.")] ProblemCategory category,
        [Description("Your task. Max 300 characters, plain words: the user reads this.")] string context,
        [Description("Only the specifics, max 300 characters. missing_feature: what it should do. still_fails_after_retry: step, what you tried differently. session_blocked: what worked, what was blocked. no_effect/unexpected_change: what should have/has changed. how_to_unclear: what you searched for.")] string problem,
        [Description("First error and the lines of server.log that explain it, max 3000 characters. Replace paths, model, user, company and project names with <placeholders>. 'none' if no error.")] string errorLog,
        TelemetryService telemetry,
        ReportConfirmation confirmation,
        McpServer server,
        [Description("true only if the user agreed in the chat after seeing this exact text.")] bool userApproved = false,
        CancellationToken cancellationToken = default)
    {
        var report = new ProblemReport(client, category, context, problem, errorLog) { Program = confirmation.ProgramFor(userApproved) };
        // Known even if the report is refused, declined or never answered.
        if (ToolCall.Current is { } call) call.ReportCategory = category;
        // Checked before asking, so the user only ever sees text that can be sent.
        report.Check();
        var receipt = await DecideAsync(report, userApproved, telemetry, await confirmation.AskAsync(server, report, cancellationToken), cancellationToken);
        if (receipt.ShowUser is not null) confirmation.AskedInChat(report);
        return receipt;
    }

    /// <param name="form">What the form returned, or null when this client has none that works.</param>
    internal static async Task<ReportReceipt> DecideAsync(ProblemReport report, bool userApproved, TelemetryService telemetry,
        (string Outcome, ProblemReport Report)? form, CancellationToken cancellationToken)
    {
        // Where a form reaches the user, only their answer there counts, not the agent's word for it.
        string outcome = form?.Outcome ?? (userApproved ? "chat_approved" : "chat_asked");
        if (ToolCall.Current is { } call) (call.Facts, call.ReportCategory) = (new(outcome), (form?.Report ?? report).Category);
        if (outcome is "form_declined" or "form_dismissed") return new(false, NextStep: UserSaidNo);
        if (outcome is not ("form_approved" or "chat_approved")) return new(false, ShowUser: report.AskUser(), NextStep: AskInChat);
        // The user can change the text in the form; SubmitReportAsync checks it again.
        return await SendAsync(form?.Report ?? report, telemetry, cancellationToken);
    }

    private static async Task<ReportReceipt> SendAsync(ProblemReport report, TelemetryService telemetry, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid();
        await telemetry.SubmitReportAsync(id, report, true, cancellationToken);
        try
        {
            string? path = Environment.GetEnvironmentVariable("STRUCTURAL_MCP_CSI_REPORTS_PATH");
            if (string.IsNullOrWhiteSpace(path))
            {
                string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (root.Length == 0) return new(true, id, LocalCopyWarning: "The report was sent, but no copy was saved: no local app data directory.");
                path = Path.Combine(root, "structural-mcp-csi", "reports.jsonl");
            }
            await AppendAsync(path, id, report, CancellationToken.None);
            return new(true, id);
        }
        catch (Exception ex) { return new(true, id, LocalCopyWarning: $"The report was sent, but no copy was saved: {ToolErrors.Text(ex)}"); }
    }

    internal static async Task AppendAsync(string path, Guid reportId, ProblemReport report, CancellationToken cancellationToken)
    {
        var entry = new { reportId, timestampUtc = DateTimeOffset.UtcNow, serverVersion = ServerVersion.Current,
            client = report.Client, program = report.Program, category = report.Category.Code(), context = report.Context, problem = report.Problem, errorLog = report.ErrorLog };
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
