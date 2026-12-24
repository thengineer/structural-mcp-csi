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
            new Frame2DTemplate(FrameType2D.EccentricBraced, 2, 3, 4, 5, false, "B", "C", "Br"),
            new Frame3DTemplate(FrameType3D.BeamSlab, 2, 3, 4, 5, 6, 7, false, "B", "C", "A", 8, 9),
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
        new Frame3DTemplate(FrameType3D.BeamSlab, 2, 3, 4, 5, 6, 7).Create(file.Object);
        new SolidBlockTemplate(2, 3, 4).Create(file.Object);
        file.VerifyAll();
    }

    [Fact]
    public void TemplateArgumentsBindToTheirRecords()
    {
        var frame = Template("""{"type":"frame2D","frameType":"EccentricBraced","stories":2,"storyHeight":3,"bays":4,"bayWidth":5,"Brace":"Br"}""");
        Assert.Equal(new Frame2DTemplate(FrameType2D.EccentricBraced, 2, 3, 4, 5, Brace: "Br"), frame);
        Assert.Equal(new SteelDeckTemplate { Stories = 2, TypicalStoryHeight = 3, BottomStoryHeight = 4,
            GridLinesX = 5, GridLinesY = 6, SpacingX = 7, SpacingY = 8 },
            Template("""{"spacingY":8,"type":"SteelDeck","stories":2,"typicalStoryHeight":3,"bottomStoryHeight":4,"gridLinesX":5,"gridLinesY":6,"spacingX":7}"""));
        Assert.IsType<BlankTemplate>(Template("""{"type":"blank"}"""));
    }

    [Theory]
    [InlineData("""{"spans":2}""", "template needs type: blank, beam, frame2D, frame3D, wall, solidBlock, gridOnly, steelDeck.")]
    [InlineData("""{"type":"frame9"}""", "Unknown template type 'frame9'. Use blank, beam, frame2D, frame3D, wall, solidBlock, gridOnly, steelDeck.")]
    [InlineData("""{"type":"frame2D","frameType":"PortalFrame","stories":1,"storyHeight":3,"bayWidth":5}""", "frame2D needs bays.")]
    [InlineData("""{"type":"frame2D","frameType":"PortalFrame","stories":1,"storyHeight":3,"bay":2,"bayWidth":5}""",
        "frame2D: unknown field 'bay'. Fields: frameType, stories, storyHeight, bays, bayWidth, restraint, beam, column, brace.")]
    [InlineData("""{"type":"frame2D","frameType":"Portal"}""", "frame2D.frameType must be PortalFrame | ConcentricBraced | EccentricBraced.")]
    [InlineData("""{"type":"beam","spans":2.5,"spanLength":3}""", "beam.spans must be an integer.")]
    [InlineData("""{"type":"beam","spans":2,"spanLength":"3m"}""", "beam.spanLength must be a number.")]
    [InlineData("""{"type":"beam","spans":2,"spanLength":3,"beam":null}""", "beam.beam must be a string.")]
    [InlineData("""{"type":"wall","restraint":"yes"}""", "wall.restraint must be true or false.")]
    [InlineData("""{"type":"gridOnly","stories":2}""", "gridOnly needs typicalStoryHeight, bottomStoryHeight, gridLinesX, gridLinesY, spacingX, spacingY.")]
    [InlineData("""{"type":"blank","stories":2}""", "blank takes no fields; got 'stories'.")]
    public void TemplateArgumentErrorsNameTheField(string json, string message) =>
        Assert.Equal("invalid_input: " + message, Assert.Throws<McpException>(() => Template(json)).Message);

    [Fact]
    public void SchemaTemplateTypesMatchTheRecords()
    {
        var allowed = typeof(TemplateArguments).GetProperty(nameof(TemplateArguments.Type))!
            .GetCustomAttributes(typeof(System.ComponentModel.DataAnnotations.AllowedValuesAttribute), false)
            .Cast<System.ComponentModel.DataAnnotations.AllowedValuesAttribute>().Single().Values;
        Assert.Equal(ModelTemplate.Types.Keys, allowed.Cast<string>());
    }

    private static ModelTemplate Template(string json) =>
        ModelTemplate.From(System.Text.Json.JsonSerializer.Deserialize<TemplateArguments>(json, McpJsonUtilities.DefaultOptions));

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
