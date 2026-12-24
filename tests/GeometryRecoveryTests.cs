using CSiAPIv1;
using ModelContextProtocol;
using Moq;
using Xunit;

namespace CsiMcp.Tests;

public class GeometryRecoveryTests : IDisposable
{
    private delegate int Units(ref eForce force, ref eLength length, ref eTemperature temperature);
    private delegate int AddPoint(double x, double y, double z, ref string name, string userName, string csys, bool mergeOff, int mergeNumber);
    private delegate int Restraints(string name, ref bool[] values);
    private delegate int Names(ref int count, ref string[] names);
    private delegate int Coordinates(string name, ref double x, ref double y, ref double z, string csys);
    private delegate int Ends(string name, ref string i, ref string j);
    private delegate int SectionNames(ref int count, ref string[] names, eFramePropType type);

    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("csi-geometry-recovery-");
    private readonly Mock<cPointObj> _points = new();
    private readonly Mock<cFile> _file = new();
    private readonly Mock<cSapModel> _model = new();
    private readonly CsiSession _session;
    private readonly string _input;

    public GeometryRecoveryTests()
    {
        var app = new Mock<cOAPI>();
        var model = _model;
        app.SetupGet(a => a.SapModel).Returns(model.Object);
        model.SetupGet(m => m.PointObj).Returns(_points.Object);
        string modelPath = Path.Combine(_folder.FullName, "model.sdb");
        model.SetupGet(m => m.File).Returns(_file.Object);
        model.Setup(m => m.GetModelFilename(true)).Returns(modelPath);
        model.Setup(m => m.GetPresentUnits_2(ref It.Ref<eForce>.IsAny, ref It.Ref<eLength>.IsAny, ref It.Ref<eTemperature>.IsAny))
            .Returns((Units)((ref eForce force, ref eLength length, ref eTemperature temperature) => { length = eLength.ft; return 0; }));
        _points.Setup(p => p.AddCartesian(0, 0, 0, ref It.Ref<string>.IsAny, "P1", "Global", true, 0))
            .Returns((AddPoint)((double x, double y, double z, ref string name, string userName, string csys, bool mergeOff, int mergeNumber) => { name = userName; return 0; }));
        _session = new(app.Object, new("sap2000-27", "", "SAP2000", ".sdb"), modelPath, OpenMode.ReadWrite, 0);
        _input = Path.Combine(_folder.FullName, "points.tsv");
        File.WriteAllText(_input, "[units]\nft\n[nodes]\n0\t0\t0\tP1\t_\n2\t0\t0\tP2\t_\n");
    }

    [Theory]
    [InlineData(0, ModelIntegrity.Modified)]
    [InlineData(1, ModelIntegrity.Uncertain)]
    public void SuccessfulInsertionSavesWithoutRollingBackOnAnAmbiguousSave(int saveCode, ModelIntegrity expected)
    {
        File.WriteAllText(_input, "[units]\nft\n[nodes]\n0\t0\t0\tP1\t_\n");
        _points.Setup(p => p.GetRestraint("P1", ref It.Ref<bool[]>.IsAny))
            .Returns((Restraints)((string name, ref bool[] values) => { values = new bool[6]; return 0; }));
        _file.Setup(f => f.Save(_session.ModelPath)).Returns(saveCode);
        if (saveCode == 0) Assert.True(File.Exists(GeometryImport.Add(_session, _input)));
        else Assert.Throws<McpException>(() => GeometryImport.Add(_session, _input));
        _file.Verify(f => f.Save(_session.ModelPath), Times.Once());
        _points.Verify(p => p.DeleteSpecialPoint("P1", eItemType.Objects), Times.Never());
        Assert.Single(_folder.GetFiles("*.resolved.*.tsv"));
        Assert.Equal(expected, _session.Integrity);
    }

    [Theory]
    [InlineData(0, ModelIntegrity.Ready)]
    [InlineData(1, ModelIntegrity.Uncertain)]
    public void FailedRollbackMarksUncertainOnlyWhenRestorationCannotBeEstablished(int deleteCode, ModelIntegrity expected)
    {
        _points.Setup(p => p.GetRestraint("P1", ref It.Ref<bool[]>.IsAny)).Returns(1);
        _points.Setup(p => p.DeleteSpecialPoint("P1", eItemType.Objects)).Returns(deleteCode);
        Assert.Throws<McpException>(() => GeometryImport.Add(_session, _input));
        Assert.Equal(expected, _session.Integrity);
        _points.Verify(p => p.DeleteSpecialPoint("P1", eItemType.Objects), Times.Once());
        Assert.Single(_folder.GetFiles());
    }

