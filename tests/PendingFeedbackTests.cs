using CSiAPIv1;
using ModelContextProtocol;
using Moq;
using Xunit;

namespace CsiMcp.Tests;

public class PendingFeedbackTests
{
    [Fact]
    public void GeometryFrameMayOmitBothReleaseFields()
    {
        var frame = Assert.Single(GeometryFile.Read(new StringReader("[units]\nft\n[frames]\n@A\t@B\tF\tS\n")).Frames);
        Assert.Null(frame.Start);
        Assert.Null(frame.End);
    }

    [Fact]
    public void LogParserFindsSpacedAndOrdinaryDiagnosticsAndRetainsContext()
    {
        var log = AnalysisLog.Parse(new StringReader("""
            B E G I N   A N A L Y S I S
            W A R N I N G : instability suspected
            Check the listed joint.

            WARN: test warning

            E R R O R: failed to converge

            ERROR: analysis failed

            0 WARNINGS; 0 ERRORS
            RELATIVE EQUILIBRIUM ERROR = 0.001

            A N A L Y S I S   C O M P L E T E
            """));
        Assert.True(log.Complete);
        Assert.Equal(new[] { "Warning", "Warning", "Error", "Error", "Diagnostic" }, log.Diagnostics.Select(d => d.Severity));
        Assert.Contains("Check the listed joint", log.Diagnostics[0].Message);
    }

    [Fact]
    public void LatestLogRunDoesNotReuseEarlierCompletionOrWarnings()
    {
        var log = AnalysisLog.Parse(new StringReader("BEGIN ANALYSIS\nWARNING: previous\nANALYSIS COMPLETE\nB E G I N  A N A L Y S I S\nW A R N: current\n"));
        Assert.False(log.Complete);
        Assert.Contains("current", Assert.Single(log.Diagnostics).Message);
    }

