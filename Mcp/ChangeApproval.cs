using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace CsiMcp;

/// <summary>What the user answered in the chat, as the agent passes it on.</summary>
public enum UserAnswer { None, Approve, Close }

/// <summary>
/// Asks the user to approve what the agent did where the program did not accept a value. The form comes from the server, so
/// where the client shows forms, the agent can neither skip the question nor answer it. The question comes with approve_changes
/// and not with the import: the agent first finishes its solution, and a value it corrects needs no question at all.
/// </summary>
public sealed class ChangeApproval
{
    // "Do something else" first: Codex sends the first option on a single Enter, and that must not be an approval.
    internal const string SomethingElse = "Do something else", Approve = "Approve", Close = "Close the model without saving";

    private readonly TimeSpan _timeout, _fastestPerson;
    private volatile bool _formsFail;

    public ChangeApproval() : this(ClientForm.DecisionTimeout, ClientForm.FastestPerson) { }
    internal ChangeApproval(TimeSpan timeout, TimeSpan fastestPerson) => (_timeout, _fastestPerson) = (timeout, fastestPerson);

    internal Task<(string Outcome, ApprovalResult Result)> AskAsync(McpServer server, CsiSessions sessions, Guid sessionId, OpenDifferences open,
        string? note, UserAnswer answer, CancellationToken cancellationToken) =>
        AskAsync(open, note, answer, AssistantName.Of(server.ClientInfo?.Name),
            server.ClientCapabilities?.Elicitation?.Form is null ? null : (request, token) => server.ElicitAsync(request, token),
            how => sessions.ApproveAsync(sessionId, open, how), () => sessions.CloseAsync(sessionId, false, open, CancellationToken.None), cancellationToken);

    /// <param name="approve">Records the approval; false if other differences are open by now.</param>
    /// <param name="close">Closes the model without saving, as the user chose.</param>
    internal async Task<(string Outcome, ApprovalResult Result)> AskAsync(OpenDifferences open, string? note, UserAnswer answer, AssistantName who,
        Func<ElicitRequestParams, CancellationToken, ValueTask<ElicitResult>>? elicit, Func<string, Task<bool>> approve, Func<Task<CloseResult>> close,
        CancellationToken cancellationToken)
    {
        if (open.IsSaveQuestion) return await AskToSaveAsync(open, answer == UserAnswer.Approve, elicit, approve, cancellationToken).ConfigureAwait(false);
        // An answer from the chat counts only for a question that was asked there.
        if (answer != UserAnswer.None && open.AskedInChat)
            return answer == UserAnswer.Approve ? await Approved("chat_approved", "Approved by the user in the chat, as passed on by the AI assistant") : await Closed();
        if (string.IsNullOrWhiteSpace(note))
            throw new McpException("invalid_input: Pass note: one sentence for the user that says what you did about the value the program did not accept.");
        string text = open.Text(who, note);
        // A client that ends tool calls after a minute would cut the next form off as well.
        if (elicit is not null && !_formsFail && !open.FormPending)
        {
            open.FormPending = true;
            var (outcome, answered) = await ClientForm.AskAsync(elicit, Form(text, who), _timeout, _fastestPerson, cancellationToken).ConfigureAwait(false);
            open.FormPending = false;
            switch (outcome)
            {
                case ClientForm.Answered:
                    string decision = Field(answered, "decision"), instead = Field(answered, "instead");
                    if (decision == Approve) return await Approved("form_approved", "Approved by the user in the form");
                    if (decision == Close) return await Closed();
                    // A client that accepts a form without its required choice asked nobody.
                    if (decision != SomethingElse) { _formsFail = true; break; }
                    open.AskedInChat = false;
                    return (ClientForm.Declined, new("something_else", "The user did not approve and wants something else" +
                        (instead.Length > 0 ? $": \"{instead}\"." : ", without saying what: ask them.") + $" {Waiting}"));
                case ClientForm.Declined or ClientForm.Dismissed:
                    return (ClientForm.Dismissed, new("open", $"The user closed the form without an answer. Ask them what they want. {Waiting}"));
                case ClientForm.TimedOut:
                    return (outcome, new("open", $"The form ran out after {_timeout.TotalMinutes:0} minutes without an answer. That counts as not approved. " +
                        "If the user answered it later, that answer did not arrive: tell them so, and that nothing was approved. " +
                        $"Go on with other work or another solution. {Waiting}"));
                case ClientForm.AutoRefused: _formsFail = true; break;
            }
        }
        open.AskedInChat = true;
        return ("chat_asked", new("open", "The user has to decide. Show them the text below word for word, with its three options, and end your turn. Never answer for them. " +
            $"When they answer: for \"{Approve}\" call approve_changes with userAnswer=Approve, for \"{Close}\" with userAnswer=Close. " +
            $"Anything else is their instruction to you: follow it, and the model keeps waiting for their approval.\n\n{text}\n\nYour decision: {SomethingElse} / {Approve} / {Close}"));

        async Task<(string, ApprovalResult)> Approved(string outcome, string how) => await approve(how).ConfigureAwait(false)
            ? (outcome, new("approved", $"{how}. Work continues."))
            : ("chat_asked", new("open", "The open differences changed in the meantime. Call approve_changes again."));

        async Task<(string, ApprovalResult)> Closed()
        {
            var closed = await close().ConfigureAwait(false);
            return ("not_saved", new("closed", "The user closed the model without saving. This session is gone, and the file is as it was last saved: everything done since then is lost." +
                (closed.ProgramExited == false ? " The program was still running after the close: tell the user, do not end it." : "")));
        }
    }

