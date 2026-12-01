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