    [Fact]
    public void AppendedLogContentCannotReusePriorCompletionMarker()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "BEGIN ANALYSIS\nWARNING: prior run\nANALYSIS COMPLETE\n");
            var baseline = AnalysisLog.Stamp(path);
            File.AppendAllText(path, "WARNING: current attempt\n");
            var log = AnalysisLog.ReadFresh(path, baseline);
            Assert.False(log.Complete);
            var message = Assert.Single(log.Diagnostics);
            Assert.Equal(4, message.Line);
            Assert.Contains("current attempt", message.Message);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(null, 3)]
    [InlineData("5", 5)]
    public void InstanceCapHasConfigurablePositiveDefault(string? setting, int expected) => Assert.Equal(expected, InstanceLimit.Maximum(setting));

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("invalid")]
    public void InvalidInstanceCapIsRejected(string setting) => Assert.Throws<McpException>(() => InstanceLimit.Maximum(setting));

    [Theory]
    [InlineData("3", "6", 6)]
    [InlineData("20", null, 20)]
    [InlineData("20", " ", 20)]
    [InlineData(null, null, 3)]
    public void UserSettingForInstanceCapWinsOverTheInheritedOne(string? process, string? user, int expected) =>
        Assert.Equal(expected, InstanceLimit.Maximum(process, user));

    [Fact]
    public void OnlyProgramsOfTheSameProductVersionCountTowardTheCap()
    {
        InstanceLimit.RunningProgram[] running =
            [new("ETABS", 23, 1), new("ETABS", 22, 2), new("SAP2000", 23, 3), new("ETABS", null, 4), new("ETABS", 23, 5)];
        Assert.Equal([1, 4, 5], InstanceLimit.Counted(running, "etabs", 23).Select(p => p.Pid));
        Assert.Equal([3], InstanceLimit.Counted(running, "SAP2000", 23).Select(p => p.Pid));
        Assert.Empty(InstanceLimit.Counted(running, "SAP2000", 27));
        Assert.Equal([1, 2, 4, 5], InstanceLimit.Counted(running, "ETABS", null).Select(p => p.Pid));
    }

    [Fact]
    public async Task ClosingWaitsForTheProgramToEndAndSaysWhenItDoesNot()
    {
        var interval = TimeSpan.FromMilliseconds(5);
        Assert.True(await CsiSessions.Exited(() => true, TimeSpan.Zero, interval));
        int asked = 0;
        Assert.True(await CsiSessions.Exited(() => ++asked >= 3, TimeSpan.FromSeconds(10), interval));
        Assert.Equal(3, asked);
        Assert.False(await CsiSessions.Exited(() => false, TimeSpan.FromMilliseconds(30), interval));

        string warning = CsiSessions.StillRunning("SAP2000", 8620, saved: false);
        Assert.Contains("process 8620 was still running 15 s later", warning);
        Assert.Contains("the model was not saved", warning);
        Assert.Contains("does not end it", warning);
    }

    [Fact]
    public void InstanceCapErrorNamesTheProgramsAndHowToChangeTheCap()
    {
        string message = InstanceLimit.LimitReached([new("ETABS", 23, 4120), new("ETABS", null, 5388), new("ETABS", 23, 6012)], "ETABS", 23, 3);
        Assert.StartsWith("3 ETABS 23 program(s) are already running (process IDs 4120, 5388 (version unknown), 6012); the limit is 3 per product version.", message);
        Assert.Contains("[Environment]::SetEnvironmentVariable('STRUCTURAL_MCP_CSI_MAX_INSTANCES', '4', 'User')", message);
        Assert.Contains("without a restart", message);
    }

    [Fact]
    public void MissedSeismicPatternNamesAreReportedWithoutChangingGenericVerification()
    {
        var expected = new TableData(["Name", "IsAuto"], 2, ["EQX", "Yes", "EQY", "Yes"]);
        var actual = new TableData(["IsAuto", "Name"], 1, ["No", "EQY"]);
        Assert.Equal(["EQX"], CsiTableExchange.MissingUserCoefficientPatterns(expected, actual));
    }

    private delegate int Status(ref int count, ref string[] names, ref int[] values);
    private delegate int Flags(ref int count, ref string[] names, ref bool[] values);
    private delegate int Names(ref int count, ref string[] names);
    private delegate int Procedure(string frame, ref int procedure);
    private delegate int Code(ref string code);
    private delegate int Overwrite(string frame, int item, ref double value, ref bool program);
    private delegate int VersionRead(ref string text, ref double number);
    private delegate int StorySet(double baseElevation, int n, ref string[] names, ref double[] heights, ref bool[] masters,
        ref string[] similar, ref bool[] splice, ref double[] spliceHeights, ref int[] colors);
    private delegate int StoryGet(ref double baseElevation, ref int n, ref string[] names, ref double[] elevations, ref double[] heights,
        ref bool[] masters, ref string[] similar, ref bool[] splice, ref double[] spliceHeights, ref int[] colors);

    [Fact]
    public void StoryDefinitionUsesNativeVariableHeightsAndVerifiesElevations()
    {
        var app = new Mock<cOAPI>(); var model = new Mock<cSapModel>(); var story = new Mock<cStory>();
        app.SetupGet(a => a.SapModel).Returns(model.Object);
        model.SetupGet(m => m.Story).Returns(story.Object);
        model.SetupGet(m => m.FrameObj).Returns(Mock.Of<cFrameObj>());
        model.SetupGet(m => m.AreaObj).Returns(Mock.Of<cAreaObj>());
        model.SetupGet(m => m.PointObj).Returns(Mock.Of<cPointObj>());
        story.Setup(s => s.SetStories_2(-2, 2, ref It.Ref<string[]>.IsAny, ref It.Ref<double[]>.IsAny, ref It.Ref<bool[]>.IsAny,
            ref It.Ref<string[]>.IsAny, ref It.Ref<bool[]>.IsAny, ref It.Ref<double[]>.IsAny, ref It.Ref<int[]>.IsAny))
            .Returns((StorySet)((double baseElevation, int n, ref string[] names, ref double[] heights, ref bool[] masters,
                ref string[] similar, ref bool[] splice, ref double[] spliceHeights, ref int[] colors) =>
            {
                Assert.Equal(["L1", "Roof"], names); Assert.Equal([12.0, 9.0], heights); Assert.All(masters, m => Assert.True(m)); return 0;
            }));
        story.Setup(s => s.GetStories_2(ref It.Ref<double>.IsAny, ref It.Ref<int>.IsAny, ref It.Ref<string[]>.IsAny,
            ref It.Ref<double[]>.IsAny, ref It.Ref<double[]>.IsAny, ref It.Ref<bool[]>.IsAny, ref It.Ref<string[]>.IsAny,
            ref It.Ref<bool[]>.IsAny, ref It.Ref<double[]>.IsAny, ref It.Ref<int[]>.IsAny))
            .Returns((StoryGet)((ref double baseElevation, ref int n, ref string[] names, ref double[] elevations, ref double[] heights,
                ref bool[] masters, ref string[] similar, ref bool[] splice, ref double[] spliceHeights, ref int[] colors) =>
            {
                baseElevation = -2; n = 2; names = ["Base", "L1", "Roof"]; elevations = [-2, 10, 19]; heights = [0, 12, 9]; masters = [false, true, true]; return 0;
            }));
        var session = new CsiSession(app.Object, new("etabs-23", "", "ETABS", ".edb"), "", OpenMode.ReadWrite, 0);
        var layout = ModelAssignments.SetStories(session, -2, [new("L1", 12), new("Roof", 9)]);
        Assert.Equal(-2, layout.BaseElevation);
        Assert.Equal(19, layout.Stories[1].Elevation);
        Assert.Equal(ModelIntegrity.Modified, session.Integrity);
    }

    [Fact]
    public void FrameProcedureAndSteelOverwritesUseDocumentedNativeItemNumbers()
    {
        var app = new Mock<cOAPI>(); var model = new Mock<cSapModel>(); var frame = new Mock<cFrameObj>();
        var design = new Mock<cDesignSteel>(); var api = new Mock<cDStAISC360_22>();
        app.SetupGet(a => a.SapModel).Returns(model.Object);
        model.SetupGet(m => m.FrameObj).Returns(frame.Object);
        model.SetupGet(m => m.DesignSteel).Returns(design.Object);
        design.SetupGet(d => d.AISC360_22).Returns(api.Object);
        design.Setup(d => d.GetCode(ref It.Ref<string>.IsAny)).Returns((Code)((ref string code) => { code = "AISC 360-22"; return 0; }));
        frame.Setup(f => f.GetNameList(ref It.Ref<int>.IsAny, ref It.Ref<string[]>.IsAny))
            .Returns((Names)((ref int n, ref string[] names) => { n = 1; names = ["B1"]; return 0; }));
        int procedure = 3;
        frame.Setup(f => f.SetDesignProcedure("B1", 1, eItemType.Objects)).Callback(() => procedure = 1).Returns(0);
        frame.Setup(f => f.GetDesignProcedure("B1", ref It.Ref<int>.IsAny))
            .Returns((Procedure)((string _, ref int value) => { value = procedure; return 0; }));
        var session = new CsiSession(app.Object, new("etabs-23", "", "ETABS", ".edb"), "", OpenMode.ReadWrite, 0);
        Assert.Equal(FrameDesignProcedure.SteelFrame, Assert.Single(ModelAssignments.SetDesignProcedure(session, ["B1"], FrameDesignProcedure.SteelFrame)).Procedure);
        double ratio = 0;
        api.Setup(a => a.SetOverwrite("B1", 28, 0.5, eItemType.Objects)).Callback(() => ratio = 0.5).Returns(0);
        api.Setup(a => a.GetOverwrite("B1", 28, ref It.Ref<double>.IsAny, ref It.Ref<bool>.IsAny))
            .Returns((Overwrite)((string _, int _item, ref double value, ref bool program) => { value = ratio; program = ratio == 0; return 0; }));
        var result = Assert.Single(ModelAssignments.SetSteelOverwrites(session, ["B1"], [new(SteelOverwriteItem.UnbracedLtbRatio, 0.5)]));
        Assert.Equal(0.5, result.Value);
        Assert.False(result.ProgramDetermined);
        Assert.Equal(ModelIntegrity.Modified, session.Integrity);
        api.Verify(a => a.SetOverwrite("B1", 28, 0.5, eItemType.Objects), Times.Once());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SwitchingReusesApplicationAndClearsOldExportState(bool save)
    {
        string source = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.sdb");
        string target = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.sdb");
        try
        {
            File.WriteAllBytes(target, System.Text.Encoding.ASCII.GetBytes($"{"SAP2000",-16}{"27.1.0",-16}{"27.00",-16}"));
            var app = new Mock<cOAPI>(); var model = new Mock<cSapModel>(); var file = new Mock<cFile>();
            string active = source;
            app.SetupGet(a => a.SapModel).Returns(model.Object);
            model.SetupGet(m => m.File).Returns(file.Object);
            model.Setup(m => m.GetModelFilename(true)).Returns(() => active);
            model.Setup(m => m.GetVersion(ref It.Ref<string>.IsAny, ref It.Ref<double>.IsAny))
                .Returns((VersionRead)((ref string text, ref double number) => { text = "27.1.0"; return 0; }));
            // SAP2000 takes the units the model was saved with when it opens it.
            var present = eUnits.kN_m_C;
            file.Setup(f => f.OpenFile(target)).Callback(() => { active = target; present = eUnits.kip_in_F; }).Returns(0);
            model.Setup(m => m.SetPresentUnits(It.IsAny<eUnits>())).Callback<eUnits>(units => present = units).Returns(0);
            model.Setup(m => m.GetPresentUnits()).Returns(() => present);
            var installation = new Installation("sap2000-27", "", "SAP2000", ".sdb", new Version(27, 1, 0));
            var session = new CsiSession(app.Object, installation, source, OpenMode.ReadWrite, 0);
            var id = session.Id;
            session.RememberExport(new(id, "export.csv", "Test", 1, [], new("lb", "ft", "F"), "hash"));
            session.MarkModified();
            var plan = ModelOpenPlan.Prepare(target, ModelFileVersion.Read(target), installation.Id, OpenMode.ReadOnly, [installation]);
            session.SwitchModel(target, OpenMode.ReadOnly, save, plan);
            Assert.Equal(eUnits.N_m_C, present);
            Assert.Equal(id, session.Id);
            Assert.Equal(target, session.ModelPath);
            Assert.Equal(OpenMode.ReadOnly, session.Mode);
            Assert.Equal(ModelIntegrity.Ready, session.Integrity);
            Assert.Throws<McpException>(() => session.GetEditSnapshot("export.csv", "Test"));
            file.Verify(f => f.Save(source), save ? Times.Once() : Times.Never());
            app.Verify(a => a.ApplicationExit(It.IsAny<bool>()), Times.Never());
        }
        finally { File.Delete(target); }
    }

    [Theory]
    [InlineData(true, "CompletedWithApiError")]
    [InlineData(false, "Unverified")]
    public void NonzeroAnalysisReturnNeedsFreshLogAndFinishedRequestedCases(bool writeFreshLog, string expected)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.sdb");
        var log = Path.ChangeExtension(path, ".LOG");
        try
        {
            File.WriteAllText(log, "BEGIN ANALYSIS\nANALYSIS COMPLETE\n");
            var app = new Mock<cOAPI>(); var model = new Mock<cSapModel>(); var analyze = new Mock<cAnalyze>();
            app.SetupGet(a => a.SapModel).Returns(model.Object);
            model.SetupGet(m => m.Analyze).Returns(analyze.Object);
            model.Setup(m => m.GetModelFilename(true)).Returns(path);
            analyze.Setup(a => a.GetRunCaseFlag(ref It.Ref<int>.IsAny, ref It.Ref<string[]>.IsAny, ref It.Ref<bool[]>.IsAny))
                .Returns((Flags)((ref int count, ref string[] names, ref bool[] values) => { count = 1; names = ["DEAD"]; values = [true]; return 0; }));
            analyze.Setup(a => a.GetCaseStatus(ref It.Ref<int>.IsAny, ref It.Ref<string[]>.IsAny, ref It.Ref<int[]>.IsAny))
                .Returns((Status)((ref int count, ref string[] names, ref int[] values) => { count = 1; names = ["DEAD"]; values = [4]; return 0; }));
            analyze.Setup(a => a.RunAnalysis()).Callback(() =>
            {
                if (writeFreshLog) File.WriteAllText(log, "BEGIN ANALYSIS\nW A R N: review\nANALYSIS COMPLETE\n");
            }).Returns(1);
            var session = new CsiSession(app.Object, new("sap2000-27", "", "SAP2000", ".sdb"), path, OpenMode.ReadWrite, 0);
            var result = session.RunAnalysis();
            Assert.Equal(expected, result.Outcome);
            Assert.Equal(writeFreshLog, result.LogFresh);
            Assert.Equal(writeFreshLog ? ModelIntegrity.Modified : ModelIntegrity.Uncertain, session.Integrity);
            if (!writeFreshLog)
            {
                File.AppendAllText(log, "BEGIN ANALYSIS\nANALYSIS COMPLETE\nupdated\n");
                Assert.Equal("CompletedWithApiError", session.RefreshAnalysis().Outcome);
                Assert.Equal(ModelIntegrity.Modified, session.Integrity);
            }
            analyze.Verify(a => a.RunAnalysis(), Times.Once());
        }
        finally { File.Delete(log); }
    }
}
