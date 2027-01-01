using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Xunit;

namespace CsiMcp.Tests;

public class ChangeApprovalTests
{
    private int _forms, _approvals, _closes;
    private string _how = "";
    private bool _stillOpen = true;
    private static readonly AssistantName Claude = AssistantName.Of("claude-code");

    private static OpenDifferences SaveQuestion() => OpenDifferences.UnknownState("test");
    private static ChangeApproval Fast() => new(TimeSpan.FromMilliseconds(200), TimeSpan.Zero);

    private static readonly TableField[] Fields = [new("Name", "Name", null, true), new("SpecType", "SpecType", null, true), new("Damping", "Damping", null, true)];
    private static TableData Rows(params string[][] rows) => new(["Name", "SpecType", "Damping"], rows.Length, rows.SelectMany(r => r).ToArray());

    /// <summary>ETABS stored type 1 where type 2 was set.</summary>
    private static OpenTable Changed()
    {
        var before = Rows(["EC8", "3", "0.05"]);
        var sent = Rows(["EC8", "2", "0.05"]);
        return new("Functions - Response Spectrum", before, sent, Fields, ReadBack.Compare("Functions - Response Spectrum", before, sent, Rows(["EC8", "1", "0.05"]), Fields));
    }

    private static OpenDifferences Values(params LaterTable[] later) => OpenDifferences.InTables("ETABS", [Changed()], "import.log", null, later);

    private Func<ElicitRequestParams, CancellationToken, ValueTask<ElicitResult>> SaveForm(string action) => (form, _) =>
    {
        _forms++;
        // The client's own buttons are the answer, so the form has no field, and its first line says what they do.
        Assert.Empty(form.RequestedSchema!.Properties);
        Assert.Contains("Accept =", form.Message.Split('\n')[0]);
        Assert.Contains("Decline =", form.Message.Split('\n')[0]);
        return ValueTask.FromResult(new ElicitResult { Action = action });
    };

    private Func<ElicitRequestParams, CancellationToken, ValueTask<ElicitResult>> Form(string action, string? decision = null, string? instead = null) => (form, _) =>
    {
        _forms++;
        var choice = Assert.IsType<ElicitRequestParams.UntitledSingleSelectEnumSchema>(form.RequestedSchema!.Properties["decision"]);
        // The first option is the one a single Enter sends in Codex, so it is not the approval.
        Assert.Equal(["Do something else", "Approve", "Close the model without saving"], choice.Enum);
        Assert.Equal(["decision"], form.RequestedSchema.Required);
        Assert.Equal("What should Claude do instead?", form.RequestedSchema.Properties["instead"].Title);
        var content = new Dictionary<string, JsonElement>();
        if (decision is not null) content["decision"] = JsonSerializer.SerializeToElement(decision);
        if (instead is not null) content["instead"] = JsonSerializer.SerializeToElement(instead);
        return ValueTask.FromResult(new ElicitResult { Action = action, Content = action == "accept" ? content : null });
    };

    private async Task<(string Outcome, ApprovalResult Result)> Ask(ChangeApproval approval, OpenDifferences open, UserAnswer answer,
        Func<ElicitRequestParams, CancellationToken, ValueTask<ElicitResult>>? elicit, string? note = "I did this.")
    {
        var (outcome, result) = await approval.AskAsync(open, note, answer, Claude, elicit, how => { _approvals++; _how = how; return Task.FromResult(_stillOpen); },
            () => { _closes++; return Task.FromResult(new CloseResult(false, 1, true)); }, default);
        Assert.Contains(outcome, CallFacts.Results.AsEnumerable());
        return (outcome, result);
    }

    private async Task<(string Outcome, string Status)> AskToSave(ChangeApproval approval, OpenDifferences open, bool userApproved,
        Func<ElicitRequestParams, CancellationToken, ValueTask<ElicitResult>>? elicit)
    {
        var (outcome, result) = await Ask(approval, open, userApproved ? UserAnswer.Approve : UserAnswer.None, elicit, null);
        if (result.Status == "open" && _stillOpen) Assert.Contains(open.SaveQuestion, result.Message);
        return (outcome, result.Status);
    }

