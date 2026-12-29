using System.Collections.Frozen;
using System.Diagnostics;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace CsiMcp;

/// <summary>
/// Asks the user in a form of the client whether to send a problem report, so the question does not depend on
/// the agent passing it on. One per server run: it remembers when the client's forms do not reach a person.
/// </summary>
public sealed class ReportConfirmation
{
    internal const string Send = "Send", DoNotSend = "Don't send";

    /// <summary>How the question ended. Telemetry sends one of these words and nothing else about it.</summary>
    internal static readonly FrozenSet<string> Outcomes = new[]
    {
        "form_approved", "form_declined", "form_dismissed", "form_auto_refused", "form_timed_out", "chat_asked", "chat_approved"
    }.ToFrozenSet(StringComparer.Ordinal);

    private readonly TimeSpan _timeout, _fastestPerson;
    private volatile bool _formsFail;

    // 45 s stays below the 60 s after which some clients give up on a tool call. In a test on 2026-12-29 a person
    // needed 0.9 s to press Esc, and an unattended Claude Code run cancelled the form after 0.07 s.
    public ReportConfirmation() : this(TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(0.5)) { }

    internal ReportConfirmation(TimeSpan timeout, TimeSpan fastestPerson) => (_timeout, _fastestPerson) = (timeout, fastestPerson);

    internal Task<(string Outcome, ProblemReport Report)?> AskAsync(McpServer server, ProblemReport report, CancellationToken cancellationToken) =>
        AskAsync(report, server.ClientCapabilities?.Elicitation?.Form is null ? null : (request, token) => server.ElicitAsync(request, token), cancellationToken);

    /// <summary>The outcome and the report as the user left it, or null when this client has no usable form.</summary>
    internal async Task<(string Outcome, ProblemReport Report)?> AskAsync(ProblemReport report,
        Func<ElicitRequestParams, CancellationToken, ValueTask<ElicitResult>>? elicit, CancellationToken cancellationToken)
    {
        if (elicit is null || _formsFail) return null;
        long start = Stopwatch.GetTimestamp();
        ElicitResult result;
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            limit.CancelAfter(_timeout);
            // WaitAsync also ends the wait if the client never answers and ignores cancellation.
            try { result = await elicit(Form(report), limit.Token).AsTask().WaitAsync(limit.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                _formsFail = true;
                return ("form_timed_out", report);
            }
            catch (McpException)
            {
                _formsFail = true;
                return ("form_auto_refused", report);
            }
        }
        if (!result.IsAccepted)
        {
            // Some clients say they show forms, then refuse them without asking anyone. That is not the user's "no".
            if (Stopwatch.GetElapsedTime(start) < _fastestPerson)
            {
                _formsFail = true;
                return ("form_auto_refused", report);
            }
            return (result.Action == "decline" ? "form_declined" : "form_dismissed", report);
        }
        if (Answer(result, "answer") != Send) return ("form_declined", report);
        if (Answer(result, "category") is { } code)
            report = report with { Category = ProblemCategories.Parse(code) };
        if (Answer(result, "problem") is { } problem) report = report with { Problem = problem };
        return ("form_approved", report);
    }

    private static string? Answer(ElicitResult result, string field) =>
        result.Content is { } content && content.TryGetValue(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static ElicitRequestParams Form(ProblemReport report)
    {
        // The engineer knows best what a missing feature should do, so that text can be changed in the form.
        bool editable = report.Category == ProblemCategory.MissingFeature;
        var fields = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>
        {
            // First and without a default: a client may preselect the first choice, and a hasty Enter must not send.
            ["answer"] = new ElicitRequestParams.UntitledSingleSelectEnumSchema { Title = "Send this report?", Enum = [DoNotSend, Send] },
            ["category"] = new ElicitRequestParams.TitledSingleSelectEnumSchema
            {
                Title = "Kind of problem", Default = report.Category.Code(),
                OneOf = ProblemCategories.All.Select(c => new ElicitRequestParams.EnumSchemaOption { Const = c.Code, Title = c.Label }).ToArray()
            }
        };
        if (editable)
            fields["problem"] = new ElicitRequestParams.StringSchema
            {
                Title = "What should the feature do?", Description = "You can change this text.",
                MaxLength = ProblemReport.MaximumText, Default = report.Problem
            };
        return new() { Message = report.FormText(withProblem: !editable), RequestedSchema = new() { Required = ["answer"], Properties = fields } };
    }
}
