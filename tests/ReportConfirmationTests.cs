using System.Net;
using System.Net.Http;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Xunit;

namespace CsiMcp.Tests;

public class ReportConfirmationTests
{
    private sealed class CaptureHandler : HttpMessageHandler
    {
        internal List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new(HttpStatusCode.OK);
        }
    }

    private static readonly ProblemReport Report = new("Test client", ProblemCategory.NoEffect, "Adding beams", "Beams are missing", "first line\nlast line") { Program = "ETABS 23.3.2.4670" };

    // Test answers arrive at once, so by default no answer counts as too fast for a person.
    private static ReportConfirmation Confirmation(double timeoutMs = 30000, double fastestMs = 0) =>
        new(TimeSpan.FromMilliseconds(timeoutMs), TimeSpan.FromMilliseconds(fastestMs));

    private static ElicitResult Accept(params (string Field, string Value)[] content) =>
        new() { Action = "accept", Content = content.ToDictionary(c => c.Field, c => JsonSerializer.SerializeToElement(c.Value)) };

    private static Func<ElicitRequestParams, CancellationToken, ValueTask<ElicitResult>> Answer(ElicitResult result) => (_, _) => ValueTask.FromResult(result);

    /// <summary>Asks, decides and returns what was sent, like one call of the tool. Usage data is off, so only reports are sent.</summary>
    private static async Task<(ReportReceipt Receipt, string Outcome, string[] Sent)> Call(ReportConfirmation confirmation,
        Func<ElicitRequestParams, CancellationToken, ValueTask<ElicitResult>>? elicit, ProblemReport? report = null, bool userApproved = false)
    {
        using var handler = new CaptureHandler();
        using var client = new HttpClient(handler);
        var options = new TelemetryOptions("false", "phc_test", null);
        using var telemetry = new TelemetryService(options, new PostHogClient(client, options), NullLogger<TelemetryService>.Instance);
        string? before = Environment.GetEnvironmentVariable("STRUCTURAL_MCP_CSI_REPORTS_PATH");
        string copy = Path.GetTempFileName();
        var call = ToolCall.Current = new ToolCall("report_problem");
        try
        {
            Environment.SetEnvironmentVariable("STRUCTURAL_MCP_CSI_REPORTS_PATH", copy);
            report ??= Report;
            var receipt = await ReportProblemTool.DecideAsync(report, userApproved, telemetry, await confirmation.AskAsync(report, elicit, default), default);
            return (receipt, call.Facts!.Result, handler.Bodies.ToArray());
        }
        finally
        {
            ToolCall.Current = null;
            Environment.SetEnvironmentVariable("STRUCTURAL_MCP_CSI_REPORTS_PATH", before);
            File.Delete(copy);
        }
    }

    [Fact]
    public async Task SendInTheFormSendsInTheSameCall()
    {
        var (receipt, outcome, sent) = await Call(Confirmation(), Answer(Accept(("answer", "Send"), ("category", "no_effect"))));
        Assert.True(receipt.Sent);
        Assert.Equal("form_approved", outcome);
        Assert.Contains("Beams are missing", Assert.Single(sent));
        Assert.Contains("\"program\":\"ETABS 23.3.2.4670\"", sent[0]);
    }

    [Fact]
    public async Task OnlyTheChoiceToSendIsApproval()
    {
        ElicitResult[] answers = [Accept(("answer", "Don't send")), Accept(), Accept(("answer", "send")), new() { Action = "accept" }, new() { Action = "decline" }];
        foreach (var answer in answers)
        {
            // The agent's own claim of approval does not count when a form reaches the user.
            var (receipt, outcome, sent) = await Call(Confirmation(), Answer(answer), userApproved: true);
            Assert.False(receipt.Sent);
            Assert.Equal("form_declined", outcome);
            Assert.Null(receipt.ShowUser);
            Assert.Contains("Do not ask again", receipt.NextStep);
            Assert.Empty(sent);
        }
    }

    [Fact]
    public async Task TheKindOfProblemIsKnownWithoutSendingTheReport()
    {
        async Task<ProblemCategory?> Kind(ElicitResult answer)
        {
            var asked = await Confirmation().AskAsync(Report, Answer(answer), default);
            var call = ToolCall.Current = new ToolCall("report_problem");
            // No address is configured, so any attempt to send would fail.
            var options = new TelemetryOptions("false", null, null);
            using var client = new HttpClient();
            using var telemetry = new TelemetryService(options, new PostHogClient(client, options), NullLogger<TelemetryService>.Instance);
            try { Assert.False((await ReportProblemTool.DecideAsync(Report, false, telemetry, asked, default)).Sent); }
            finally { ToolCall.Current = null; }
            return call.ReportCategory;
        }
        Assert.Equal(ProblemCategory.NoEffect, await Kind(new() { Action = "cancel" }));
        Assert.Equal(ProblemCategory.NoEffect, await Kind(Accept(("answer", "Don't send"), ("category", "made up"))));
        Assert.Equal(ProblemCategory.MissingFeature, await Kind(Accept(("answer", "Don't send"), ("category", "missing_feature"))));
    }

    [Fact]
    public async Task ClosingTheFormIsANoButAnInstantRefusalIsNot()
    {
        var cancel = new ElicitResult { Action = "cancel" };
        var closed = await Call(Confirmation(), Answer(cancel));
        Assert.Equal("form_dismissed", closed.Outcome);
        Assert.Null(closed.Receipt.ShowUser);

        var confirmation = Confirmation(fastestMs: 10000);
        var instant = await Call(confirmation, Answer(cancel));
        Assert.Equal("form_auto_refused", instant.Outcome);
        Assert.NotNull(instant.Receipt.ShowUser);
        Assert.StartsWith("Not finished", instant.Receipt.NextStep);
        Assert.Empty(instant.Sent);
        // The answer from the chat must get through instead of meeting the same refusal again.
        var chat = await Call(confirmation, Answer(cancel), userApproved: true);
        Assert.Equal("chat_approved", chat.Outcome);
        Assert.Single(chat.Sent);
    }

    [Fact]
    public async Task AnUnansweredFormFallsBackToTheChatAndIsNotShownAgain()
    {
        var never = new TaskCompletionSource<ElicitResult>();
        int shown = 0;
        var confirmation = Confirmation(timeoutMs: 50);
        ValueTask<ElicitResult> Ignore(ElicitRequestParams request, CancellationToken token) { shown++; return new(never.Task); }
        var first = await Call(confirmation, Ignore);
        Assert.Equal("form_timed_out", first.Outcome);
        Assert.NotNull(first.Receipt.ShowUser);
        Assert.Equal("chat_asked", (await Call(confirmation, Ignore)).Outcome);
        Assert.Equal(1, shown);
    }

    [Fact]
    public async Task AFormTheClientCannotShowFallsBackToTheChat()
    {
        Assert.Equal("chat_asked", (await Call(Confirmation(), null)).Outcome);
        var failed = await Call(Confirmation(), (_, _) => throw new McpException("no forms"));
        Assert.Equal("form_auto_refused", failed.Outcome);
        Assert.NotNull(failed.Receipt.ShowUser);
    }

    [Fact]
    public async Task CancellingTheCallIsNotATimeout()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        var never = new TaskCompletionSource<ElicitResult>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Confirmation().AskAsync(Report, (_, _) => new(never.Task), cancel.Token));
    }

    [Fact]
    public async Task TheFormShowsEverythingThatIsSentAndNeedsOneConfirmation()
    {
        foreach (var category in ProblemCategories.All)
        {
            ElicitRequestParams? form = null;
            await Confirmation().AskAsync(Report with { Category = category.Category }, (request, _) => { form = request; return ValueTask.FromResult(Accept()); }, default);
            var fields = form!.RequestedSchema!.Properties;
            foreach (string part in new[] { "Test client", "ETABS 23.3.2.4670", "Adding beams", "first line\nlast line" }) Assert.Contains(part, form.Message.ReplaceLineEndings("\n"));
            var answer = Assert.IsType<ElicitRequestParams.UntitledSingleSelectEnumSchema>(fields["answer"]);
            Assert.Equal(["Send", "Don't send"], answer.Enum);
            Assert.Equal("Send", answer.Default);
            Assert.Equal(category.Code, Assert.IsType<ElicitRequestParams.TitledSingleSelectEnumSchema>(fields["category"]).Default);
            // Only a missing feature can be described in the form; otherwise the text is part of the message.
            bool editable = category.Category == ProblemCategory.MissingFeature;
            Assert.Equal(editable, fields.ContainsKey("problem"));
            Assert.Equal(!editable, form.Message.Contains("Beams are missing"));
            if (editable) Assert.Equal("Beams are missing", Assert.IsType<ElicitRequestParams.StringSchema>(fields["problem"]).Default);
        }
    }

    [Fact]
    public async Task TheUsersVersionIsCheckedAndSent()
    {
        var missing = Report with { Category = ProblemCategory.MissingFeature };
        var (_, _, sent) = await Call(Confirmation(), Answer(Accept(("answer", "Send"), ("category", "other"), ("problem", "Delete frames by story"))), missing);
        using var body = JsonDocument.Parse(Assert.Single(sent));
        var properties = body.RootElement.GetProperty("batch")[0].GetProperty("properties");
        Assert.Equal("other", properties.GetProperty("category").GetString());
        Assert.Equal("Delete frames by story", properties.GetProperty("problem").GetString());

        foreach (var (field, value, code) in new[] { ("problem", @"See C:\Tower\a.sdb", "not_anonymized: "), ("problem", new string('x', 301), "invalid_input: "), ("category", "made up", "invalid_input: ") })
        {
            var error = await Assert.ThrowsAsync<McpException>(() => Call(Confirmation(), Answer(Accept(("answer", "Send"), (field, value))), missing));
            Assert.StartsWith(code, error.Message);
            Assert.DoesNotContain("Tower", error.Message);
        }
    }

    [Fact]
    public void TheProgramComesFromTheServerAndIsTheOneTheUserSaw()
    {
        Assert.Equal("ETABS 23.3.2.4670", ToolCall.ProgramName(new("etabs-23", "", "ETABS", ".edb", new(23, 3, 2, 4670))));
        Assert.Equal("SAP2000 (version unknown)", ToolCall.ProgramName(new("sap2000-22", "", "SAP2000", ".sdb")));
        Assert.Null(ToolCall.ProgramName(new("jane-27", "", "JanesTower", ".edb")));
        var confirmation = Confirmation();
        confirmation.AskedInChat(Report with { Program = "SAP2000 27.1.0.1" });
        Assert.Equal("SAP2000 27.1.0.1", confirmation.ProgramFor(userApproved: true));
        Assert.Contains("Program:** ETABS 23.3.2.4670", Report.AskUser());
    }

    [Fact]
    public void EveryCategoryHasOneCodeThatMatchesTheToolSchema()
    {
        Assert.Equal(Enum.GetValues<ProblemCategory>(), ProblemCategories.All.Select(c => c.Category));
        foreach (var (category, code, _) in ProblemCategories.All)
        {
            Assert.Equal($"\"{code}\"", JsonSerializer.Serialize(category));
            Assert.Equal(category, ProblemCategories.Parse(code));
        }
    }
}