    [Fact]
    public void TheTextShowsEachValueAsSetAsStoredAndAsItIsNow()
    {
        string[] lines = Values().Text(Claude, "ETABS cannot store type 2 here.\nI entered the curve by hand.").Split('\n');
        Assert.Equal("ETABS did not accept a value Claude set. Verify what Claude did to fix it.", lines[0]);
        Assert.Equal("\"Functions - Response Spectrum\", EC8, \"SpecType\": 2 --> 1 --> 1 (Claude-->ETABS-->current)", lines[1]);
        Assert.Equal("Claude's note: ETABS cannot store type 2 here. I entered the curve by hand.", lines[2]);
        Assert.Equal(3, lines.Length);
    }

    [Fact]
    public void TheTextListsTheTablesChangedSinceWithTheirChangedRows()
    {
        var cases = new LaterTable("Load Case Definitions - Response Spectrum", Rows(["A", "EC8", ""], ["B", "EC8", ""], ["C", "X", ""]), Rows(["A", "User", ""], ["B", "User", ""], ["C", "X", ""]));
        var untouched = new LaterTable("Materials", Rows(["A", "1", ""]), Rows(["A", "1", ""]));
        string[] lines = Values(cases, untouched).Text(Claude, "Done.").Split('\n');
        Assert.Equal(["Also changed since then:", "* \"Load Case Definitions - Response Spectrum\" (2 rows)"], lines[3..]);
        Assert.Equal(1, new LaterTable("T", Rows(["A", "1", ""]), Rows(["A", "1", ""], ["B", "1", ""])).ChangedRows);
        Assert.Equal(1, new LaterTable("T", Rows(["A", "1", ""], ["B", "1", ""]), Rows(["A", "1", ""])).ChangedRows);
    }

