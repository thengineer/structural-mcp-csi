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

    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("csi-geometry-recovery-");
    private readonly Mock<cPointObj> _points = new();
    private readonly Mock<cFile> _file = new();
    private readonly CsiSession _session;
    private readonly string _input;

    public GeometryRecoveryTests()
    {
        var app = new Mock<cOAPI>();
        var model = new Mock<cSapModel>();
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
