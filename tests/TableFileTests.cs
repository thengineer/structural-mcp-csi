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

    private static TableData PatternTable(params string[][] rows) =>
        new(["Name", "Type", "SelfWtMult", "GUID"], rows.Length, rows.SelectMany(row => row).ToArray());

    [Fact]
    public void WarningsAreReadFromEtabsAndSap2000ImportLogs()
    {
        string etabs = "Material Properties - General Table:  1 of 1 records successfully read\r\n\r\n*** Warning Message 1 ***\r\n" +
            "Can not delete material property A992Fy50!  It is used in the frame section property named W14X500.\r\n\r\n" +
            "*** Warning Message 2 ***\r\nCan not delete material property A615Gr60!  It is used in the frame section property named ConcCol.\r\n\r\n";
        Assert.Equal(new[] {
            "Can not delete material property A992Fy50!  It is used in the frame section property named W14X500.",
            "Can not delete material property A615Gr60!  It is used in the frame section property named ConcCol." },
            CsiTableExchange.ImportWarnings(etabs));
        string sap = "*** Warning Message 1 ***\nTable name:  MATERIAL PROPERTIES 01 - GENERAL\n" +
            "Can not delete material Q355!  It is used in the frame section property named FSEC1.\n\n";
        Assert.Equal(new[] { "MATERIAL PROPERTIES 01 - GENERAL: Can not delete material Q355!  It is used in the frame section property named FSEC1." },
            CsiTableExchange.ImportWarnings(sap));
        Assert.Empty(CsiTableExchange.ImportWarnings("Number of warnings:  0\r\n"));
    }

    [Fact]
    public void RowsTheCsvLeavesOutAreFoundByIdentifier()
    {
        var current = PatternTable(["Dead", "Dead", "1", "g-dead"], ["Live", "Live", "0", "g-live"], ["Wind", "Wind", "0", "g-wind"]);
        // Only the new row was written: the classic way to delete everything else by accident.
        Assert.Equal((3, "Dead,Live,Wind"), LeftOut(current, PatternTable(["IT_LIVE", "Live", "0", ""])));
        // As many rows as before, but one of them replaced an existing row.
        Assert.Equal((1, "Wind"), LeftOut(current,
            PatternTable(["Dead", "Dead", "1", "g-dead"], ["Live", "Live", "0", "g-live"], ["IT_LIVE", "Live", "0", ""])));
        // Renaming, editing, reordering and adding rows leave nothing out.
        Assert.Equal(0, LeftOut(current, PatternTable(["Wind X", "Wind", "0", "g-wind"], ["Dead", "Dead", "0", "g-dead"],
            ["Live", "Live", "0", "g-live"], ["IT_LIVE", "Live", "0", ""])).Item1);
    }

    [Fact]
    public void WithoutAnIdentifierOnlyFewerRowsCountAsLeftOut()
    {
        static TableData Sections(params string[] names) => new(["Name"], names.Length, names);
        var current = Sections("W14X90", "W16X40", "W16X40");
        Assert.Equal((2, "W16X40"), LeftOut(current, Sections("W14X90")));
        // The remaining names are all still there, so only the number of rows can be reported.
        Assert.Equal((1, ""), LeftOut(current, Sections("W14X90", "W16X40")));
        // An edited name in a table without identifiers cannot be told from a replaced row.
        Assert.Equal(0, LeftOut(current, Sections("W14X90", "W16X40", "W18X50")).Item1);
    }

    private static (int, string) LeftOut(TableData current, TableData submitted)
    {
        var (count, labels, _) = CsiTableExchange.RowsLeftOut(current, submitted);
        return (count, string.Join(",", labels));
    }

    [Fact]
    public void ARowLeftOutByItsGuidIsNotReportedAsIfItsNameWereMissing()
    {
        // ETABS 23.3.2: an agent kept the name of the only row and wrote a GUID of its own. The error named the row, which was in the file.
        TableData current = new(["Name", "Color", "GUID"], 1, ["CORE", "Blue", "g-etabs"]), submitted = new(["Name", "Color", "GUID"], 1, ["CORE", "Blue", "g-own"]);
        var (count, labels, identifier) = CsiTableExchange.RowsLeftOut(current, submitted);
        Assert.Equal((1, "CORE", "GUID"), (count, Assert.Single(labels), identifier));
        string message = CsiTableExchange.LeftOutText(count, labels, identifier);
        Assert.StartsWith("the CSV leaves out 1 existing row (CORE), which would delete it. This table's rows are identified by GUID, not by name:", message);
        Assert.EndsWith("or set deleteMissingRows=true to delete.", message);
        // Without an identifier only the number of rows is compared, and the message says nothing about one.
        var names = CsiTableExchange.RowsLeftOut(new(["Name"], 2, ["A", "B"]), new(["Name"], 1, ["A"]));
        Assert.Null(names.Identifier);
        Assert.DoesNotContain("identified", CsiTableExchange.LeftOutText(names.Count, names.Labels, names.Identifier));
    }
}
