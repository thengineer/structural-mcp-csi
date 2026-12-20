using CSiAPIv1;
using ModelContextProtocol;
using Moq;
using Xunit;

namespace CsiMcp.Tests;

public class Version01Tests
{
    [Fact]
    public void SlabStoriesDefaultToAllAndMatchExactDialogNames()
    {
        string[] eligible = ["Roof", "Level 2", "Base"];
        Assert.Equal(new[] { true, true, true }, SlabStoryDialog.MatchStories(null, eligible));
        Assert.Equal(new[] { true, false, true }, SlabStoryDialog.MatchStories(["Base", "Roof"], eligible));
        Assert.Throws<McpException>(() => SlabStoryDialog.MatchStories(["roof"], eligible));
    }

    [Theory]
    [InlineData(null, "Roof,Level 2,Base")]
    [InlineData("Base", "Base")]
    public void SlabPickerConfirmsExactlyTheRequestedStories(string? story, string expected)
    {
        // Exercise the actual cross-thread WinForms messages without opening a licensed product.
        string? selected = null;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var dialog = new System.Windows.Forms.Form { Text = "Select Stories for Slab Design", ShowInTaskbar = false };
                using var list = new System.Windows.Forms.ListBox { SelectionMode = System.Windows.Forms.SelectionMode.MultiExtended };
                list.Items.AddRange(["Roof", "Level 2", "Base"]);
                using var ok = new System.Windows.Forms.Button { Text = "OK", DialogResult = System.Windows.Forms.DialogResult.OK };
                using var cancel = new System.Windows.Forms.Button { Text = "Cancel", DialogResult = System.Windows.Forms.DialogResult.Cancel };
                dialog.Controls.AddRange([list, ok, cancel]);
                using var timeout = new System.Windows.Forms.Timer { Interval = 5000 };
                timeout.Tick += (_, _) => dialog.Close();
                timeout.Start();
                list.SetSelected(1, true);
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                var picker = Task.Run(() => SlabStoryDialog.Choose(Environment.ProcessId, story == null ? null : [story], stop.Token));
                Assert.Equal(System.Windows.Forms.DialogResult.OK, dialog.ShowDialog());
                Assert.Equal(new[] { "Level 2" }, picker.GetAwaiter().GetResult());
                selected = string.Join(",", list.SelectedItems.Cast<string>());
            }
            catch (Exception ex) { failure = ex; }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)));
        Assert.Null(failure);
        Assert.Equal(expected, selected);
    }

    [Fact]
    public void DesignRejectsInapplicableOrEmptyStoryInputBeforeStartingAnyProcedure()
    {
        var model = new Mock<cSapModel>(MockBehavior.Strict);
        var app = new Mock<cOAPI>();
        app.SetupGet(a => a.SapModel).Returns(model.Object);
        var session = new CsiSession(app.Object, new("etabs-23", "", "ETABS", ".edb"), "", OpenMode.ReadWrite, 1);
        Assert.Throws<McpException>(() => DesignRunner.Run(session, ["steel"], ["Roof"]));
        Assert.Throws<McpException>(() => DesignRunner.Run(session, ["all"], []));
        Assert.Throws<McpException>(() => DesignRunner.Run(session, ["concrete-slab"], ["Roof", "Roof"]));
        model.VerifyNoOtherCalls();
    }

    [Fact]
    public void EtabsBackupAliasRequiresAnOwnedSlabRunAndTheNativeModelIdentity()
    {
        string path = Path.GetFullPath("floor.edb");
        var model = new Mock<cSapModel>();
        var app = new Mock<cOAPI>();
        app.SetupGet(a => a.SapModel).Returns(model.Object);
        model.Setup(m => m.GetModelFilename(true)).Returns(Path.ChangeExtension(path, ".$et"));
        model.Setup(m => m.GetModelFilename(false)).Returns("floor.EDB");
        model.Setup(m => m.GetModelFilepath()).Returns(Path.GetDirectoryName(path)! + Path.DirectorySeparatorChar);
        var session = new CsiSession(app.Object, new("etabs-23", "", "ETABS", ".edb"), path, OpenMode.ReadWrite, 1);
        Assert.Throws<McpException>(() => session.CheckModelPath());
        session.CheckModelPath(allowEtabsTextBackup: true);
        session.CheckModelPath();
        model.Setup(m => m.GetModelFilename(false)).Returns("other.edb");
        Assert.Throws<McpException>(() => session.CheckModelPath());
    }

    [Fact]
    public void AllDesignsReportsUnavailableEtabsShearWallAndSkipsSlabsOnAFrameOnlyModel()
    {
        string path = Path.GetFullPath("frame.edb");
        var model = new Mock<cSapModel> { DefaultValue = DefaultValue.Mock };
        model.Setup(m => m.GetModelFilename(true)).Returns(path);
        var app = new Mock<cOAPI>();
        app.SetupGet(a => a.SapModel).Returns(model.Object);
        var session = new CsiSession(app.Object, new("etabs-23", "", "ETABS", ".edb"), path, OpenMode.ReadWrite, 0);
        var outcomes = DesignRunner.Run(session, ["all"]);
        Assert.Contains(outcomes, o => o.Type == "shear-wall" && o.Status == "Unavailable");
        Assert.Contains(outcomes, o => o.Type == "concrete-slab" && o.Status == "NotApplicable");
        Assert.Contains(outcomes, o => o.Type == "steel" && o.Status == "NoResults");
    }

    [Fact]
    public void FailedDesignStopsFurtherMutationsAndMarksIntegrityUncertain()
    {
        string path = Path.GetFullPath("frame.sdb");
        var model = new Mock<cSapModel> { DefaultValue = DefaultValue.Mock };
        model.Setup(m => m.GetModelFilename(true)).Returns(path);
        var steel = new Mock<cDesignSteel>();
        steel.Setup(d => d.StartDesign()).Returns(1);
        model.SetupGet(m => m.DesignSteel).Returns(steel.Object);
        var concrete = new Mock<cDesignConcrete>();
        model.SetupGet(m => m.DesignConcrete).Returns(concrete.Object);
        var app = new Mock<cOAPI>();
        app.SetupGet(a => a.SapModel).Returns(model.Object);
        var session = new CsiSession(app.Object, new("sap2000-27", "", "SAP2000", ".sdb"), path, OpenMode.ReadWrite, 0);
        var outcomes = DesignRunner.Run(session, ["steel", "concrete"]);
        Assert.Equal(new[] { "Failed", "Skipped" }, outcomes.Select(o => o.Status));
        Assert.Equal(ModelIntegrity.Uncertain, session.Integrity);
        concrete.Verify(d => d.StartDesign(), Times.Never());
    }

    [Fact]
    public void CancellationBetweenDesignFamiliesPreservesCompletedOperationState()
    {
        using var cancellation = new CancellationTokenSource();
        string path = Path.GetFullPath("frame.sdb");
        var model = new Mock<cSapModel> { DefaultValue = DefaultValue.Mock };
        model.Setup(m => m.GetModelFilename(true)).Returns(path);
        var steel = new Mock<cDesignSteel>();
        steel.Setup(d => d.StartDesign()).Callback(cancellation.Cancel).Returns(0);
        steel.Setup(d => d.GetResultsAvailable()).Returns(true);
        model.SetupGet(m => m.DesignSteel).Returns(steel.Object);
        var concrete = new Mock<cDesignConcrete>();
        model.SetupGet(m => m.DesignConcrete).Returns(concrete.Object);
        var app = new Mock<cOAPI>();
        app.SetupGet(a => a.SapModel).Returns(model.Object);
        var session = new CsiSession(app.Object, new("sap2000-27", "", "SAP2000", ".sdb"), path, OpenMode.ReadWrite, 0);
        Assert.Throws<OperationCanceledException>(() => DesignRunner.Run(session, ["steel", "concrete"], cancellationToken: cancellation.Token));
        Assert.Equal(ModelIntegrity.Modified, session.Integrity);
        concrete.Verify(d => d.StartDesign(), Times.Never());
    }

    [Theory]
    [InlineData("inch", .0254)]
    [InlineData("ft", .3048)]
    [InlineData("micron", .000001)]
    [InlineData("mm", .001)]
    [InlineData("cm", .01)]
    [InlineData("m", 1)]
    public void GeometryUnitsAndOptionalInputs(string unit, double metre)
    {
        var g = GeometryFile.Read(new StringReader($"[units]\n{unit}\n[nodes]\n0\t1\t2\t\"_\"\t_\n" +
            "[frames]\n1\t@1\t_\tSection A\t000011\n@_\t@J1\tF\tSection A\t_\t000001\n"));
        Assert.Equal(metre, GeometryFile.Metres(g.Unit));
        Assert.Equal("_", g.Nodes[0].Name);
        Assert.Null(g.Nodes[0].Restraints);
        Assert.Equal("", g.Frames[0].Name);
        Assert.Equal(g.Frames[0].Start, g.Frames[0].End);
        Assert.Equal("@1", g.Frames[0].J);
        Assert.Null(g.Frames[1].Start);
        Assert.Equal("000001", g.Frames[1].End);
        Assert.Throws<McpException>(() => g.LocalIndex("2"));
        Assert.Equal("\"_\"", GeometryFile.EncodeName("_"));
    }

    [Theory]
    [InlineData("[units]\nyd\n[nodes]\n0\t0\t0\t_\t_")]
    [InlineData("[units]\nft\n[nodes]\nNaN\t0\t0\t_\t_")]
    [InlineData("[units]\nft\n[nodes]\n0\t0\t0\t\t_")]
    [InlineData("[units]\nft\n[areas]\n_\tS\t1\t2")]
    [InlineData("[units]\nft\n[frames]\n1\t2\tF\tS\t01001")]
    public void InvalidGeometryIsRejected(string input) =>
        Assert.Throws<McpException>(() => GeometryFile.Read(new StringReader(input)));

    [Fact]
    public void AcrossCaseExtremaKeepTheirOwnStepAndStation()
    {
        var table = new TableData(["Frame","Station","OutputCase","StepNum","P","M2"], 4, [
            "1","0","A","2","-7","30", "1","0","A","3","4","11",
            "1","0","B","9","-8","12", "1","1","B","9","2","0"]);
        var options = new ResultOptions(null,null,null,ResultEnvelope.AcrossCases,null,null);
        var summary = ResultEnvelopeTable.Reduce("Element Forces - Frames",table,options);
        Assert.Equal(8,summary.RowCount);
        Assert.Equal(new[] {"Frame","Station","Field","Extreme","Value","GoverningOutputCase","GoverningStepNum"},summary.FieldKeys);
        var records = summary.Cells.Chunk(summary.FieldKeys.Length).Select(r => string.Join("|",r)).ToArray();
        Assert.Contains("1|0|P|Min|-8|B|9",records);
        Assert.Contains("1|0|P|Max|4|A|3",records);
        Assert.Contains("1|0|M2|Max|30|A|2",records);
        Assert.Contains("1|1|P|Min|2|B|9",records);
        Assert.Equal(12,ResultEnvelopeTable.Reduce("Element Forces - Frames",table,options with {Envelope=ResultEnvelope.ByCase}).RowCount);
    }

    [Fact]
    public void OverlappingGroupUnionPreservesRepeatedPhysicalRows()
    {
        var a = new TableData(["P"],3,["1","1","2"]);
        var b = new TableData(["P"],4,["1","2","2","3"]);
        Assert.Equal(new[] {"1","1","2","2","3"},ResultEnvelopeTable.Union(a,b).Cells);
    }

    [Fact]
    public void GenericEnvelopeRequiresExplicitFieldRoles()
    {
        var custom = new TableData(["OutputCase","Index","Value"],2,["X","1","45", "Y","1","-12"]);
        var options = new ResultOptions(null,null,null,ResultEnvelope.AcrossCases,null,null);
        Assert.Throws<McpException>(() => ResultEnvelopeTable.Reduce("Custom",custom,options));
        Assert.Equal(2,ResultEnvelopeTable.Reduce("Custom",custom,options with {ValueFields=["Value"],LocationFields=["Index"]}).RowCount);
    }

    private delegate int Get(ref int count, ref string[] keys);
    private delegate int Set(ref string[] keys);

    [Fact]
    public void FailedDisplayReadRestoresBothSelections()
    {
        var db = new Mock<cDatabaseTables>();
        string[] cases = ["A"], combos = ["C"];
        db.Setup(d=>d.GetLoadCasesSelectedForDisplay(ref It.Ref<int>.IsAny,ref It.Ref<string[]>.IsAny))
            .Returns((Get)((ref int n,ref string[] v)=>{v=cases; n=v.Length; return 0;}));
        db.Setup(d=>d.GetLoadCombinationsSelectedForDisplay(ref It.Ref<int>.IsAny,ref It.Ref<string[]>.IsAny))
            .Returns((Get)((ref int n,ref string[] v)=>{v=combos; n=v.Length; return 0;}));
        db.Setup(d=>d.SetLoadCasesSelectedForDisplay(ref It.Ref<string[]>.IsAny))
            .Returns((Set)((ref string[] v)=>{cases=v;return 0;}));
        db.Setup(d=>d.SetLoadCombinationsSelectedForDisplay(ref It.Ref<string[]>.IsAny))
            .Returns((Set)((ref string[] v)=>{combos=v;return 0;}));
        var model = new Mock<cSapModel>();
        model.SetupGet(m=>m.DatabaseTables).Returns(db.Object);
        var app = new Mock<cOAPI>();
        app.SetupGet(a=>a.SapModel).Returns(model.Object);
        var session = new CsiSession(app.Object,new("etabs-23","","ETABS",".edb"),"",OpenMode.ReadOnly,0);
        Assert.Throws<IOException>(()=>ResultDisplay.WithSettings<int>(session,new([],[],null,null,null,null),_=>{
            Assert.Equal(new[] {""},cases);
            Assert.Equal(new[] {""},combos);
            throw new IOException("read failed");
        }));
        Assert.Equal(new[] {"A"},cases);
        Assert.Equal(new[] {"C"},combos);
    }

    private delegate int TypedNames(ref int count, ref string[] keys, eLoadCaseType type);
    private delegate int Statuses(ref int count, ref string[] keys, ref int[] values);

    [Theory]
    [InlineData("A", true)]   // not run
    [InlineData("B", true)]   // could not start
    [InlineData("C", false)]  // not finished: completed steps have results
    [InlineData("*", false)]  // at least one of them has results
    public void ExportOfCasesWithoutResultsSaysSo(string requested, bool rejected)
    {
        var db = new Mock<cDatabaseTables>();
        var loadCases = new Mock<cLoadCases>();
        loadCases.Setup(l=>l.GetNameList(ref It.Ref<int>.IsAny,ref It.Ref<string[]>.IsAny,It.IsAny<eLoadCaseType>()))
            .Returns((TypedNames)((ref int n,ref string[] v,eLoadCaseType _)=>{v=["A","B","C","D"]; n=4; return 0;}));
        var analyze = new Mock<cAnalyze>();
        analyze.Setup(a=>a.GetCaseStatus(ref It.Ref<int>.IsAny,ref It.Ref<string[]>.IsAny,ref It.Ref<int[]>.IsAny))
            .Returns((Statuses)((ref int n,ref string[] v,ref int[] s)=>{v=["A","B","C","D"]; s=[1,2,3,4]; n=4; return 0;}));
        var model = new Mock<cSapModel>();
        model.SetupGet(m=>m.DatabaseTables).Returns(db.Object);
        model.SetupGet(m=>m.LoadCases).Returns(loadCases.Object);
        model.SetupGet(m=>m.Analyze).Returns(analyze.Object);
        var app = new Mock<cOAPI>();
        app.SetupGet(a=>a.SapModel).Returns(model.Object);
        var session = new CsiSession(app.Object,new("etabs-23","","ETABS",".edb"),"",OpenMode.ReadOnly,0);
        var options = new ResultOptions([requested],null,null,null,null,null);
        if (!rejected) { Assert.Equal(7, ResultDisplay.WithSettings(session,options,_=>7)); return; }
        var error = Assert.Throws<McpException>(()=>ResultDisplay.WithSettings(session,options,_=>7));
        Assert.Contains($"'{requested}'", error.Message);
        Assert.Contains("run_analysis", error.Message);
        db.Verify(d=>d.SetLoadCasesSelectedForDisplay(ref It.Ref<string[]>.IsAny), Times.Never());
    }

    [Fact]
    public void EmptyFilterListsMeanNoFilter()
    {
        var none = new ResultOptions([], [], [], null, null, null).Normalized();
        Assert.False(none.Active);
        // Naming either cases or combinations still deselects the other kind.
        var cases = new ResultOptions(["A"], [], [], null, null, null).Normalized();
        Assert.Equal(new[] { "A" }, cases.Cases);
        Assert.Empty(cases.Combos!);
        Assert.Null(cases.Groups);
        var combos = new ResultOptions(null, ["C"], ["G"], null, null, null).Normalized();
        Assert.Null(combos.Cases);
        Assert.Equal(new[] { "C" }, combos.Combos);
        Assert.Equal(new[] { "G" }, combos.Groups);
    }

    [Fact]
    public void NothingSelectedForDisplayIsNotAReadFailure()
    {
        // ETABS 23 returns 1 and no names when nothing is selected, even with combinations defined.
        var db = new Mock<cDatabaseTables>();
        string[] cases = ["A"];
        var comboSets = new List<string[]>();
        db.Setup(d=>d.GetLoadCasesSelectedForDisplay(ref It.Ref<int>.IsAny,ref It.Ref<string[]>.IsAny))
            .Returns((Get)((ref int n,ref string[] v)=>{v=cases; n=v.Length; return 0;}));
        db.Setup(d=>d.GetLoadCombinationsSelectedForDisplay(ref It.Ref<int>.IsAny,ref It.Ref<string[]>.IsAny))
            .Returns((Get)((ref int n,ref string[] v)=>{n=0; return 1;}));
        db.Setup(d=>d.SetLoadCasesSelectedForDisplay(ref It.Ref<string[]>.IsAny))
            .Returns((Set)((ref string[] v)=>{cases=v;return 0;}));
        db.Setup(d=>d.SetLoadCombinationsSelectedForDisplay(ref It.Ref<string[]>.IsAny))
            .Returns((Set)((ref string[] v)=>{comboSets.Add(v);return 0;}));
        var defined = new Mock<cCombo>();
        defined.Setup(c=>c.GetNameList(ref It.Ref<int>.IsAny,ref It.Ref<string[]>.IsAny))
            .Returns((Get)((ref int n,ref string[] v)=>{v=["C"]; n=1; return 0;}));
        var model = new Mock<cSapModel>();
        model.SetupGet(m=>m.DatabaseTables).Returns(db.Object);
        model.SetupGet(m=>m.RespCombo).Returns(defined.Object);
        var app = new Mock<cOAPI>();
        app.SetupGet(a=>a.SapModel).Returns(model.Object);
        var session = new CsiSession(app.Object,new("etabs-23","","ETABS",".edb"),"",OpenMode.ReadOnly,0);
        foreach (string[] combos in new string[][] { [], ["C"] })
        {
            comboSets.Clear();
            Assert.Equal(7, ResultDisplay.WithSettings(session,new([],combos,null,null,null,null),_=>7));
            // Asking for none changes nothing. Asking for one selects it, then puts back nothing selected.
            Assert.Equal(combos.Length == 0 ? [] : new[] { "C", "" }, comboSets.Select(s => s.Single()));
        }
        Assert.Equal(new[] {"A"},cases);
        Assert.Equal(ModelIntegrity.Ready, session.Integrity);
    }

    [Fact]
    public void FailedDisplayRestorationMarksSessionUncertainAndPreservesOriginalFailure()
    {
        var db = new Mock<cDatabaseTables>();
        db.SetupSequence(d => d.SetLoadCasesSelectedForDisplay(ref It.Ref<string[]>.IsAny)).Returns(0).Returns(1);
        var model = new Mock<cSapModel>();
        model.SetupGet(m => m.DatabaseTables).Returns(db.Object);
        var app = new Mock<cOAPI>();
        app.SetupGet(a => a.SapModel).Returns(model.Object);
        var session = new CsiSession(app.Object, new("etabs-23", "", "ETABS", ".edb"), "", OpenMode.ReadWrite, 0);
        var original = new IOException("read failed");
        var error = Assert.Throws<McpException>(() => ResultDisplay.WithSettings<int>(session,
            new([], [], null, null, null, null), _ => throw original));
        Assert.Equal(ModelIntegrity.Uncertain, session.Integrity);
        Assert.Contains("could not be restored", session.IntegrityDetail);
        Assert.Same(original, Assert.IsType<AggregateException>(error.InnerException).InnerExceptions[0]);
    }
}
