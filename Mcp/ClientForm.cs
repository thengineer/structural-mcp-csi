using System.Diagnostics;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace CsiMcp;

/// <summary>Shows one form in the client and tells a person's answer from a client that never asked anyone.</summary>
internal static class ClientForm
{
    // 45 s stays below the 60 s after which some clients give up on a tool call. In a test on 2026-12-29 a person
    // needed 0.9 s to press Esc, and an unattended Claude Code run cancelled the form after 0.07 s.
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(45), FastestPerson = TimeSpan.FromSeconds(0.5);

    // For a decision that needs a look at the model. Claude Code keeps a form open and holds the result back until it is
    // answered, so a shorter limit only discards the answer: on 2026-12-30, 6 of 10 forms were open longer than 45 s.
    internal static readonly TimeSpan DecisionTimeout = TimeSpan.FromMinutes(10);

    internal const string Answered = "form_answered", Declined = "form_declined", Dismissed = "form_dismissed",
        AutoRefused = "form_auto_refused", TimedOut = "form_timed_out";

    internal static async Task<(string Outcome, ElicitResult? Result)> AskAsync(Func<ElicitRequestParams, CancellationToken, ValueTask<ElicitResult>> elicit,
        ElicitRequestParams form, TimeSpan timeout, TimeSpan fastestPerson, CancellationToken cancellationToken, bool acceptIsTheAnswer = false)
    {
        long start = Stopwatch.GetTimestamp();
        ElicitResult result;
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            limit.CancelAfter(timeout);
            // WaitAsync also ends the wait if the client never answers and ignores cancellation.
            try { result = await elicit(form, limit.Token).AsTask().WaitAsync(limit.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return (TimedOut, null); }
            catch (McpException) { return (AutoRefused, null); }
        }
        // Some clients say they show forms, then answer them without asking anyone. That is not the user's "no", and where the form
        // has no field to fill in, not their "yes" either.
        bool tooFast = Stopwatch.GetElapsedTime(start) < fastestPerson;
        if (result.IsAccepted) return (tooFast && acceptIsTheAnswer ? AutoRefused : Answered, result);
        return (tooFast ? AutoRefused : result.Action == "decline" ? Declined : Dismissed, result);
    }
}
