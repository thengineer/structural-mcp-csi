using ModelContextProtocol;
using Xunit;

namespace CsiMcp.Tests;

public class TableFileTests
{
    private static readonly TableField[] Fields = [
        new("Name", "Label", null, true), new("Note", "Note", null, true), new("Z", "Elevation", "m", true)
    ];

    [Fact]
    public void TheDesignCodeNoteIsServedAndTheTableNotesPointToIt()
    {
        Assert.Contains("EN 1993-1-1:2005/A1:2014", CatalogEndpoints.DesignCodes());
        Assert.Contains("csi://knowledge/design-codes", CatalogEndpoints.TableImportNotes());
    }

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

    private static PlacedMessage[] Messages(string log, params (string Key, TableData Data, TableField[] Fields)[] submitted) =>
        ImportMessage.Read(log).Select(message => PlacedMessage.Place(message, submitted)).ToArray();

    [Fact]
    public void WarningsAreReadFromEtabsAndSap2000ImportLogs()
    {
        string etabs = "Material Properties - General Table:  1 of 1 records successfully read\r\n\r\n*** Warning Message 1 ***\r\n" +
            "Can not delete material property A992Fy50!  It is used in the frame section property named W14X500.\r\n\r\n" +
            "*** Warning Message 2 ***\r\nCan not delete material property A615Gr60!  It is used in the frame section property named ConcCol.\r\n\r\n";
        Assert.Equal(new[] {
            "Can not delete material property A992Fy50!  It is used in the frame section property named W14X500.",
            "Can not delete material property A615Gr60!  It is used in the frame section property named ConcCol." },
            Messages(etabs).Select(m => m.Line()));
        string sap = "*** Warning Message 1 ***\nTable name:  MATERIAL PROPERTIES 01 - GENERAL\n" +
            "Can not delete material Q355!  It is used in the frame section property named FSEC1.\n\n";
        Assert.Equal(new[] { "MATERIAL PROPERTIES 01 - GENERAL: Can not delete material Q355!  It is used in the frame section property named FSEC1." },
            Messages(sap).Select(m => m.Line()));
        Assert.All(Messages(etabs + sap), m => Assert.False(m.Message.IsError));
        Assert.Empty(Messages("Number of errors:  0\r\nNumber of warnings:  0\r\n"));
    }

    // The detailed part of the import logs of ETABS 23.3.2 and SAP2000 27.1.0, as they wrote it.
    private static string DetailedLog(string kind, string table, string field, int record, string text, string summary) =>
        $"Number of errors:  1\r\nNumber of warnings:  0\r\nNumber of informational messages:  0\r\n\r\n\r\n********** DATABASE IMPORT SUMMARY LOG **********\r\n\r\n{summary}\r\n\r\n\r\n\r\n" +
        $"********** DATABASE IMPORT DETAILED LOG **********\r\n\r\n\r\n*** {kind} Message 1 ***\r\nTable name:  {table}\r\nField name:  {field}\r\nRecord:  {record}\r\n{text}\r\n\r\n{summary}\r\n";