    [Theory]
    [InlineData("sap2000-27", "SAP2000", false, true)]
    [InlineData("sap2000-27", "SAP2000", true, false)]
    [InlineData("etabs-23", "ETABS", false, false)]
    public void FailedPointSaysWhatIsInTheModelAndExplainsOnlyTheKnownCase(string id, string product, bool visible, bool explains)
    {
        var app = new Mock<cOAPI>();
        app.SetupGet(a => a.SapModel).Returns(_model.Object);
        app.Setup(a => a.Visible()).Returns(visible);
        var session = new CsiSession(app.Object, new(id, "", product, ".sdb"), _session.ModelPath, OpenMode.ReadWrite, 0);
        // CSI adds the point under its own name, reports a failure and returns no name.
        string[] listed = ["7"];
        _points.Setup(p => p.GetNameList(ref It.Ref<int>.IsAny, ref It.Ref<string[]>.IsAny))
            .Returns((Names)((ref int count, ref string[] names) => { names = listed; count = listed.Length; return 0; }));
        _points.Setup(p => p.AddCartesian(0, 0, 0, ref It.Ref<string>.IsAny, "P1", "Global", true, 0))
            .Returns((AddPoint)((double x, double y, double z, ref string name, string userName, string csys, bool mergeOff, int mergeNumber) => { listed = ["7", "8"]; return 1; }));
        var error = Assert.Throws<McpException>(() => GeometryImport.Add(session, _input));
        Assert.StartsWith("object_add_failed: Geometry import failed: Add point 1 failed (CSI return code 1).", error.Message);
        Assert.Contains($"{product} reported a failure but added point '8'.", error.Message);
        Assert.Equal(explains, error.Message.Contains("visible=true", StringComparison.Ordinal));
        Assert.DoesNotContain("..", error.Message);
        Assert.Equal(ModelIntegrity.Uncertain, session.Integrity);
    }

    [Fact]
    public void RefusedDuplicateFrameNamesTheExistingFrameAndLeavesTheSessionUsable()
    {
        var frames = new Mock<cFrameObj>();
        var sections = new Mock<cPropFrame>();
        _model.SetupGet(m => m.FrameObj).Returns(frames.Object);
        _model.SetupGet(m => m.PropFrame).Returns(sections.Object);
        sections.Setup(s => s.GetNameList(ref It.Ref<int>.IsAny, ref It.Ref<string[]>.IsAny, It.IsAny<eFramePropType>()))
            .Returns((SectionNames)((ref int count, ref string[] names, eFramePropType type) => { names = ["W14"]; count = 1; return 0; }));
        frames.Setup(f => f.GetNameList(ref It.Ref<int>.IsAny, ref It.Ref<string[]>.IsAny))
            .Returns((Names)((ref int count, ref string[] names) => { names = ["B7"]; count = 1; return 0; }));
        frames.Setup(f => f.GetPoints("B7", ref It.Ref<string>.IsAny, ref It.Ref<string>.IsAny))
            .Returns((Ends)((string name, ref string i, ref string j) => { i = "20"; j = "10"; return 0; }));
        frames.Setup(f => f.AddByPoint("P1", "P2", ref It.Ref<string>.IsAny, "W14", "")).Returns(1);
        var located = new Dictionary<string, double> { ["P1"] = 0, ["P2"] = 2, ["10"] = 0, ["20"] = 2 };
        _points.Setup(p => p.AddCartesian(2, 0, 0, ref It.Ref<string>.IsAny, "P2", "Global", true, 0))
            .Returns((AddPoint)((double x, double y, double z, ref string name, string userName, string csys, bool mergeOff, int mergeNumber) => { name = userName; return 0; }));
        _points.Setup(p => p.GetRestraint(It.IsAny<string>(), ref It.Ref<bool[]>.IsAny))
            .Returns((Restraints)((string name, ref bool[] values) => { values = new bool[6]; return 0; }));
        _points.Setup(p => p.GetCoordCartesian(It.IsAny<string>(), ref It.Ref<double>.IsAny, ref It.Ref<double>.IsAny, ref It.Ref<double>.IsAny, "Global"))
            .Returns((Coordinates)((string name, ref double x, ref double y, ref double z, string csys) => { x = located[name]; return 0; }));
        File.WriteAllText(_input, "[units]\nft\n[nodes]\n0\t0\t0\tP1\t_\n2\t0\t0\tP2\t_\n[frames]\n1\t2\t_\tW14\n");
        var error = Assert.Throws<McpException>(() => GeometryImport.Add(_session, _input));
        Assert.Contains("frame 'B7' already has its ends at these two locations", error.Message);
        Assert.DoesNotContain("could not be verified", error.Message);
        _points.Verify(p => p.DeleteSpecialPoint("P2", eItemType.Objects), Times.Once());
        Assert.Equal(ModelIntegrity.Ready, _session.Integrity);
    }

    [Fact]
    public void CancellationRollsBackCreatedPointsBeforeReturning()
    {
        using var cancellation = new CancellationTokenSource();
        _points.Setup(p => p.GetRestraint("P1", ref It.Ref<bool[]>.IsAny))
            .Returns((Restraints)((string name, ref bool[] values) =>
            {
                values = new bool[6];
                cancellation.Cancel();
                return 0;
            }));
        Assert.Throws<OperationCanceledException>(() => GeometryImport.Add(_session, _input, cancellation.Token));
        _points.Verify(p => p.DeleteSpecialPoint("P1", eItemType.Objects), Times.Once());
        _points.Verify(p => p.AddCartesian(2, 0, 0, ref It.Ref<string>.IsAny, "P2", "Global", true, 0), Times.Never());
        Assert.Equal(ModelIntegrity.Ready, _session.Integrity);
        Assert.Single(_folder.GetFiles());
    }

    public void Dispose()
    {
        foreach (var file in _folder.EnumerateFiles()) file.Delete();
        _folder.Delete();
    }
}