    private const string Waiting = "The model is unchanged and still waiting for their approval: saving, analysis, design and closing are refused, table edits stay open. " +
        "Call approve_changes again when you have a solution.";

    /// <summary>Whether to save a model whose state is unknown: the client's own Accept and Decline are the answer.</summary>
    private async Task<(string Outcome, ApprovalResult Result)> AskToSaveAsync(OpenDifferences open, bool userApproved,
        Func<ElicitRequestParams, CancellationToken, ValueTask<ElicitResult>>? elicit, Func<string, Task<bool>> approve, CancellationToken cancellationToken)
    {
        const string until = "Until then edits, analysis, design and saving are refused. Closing with saveChanges=false discards all unsaved changes.";
        if (userApproved && open.AskedInChat) return await Approved("chat_approved", "Approved by the user in the chat, as passed on by the AI assistant");
        if (elicit is not null && !_formsFail && !open.FormPending)
        {
            open.FormPending = true;
            var form = new ElicitRequestParams { Message = open.SaveForm, RequestedSchema = new() { Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>() } };
            var (outcome, _) = await ClientForm.AskAsync(elicit, form, _timeout, _fastestPerson, cancellationToken, acceptIsTheAnswer: true).ConfigureAwait(false);
            open.FormPending = false;
            switch (outcome)
            {
                case ClientForm.Answered: return await Approved("form_approved", "Approved by the user in the form");
                case ClientForm.Declined:
                    open.AskedInChat = false;
                    return (outcome, new("declined", $"The user did not approve. Ask what they want instead. {until}\n\n{open.SaveQuestion}"));
                case ClientForm.Dismissed:
                    return (outcome, new("open", $"The user closed the form without an answer. Show them the question and ask what to do; approve_changes shows the form again. {until}\n\n{open.SaveQuestion}"));
                case ClientForm.AutoRefused: _formsFail = true; break;
            }
        }
        open.AskedInChat = true;
        return ("chat_asked", new("open", "The user has to decide. Show them this question word for word and end your turn. Call approve_changes with userAnswer=Approve only after they agree; " +
            $"never answer for them. {until}\n\n{open.SaveQuestion}"));

        async Task<(string, ApprovalResult)> Approved(string outcome, string how) => await approve(how).ConfigureAwait(false)
            ? (outcome, new("approved", $"{how}."))
            : ("chat_asked", new("open", "The state of the model changed in the meantime. Call approve_changes again."));
    }

    /// <summary>What the agent gets with the import result. Nobody has been asked yet.</summary>
    internal static ApprovalResult AfterImport(OpenDifferences open) => new("open",
        "The model now waits for the user's approval: saving, analysis, design and closing are refused until then. Table edits stay open, for every table. " +
        "If a value the program can store serves as well, enter it in the same table: once no changed cell holds the program's value, the approval ends by itself. " +
        "Tell the user every value you changed that way. Importing what the program stored does not settle it. " +
        "Otherwise finish your solution first, then call approve_changes with one sentence on what you did: it asks the user, who can approve, ask for something else, " +
        $"or close the model without saving. Never decide for them.\n\n{open.Details}");

    // One required choice and a text: Claude Code and Codex both send them with Accept. Decline and a closed form send nothing.
    private static ElicitRequestParams Form(string text, AssistantName who) => new()
    {
        Message = text,
        RequestedSchema = new()
        {
            Required = ["decision"],
            Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>
            {
                ["decision"] = new ElicitRequestParams.UntitledSingleSelectEnumSchema { Title = "Your decision", Enum = [SomethingElse, Approve, Close] },
                ["instead"] = new ElicitRequestParams.StringSchema { Title = $"What should {who.Name} do instead?" }
            }
        }
    };

    private static string Field(ElicitResult? result, string key) =>
        result?.Content is { } content && content.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim() : "";
}
