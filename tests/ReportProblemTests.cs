using System.Net;
using System.Net.Http;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using Xunit;

namespace CsiMcp.Tests;

public class ReportProblemTests
{
    private static ProblemReport Report(string client = "Claude Code, Opus", string log = "none") => new(client, ProblemCategory.StillFailsAfterRetry, "context", "problem", log);

    [Fact]
    public async Task ConcurrentReportsAreSavedAsCompleteLinesAfterAnExistingRecord()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "{\"old\":true}"); // no final newline
            var ids = Enumerable.Range(0, 12).Select(_ => Guid.NewGuid()).ToArray();
            await Task.WhenAll(ids.Select(id => Task.Run(() => ReportProblemTool.AppendAsync(path, id, Report(log: "line one\nline two ∆"), default))));
            string[] lines = File.ReadAllLines(path);
            Assert.Equal("{\"old\":true}", lines[0]);
            var saved = lines.Skip(1).Select(line => JsonDocument.Parse(line).RootElement).ToArray();
            Assert.Equal(ids.Order(), saved.Select(r => r.GetProperty("reportId").GetGuid()).Order());
            Assert.All(saved, r => Assert.Equal("line one\nline two ∆", r.GetProperty("errorLog").GetString()));
            Assert.All(saved, r => Assert.Equal("Claude Code, Opus", r.GetProperty("client").GetString()));
            Assert.All(saved, r => Assert.Equal("still_fails_after_retry", r.GetProperty("category").GetString()));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(@"Open 'C:\Projects\Tower' failed", "a file path")]
    [InlineData("in d:/work/a.cs", "a file path")]
    [InlineData(@"\\server\share", "a file path")]
    [InlineData("/Users/jane/x", "a file path")]
    [InlineData("Open tower.EDB failed", "a model file name")]
    [InlineData("ask jane@example.com", "an email address")]
    [InlineData("from 192.0.2.1:80", "an IP address")]
    [InlineData("from 2001:db8::1", "an IP address")]
    [InlineData("ghp_A1b2C3d4E5f6G7h8I9j0", "an access token")]
    [InlineData("owner JDOE wrote", "the Windows user name")]
    [InlineData("on JANES-PC.", "the computer name")]
    public void PrivateTextIsFound(string text, string kind) => Assert.Contains(kind, PrivateText.Find(text, "jdoe", "JANES-PC"));

    [Theory]
    [InlineData("none")]
    [InlineData("open_failed: sap2000-27 '<path>': Open '<path>' failed (CSI return code 1). <model>.edb")]
    [InlineData("ETABS 23.1.0.0 and SAP2000 27.1.0.4321, see https://github.com/x/y")]
    [InlineData("at CsiMcp.CsiSessions.LaunchCore(Installation installation) in <path>:line 146\n   at System.Threading.Tasks.Task`1.InnerInvoke()")]
    [InlineData("std::vector and HRESULT 0x80040154, table \"Joint Reactions\"")]
    public void AnAnonymizedLogIsAccepted(string text) => Assert.Empty(PrivateText.Find(text, "jdoe", "JANES-PC"));

    [Fact]
    public void AnOrdinaryWordAsUserNameDoesNotBlockReports() => Assert.Empty(PrivateText.Find("the user opened it", "User", "PC"));

    [Fact]
    public void RefusalNamesTheFieldWithoutRepeatingTheText()
    {
        var error = Assert.Throws<McpException>(() => Report(log: @"C:\Secret Tower\a.sdb").Check());
        Assert.StartsWith("not_anonymized: ", error.Message);
        Assert.Contains("errorLog contains a file path", error.Message);
        Assert.DoesNotContain("Secret", error.Message);
        Assert.StartsWith("invalid_input: ", Assert.Throws<McpException>(() => Report(client: " ").Check()).Message);
        Assert.StartsWith("invalid_input: ", Assert.Throws<McpException>(() => Report(log: new('x', 3001)).Check()).Message);
        Report(log: new string('x', 3000)).Check();
        Assert.Contains("problem has 301 of 300", Assert.Throws<McpException>(() => (Report() with { Problem = new('x', 301) }).Check()).Message);
        Assert.StartsWith("invalid_input: ", Assert.Throws<McpException>(() => (Report() with { Category = (ProblemCategory)99 }).Check()).Message);
    }

    [Fact]
    public async Task WithoutApprovalTheUserGetsTheWholeReportAndNothingIsSent()
    {
        // No address is configured, so any attempt to send would fail.
        var options = new TelemetryOptions("false", null, null);
        using var client = new HttpClient();
        using var telemetry = new TelemetryService(options, new PostHogClient(client, options), NullLogger<TelemetryService>.Instance);
        var receipt = await ReportProblemTool.DecideAsync(new("Claude Code, Opus", ProblemCategory.NoEffect, "Adding beams", "It failed", "line one\nline two"), false, telemetry, null, default);
        Assert.False(receipt.Sent);
        Assert.Null(receipt.ReportId);
        foreach (string part in new[] { "Claude Code, Opus", "It reported success, but nothing changed", "Adding beams", "It failed", "> **Error log:** line one\n> line two", "\"no\"" })
            Assert.Contains(part, receipt.ShowUser!.ReplaceLineEndings("\n"));
        var error = await Assert.ThrowsAsync<McpException>(() => ReportProblemTool.DecideAsync(Report(), true, telemetry, null, default));
        Assert.StartsWith("report_unavailable: ", error.Message);
    }

    [Fact]
    public void EveryErrorPointsToTheReportExceptWhereItCannotHelp()
    {
        var failure = new McpException("start_failed: No start");
        string text = ToolErrors.ForAgent(failure, "open_model").Message;
        Assert.StartsWith("start_failed: No start. ", text);
        Assert.Contains("MUST call report_problem", text);
        Assert.Contains(LocalLog.Default.Path!, text);
        Assert.Same(failure, ToolErrors.ForAgent(failure, "report_problem"));
        var protocol = Assert.IsType<McpProtocolException>(ToolErrors.ForAgent(new McpProtocolException("Unknown tool", McpErrorCode.InvalidParams), "unknown_tool"));
        Assert.Equal(McpErrorCode.InvalidParams, protocol.ErrorCode);
        Assert.Contains("report_problem", protocol.Message);
    }
}