    [Theory]
    [InlineData("claude-code", "Claude")]
    [InlineData("Claude Desktop", "Claude")]
    [InlineData("codex-mcp-client", "Codex")]
    public void TheAssistantIsNamedAfterTheClient(string client, string name)
    {
        string text = Values().Text(AssistantName.Of(client), "Done.");
        Assert.Contains($"a value {name} set", text);
        Assert.Contains($"({name}-->ETABS-->current)", text);
        Assert.Contains($"\n{name}'s note: Done.", text);
        // What the user reads names the program and the assistant, and has none of the server's own words.
        foreach (string word in new[] { "CSI", "hold", "assistant" }) Assert.DoesNotContain(word, text, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("some-new-client")]
    public void AClientThatIsNotKnownIsTheAiAssistant(string? client)
    {
        string text = Values().Text(AssistantName.Of(client), "Done.");
        Assert.StartsWith("ETABS did not accept a value the AI assistant set. Verify what the AI assistant did to fix it.", text);
        Assert.Contains("(AI assistant-->ETABS-->current)", text);
        Assert.Contains("\nThe AI assistant's note: Done.", text);
    }

    [Theory]
    [InlineData("0.050000000001", "0.05")]
    [InlineData("24855578.06", "24855600")]
    [InlineData("0.0000123456789", "0.0000123457")]
    [InlineData("-3600", "-3600")]
    [InlineData("Eurocode 3-2005", "Eurocode 3-2005")]
    [InlineData("", "(empty)")]
    public void NumbersAreShownWithSixSignificantDigits(string value, string shown) => Assert.Equal(shown, OpenDifferences.Six(value));

    [Fact]
    public async Task ApproveInTheFormEndsTheApproval()
    {
        var (outcome, result) = await Ask(Fast(), Values(), UserAnswer.None, Form("accept", "Approve"));
        Assert.Equal(("form_approved", "approved"), (outcome, result.Status));
        Assert.Equal((1, 1, 0), (_forms, _approvals, _closes));
    }

    [Fact]
    public async Task DoSomethingElsePassesTheUsersTextOnAndKeepsWaiting()
    {
        var (outcome, result) = await Ask(Fast(), Values(), UserAnswer.None, Form("accept", "Do something else", " Use a user-defined spectrum. "));
        Assert.Equal(("form_declined", "something_else"), (outcome, result.Status));
        Assert.Contains("\"Use a user-defined spectrum.\"", result.Message);
        Assert.Contains("still waiting for their approval", result.Message);
        Assert.Equal((0, 0), (_approvals, _closes));
        // Without a text the agent asks.
        Assert.Contains("ask them", (await Ask(Fast(), Values(), UserAnswer.None, Form("accept", "Do something else"))).Result.Message);
    }

    [Fact]
    public async Task CloseInTheFormClosesTheModelAtOnce()
    {
        var (outcome, result) = await Ask(Fast(), Values(), UserAnswer.None, Form("accept", "Close the model without saving"));
        Assert.Equal(("not_saved", "closed"), (outcome, result.Status));
        Assert.Equal((0, 1), (_approvals, _closes));
    }

    [Theory]
    [InlineData("decline")]
    [InlineData("cancel")]
    public async Task AFormThatIsDeclinedOrClosedIsNoAnswer(string action)
    {
        var approval = Fast();
        var open = Values();
        var (outcome, result) = await Ask(approval, open, UserAnswer.Approve, Form(action, "Approve"));
        Assert.Equal(("form_dismissed", "open"), (outcome, result.Status));
        Assert.Contains("still waiting for their approval", result.Message);
        // The agent cannot turn that into a yes, and the next call shows the form again.
        Assert.Equal("form_approved", (await Ask(approval, open, UserAnswer.Approve, Form("accept", "Approve"))).Outcome);
        Assert.Equal((2, 1, 0), (_forms, _approvals, _closes));
    }

    [Fact]
    public async Task AFormThatRunsOutCountsAsNotApprovedAndSaysThatALaterAnswerDidNotArrive()
    {
        var approval = Fast();
        var open = Values();
        var (outcome, result) = await Ask(approval, open, UserAnswer.None, (_, _) => new(new TaskCompletionSource<ElicitResult>().Task));
        Assert.Equal(("form_timed_out", "open"), (outcome, result.Status));
        Assert.Contains("ran out", result.Message);
        Assert.Contains("counts as not approved", result.Message);
        Assert.Contains("that answer did not arrive", result.Message);
        Assert.Contains("Call approve_changes again when you have a solution", result.Message);
        Assert.Equal(0, _approvals);
        // The agent asks again when it sees fit, with a form.
        Assert.Equal("form_approved", (await Ask(approval, open, UserAnswer.None, Form("accept", "Approve"))).Outcome);
    }

    [Fact]
    public async Task WithoutFormsTheTextGoesToTheChatAndAnAnswerCountsOnlyAfterThat()
    {
        var approval = Fast();
        var open = Values();
        var (outcome, result) = await Ask(approval, open, UserAnswer.Approve, null);
        Assert.Equal(("chat_asked", "open"), (outcome, result.Status));
        Assert.Contains(open.Text(Claude, "I did this."), result.Message);
        Assert.EndsWith("Your decision: Do something else / Approve / Close the model without saving", result.Message);
        Assert.Equal(("chat_approved", "approved"), ((await Ask(approval, open, UserAnswer.Approve, null)) is var (o, r) ? (o, r.Status) : default));
        Assert.Contains("chat", _how);
        // Closing goes the same way, and a new question starts over.
        var next = Values();
        Assert.Equal("open", (await Ask(approval, next, UserAnswer.Close, null)).Result.Status);
        Assert.Equal(("not_saved", "closed"), ((await Ask(approval, next, UserAnswer.Close, null)) is var (o2, r2) ? (o2, r2.Status) : default));
        Assert.Equal((1, 1), (_approvals, _closes));
    }

    [Fact]
    public async Task TheAgentHasToSayWhatItDid()
    {
        foreach (string? note in new[] { null, "  " })
            Assert.StartsWith("invalid_input:", (await Assert.ThrowsAsync<McpException>(() => Ask(Fast(), Values(), UserAnswer.None, Form("accept", "Approve"), note))).Message);
        Assert.Equal(0, _forms);
    }

    [Fact]
    public async Task AFormAcceptedWithoutItsChoiceAskedNobody()
    {
        var approval = Fast();
        Assert.Equal("chat_asked", (await Ask(approval, Values(), UserAnswer.None, Form("accept"))).Outcome);
        // Forms do not work in this client, so the next question goes to the chat too.
        Assert.Equal("chat_asked", (await Ask(approval, Values(), UserAnswer.None, Form("accept", "Approve"))).Outcome);
        Assert.Equal((1, 0), (_forms, _approvals));
    }

    [Fact]
    public async Task AFormTheClientCutsOffMovesTheQuestionToTheChat()
    {
        // Some clients end a tool call after a minute, with the form still open.
        var approval = new ChangeApproval();
        var open = Values();
        using var call = new CancellationTokenSource();
        var pending = approval.AskAsync(open, "Done.", UserAnswer.None, Claude, (_, _) => new(new TaskCompletionSource<ElicitResult>().Task), _ => Task.FromResult(true),
            () => Task.FromResult(new CloseResult(false, 1, true)), call.Token);
        // While the form is open, and after the call was cut off, there is no second form. A yes counts only once the question was in the chat.
        Assert.Equal("chat_asked", (await Ask(approval, open, UserAnswer.Approve, Form("accept", "Approve"))).Outcome);
        call.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal("chat_approved", (await Ask(approval, open, UserAnswer.Approve, Form("accept", "Approve"))).Outcome);
        Assert.Equal((0, 1), (_forms, _approvals));
        // The next question gets a form again.
        Assert.Equal("form_approved", (await Ask(Fast(), Values(), UserAnswer.None, Form("accept", "Approve"))).Outcome);
    }

    [Fact]
    public async Task AnApprovalForDifferencesThatChangedMeanwhileDoesNotCount()
    {
        _stillOpen = false;
        Assert.Equal("open", (await Ask(Fast(), Values(), UserAnswer.None, Form("accept", "Approve"))).Result.Status);
        Assert.Equal("open", (await AskToSave(Fast(), SaveQuestion(), false, SaveForm("accept"))).Status);
    }

    [Fact]
    public void TheAgentIsToldHowAnApprovalEndsWithoutAQuestion()
    {
        string message = ChangeApproval.AfterImport(Values()).Message;
        Assert.Contains("Table edits stay open, for every table", message);
        Assert.Contains("the approval ends by itself", message);
        Assert.Contains("Importing what the program stored does not settle it", message);
        Assert.Contains("EC8, SpecType: 2 → 1", message);
    }

    [Theory]
    [InlineData("accept", "form_approved", "approved")]
    [InlineData("decline", "form_declined", "declined")]
    [InlineData("cancel", "form_dismissed", "open")]
    public async Task SavingAnUnknownStateNeedsAClearYesInTheForm(string action, string outcome, string status)
    {
        Assert.Equal((outcome, status), await AskToSave(Fast(), SaveQuestion(), false, SaveForm(action)));
        Assert.Equal(status == "approved" ? 1 : 0, _approvals);
    }

    [Fact]
    public async Task SavingAnUnknownStateWithoutFormsNeedsAYesAfterTheQuestion()
    {
        var approval = Fast();
        var open = SaveQuestion();
        Assert.Equal(("chat_asked", "open"), await AskToSave(approval, open, true, null));
        Assert.Equal(("chat_approved", "approved"), await AskToSave(approval, open, true, null));
        // The save question has no table to correct and no way to close through it.
        Assert.Equal(0, _closes);
    }

    [Fact]
    public async Task ASaveFormTheClientAcceptsByItselfApprovesNothing()
    {
        var unattended = new ChangeApproval(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(10));
        Assert.Equal(("chat_asked", "open"), await AskToSave(unattended, SaveQuestion(), false, SaveForm("accept")));
        Assert.Equal((1, 0), (_forms, _approvals));
    }

    [Fact]
    public void TheDetailsForTheAgentNameUnitErrorsFirstAndLeaveOutMinorChanges()
    {
        TableField[] fields = [new("Material", "Material", null, true), new("E1", "E1", "ksi", true), new("A1", "A1", "1/F", true), new("GUID", "GUID", null, true)];
        TableData Rows(params string[][] rows) => new(["Material", "E1", "A1", "GUID"], rows.Length, rows.SelectMany(r => r).ToArray());
        var sent = Rows(["C1", "3600", "0.5", "g1"], ["C2", "3700", "0.5", "g2"]);
        var check = ReadBack.Compare("Materials", sent, sent, Rows(["C1", "3600000", "0.6", "n1"], ["C2", "3700", "0.5", "n2"]), fields);
        OpenTable[] tables = [new("Materials", sent, sent, fields, check)];
        var open = OpenDifferences.InTables("ETABS", tables, "import.log");
        string[] lines = open.Details.Split('\n');
        Assert.Contains("C1, E1 [ksi]: 3600 → 3600000 (the edit did not change this value; it is 1000 times", lines[2]);
        Assert.Contains("C1, A1 [1/F]: 0.5 → 0.6", lines[3]);
        Assert.Contains("import.log", open.Details);
        Assert.Empty(check.Known);
        Assert.Equal(2, check.Rounded.Count(c => c.Field == "GUID"));
        Assert.DoesNotContain("GUID", open.Details);
        // The user's text has the unit error first as well, with the unit after the field.
        Assert.StartsWith("\"Materials\", C1, \"E1\" [ksi]: 3600 --> 3600000 --> 3600000 (Claude-->ETABS-->current)", open.Text(Claude, "x").Split('\n')[1]);
    }
}
