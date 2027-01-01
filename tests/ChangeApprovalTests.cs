using ModelContextProtocol.Protocol;
using Xunit;

namespace CsiMcp.Tests;

public class ChangeApprovalTests
{
    private int _forms, _approvals;
    private string _how = "";
    private bool _stillOpen = true;

    private static OpenDifferences Question() => OpenDifferences.UnknownState("test");
    private static ChangeApproval Fast() => new(TimeSpan.FromMilliseconds(200), TimeSpan.Zero);

    private Func<ElicitRequestParams, CancellationToken, ValueTask<ElicitResult>> Answer(string action) => (form, _) =>
    {
        _forms++;
        // The client's own buttons are the answer, so the form has no field, and its first line says what they do.
        Assert.Empty(form.RequestedSchema!.Properties);
        Assert.Contains("Accept =", form.Message.Split('\n')[0]);
        Assert.Contains("Decline =", form.Message.Split('\n')[0]);
        return ValueTask.FromResult(new ElicitResult { Action = action });
    };

    private async Task<(string Outcome, string Status)> Ask(ChangeApproval approval, OpenDifferences open, bool userApproved,
        Func<ElicitRequestParams, CancellationToken, ValueTask<ElicitResult>>? elicit)
    {
        var (outcome, result) = await approval.AskAsync(open, userApproved, elicit, how => { _approvals++; _how = how; return Task.FromResult(_stillOpen); }, default);
        if (result.Status == "open" && _stillOpen) Assert.Contains(open.Question, result.Message);
        Assert.Contains(outcome, CallFacts.Results.AsEnumerable());
        return (outcome, result.Status);
    }

    [Theory]
    [InlineData("accept", "form_approved", "approved")]
    [InlineData("decline", "form_declined", "declined")]
    [InlineData("cancel", "form_dismissed", "open")]
    public async Task OnlyAClearYesInTheFormApproves(string action, string outcome, string status)
    {
        Assert.Equal((outcome, status), await Ask(Fast(), Question(), false, Answer(action)));
        Assert.Equal(status == "approved" ? 1 : 0, _approvals);
    }

    [Fact]
    public async Task WhereFormsWorkTheAgentCannotAnswerForTheUser()
    {
        var approval = Fast();
        var open = Question();
        Assert.Equal("declined", (await Ask(approval, open, true, Answer("decline"))).Status);
        Assert.Equal("open", (await Ask(approval, open, true, Answer("cancel"))).Status);
        Assert.Equal((2, 0), (_forms, _approvals));
    }

    [Fact]
    public async Task WithoutFormsAYesCountsOnlyAfterTheQuestionWasAsked()
    {
        var approval = Fast();
        var open = Question();
        Assert.Equal(("chat_asked", "open"), await Ask(approval, open, true, null));
        Assert.Equal(("chat_approved", "approved"), await Ask(approval, open, true, null));
        Assert.Contains("chat", _how);
        // A new question starts over.
        Assert.Equal("open", (await Ask(approval, Question(), true, null)).Status);
    }

    [Fact]
    public async Task AFormTheClientAcceptsByItselfApprovesNothing()
    {
        var unattended = new ChangeApproval(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(10));
        Assert.Equal(("chat_asked", "open"), await Ask(unattended, Question(), false, Answer("accept")));
        Assert.Equal((1, 0), (_forms, _approvals));
    }

    [Fact]
    public async Task AFormTheClientCutsOffMovesTheQuestionToTheChat()
    {
        // Some clients end a tool call after a minute, with the form still open.
        var approval = new ChangeApproval();
        var open = Question();
        using var call = new CancellationTokenSource();
        var pending = approval.AskAsync(open, false, (_, _) => new(new TaskCompletionSource<ElicitResult>().Task), _ => Task.FromResult(true), call.Token);
        // While the form is open, and after the call was cut off, there is no second form. A yes counts only once the question was in the chat.
        Assert.Equal(("chat_asked", "open"), await Ask(approval, open, true, Answer("accept")));
        call.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal("open", (await Ask(approval, open, false, Answer("accept"))).Status);
        Assert.Equal(("chat_approved", "approved"), await Ask(approval, open, true, Answer("accept")));
        Assert.Equal((0, 1), (_forms, _approvals));
        // The next question gets a form again.
        Assert.Equal("form_approved", (await Ask(Fast(), Question(), false, Answer("accept"))).Outcome);
    }

