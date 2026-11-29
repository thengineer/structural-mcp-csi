using System.Text;
using ModelContextProtocol;
using Xunit;

namespace CsiMcp.Tests;

public class ModelVersionTests
{
    private static byte[] Header(string product, string second, string third) =>
        Encoding.ASCII.GetBytes($"{product,-16}{second,-16}{third,-16}");

    [Theory]
    [InlineData("SAP2000", "27.1.0", "27.00", "a.sdb", "SAP2000", "27.1.0")]
    [InlineData("ETABS", "16.28", "17.0.0", "a.EDB", "ETABS", "17.0.0")]
    [InlineData("ETABS 2016", "16.05", "16.0.3", "a.edb", "ETABS", "16.0.3")]
    [InlineData("SAFE", "22.00", "22.2.1", "a.fdb", "SAFE", "22.2.1")]
    [InlineData("SAP2000", "27.2.1.3456", "27.00", "a.sdb", "SAP2000", "27.2.1.3456")]
    public void ReadsProductSpecificHeader(string label, string second, string third, string path, string product, string saved)
    {
        using var stream = new MemoryStream(Header(label, second, third));
        Assert.Equal(new ModelFileVersion(product, Version.Parse(saved)), ModelFileVersion.Read(stream, path));
    }

    [Theory]
    [InlineData("CSiBridge", "25.0.1", "25.00", "a.bdb")]
    [InlineData("SAP2000", "27.1.0", "27.00", "a.edb")]
    [InlineData("ETABS", "23.3.2", "23.30", "a.edb")]
    [InlineData("ETABS", "23.30", "bad23.3.2", "a.edb")]
    public void UnknownOrConflictingLayoutsAreRejected(string product, string second, string third, string path)
    {
        using var stream = new MemoryStream(Header(product, second, third));
        Assert.Throws<McpException>(() => ModelFileVersion.Read(stream, path));
        using var truncated = new MemoryStream(Header(product, second, third)[..47]);
        Assert.Throws<McpException>(() => ModelFileVersion.Read(truncated, path));
    }

    private static Installation Sap(string release) =>
        new($"sap2000-{release}", "", "SAP2000", ".sdb", Version.Parse(release));

    private static ModelOpenPlan Plan(string saved, Installation[] installed, string? id = null) =>
        ModelOpenPlan.Prepare(Path.GetFullPath("model.sdb"), new("SAP2000", Version.Parse(saved)), id, OpenMode.ReadOnly, installed);

    [Fact]
    public void SelectsExactReleaseOrNearestNumericUpgrade()
    {
        var exact = Sap("27.2.1.3000");
        var next = Sap("27.2.2.4000");
        Installation[] installed = [Sap("27.10.0"), next, Sap("27.1.0"), exact];
        var plan = Plan("27.2.1", installed);
        Assert.Equal(exact, plan.Installation);
        Assert.False(plan.IsUpgrade);
        Assert.True(Plan("27.2.1", installed, next.Id).IsUpgrade);
        Assert.True(Plan("27.2.0", installed).IsUpgrade);
        Assert.Equal(exact, Plan("27.2.0", installed).Installation);
        Assert.Throws<McpException>(() => Plan("27.10.1", installed));
        var older = Assert.Throws<McpException>(() => Plan("27.2.1", installed, "sap2000-27.1.0"));
        Assert.Contains(exact.Id, older.Message);
    }

    [Fact]
    public void ComparesFourthComponentOnlyWhenRecordedAndRequiresKnownVersion()
    {
        var a = Sap("27.2.1.9");
        var b = Sap("27.2.1.10");
        Assert.False(Plan("27.2.1.10", [a, b]).IsUpgrade);
        Assert.True(Plan("27.2.1.9", [b]).IsUpgrade);
        Assert.Throws<McpException>(() => Plan("27.2.1.10", [a]));
        Assert.Throws<McpException>(() => Plan("27.2.1.9", [Sap("27.2.1")]));
        Assert.Throws<McpException>(() => Plan("27.2.1", [a with { ExecutableVersion = null }], a.Id));
        Assert.Throws<McpException>(() => Plan("27.2.1", [b with { Product = "ETABS" }], b.Id));
    }

    [Theory]
    [InlineData(OpenMode.ReadOnly)]
    [InlineData(OpenMode.ReadOnlyWithAnalysis)]
    [InlineData(OpenMode.ReadWrite)]
    public void UpgradeDestinationIsBoundToModeAndNeverOverwritesACopy(OpenMode mode)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            string source = Path.Combine(folder.FullName, "model.sdb");
            byte[] data = Header("SAP2000", "22.0.0", "22.00");
            File.WriteAllBytes(source, data);
            var plan = ModelOpenPlan.Prepare(source, ModelFileVersion.Read(source), null, mode, [Sap("27.1.0")]);
            if (mode == OpenMode.ReadWrite) Assert.Equal(source, plan.UpgradeDestination("inPlace", null));
            else Assert.Throws<McpException>(() => plan.UpgradeDestination("inPlace", null));
            Assert.Throws<McpException>(() => plan.UpgradeDestination("copy", source));
            string copy = plan.UpgradeDestination("copy", null);
            plan.CopyForUpgrade(copy);
            Assert.Equal(data, File.ReadAllBytes(source));
            Assert.Equal(data, File.ReadAllBytes(copy));
            Assert.Throws<IOException>(() => plan.CopyForUpgrade(copy));
            File.WriteAllBytes(source, Header("SAP2000", "27.0.1", "27.00"));
            string another = Path.Combine(folder.FullName, "another.sdb");
            Assert.Throws<McpException>(() => plan.CopyForUpgrade(another));
            Assert.False(File.Exists(another));
        }
        finally { folder.Delete(true); }
    }
}
