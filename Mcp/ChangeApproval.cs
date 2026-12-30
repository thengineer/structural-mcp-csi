using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace CsiMcp;

/// <summary>
/// Asks the user whether to keep what CSI did differently. The form comes from the server, so where the client
/// shows forms, the agent can neither skip the question nor answer it.
/// </summary>
public sealed class ChangeApproval
{
    private readonly TimeSpan _timeout, _fastestPerson;
    private volatile bool _formsFail;

    public ChangeApproval() : this(ClientForm.Timeout, ClientForm.FastestPerson) { }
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
        if (elicit is not null && !_formsFail)
        {
            var (outcome, answer) = await ClientForm.AskAsync(elicit, Form(open), _timeout, _fastestPerson, cancellationToken).ConfigureAwait(false);
            if (outcome == ClientForm.Answered)
                outcome = answer!.Content is { } content && content.TryGetValue("answer", out var value) && value.ValueKind == JsonValueKind.String &&
                    value.GetString() == open.Keep ? "form_approved" : ClientForm.Declined;
            switch (outcome)
            {
                case "form_approved": return await Approved(outcome, "Approved by the user in the form");
                case ClientForm.Declined:
                    open.AskedInChat = false;
                    return (outcome, new("declined", "The user did not approve. Ask what they want instead: correct the same tables with another import, or close with saveChanges=false, " +
                        $"which also discards all other unsaved changes. Until then edits, analysis, design and saving are refused.\n\n{open.Question}"));
                case ClientForm.Dismissed:
                    return (outcome, new("open", "The user closed the form without an answer. Show them the differences and ask what to do; approve_changes shows the form again. " +
                        $"Until then edits, analysis, design and saving are refused.\n\n{open.Question}"));
                case ClientForm.AutoRefused: _formsFail = true; break;
            }
        }
        open.AskedInChat = true;
        return ("chat_asked", new("open", "The user has to decide. Show them this question word for word and end your turn. Call approve_changes with userApproved=true only after they agree; " +
            $"never answer for them. Until then edits, analysis, design and saving are refused.\n\n{open.Question}"));

        async Task<(string, ApprovalResult)> Approved(string outcome, string how) => await approve(how).ConfigureAwait(false)
            ? (outcome, new("approved", $"{how}."))
            : ("chat_asked", new("open", "The open differences changed in the meantime. Call approve_changes again."));
    }

    private static ElicitRequestParams Form(OpenDifferences open) => new()
    {
        Message = open.Question,
        RequestedSchema = new()
        {
            Required = ["answer"],
            Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>
            {
                // Nothing is preselected: this has to be a decision.
                ["answer"] = new ElicitRequestParams.UntitledSingleSelectEnumSchema { Title = "Your decision", Enum = [open.Keep, open.Refuse] }
            }
        }
    };
}
