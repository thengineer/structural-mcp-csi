using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace CsiMcp;

/// <summary>
/// Asks the user whether to keep what CSI did differently. The form comes from the server, so where the client
/// shows forms, the agent can neither skip the question nor answer it. The question comes with approve_changes and
/// not with the import: most differences are the agent's own slips, which it corrects, or sit in a model it discards.
/// </summary>
public sealed class ChangeApproval
{
    private readonly TimeSpan _timeout, _fastestPerson;
    private volatile bool _formsFail;

    public ChangeApproval() : this(ClientForm.DecisionTimeout, ClientForm.FastestPerson) { }
    internal ChangeApproval(TimeSpan timeout, TimeSpan fastestPerson) => (_timeout, _fastestPerson) = (timeout, fastestPerson);

    internal Task<(string Outcome, ApprovalResult Result)> AskAsync(McpServer server, CsiSessions sessions, Guid sessionId, OpenDifferences open,
        bool userApproved, CancellationToken cancellationToken) =>
        AskAsync(open, userApproved, server.ClientCapabilities?.Elicitation?.Form is null ? null : (request, token) => server.ElicitAsync(request, token),
            how => sessions.ApproveAsync(sessionId, open, how), cancellationToken);

    /// <param name="approve">Records the approval; false if other differences are open by now.</param>
    internal async Task<(string Outcome, ApprovalResult Result)> AskAsync(OpenDifferences open, bool userApproved,
        Func<ElicitRequestParams, CancellationToken, ValueTask<ElicitResult>>? elicit, Func<string, Task<bool>> approve, CancellationToken cancellationToken)
    {
        // An answer from the chat counts only for a question that was asked there.
        if (userApproved && open.AskedInChat)
            return await Approved("chat_approved", "Approved by the user in the chat, as passed on by the AI assistant");
        // A client that ends tool calls after a minute would cut the next form off as well.
        if (elicit is not null && !_formsFail && !open.FormPending)
        {
            open.FormPending = true;
            var (outcome, _) = await ClientForm.AskAsync(elicit, Form(open), _timeout, _fastestPerson, cancellationToken, acceptIsTheAnswer: true).ConfigureAwait(false);
            open.FormPending = false;
            switch (outcome)
            {
                case ClientForm.Answered: return await Approved("form_approved", "Approved by the user in the form");
                case ClientForm.Declined:
                    open.AskedInChat = false;
                    return (outcome, new("declined", $"The user did not approve. Ask what they want instead. {Hold(open)}\n\n{open.Question}"));
                case ClientForm.Dismissed:
                    return (outcome, new("open", "The user closed the form without an answer. Show them the differences and ask what to do; approve_changes shows the form again. " +
                        $"{Hold(open)}\n\n{open.Question}"));
                case ClientForm.AutoRefused: _formsFail = true; break;
            }
        }
        open.AskedInChat = true;
        return ("chat_asked", new("open", "The user has to decide. Show them this question word for word and end your turn. Call approve_changes with userApproved=true only after they agree; " +
            $"never answer for them. {Hold(open)}\n\n{open.Question}"));

        async Task<(string, ApprovalResult)> Approved(string outcome, string how) => await approve(how).ConfigureAwait(false)
            ? (outcome, new("approved", $"{how}."))
            : ("chat_asked", new("open", "The open differences changed in the meantime. Call approve_changes again."));
    }

    /// <summary>What the agent gets with the import result. Nobody has been asked yet.</summary>
    internal static ApprovalResult AfterImport(OpenDifferences open) => new("open",
        "The model is on hold: other edits, analysis, design and saving are refused until these differences are settled. " +
        "If the submitted value was your own choice or slip, correct the same tables: read_database (ForEditing), then apply_database with a value CSI can store; " +
        "importing what it stored now does not settle it. Tell the user every value you changed that way. " +
        "If the user asked for the submitted value, or what CSI stored should stay, call approve_changes: it asks the user. Never decide for them. " +
        $"Closing with saveChanges=false discards all unsaved changes.\n\n{open.Details}");

    /// <summary>What is refused until then, and the ways out other than an approval.</summary>
    private static string Hold(OpenDifferences open) => open.Tables.Length == 0
        ? "Until then edits, analysis, design and saving are refused. Closing with saveChanges=false discards all unsaved changes."
        : "Until then other edits, analysis, design and saving are refused. Correcting the same tables needs no approval: read_database (ForEditing), then apply_database " +
            "with a value CSI can store; importing what it stored now does not settle it. Closing with saveChanges=false discards all unsaved changes.";

    // No field: the client's own Accept and Decline are the answer. A choice above them made people decide twice.
    private static ElicitRequestParams Form(OpenDifferences open) => new()
    {
        Message = open.FormText,
        RequestedSchema = new() { Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>() }
    };
}