    [Fact]
    public async Task TheAgentIsToldHowToCorrectATableWithoutAnApproval()
    {
        TableField[] fields = [new("Name", "Name", null, true)];
        TableData table = new(["Name"], 1, ["A"]);
        var open = OpenDifferences.InTables("ETABS", [new("T", table, table, fields, ReadBack.Compare("T", table, table, new(["Name"], 1, ["B"]), fields))], "import.log");
        foreach (string action in new[] { "decline", "cancel" })
        {
            var (_, result) = await Fast().AskAsync(open, false, Answer(action), _ => Task.FromResult(true), default);
            Assert.Contains("Correcting the same tables needs no approval", result.Message);
        }
        Assert.Contains("Correcting the same tables needs no approval", (await Fast().AskAsync(open, false, null, _ => Task.FromResult(true), default)).Result.Message);
        // A model in an unknown state has no table to correct.
        Assert.DoesNotContain("Correcting", (await Fast().AskAsync(Question(), false, null, _ => Task.FromResult(true), default)).Result.Message);
    }

    [Fact]
    public async Task AFormNobodySeesMovesTheQuestionToTheChat()
    {
        var refusing = new ChangeApproval(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(10));
        Assert.Equal(("chat_asked", "open"), await Ask(refusing, Question(), false, Answer("cancel")));
        Assert.Equal("open", (await Ask(refusing, Question(), false, Answer("accept"))).Status);
        Assert.Equal(1, _forms);

        // Someone who needs longer than the form allows gets another form for the next question.
        var slow = Fast();
        var open = Question();
        Assert.Equal("open", (await Ask(slow, open, false, (_, _) => new(new TaskCompletionSource<ElicitResult>().Task))).Status);
        Assert.Equal("approved", (await Ask(slow, open, true, Answer("cancel"))).Status);
        Assert.Equal("approved", (await Ask(slow, Question(), false, Answer("accept"))).Status);
    }

    [Fact]
    public async Task AnApprovalForDifferencesThatChangedMeanwhileDoesNotCount()
    {
        _stillOpen = false;
        Assert.Equal("open", (await Ask(Fast(), Question(), false, Answer("accept"))).Status);
    }

    [Fact]
    public void TheQuestionNamesUnitErrorsFirstAndLeavesOutMinorChanges()
    {
        TableField[] fields = [new("Material", "Material", null, true), new("E1", "E1", "ksi", true), new("A1", "A1", "1/F", true), new("GUID", "GUID", null, true)];
        TableData Rows(params string[][] rows) => new(["Material", "E1", "A1", "GUID"], rows.Length, rows.SelectMany(r => r).ToArray());
        var sent = Rows(["C1", "3600", "0.5", "g1"], ["C2", "3700", "0.5", "g2"]);
        var check = ReadBack.Compare("Materials", sent, sent, Rows(["C1", "3600000", "0.6", "n1"], ["C2", "3700", "0.5", "n2"]), fields);
        OpenTable[] tables = [new("Materials", sent, sent, fields, check)];
        var open = OpenDifferences.InTables("ETABS", tables, "import.log");
        string[] lines = open.Question.Split('\n');
        Assert.Contains("C1, E1 [ksi]: 3600 → 3600000 (the edit did not change this value; it is 1000 times", lines[2]);
        Assert.Contains("C1, A1 [1/F]: 0.5 → 0.6", lines[3]);
        Assert.Contains("import.log", open.Question);
        Assert.Empty(check.Known);
        Assert.Equal(2, check.Rounded.Count(c => c.Field == "GUID"));
        Assert.DoesNotContain("GUID", open.Question);
    }
}
