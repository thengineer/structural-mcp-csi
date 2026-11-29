using CSiAPIv1;
using ModelContextProtocol;
using Moq;
using Xunit;

namespace CsiMcp.Tests;

public class ModelCreationTests
{
    [Fact]
    public void SapTemplatesForwardEveryOptionInNativeOrder()
    {
        var file = new Mock<cFile>(MockBehavior.Strict);
        file.Setup(f => f.NewBlank()).Returns(0);
        file.Setup(f => f.NewBeam(2, 8, false, "B")).Returns(0);
        file.Setup(f => f.New2DFrame(e2DFrameType.EccentricBraced, 2, 3, 4, 5, false, "B", "C", "Br")).Returns(0);
        file.Setup(f => f.New3DFrame(e3DFrameType.BeamSlab, 2, 3, 4, 5, 6, 7, false, "B", "C", "A", 8, 9)).Returns(0);
        file.Setup(f => f.NewWall(2, 3, 4, 5, false, "A")).Returns(0);
        file.Setup(f => f.NewSolidBlock(2, 3, 4, false, "S", 5, 6, 7)).Returns(0);

        ModelTemplate[] templates = [
            new BlankTemplate(), new BeamTemplate(2, 8, false, "B"),
            new Frame2DTemplate(e2DFrameType.EccentricBraced, 2, 3, 4, 5, false, "B", "C", "Br"),
            new Frame3DTemplate(e3DFrameType.BeamSlab, 2, 3, 4, 5, 6, 7, false, "B", "C", "A", 8, 9),
            new WallTemplate(2, 3, 4, 5, false, "A"), new SolidBlockTemplate(2, 3, 4, false, "S", 5, 6, 7)
        ];
        foreach (var template in templates)
        {
            template.CheckProduct("SAP2000");
            Assert.Equal(0, template.Create(file.Object));
        }
        file.VerifyAll();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EtabsTemplatesUseGridLineCountsAndDistinctStoryHeights(bool steelDeck)
    {
        var file = new Mock<cFile>(MockBehavior.Strict);
        EtabsBuildingTemplate template;
        if (steelDeck)
        {
            file.Setup(f => f.NewSteelDeck(2, 3, 4, 5, 6, 7, 8)).Returns(0);
            template = new SteelDeckTemplate { Stories = 2, TypicalStoryHeight = 3, BottomStoryHeight = 4,
                GridLinesX = 5, GridLinesY = 6, SpacingX = 7, SpacingY = 8 };
        }
        else
        {
            file.Setup(f => f.NewGridOnly(2, 3, 4, 5, 6, 7, 8)).Returns(0);
            template = new GridOnlyTemplate { Stories = 2, TypicalStoryHeight = 3, BottomStoryHeight = 4,
                GridLinesX = 5, GridLinesY = 6, SpacingX = 7, SpacingY = 8 };
        }
        Assert.Throws<McpException>(() => template.CheckProduct("SAP2000"));
        template.CheckProduct("ETABS");
        Assert.Equal(0, template.Create(file.Object));
        file.VerifyAll();
    }

    [Fact]
    public void OmittedSapOptionsUseTheNativeDefaults()
    {
        var file = new Mock<cFile>(MockBehavior.Strict);
        file.Setup(f => f.New3DFrame(e3DFrameType.BeamSlab, 2, 3, 4, 5, 6, 7, true, "Default", "Default",
            "Default", 4, 4)).Returns(0);
        file.Setup(f => f.NewSolidBlock(2, 3, 4, true, "Default", 5, 8, 10)).Returns(0);
        new Frame3DTemplate(e3DFrameType.BeamSlab, 2, 3, 4, 5, 6, 7).Create(file.Object);
        new SolidBlockTemplate(2, 3, 4).Create(file.Object);
        file.VerifyAll();
    }

    [Fact]
    public void FirstSaveReservesThePathAndPreservesExistingData()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.sdb");
        try
        {
            var file = new Mock<cFile>(MockBehavior.Strict);
            file.Setup(f => f.Save(path)).Callback(() =>
            {
                Assert.Throws<IOException>(() => CsiSessions.SaveNew(file.Object, path));
                File.WriteAllText(path, "native model");
            }).Returns(0);
            CsiSessions.SaveNew(file.Object, path);
            Assert.Throws<IOException>(() => CsiSessions.SaveNew(file.Object, path));
            Assert.Equal("native model", File.ReadAllText(path));
            file.Verify(f => f.Save(path), Times.Once);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(1, "")]
    [InlineData(0, "")]
    [InlineData(1, "partial")]
    public void FailedFirstSaveCleansUpOnlyTheEmptyReservation(int code, string contents)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.edb");
        try
        {
            var file = new Mock<cFile>();
            file.Setup(f => f.Save(path)).Callback(() => File.WriteAllText(path, contents)).Returns(code);
            Assert.Throws<McpException>(() => CsiSessions.SaveNew(file.Object, path));
            if (contents.Length > 0) Assert.Equal(contents, File.ReadAllText(path));
            else Assert.False(File.Exists(path));
        }
        finally { File.Delete(path); }
    }
}