    [Fact]
    public void AMessageIsPlacedInTheSubmittedRowAndField()
    {
        // ETABS names the field by its display name, in capitals. Here the load pattern Live was given the type Earthquake.
        TableField[] patterns = [new("Name", "Name", null, true), new("Type", "Type", null, true), new("SelfWtMult", "Self Weight Multiplier", null, true), new("GUID", "GUID", null, true)];
        var error = Assert.Single(Messages(DetailedLog("Error", "LOAD PATTERN DEFINITIONS", "TYPE", 2, "Item Earthquake not recognized; record skipped",
            "Load Pattern Definitions Table:  1 of 2 records successfully read"),
            ("Load Pattern Definitions", PatternTable(["Dead", "Dead", "1", "g-dead"], ["Live", "Earthquake", "0", "g-live"]), patterns)));
        Assert.True(error.Message.IsError);
        Assert.Equal(("Load Pattern Definitions", 1, "Live", "Type", "Earthquake"), (error.TableKey, error.Row, error.RowLabel, error.Field?.FieldKey, error.Submitted));
        Assert.Equal("Load Pattern Definitions, row 2 (Live), Type 'Earthquake': Item Earthquake not recognized; record skipped", error.Line());
        Assert.Equal("row 2 (Live), Type 'Earthquake': Item Earthquake not recognized; record skipped", error.Line(withTable: false));

        // "Concrete Design?" is the display name of the field Concrete, which was left empty.
        TableField[] groups = [new("Name", "Name", null, true), new("Steel", "Steel Design?", null, true), new("Concrete", "Concrete Design?", null, true)];
        var warning = Assert.Single(Messages(DetailedLog("Warning", "GROUP DEFINITIONS", "CONCRETE DESIGN?", 2, "The Concrete Design? field is blank; default value is used",
            "Group Definitions Table:  2 of 2 records successfully read"),
            ("Group Definitions", new(["Name", "Steel", "Concrete"], 2, ["All", "Yes", "Yes", "G1", "No", ""]), groups)));
        Assert.False(warning.Message.IsError);
        Assert.Equal("Group Definitions, row 2 (G1), Concrete '': The Concrete Design? field is blank; default value is used", warning.Line());

        // SAP2000 writes the field key. A table without a Name column is labeled by its first column.
        TableField[] members = [new("GroupName", "GroupName", null, true), new("ObjectType", "ObjectType", null, true), new("ObjectLabel", "ObjectLabel", null, true)];
        var sap = Assert.Single(Messages(DetailedLog("Error", "GROUPS 2 - ASSIGNMENTS", "OBJECTTYPE", 1, "Element type Beam not recognized; record skipped",
            "Groups 2 - Assignments Table:  0 of 1 records successfully read"),
            ("Joint Coordinates", new(["Joint"], 1, ["1"]), [new("Joint", "Joint", null, true)]),
            ("Groups 2 - Assignments", new(["GroupName", "ObjectType", "ObjectLabel"], 1, ["G1", "Beam", "1"]), members)));
        Assert.Equal("Groups 2 - Assignments, row 1 (G1), ObjectType 'Beam': Element type Beam not recognized; record skipped", sap.Line());
    }

    [Fact]
    public void AMessageThatCannotBePlacedKeepsWhatCsiSaid()
    {
        TableField[] fields = [new("Name", "Name", null, true), new("Type", "Type", null, true)];
        (string, TableData, TableField[]) patterns = ("Load Pattern Definitions", new(["Name", "Type"], 1, ["Dead", "Dead"]), fields);
        string Line(string table, string field, int record) =>
            Assert.Single(Messages(DetailedLog("Error", table, field, record, "Item X not recognized; record skipped", ""), patterns)).Line();
        // A record beyond the submitted rows, a field the table does not have, a table that was not submitted.
        Assert.Equal("Load Pattern Definitions, record 5, Type: Item X not recognized; record skipped", Line("LOAD PATTERN DEFINITIONS", "TYPE", 5));
        Assert.Equal("Load Pattern Definitions, row 1 (Dead), AUTO LOAD: Item X not recognized; record skipped", Line("LOAD PATTERN DEFINITIONS", "AUTO LOAD", 1));
        Assert.Equal("LOAD CASES, record 1, TYPE: Item X not recognized; record skipped", Line("LOAD CASES", "TYPE", 1));
        var unplaced = Assert.Single(Messages(DetailedLog("Error", "LOAD CASES", "TYPE", 1, "Item X not recognized; record skipped", ""), patterns));
        Assert.Null(unplaced.TableKey);
        Assert.Null(unplaced.Row);
        Assert.Null(unplaced.Field);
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

    [Fact]
    public void ARowWhoseGuidIsGoneOrRewrittenIsStillThereUnderItsName()
    {
        // ETABS 23.3.2: an agent kept the name of the only row and wrote a GUID of its own. The import was refused for leaving that row out.
        static TableData Piers(params string[][] rows) => new(["Name", "Color", "GUID"], rows.Length, rows.SelectMany(row => row).ToArray());
        var current = Piers(["CORE", "Blue", "g-1"], ["WEST", "Red", "g-2"]);
        Assert.Equal(0, LeftOut(current, Piers(["CORE", "Blue", "g-own"], ["WEST", "Red", ""])).Item1);
        // A row whose name is gone as well is left out.
        Assert.Equal((1, "WEST"), LeftOut(current, Piers(["CORE", "Blue", ""], ["EAST", "Red", ""])));
        // A renamed row keeps its GUID and is no new row that could stand in for another one.
        Assert.Equal((1, "WEST"), LeftOut(current, Piers(["WEST", "Blue", "g-1"])));
        // Where names repeat, as the tower of each story does, a name cannot stand in for a row.
        var stories = Piers(["T1", "Story1", "g-1"], ["T1", "Story2", "g-2"]);
        Assert.Equal(2, LeftOut(stories, Piers(["T1", "Story3", ""])).Item1);
    }
}
