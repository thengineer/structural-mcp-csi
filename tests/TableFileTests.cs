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

    private static readonly TableField[] Patterns = [
        new("Name", "Name", null, true), new("Type", "Type", null, true), new("SelfWtMult", "Self Weight", null, true),
        new("GUID", "GUID", null, true)
    ];

    private static TableData PatternTable(params string[][] rows) =>
        new(["Name", "Type", "SelfWtMult", "GUID"], rows.Length, rows.SelectMany(row => row).ToArray());

    [Fact]
    public void AddedRowWithoutGuidMatchesTheRowCsiCreated()
    {
        // CSI-009: CSI assigns the GUID on import, and may return rows in another order.
        var submitted = PatternTable(["Dead", "Dead", "1", "g-dead"], ["IT_LIVE", "Live", "0", ""]);
        var readBack = PatternTable(["IT_LIVE", "Live", "0", "g-new"], ["Dead", "Dead", "1", "g-dead"]);
        Assert.True(CsiTableExchange.Matches(submitted, readBack, Patterns));
    }

    [Fact]
    public void AddedRowMustStillMatchOnEveryOtherField()
    {
        var submitted = PatternTable(["Dead", "Dead", "1", "g-dead"], ["IT_LIVE", "Live", "0", ""]);
        Assert.False(CsiTableExchange.Matches(submitted,
            PatternTable(["Dead", "Dead", "1", "g-dead"], ["IT_LIVE", "Dead", "0", "g-new"]), Patterns));
        // An existing row cannot stand in for the added one.
        Assert.False(CsiTableExchange.Matches(submitted,
            PatternTable(["Dead", "Dead", "1", "g-dead"], ["Dead", "Dead", "1", "g-copy"]), Patterns));
    }

    [Fact]
    public void ExistingRowsStillMatchByGuid()
    {
        var submitted = PatternTable(["Dead", "Dead", "1", "g-dead"], ["Live", "Live", "0", "g-live"]);
        Assert.True(CsiTableExchange.Matches(submitted,
            PatternTable(["Live", "Live", "0", "g-live"], ["Dead", "Dead", "1", "g-dead"]), Patterns));
        Assert.False(CsiTableExchange.Matches(submitted,
            PatternTable(["Dead", "Dead", "1", "g-dead"], ["Live", "Live", "0", "g-other"]), Patterns));
    }

    [Fact]
    public void RowsCsiRefusedToDeleteAreNamed()
    {
        // ETABS keeps a section an auto-select list still uses, even when the CSV left it out.
        var submitted = PatternTable(["Dead", "Dead", "1", "g-dead"], ["IT_LIVE", "Live", "0", ""]);
        var readBack = PatternTable(["Kept", "Dead", "1", "g-kept"], ["IT_LIVE", "Live", "0", "g-new"], ["Dead", "Dead", "1", "g-dead"]);
        Assert.False(CsiTableExchange.Matches(submitted, readBack, Patterns));
        Assert.Equal(new[] { 0 }, CsiTableExchange.RetainedRows(submitted, readBack, Patterns));
    }

    [Fact]
    public void RetainedRowsNeedEverySubmittedRowPresent()
    {
        var submitted = PatternTable(["Dead", "Dead", "1", "g-dead"], ["IT_LIVE", "Live", "0", ""]);
        Assert.Null(CsiTableExchange.RetainedRows(submitted,
            PatternTable(["Kept", "Dead", "1", "g-kept"], ["IT_LIVE", "Live", "2", "g-new"], ["Dead", "Dead", "1", "g-dead"]), Patterns));
        Assert.Null(CsiTableExchange.RetainedRows(submitted, submitted, Patterns));
    }

    [Fact]
    public void ExtraRowsAreKeptOnlyWhenIdenticalToARowFromBeforeTheApply()
    {
        // SAP2000 keeps a material that is in use and also adds default materials of its own.
        var before = PatternTable(["C30", "Concrete", "1", "g-c30"], ["Q355", "Steel", "1", "g-q355"]);
        var submitted = PatternTable(["C30", "Concrete", "1", "g-c30"]);
        var extra = CsiTableExchange.ExtraRows(before, submitted,
            PatternTable(["C30", "Concrete", "1", "g-c30"], ["Tendon", "Tendon", "1", "g-new"], ["Q355", "Steel", "1", "g-q355"], ["Q355-1", "Steel", "1", "g-copy"]), Patterns);
        Assert.Equal(new[] { "Q355" }, extra!.Value.Kept);
        Assert.Equal(new[] { "Tendon", "Q355-1" }, extra.Value.Added);
        // A row from before that came back changed was neither kept nor added.
        Assert.Null(CsiTableExchange.ExtraRows(before, submitted,
            PatternTable(["C30", "Concrete", "1", "g-c30"], ["Q355", "Steel", "2", "g-q355"]), Patterns));
        // A submitted row that is missing or changed is never explained by extra rows.
        Assert.Null(CsiTableExchange.ExtraRows(before, submitted,
            PatternTable(["C30", "Concrete", "2", "g-c30"], ["Q355", "Steel", "1", "g-q355"]), Patterns));
    }

    [Fact]
    public void WithoutAnIdentifierExtraRowsMustLeaveTheSubmittedOrderIntact()
    {
        static TableData Points(params string[] names) => new(["Name"], names.Length, names);
        TableField[] fields = [new("Name", "Name", null, true)];
        var before = Points("P1", "P2", "P3");
        var extra = CsiTableExchange.ExtraRows(before, Points("P1", "P3"), Points("P1", "P2", "P3"), fields);
        Assert.Equal(new[] { "P2" }, extra!.Value.Kept);
        Assert.Null(CsiTableExchange.ExtraRows(before, Points("P1", "P3"), Points("P3", "P2", "P1"), fields));
    }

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
        var (count, labels) = CsiTableExchange.RowsLeftOut(current, submitted);
        return (count, string.Join(",", labels));
    }
}
