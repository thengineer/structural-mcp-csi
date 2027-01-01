using CSiAPIv1;
using ModelContextProtocol;
using Moq;
using Xunit;

namespace CsiMcp.Tests;

public class SessionTests
{
    private readonly Mock<cOAPI> _app = new();
    private readonly Mock<cSapModel> _model = new();
    private readonly Mock<cFile> _file = new();
    private readonly Mock<cAnalyze> _analyze = new();
    private readonly string _path = Path.GetFullPath("sample.sdb");

    private CsiSession Session(OpenMode mode)
    {
        _app.SetupGet(app => app.SapModel).Returns(_model.Object);
        _model.SetupGet(m => m.File).Returns(_file.Object);
        _model.SetupGet(m => m.Analyze).Returns(_analyze.Object);
        _model.Setup(m => m.GetModelFilename(true)).Returns(_path);
        return new(_app.Object, new("sap2000-27", "", "SAP2000", ".sdb"), _path, mode, 42);
    }

    [Theory]
    [InlineData(OpenMode.ReadOnly)]
    [InlineData(OpenMode.ReadOnlyWithAnalysis)]
    public void ReadOnlyModesRejectEditsAndExitWithoutSaving(OpenMode mode)
    {
        var session = Session(mode);
        Assert.Throws<McpException>(() => session.Unlock());
        _model.Verify(m => m.SetModelIsLocked(false), Times.Never());
        Assert.Throws<McpException>(() => CsiTableExchange.ReadDatabase(session, ".", ["Points"], TableReadMode.ForEditing));
        Assert.Throws<McpException>(() => CsiTableExchange.ApplyDatabase(session, ".", ["Points"]));
        if (mode == OpenMode.ReadOnly) Assert.Throws<McpException>(() => session.RunAnalysis());
        else session.RunAnalysis();
        _analyze.Verify(m => m.RunAnalysis(), mode == OpenMode.ReadOnly ? Times.Never() : Times.Once());
        session.Close();
        _file.Verify(f => f.Save(It.IsAny<string>()), Times.Never());
        _app.Verify(a => a.ApplicationExit(false), Times.Once());
    }

    [Fact]
    public void UnlockChecksTheResultAndOnlyChangesTheLockOnce()
    {
        var session = Session(OpenMode.ReadWrite);
        _model.SetupSequence(m => m.GetModelIsLocked()).Returns(true).Returns(true).Returns(true).Returns(false).Returns(false);
        Assert.Throws<McpException>(() => session.Unlock());
        Assert.Equal(new UnlockResult(true, false), session.Unlock());
        Assert.Equal(new UnlockResult(false, false), session.Unlock());
        _model.Verify(m => m.SetModelIsLocked(false), Times.Exactly(2));
        _file.Verify(f => f.Save(It.IsAny<string>()), Times.Never());
    }

    [Fact]
    public void FailedSaveCanBeRetriedBeforeExiting()
    {
        var session = Session(OpenMode.ReadWrite);
        _file.SetupSequence(f => f.Save(_path)).Returns(1).Returns(0);
        Assert.Throws<McpException>(() => session.Close());
        _app.Verify(a => a.ApplicationExit(false), Times.Never());
        session.Close();
        _file.Verify(f => f.Save(_path), Times.Exactly(2));
        _app.Verify(a => a.ApplicationExit(false), Times.Once());
    }

