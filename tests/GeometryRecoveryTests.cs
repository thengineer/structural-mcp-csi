using CSiAPIv1;
using ModelContextProtocol;
using Moq;
using Xunit;

namespace CsiMcp.Tests;

public class GeometryRecoveryTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("csi-geometry-recovery-");
    private readonly FakeGeometry _csi = new();
    private readonly CsiSession _session;
    private readonly string _input;

    public GeometryRecoveryTests()
    {
        _session = Session("etabs-23", "ETABS");
        _input = Path.Combine(_folder.FullName, "points.tsv");
        Write("[nodes]\n0\t0\t0\tP1\t_\n2\t0\t0\tP2\t_\n");
    }

    private CsiSession Session(string id, string product, bool visible = false)
    {
        var app = new Mock<cOAPI>();
        app.SetupGet(a => a.SapModel).Returns(_csi.Model.Object);
        app.Setup(a => a.Visible()).Returns(visible);
        string path = Path.Combine(_folder.FullName, "model.sdb");
        _csi.Model.Setup(m => m.GetModelFilename(true)).Returns(path);
        return new(app.Object, new(id, "", product, ".sdb"), path, OpenMode.ReadWrite, 0);
    }

    [Fact]
    public void GeometryIsReadOnlyFromAnAbsolutePath()
    {
        var error = Assert.Throws<McpException>(() => GeometryImport.Add(_session, "points.tsv"));
        Assert.StartsWith("invalid_path: 'points.tsv' is not an absolute path.", error.Message);
    }

    private void Write(string rows) => File.WriteAllText(_input, "[units]\nm\n" + rows);
    private string[] Add() => GeometryImport.Add(_session, _input).Split('\n');
    private string Refused() => Assert.Throws<McpException>(() => GeometryImport.Add(_session, _input)).Message;

    private void AssertRestored()
    {
        Assert.Equal(_csi.Original, _csi.Everything);
        Assert.Equal(ModelIntegrity.Ready, _session.Integrity);
        _csi.File.Verify(f => f.Save(It.IsAny<string>()), Times.Never());
        Assert.Single(_folder.GetFiles());
    }

    [Theory]
    [InlineData(0, ModelIntegrity.Modified)]
    [InlineData(1, ModelIntegrity.Uncertain)]
    public void SuccessfulInsertionSavesWithoutRollingBackOnAnAmbiguousSave(int saveCode, ModelIntegrity expected)
    {
        _csi.File.Setup(f => f.Save(_session.ModelPath)).Returns(saveCode);
        // Nothing unusual happened, so the result is only the path.
        if (saveCode == 0) Assert.True(File.Exists(Assert.Single(Add())));
        else Refused();
        _csi.File.Verify(f => f.Save(_session.ModelPath), Times.Once());
        Assert.Equal(["P1", "P2"], _csi.Points.Keys);
        Assert.Single(_folder.GetFiles("*.resolved.*.tsv"));
        Assert.Equal(expected, _session.Integrity);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedRollbackMarksUncertainOnlyWhenRestorationCannotBeEstablished(bool stuck)
    {
        _csi.RestraintReadCode = 1;
        _csi.Stuck = stuck ? ["P1"] : [];
        string error = Refused();
        Assert.Contains("Node row 1: Read restraints failed (CSI return code 1).", error);
        Assert.Contains("Node row 2: Read restraints failed (CSI return code 1).", error);
        if (stuck)
        {
            Assert.Contains("Still in the model: point 'P1'.", error);
            Assert.DoesNotContain("Nothing was added", error);
            Assert.Equal(ModelIntegrity.Uncertain, _session.Integrity);
        }
        else AssertRestored();
    }

    [Theory]
    [InlineData("sap2000-27", "SAP2000", false, true)]
    [InlineData("sap2000-27", "SAP2000", true, false)]
    [InlineData("etabs-23", "ETABS", false, false)]
    public void FailedPointSaysWhatIsInTheModelAndExplainsOnlyTheKnownCase(string id, string product, bool visible, bool explains)
    {
        var session = Session(id, product, visible);
        // CSI adds the point under its own name, reports a failure and returns no name.
        _csi.AddsPointsButReports = 1;
        var error = Assert.Throws<McpException>(() => GeometryImport.Add(session, _input));
        Assert.StartsWith("object_add_failed: Geometry import failed. Still in the model: point '1'.", error.Message);
        Assert.Contains($"Node row 1: {product} reported a failure (CSI return code 1) but added point '1'.", error.Message);
        Assert.Equal(explains, error.Message.Contains("visible=true", StringComparison.Ordinal));
        Assert.DoesNotContain("..", error.Message);
        Assert.Single(_csi.Points);
        Assert.Equal(ModelIntegrity.Uncertain, session.Integrity);
    }

    [Fact]
    public void EveryRefusedRowIsReportedWithItsLikelyReasonAndNothingIsAdded()
    {
        _csi.Existing("10", 0, 0, 0).Existing("20", 6, 0, 0).ExistingFrame("B7", "20", "10");
        // Rows 2 and 3 are 1.6 mm apart in the file, but ETABS moves both onto the story between them.
        _csi.Story = 0;
        Write("[nodes]\n0\t0\t0\t_\t_\n6\t0\t0.0008\t_\t_\n6\t0\t-0.0008\t_\t_\n6\t5\t0\t_\t_\n" +
            "[frames]\n1\t2\t_\tW14\n2\t3\t_\tW14\n2\t4\tOK\tW14\n4\t2\t_\tW14\n@20\t4\t_\tNOTE\n");
        _csi.RefusedSection = "NOTE";
        string[] lines = Refused().Split('\n');
        Assert.Equal("duplicate_object: Geometry import failed. Nothing was added. 4 of 9 rows failed.", lines[0]);
        Assert.Equal("Frame row 1 (1 to 2): ETABS refused it (CSI return code 1). Likely reason: frame 'B7' already has its ends at these two locations.", lines[1]);
        Assert.Equal("Frame row 2 (2 to 3): ETABS reported success but created no frame. Likely reason: its ends are 0 m apart, within the model's merge tolerance (0.001 m).", lines[2]);
        Assert.Equal("Frame row 4 (4 to 2): ETABS refused it (CSI return code 1). Likely reason: frame row 3 of this file already has its ends at these two locations.", lines[3]);
        Assert.StartsWith("Frame row 5 (@20 to 4): ETABS refused it (CSI return code 1). Likely reason: frame row 3", lines[4]);
        Assert.Equal(5, lines.Length);
        AssertRestored();
    }

    [Fact]
    public void ARefusalWithoutAKnownCauseSaysSo()
    {
        _csi.RefusedSection = "NOTE";
        Write("[nodes]\n0\t0\t0\t_\t_\n6\t0\t0\t_\t_\n[frames]\n1\t2\t_\tNOTE\n");
        Assert.EndsWith("ETABS refused it (CSI return code 1). No likely reason was found.", Refused());
        AssertRestored();
    }

    [Fact]
    public void RefusedAreasAreExplained()
    {
        Write("[nodes]\n0\t0\t0\t_\t_\n2\t0\t0\t_\t_\n2\t2\t0\t_\t_\n0\t2\t0\t_\t_\n4\t0\t0\t_\t_\n" +
            "2\t2\t0.5\t_\t_\n4\t0.005\t0\t_\t_\n" +
            "[areas]\n_\tSlab\t1\t2\t3\t4\n_\tSlab\t3\t2\t1\t4\n_\tSlab\t1\t2\t7\n_\tSlab\t1\t6\t2\t4\n");
        // A nearly flat triangle and a warped crossing, which the two programs treat differently.
        _csi.PhantomArea = outline => outline.Length == 3 || outline[1] == "6";
        string[] lines = Refused().Split('\n');
        Assert.Contains("Likely reason: area row 1 of this file already has its corners at these locations.", lines[1]);
        Assert.Contains("created no area. Likely reason: its points lie on or almost on one line.", lines[2]);
        Assert.Contains("created no area. Likely reason: its outline crosses itself between points 1-2 and 3-4.", lines[3]);
        AssertRestored();
    }

    [Theory]
    [InlineData("000011\t000001", "000001", "000011")]
    [InlineData("_\t000001", "000001", "000000")]
    [InlineData("000011\t_", "000000", "000011")]
    public void ReleasesStayAtTheirPointsWhenCsiSwapsTheEnds(string releases, string atLeft, string atRight)
    {
        _csi.SwapsEnds = true;
        Write($"[nodes]\n6\t0\t0\tRight\t_\n0\t0\t0\tLeft\t_\n[frames]\n1\t2\tB\tW14\t{releases}\n");
        string[] result = Add();
        Assert.Equal("1 frame orientation was normalized by ETABS. See the resolved file.", result[1]);
        Assert.Equal(2, result.Length);
        Assert.Contains($"@Left\t@Right\tB\tW14\t{atLeft}\t{atRight}", File.ReadAllText(result[0]));
        Assert.Equal((atLeft, atRight), _csi.Releases["B"]);
        Assert.Equal(ModelIntegrity.Modified, _session.Integrity);
    }

    [Fact]
    public void EndsAtAnotherPointAreStillAnError()
    {
        _csi.Existing("X", 9, 9, 9);
        _csi.ConnectsTo = "X";
        Write("[nodes]\n0\t0\t0\tA\t_\n6\t0\t0\tB\t_\n[frames]\n1\t2\t_\tW14\n");
        string error = Refused();
        Assert.StartsWith("readback_mismatch: ", error);
        Assert.Contains("connected the frame from point 'A' to 'X', requested 'A' to 'B'", error);
        AssertRestored();
    }

    [Fact]
    public void PropertiesCsiDidNotKeepAreReported()
    {
        _csi.IgnoresRestraints = true;
        Write("[nodes]\n0\t0\t0\t_\t111000\n");
        Assert.Contains("Node row 1: ETABS stored restraints as '000000', requested '111000'.", Refused());
        AssertRestored();
    }

    [Fact]
    public void AnObjectThatDisappearsBeforeTheEndIsReported()
    {
        _csi.Vanishes = "P1";
        Assert.Contains("Node row 1: ETABS does not list the new point 'P1'.", Refused());
        AssertRestored();
    }

    [Theory]
    [InlineData(4.0005, true)]
    [InlineData(4, false)]
    public void PointsMovedOntoAStoryAndOverlapsAreMentioned(double z, bool moved)
    {
        _csi.Existing("10", 1, 1, 4);
        _csi.Story = 4;
        Write(FormattableString.Invariant($"[nodes]\n1\t1\t{z}\t_\t_\n5\t5\t4\t_\t_\n"));
        string[] notes = Add()[1..];
        if (moved) Assert.Equal("1 point was moved by ETABS within the model's merge tolerance (0.001 m). See the resolved file.", notes[0]);
        Assert.Equal("1 new point shares its location with another point and was not merged.", notes[^1]);
        Assert.Equal(moved ? 2 : 1, notes.Length);
    }

    [Fact]
    public void APointFarFromTheRequestedLocationIsAnError()
    {
        _csi.Offset = 0.5;
        Write("[nodes]\n1\t2\t3\t_\t_\n");
        Assert.Contains("ETABS put the point at (1.5, 2, 3) m, requested (1, 2, 3) m.", Refused());
        AssertRestored();
    }

    [Fact]
    public void RowsThatUseAFailedNodeAreCountedNotTried()
    {
        _csi.RefusedPoint = "BAD";
        Write("[nodes]\n0\t0\t0\tBAD\t_\n6\t0\t0\t_\t_\n[frames]\n1\t2\t_\tW14\n");
        string error = Refused();
        Assert.Contains("1 of 3 rows failed. 1 more that uses a failed node was not tried.", error);
        AssertRestored();
    }

    [Fact]
    public void AllFileMistakesAreReportedAtOnceBeforeAnythingIsCreated()
    {
        _csi.Existing("OLD", 9, 9, 9);
        Write("[nodes]\n0\t0\t0\tOLD\t_\nx\t0\t0\t_\t_\n6\t0\t0\t_\t_\n" +
            "[frames]\n1\t3\t_\tW15\n1\t9\t_\tW14\n1\t1\t_\tW14\n1\t3\t_\tW14\t01\n@NO\t3\t_\tW14\n");
        string[] lines = Refused().Split('\n');
        Assert.Equal("invalid_geometry_file: 7 problems in the geometry file. Nothing was added.", lines[0]);
        Assert.Equal(8, lines.Length);
        Assert.Contains("Line 5: Invalid coordinate 'x'.", lines);
        Assert.Contains("Line 11: Invalid mask '01'.", lines);
        Assert.Contains("Node row 1: Duplicate point name 'OLD'.", lines);
        Assert.Contains(lines, l => l.StartsWith("Frame row 1: Unknown frame section 'W15'.", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("Frame row 2: Unknown local point '9'.", StringComparison.Ordinal));
        Assert.Contains("Frame row 3: Frame endpoints must be distinct.", lines);
        // The row with the bad mask still counts, so later rows keep their numbers.
        Assert.Contains("Frame row 5: Unknown existing point '@NO'.", lines);
        AssertRestored();
        Assert.Equal(0, _csi.AddCalls);
    }

    [Fact]
    public void ShapesBothProgramsDropAreRejectedBeforeTheModelChanges()
    {
        _csi.Existing("OLD", 6, 0, 0);
        Write("[nodes]\n0\t0\t0\t_\t_\n2\t0\t0\t_\t_\n2\t2\t0\t_\t_\n0\t2\t0\t_\t_\n2\t0.0005\t0\t_\t_\n" +
            "[frames]\n2\t5\t_\tW14\n1\t@OLD\t_\tW14\n[areas]\n_\tSlab\t1\t2\t@OLD\n_\tSlab\t1\t3\t2\t4\n_\tSlab\t1\t2\t3\t4\n");
        Assert.Equal(["invalid_geometry_file: 3 problems in the geometry file. Nothing was added.",
            "Frame row 1 (2 to 5): Too short for a frame: its ends are 0.0005 m apart, within the model's merge tolerance (0.001 m).",
            "Area row 1 (1, 2, @OLD): Not an area: its points lie on or almost on one line.",
            "Area row 2 (1, 3, 2, 4): Not an area: its outline crosses itself between points 1-2 and 3-4."], Refused().Split('\n'));
        Assert.Equal(0, _csi.AddCalls);
    }

    [Fact]
    public void ACornerConnectedToAnotherPointAtTheSameLocationIsMentioned()
    {
        _csi.Existing("OLD", 0, 0, 0);
        Write("[nodes]\n0\t0\t0\tNEW\t111000\n6\t0\t0\tFAR\t_\n[frames]\n1\t2\tB\tW14\t000011\t000001\n");
        string[] result = Add();
        Assert.StartsWith("1 frame or area corner was connected by ETABS to another point at the same location", result[1]);
        Assert.StartsWith("1 new point shares", result[2]);
        Assert.Equal(3, result.Length);
        Assert.Contains("@OLD\t@FAR\tB\tW14\t000011\t000001", File.ReadAllText(result[0]));
    }

    [Fact]
    public void ThePointEtabsKeepsAfterDeletingATriangleIsRemoved()
    {
        _csi.RefusedSection = "NOTE";
        Write("[nodes]\n0\t0\t0\t_\t_\n2\t0\t0\t_\t_\n2\t2\t0\t_\t_\n[frames]\n1\t2\t_\tNOTE\n[areas]\n_\tSlab\t1\t2\t3\n");
        Assert.Contains("Nothing was added. 1 of 5 rows failed.", Refused());
        AssertRestored();
    }

    [Fact]
    public void LongProblemListsAreCut()
    {
        Write("[nodes]\n" + string.Concat(Enumerable.Repeat("0 0 0 _ _\n", 12)));
        string[] lines = Refused().Split('\n');
        Assert.Equal(12, lines.Length);
        Assert.Equal("and 2 more.", lines[^1]);
    }

    [Fact]
    public void AnUnknownSectionMarkerDoesNotCauseMoreErrors()
    {
        Write("[points]\n0\t0\t0\t_\t_\n6\t0\t0\t_\t_\n[frames]\n1\t2\t_\tW14\n");
        Assert.Equal("invalid_geometry_file: Line 3: Unknown section '[points]'. Use [units], [nodes], [frames] or [areas].", Refused());
    }

    [Fact]
    public void CancellationRollsBackCreatedPointsBeforeReturning()
    {
        using var cancellation = new CancellationTokenSource();
        _csi.OnAdd = cancellation.Cancel;
        Assert.Throws<OperationCanceledException>(() => GeometryImport.Add(_session, _input, cancellation.Token));
        Assert.Equal(1, _csi.AddCalls);
        AssertRestored();
    }

    public void Dispose()
    {
        foreach (var file in _folder.EnumerateFiles()) file.Delete();
        _folder.Delete();
    }
}
