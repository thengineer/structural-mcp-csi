using ModelContextProtocol;
using Xunit;

namespace CsiMcp.Tests;

public class TableFileTests
{
    private static readonly TableField[] Fields = [
        new("Name", "Label", null, true), new("Note", "Note", null, true), new("Z", "Elevation", "m", true)
    ];

    [Fact]
    public void CsiTabsRoundTripThroughRealCsv()
    {
        const string tabData = "Label\tNote\tElevation\r\n001\tLevel 2, \"North\"\t\r\n";
        var data = TableFileCodec.ReadCsiTabExport("Points", new StringReader(tabData), Fields);
        var output = new StringWriter();
        TableFileCodec.WriteCsv(output, data);
        Assert.Contains("\"Level 2, \"\"North\"\"\",", output.ToString());
        var reread = TableFileCodec.ReadCsv("Points", new StringReader(output.ToString()), data.FieldKeys);
        Assert.Equal(new[] { "Name", "Note", "Z" }, reread.FieldKeys);
        Assert.Equal(new[] { "001", "Level 2, \"North\"", "" }, reread.Cells);
    }

    [Theory]
    [InlineData("x\ty", 2)]
    [InlineData("x\ty\tz\tbad", 4)]
    public void CsiWidthErrorsIdentifyTheBadRow(string malformed, int actual)
    {
        var input = new StringReader("Label\tNote\tZ\nx\t\t\n" + malformed);
        var error = Assert.Throws<McpException>(() => TableFileCodec.ReadCsiTabExport("Points", input, Fields));
        Assert.Contains($"'Points', record 3: expected 3 columns, found {actual}", error.Message);
    }

    [Theory]
    [InlineData("Name,Note,Z\nx,bad\"quote,z\n")]
    [InlineData("Name,Note,Z\nx,\"unfinished")]
    [InlineData("Name,Note,Z\nx,z\n")]
    [InlineData("Name,Z,Note\nx,z,y\n")]
    public void InvalidEditedCsvIsRejected(string csv) =>
        Assert.Throws<McpException>(() => TableFileCodec.ReadCsv("Points", new StringReader(csv), ["Name", "Note", "Z"]));

    [Fact]
    public void EmbeddedNewlinesAreOneCsvRecord()
    {
        var data = TableFileCodec.ReadCsv("Points", new StringReader("Name,Note,Z\r\nA,\"x\r\ny\",\r\n"), ["Name", "Note", "Z"]);
        Assert.Equal(1, data.RowCount);
        Assert.Equal(new[] { "A", "x\r\ny", "" }, data.Cells);
    }

    [Fact]
    public void ReadbackPreservesNumericLookingIdentifiers()
    {
        var first = new TableData(["Name","Z"], 1, ["001","2.00"]);
        Assert.True(CsiTableExchange.Matches(first, first with { Cells = ["001","2"] }, Fields));
        Assert.False(CsiTableExchange.Matches(first, first with { Cells = ["1","2.00"] }, Fields));
        Assert.False(CsiTableExchange.Matches(first with { Cells = ["001","0.000000000000000000000000000001"] },
            first with { Cells = ["001","0"] }, Fields));
    }
}