    [Fact]
    public void ChangingTheActiveModelPreventsAnInPlaceSave()
    {
        var session = Session(OpenMode.ReadWrite);
        _model.Setup(m => m.GetModelFilename(true)).Returns(Path.GetFullPath("other.sdb"));
        Assert.Throws<McpException>(() => session.Close());
        _file.Verify(f => f.Save(It.IsAny<string>()), Times.Never());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UncertainModelNeedsExplicitSaveOrDiscardDecision(bool save)
    {
        var session = Session(OpenMode.ReadWrite);
        _analyze.Setup(a => a.RunAnalysis()).Returns(1);
        Assert.Equal("Unverified", session.RunAnalysis().Outcome);
        Assert.Equal(ModelIntegrity.Uncertain, session.Integrity);
        Assert.Contains("Analysis", session.IntegrityDetail);
        Assert.Throws<McpException>(() => session.Close());
        Assert.Throws<McpException>(() => session.Unlock());
        _file.Verify(f => f.Save(It.IsAny<string>()), Times.Never());
        _app.Verify(a => a.ApplicationExit(false), Times.Never());
        session.ShowForRecovery();
        _app.Verify(a => a.Unhide(), Times.Once());
        if (save)
        {
            Assert.StartsWith("approval_required", Assert.Throws<McpException>(() => session.Close(true)).Message);
            Assert.True(session.Approve(session.ToApprove()!, "Approved"));
        }
        session.Close(save);
        _file.Verify(f => f.Save(_path), save ? Times.Once() : Times.Never());
        _app.Verify(a => a.ApplicationExit(false), Times.Once());
    }

    [Fact]
    public void SuccessfulAnalysisMarksModelModifiedAndKeepsNormalSaveBehavior()
    {
        var session = Session(OpenMode.ReadWrite);
        Assert.Empty(session.RunAnalysis().Cases);
        Assert.Equal(ModelIntegrity.Modified, session.Integrity);
        session.Close();
        _file.Verify(f => f.Save(_path), Times.Once());
    }

    private delegate int Flags(ref int count, ref string[] names, ref bool[] values);
    private delegate int Status(ref int count, ref string[] names, ref int[] values);

    // Three cases; DEAD and PUSH are flagged to run. Records every flag change in order.
    private (CsiSession Session, Dictionary<string, bool> Flags, List<string> Changes) SessionWithCases(Func<string, bool, int>? set = null)
    {
        var session = Session(OpenMode.ReadWrite);
        string[] names = ["DEAD", "MODAL", "PUSH"];
        var flags = new Dictionary<string, bool> { ["DEAD"] = true, ["MODAL"] = false, ["PUSH"] = true };
        var changes = new List<string>();
        _analyze.Setup(a => a.GetRunCaseFlag(ref It.Ref<int>.IsAny, ref It.Ref<string[]>.IsAny, ref It.Ref<bool[]>.IsAny))
            .Returns((Flags)((ref int count, ref string[] n, ref bool[] v) => { count = 3; n = names; v = names.Select(x => flags[x]).ToArray(); return 0; }));
        _analyze.Setup(a => a.GetCaseStatus(ref It.Ref<int>.IsAny, ref It.Ref<string[]>.IsAny, ref It.Ref<int[]>.IsAny))
            .Returns((Status)((ref int count, ref string[] n, ref int[] v) => { count = 3; n = names; v = [4, 4, 1]; return 0; }));
        _analyze.Setup(a => a.SetRunCaseFlag(It.IsAny<string>(), It.IsAny<bool>(), false)).Returns((string name, bool run, bool _) =>
        {
            int code = set?.Invoke(name, run) ?? 0;
            if (code == 0) { flags[name] = run; changes.Add($"{name}={run}"); }
            return code;
        });
        return (session, flags, changes);
    }

    [Fact]
    public void ChosenCasesRunAndTheModelsRunFlagsComeBack()
    {
        var (session, flags, changes) = SessionWithCases();
        string during = "";
        _analyze.Setup(a => a.RunAnalysis()).Callback(() => during = string.Join(",", flags.Where(f => f.Value).Select(f => f.Key))).Returns(0);
        var result = session.RunAnalysis(["dead", "MOD*"]);
        Assert.Equal("DEAD,MODAL", during);
        Assert.Equal(new[] { "DEAD", "MODAL" }, result.RequestedCases);
        // Only the flags that differ are touched, and each is put back.
        Assert.Equal(new[] { "MODAL=True", "PUSH=False", "PUSH=True", "MODAL=False" }, changes);
        Assert.Equal(new bool?[] { true, false, true }, result.Cases.Select(c => c.Run));
        Assert.NotEqual(ModelIntegrity.Uncertain, session.Integrity);
        _analyze.Verify(a => a.RunAnalysis(), Times.Once());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OmittedOrEmptyCasesRunWhatTheModelHasFlagged(bool empty)
    {
        var (session, _, changes) = SessionWithCases();
        Assert.Equal(new[] { "DEAD", "PUSH" }, session.RunAnalysis(empty ? [] : null).RequestedCases);
        Assert.Empty(changes);
        _analyze.Verify(a => a.SetRunCaseFlag(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>()), Times.Never());
    }

    [Theory]
    [InlineData("WIND")]
    [InlineData("")]
    public void UnknownOrBlankCaseNamesRunNothing(string name)
    {
        var (session, _, changes) = SessionWithCases();
        Assert.Throws<McpException>(() => session.RunAnalysis(["DEAD", name]));
        Assert.Empty(changes);
        _analyze.Verify(a => a.RunAnalysis(), Times.Never());
        Assert.Equal(ModelIntegrity.Ready, session.Integrity);
    }

    [Fact]
    public void RunFlagThatCannotBeSetRestoresTheOthersAndRunsNothing()
    {
        var (session, flags, _) = SessionWithCases((name, run) => name == "PUSH" && !run ? 1 : 0);
        Assert.Throws<McpException>(() => session.RunAnalysis(["MODAL"]));
        Assert.Equal(new[] { true, false, true }, flags.Values);
        _analyze.Verify(a => a.RunAnalysis(), Times.Never());
        Assert.Equal(ModelIntegrity.Ready, session.Integrity);
    }

    [Fact]
    public void RunFlagsThatCannotBeRestoredAreReportedWithTheResult()
    {
        bool ran = false;
        var (session, _, _) = SessionWithCases((name, run) => ran && name == "PUSH" ? 1 : 0);
        _analyze.Setup(a => a.RunAnalysis()).Callback(() => ran = true).Returns(0);
        var result = session.RunAnalysis(["DEAD"]);
        Assert.Contains("PUSH", result.Detail);
        Assert.Equal(ModelIntegrity.Uncertain, session.Integrity);
        Assert.Contains("Run flags", session.IntegrityDetail);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CasesThatDidNotFinishLeaveTheSessionUsable(bool freshLog)
    {
        string path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.sdb"), log = Path.ChangeExtension(path, ".LOG");
        try
        {
            File.WriteAllText(log, "BEGIN ANALYSIS\nANALYSIS COMPLETE\n");
            var app = new Mock<cOAPI>(); var model = new Mock<cSapModel>(); var analyze = new Mock<cAnalyze>();
            app.SetupGet(a => a.SapModel).Returns(model.Object);
            model.SetupGet(m => m.Analyze).Returns(analyze.Object);
            model.Setup(m => m.GetModelFilename(true)).Returns(path);
            string[] names = ["DEAD", "PUSH", "MODAL"];
            analyze.Setup(a => a.GetRunCaseFlag(ref It.Ref<int>.IsAny, ref It.Ref<string[]>.IsAny, ref It.Ref<bool[]>.IsAny))
                .Returns((Flags)((ref int count, ref string[] n, ref bool[] v) => { count = 3; n = names; v = [true, true, false]; return 0; }));
            analyze.Setup(a => a.GetCaseStatus(ref It.Ref<int>.IsAny, ref It.Ref<string[]>.IsAny, ref It.Ref<int[]>.IsAny))
                .Returns((Status)((ref int count, ref string[] n, ref int[] v) => { count = 3; n = names; v = [4, 3, 1]; return 0; }));
            const string solverLog = "BEGIN ANALYSIS\nE R R O R: PUSH did not converge\nANALYSIS COMPLETE\n";
            analyze.Setup(a => a.RunAnalysis()).Callback(() => { if (freshLog) File.WriteAllText(log, solverLog); }).Returns(1);
            var session = new CsiSession(app.Object, new("sap2000-27", "", "SAP2000", ".sdb"), path, OpenMode.ReadWrite, 0);
            var result = session.RunAnalysis();
            if (!freshLog)
            {
                // Without a solver log from this run nothing is known, so the session stays blocked.
                Assert.Equal("Unverified", result.Outcome);
                Assert.Equal(ModelIntegrity.Uncertain, session.Integrity);
                File.WriteAllText(log, solverLog);
                result = session.RefreshAnalysis();
            }
            Assert.Equal("Incomplete", result.Outcome);
            Assert.Equal(new[] { "PUSH" }, result.UnfinishedCases);
            Assert.Contains("PUSH (Not finished)", result.Detail);
            Assert.Equal(ModelIntegrity.Modified, session.Integrity);
            Assert.Null(session.IntegrityDetail);
            session.RequireKnownIntegrity();
        }
        finally { File.Delete(log); }
    }

    [Fact]
    public void CleanupPreservesBothPrimaryAndRestorationFailures()
    {
        var primary = new IOException("operation failed");
        var cleanup = new InvalidOperationException("restore failed");
        var error = Assert.Throws<McpException>(() => Cleanup.After<int>(() => throw primary,
            () => throw cleanup, "Restoration failed"));
        var causes = Assert.IsType<AggregateException>(error.InnerException);
        Assert.Equal(new Exception[] { primary, cleanup }, causes.InnerExceptions);
        Assert.Same(primary, Assert.Throws<IOException>(() => Cleanup.After<int>(() => throw primary,
            () => { }, "Restoration failed")));
    }
}
