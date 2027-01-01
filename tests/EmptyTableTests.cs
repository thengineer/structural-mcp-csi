using CSiAPIv1;
using ModelContextProtocol;
using Moq;
using Xunit;

namespace CsiMcp.Tests;

/// <summary>Tables without rows, as ETABS 23 and SAP2000 27 report them (measured on 2026-12-29 and 2026-12-30).</summary>
public class EmptyTableTests : IDisposable
{
    private delegate int ListTables(ref int count, ref string[] keys, ref string[] names, ref int[] types, ref bool[] empty);
    private delegate int ListFields(string key, ref int version, ref int count, ref string[] keys, ref string[] names,
        ref string[] descriptions, ref string[] units, ref bool[] editable);
    private delegate int ExportForEditing(string key, string group, ref int version, string path, string separator);
    private delegate int ExportForDisplay(string key, ref string[] fields, string group, ref int version, string path, string separator);
    private delegate int Stage(string key, ref int version, ref string[] fields, int rows, ref string[] cells);
    private delegate int Apply(bool fill, ref int fatal, ref int errors, ref int warnings, ref int info, ref string log);
    private delegate int Statuses(ref int count, ref string[] names, ref int[] status);
    private delegate int Selection(ref int count, ref string[] names);

    private sealed class Table(int type, string[] fields, string[] readOnly)
    {
        public int Type => type;
        public string[] Fields => fields;
        public string[] Importable => fields.Except(readOnly).ToArray();
        public List<string[]> Rows { get; } = [];
        public bool? Flag { get; set; }
        public bool Fails { get; set; }
    }

    private const string Loads = "Joint Loads", Reactions = "Joint Reactions", Cuts = "Section Cut Forces", Points = "Points";
    private readonly Dictionary<string, Table> _tables = new()
    {
        [Loads] = new(2, ["Story", "Joint", "F3", "GUID"], ["Story"]),
        [Reactions] = new(0, ["Joint", "OutputCase", "F3"], []),
        [Cuts] = new(0, ["Cut", "OutputCase", "F3"], []),
        [Points] = new(2, ["Joint", "X"], []) { Rows = { new[] { "1", "0" } } }
    };
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("structural-mcp-csi-tests-");
    private readonly CsiSession _session;
    private (string Name, int Status)[] _cases = [("DEAD", 1), ("MODAL", 1)];
    private string[] _selectedCases = [], _selectedCombos = [];
    private bool _writesAnotherTable, _exportsHeaders, _ignoresImport;
    private string _generatedGuid = "";
    private (string Key, string[] Cells, int Rows)? _staged;
    private int _stages;
    private string[]? _shortHeader;

    public EmptyTableTests()
    {
        var app = new Mock<cOAPI>();
        var model = new Mock<cSapModel>();
        var db = new Mock<cDatabaseTables>();
        var analyze = new Mock<cAnalyze>();
        app.SetupGet(a => a.SapModel).Returns(model.Object);
        model.SetupGet(m => m.DatabaseTables).Returns(db.Object);
        model.SetupGet(m => m.Analyze).Returns(analyze.Object);
        _session = new(app.Object, new("test", "", "", ""), "", OpenMode.ReadWrite, 0);

        db.Setup(d => d.GetAllTables(ref It.Ref<int>.IsAny, ref It.Ref<string[]>.IsAny, ref It.Ref<string[]>.IsAny,
            ref It.Ref<int[]>.IsAny, ref It.Ref<bool[]>.IsAny)).Returns((ListTables)((ref int count, ref string[] keys, ref string[] names, ref int[] types, ref bool[] empty) =>
        {
            keys = names = _tables.Keys.ToArray(); count = keys.Length;
            types = _tables.Values.Select(t => t.Type).ToArray();
            empty = _tables.Values.Select(t => t.Flag ?? t.Rows.Count == 0).ToArray();
            return 0;
        }));
        db.Setup(d => d.GetAllFieldsInTable(It.IsAny<string>(), ref It.Ref<int>.IsAny, ref It.Ref<int>.IsAny,
            ref It.Ref<string[]>.IsAny, ref It.Ref<string[]>.IsAny, ref It.Ref<string[]>.IsAny,
            ref It.Ref<string[]>.IsAny, ref It.Ref<bool[]>.IsAny)).Returns((ListFields)((string key, ref int version, ref int count, ref string[] keys,
                ref string[] names, ref string[] descriptions, ref string[] units, ref bool[] editable) =>
        {
            var table = _tables[key];
            version = 1; keys = names = table.Fields; count = keys.Length;
            descriptions = units = keys.Select(_ => "").ToArray();
            editable = keys.Select(k => table.Importable.Contains(k)).ToArray();
            return 0;
        }));
        db.Setup(d => d.GetTableForEditingCSVFile(It.IsAny<string>(), "", ref It.Ref<int>.IsAny, It.IsAny<string>(), It.IsAny<string>()))
            .Returns((ExportForEditing)((string key, string _, ref int version, string path, string _) => { version = 1; return Export(key, path, _shortHeader ?? _tables[key].Importable); }));
        db.Setup(d => d.GetTableForDisplayCSVFile(It.IsAny<string>(), ref It.Ref<string[]>.IsAny, It.IsAny<string>(), ref It.Ref<int>.IsAny,
            It.IsAny<string>(), It.IsAny<string>()))
            .Returns((ExportForDisplay)((string key, ref string[] _, string _, ref int version, string path, string _) => { version = 1; return Export(key, path, _tables[key].Fields); }));
        db.Setup(d => d.SetTableForEditingArray(It.IsAny<string>(), ref It.Ref<int>.IsAny, ref It.Ref<string[]>.IsAny, It.IsAny<int>(), ref It.Ref<string[]>.IsAny))
            .Returns((Stage)((string key, ref int _, ref string[] fields, int rows, ref string[] cells) =>
        {
            Assert.Equal(_tables[key].Rows.Count > 0 ? _shortHeader ?? _tables[key].Importable : _tables[key].Importable, fields);
            _staged = (key, cells, rows); _stages++;
            return 0;
        }));
        db.Setup(d => d.ApplyEditedTables(true, ref It.Ref<int>.IsAny, ref It.Ref<int>.IsAny, ref It.Ref<int>.IsAny, ref It.Ref<int>.IsAny, ref It.Ref<string>.IsAny))
            .Returns((Apply)((bool _, ref int _, ref int _, ref int _, ref int _, ref string _) =>
        {
            if (_ignoresImport || _staged is not { } staged) return 0;
            var table = _tables[staged.Key];
            table.Rows.Clear();
            foreach (var cells in staged.Cells.Chunk(table.Importable.Length))
                table.Rows.Add(table.Fields.Select(f => Array.IndexOf(table.Importable, f) is >= 0 and var i
                    ? f == "GUID" && cells[i].Length == 0 ? _generatedGuid : cells[i] : "").ToArray());
            return 0;
        }));
        db.Setup(d => d.GetLoadCasesSelectedForDisplay(ref It.Ref<int>.IsAny, ref It.Ref<string[]>.IsAny))
            .Returns((Selection)((ref int count, ref string[] names) => { names = _selectedCases; count = names.Length; return 0; }));
        db.Setup(d => d.GetLoadCombinationsSelectedForDisplay(ref It.Ref<int>.IsAny, ref It.Ref<string[]>.IsAny))
            .Returns((Selection)((ref int count, ref string[] names) => { names = _selectedCombos; count = names.Length; return count == 0 ? 1 : 0; }));
        analyze.Setup(a => a.GetCaseStatus(ref It.Ref<int>.IsAny, ref It.Ref<string[]>.IsAny, ref It.Ref<int[]>.IsAny))
            .Returns((Statuses)((ref int count, ref string[] names, ref int[] status) =>
        {
            count = _cases.Length; names = _cases.Select(c => c.Name).ToArray(); status = _cases.Select(c => c.Status).ToArray();
            return 0;
        }));
    }

    private int Export(string key, string path, string[] columns)
    {
        var table = _tables[key];
        if (table.Fails) return 1;
        if (table.Rows.Count == 0 && !_exportsHeaders)
        {
            if (!_writesAnotherTable) return 1;
            File.WriteAllText(path, "ProgramName\tVersion\r\nSAP2000\t27.1.0\r\n");
            return 0;
        }
        File.WriteAllLines(path, table.Rows.Select(row => columns.Select(c => row[Array.IndexOf(table.Fields, c)])).Prepend(columns).Select(row => string.Join('\t', row)));
        return 0;
    }

    private TableExport[] Read(TableReadMode mode, params string[] keys) => CsiTableExchange.ReadDatabase(_session, _folder.FullName, keys, mode);
    private TableApplyResult ApplyLoads(string csv, bool deleteMissingRows = false)
    {
        var export = Assert.Single(Read(TableReadMode.ForEditing, Loads));
        File.WriteAllText(export.CsvPath, csv);
        return CsiTableExchange.ApplyDatabase(_session, _folder.FullName, [Loads], deleteMissingRows: deleteMissingRows);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void AnEmptyTableExportsItsEditableColumnsAndTakesRows(bool writesAnotherTable, bool exportsHeaders)
    {
        (_writesAnotherTable, _exportsHeaders) = (writesAnotherTable, exportsHeaders);
        var exports = Read(TableReadMode.ForEditing, Loads, Points);
        Assert.Equal([0, 1], exports.Select(e => e.RowCount));
        Assert.All(exports, e => Assert.Null(e.EmptyReason));
        Assert.Equal("Joint,F3,GUID", File.ReadAllText(exports[0].CsvPath).Trim());

        var result = ApplyLoads("Joint,F3,GUID\r\n1,-10,\r\n");
        Assert.Equal([Loads], result.VerifiedTableKeys);
        Assert.Equal(ModelIntegrity.Modified, _session.Integrity);
        Assert.Equal("-10", Assert.Single(_tables[Loads].Rows)[2]);
    }

    [Fact]
    public void RowsOfATableFlaggedEmptyAreKept()
    {
        _tables[Points].Flag = true;
        Assert.Equal(1, Assert.Single(Read(TableReadMode.ForEditing, Points)).RowCount);
        var shown = Assert.Single(Read(TableReadMode.Display, Points));
        Assert.Equal((1, null), (shown.RowCount, shown.EmptyReason));
    }

    [Theory]
    [InlineData(TableReadMode.ForEditing)]
    [InlineData(TableReadMode.Display)]
    public void AFailedExportOfAFilledTableIsStillAnError(TableReadMode mode)
    {
        _tables[Points].Fails = true;
        Assert.Equal("table_export_failed", ToolErrors.Code(Assert.Throws<McpException>(() => Read(mode, Points))));
    }

    [Fact]
    public void ATableFilledAfterTheExportHasToBeExportedAgain()
    {
        var export = Assert.Single(Read(TableReadMode.ForEditing, Loads));
        File.WriteAllText(export.CsvPath, "Joint,F3,GUID\r\n1,-10,\r\n");
        _tables[Loads].Rows.Add(["", "2", "-5", ""]);
        var error = Assert.Throws<McpException>(() => CsiTableExchange.ApplyDatabase(_session, _folder.FullName, [Loads]));
        Assert.Equal("export_outdated", ToolErrors.Code(error));
        Assert.Equal(0, _stages);
    }

    [Fact]
    public void AnotherHeaderForTheSameEmptyTableIsNotAChange()
    {
        var export = Assert.Single(Read(TableReadMode.ForEditing, Loads));
        File.WriteAllText(export.CsvPath, "Joint,F3,GUID\r\n1,-10,\r\n");
        _shortHeader = ["Joint", "F3"];
        Assert.Equal([Loads], CsiTableExchange.ApplyDatabase(_session, _folder.FullName, [Loads]).VerifiedTableKeys);
    }

    [Fact]
    public void AValueInAColumnThatIsNotReadBackIsNotVerified()
    {
        _shortHeader = ["Joint", "GUID"];
        var export = Assert.Single(Read(TableReadMode.ForEditing, Loads));
        Assert.Equal("Joint,F3,GUID", File.ReadAllText(export.CsvPath).Trim());
        File.WriteAllText(export.CsvPath, "Joint,F3,GUID\r\n1,-10,\r\n");
        var result = CsiTableExchange.ApplyDatabase(_session, _folder.FullName, [Loads]);
        var cell = Assert.Single(Assert.Single(result.Mismatches!).Cells);
        Assert.Equal(("F3", "-10", ""), (cell.Field, cell.Submitted, cell.ReadBack));
        Assert.Equal(ModelIntegrity.NeedsApproval, _session.Integrity);
    }

    [Fact]
    public void DeletingTheLastRowIsVerified()
    {
        _tables[Loads].Rows.Add(["", "1", "-10", ""]);
        Assert.Equal([Loads], ApplyLoads("Joint,F3,GUID\r\n", deleteMissingRows: true).VerifiedTableKeys);
        Assert.Equal(ModelIntegrity.Modified, _session.Integrity);
    }

    [Fact]
    public void DeletingTheLastRowIsVerifiedWhenTheEmptyTableHasAnotherHeader()
    {
        _tables[Loads].Rows.Add(["", "1", "-10", ""]);
        _shortHeader = ["Joint", "F3"];
        Assert.Equal([Loads], ApplyLoads("Joint,F3\r\n", deleteMissingRows: true).VerifiedTableKeys);
        Assert.Equal(ModelIntegrity.Modified, _session.Integrity);
    }

    [Fact]
    public void ALastRowThatIsNotDeletedIsNotReportedAsVerified()
    {
        _tables[Loads].Rows.Add(["", "1", "-10", ""]);
        _shortHeader = ["Joint", "F3"];
        _ignoresImport = true;
        var result = ApplyLoads("Joint,F3\r\n", deleteMissingRows: true);
        Assert.Empty(result.VerifiedTableKeys);
        Assert.Single(Assert.Single(result.TablesWithDifferences!).RowsKeptByCsi);
    }

    [Fact]
    public void ARowThatNeverArrivesIsNotVerified()
    {
        _ignoresImport = true;
        Assert.NotEmpty(Assert.Single(ApplyLoads("Joint,F3,GUID\r\n1,-10,\r\n").Mismatches!).MissingRows!);
        Assert.Equal(ModelIntegrity.NeedsApproval, _session.Integrity);
    }

    [Fact]
    public void AGeneratedGuidIsOnlyLoggedAndDoesNotBlock()
    {
        _generatedGuid = "8fb89423";
        var result = ApplyLoads("Joint,F3,GUID\r\n1,-10,\r\n");
        Assert.Equal([Loads], result.VerifiedTableKeys);
        // A GUID is the program's internal ID: nothing to report.
        Assert.Null(result.KnownChanges);
        Assert.Contains("8fb89423", File.ReadAllText(result.ImportLogPath));
        Assert.Equal(ModelIntegrity.Modified, _session.Integrity);
    }

    [Fact]
    public void AColumnThatOnlyOneSideOfAnEmptyTableHasCountsAsBlank()
    {
        TableField[] fields = [new("Joint", "", "", true), new("Z", "", "m", true), new("TargetGX", "", "m", true)];
        TableData Rows(string[] keys, params string[] cells) => new(keys, cells.Length / keys.Length, cells);
        string[] all = ["Joint", "Z", "TargetGX"], few = ["Joint", "Z"];
        ReadBack.Result Compare(TableData before, TableData sent, TableData back) => ReadBack.Compare("Joint Coordinates", before, sent, back, fields);

        Assert.True(Compare(Rows(all), Rows(all, "1", "3", ""), Rows(few, "1", "3")).Verified);
        Assert.Equal(ReadBack.NotReturned, Assert.Single(Compare(Rows(all), Rows(all, "1", "3", "5"), Rows(few, "1", "3")).Mismatches).Note);
        var filled = Compare(Rows(few), Rows(few, "1", "3"), Rows(all, "1", "3", "5"));
        Assert.True(filled.Verified);
        Assert.Equal(("TargetGX", "5"), (Assert.Single(filled.Known).Field, filled.Known[0].ReadBack));
        // The last row was deleted.
        Assert.True(Compare(Rows(few, "1", "3"), Rows(few), Rows(all)).Verified);
        // With rows before and after, another header is not explained by an empty table.
        Assert.False(Compare(Rows(few, "1", "3"), Rows(few, "1", "4"), Rows(all, "1", "4", "")).Verified);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResultsBeforeAnAnalysisSaySoAndDoNotStopOtherTables(bool exportsHeaders)
    {
        _exportsHeaders = exportsHeaders;
        var exports = Read(TableReadMode.Display, Reactions, Points, Loads);
        Assert.Equal([0, 1, 0], exports.Select(e => e.RowCount));
        Assert.StartsWith("Not analyzed", exports[0].EmptyReason);
        Assert.Null(exports[1].EmptyReason);
        Assert.StartsWith("The model has no data of this kind", exports[2].EmptyReason);
        Assert.Equal("Joint,OutputCase,F3", File.ReadAllText(exports[0].CsvPath).Trim());
    }

    [Theory]
    [InlineData("")]
    [InlineData("MODAL")]
    public void ResultsWithoutASelectedFinishedCaseNameTheCasesToPass(string selected)
    {
        _cases = [("DEAD", 4), ("PUSH", 3), ("MODAL", 1)];
        // ETABS 23 can report blank names when nothing is selected.
        _selectedCases = [selected];
        _tables[Reactions].Flag = false;
        var export = Assert.Single(Read(TableReadMode.Display, Reactions));
        Assert.Equal(0, export.RowCount);
        Assert.Contains("selected for display", export.EmptyReason);
        Assert.Contains("'DEAD', 'PUSH'", export.EmptyReason);
        Assert.DoesNotContain("MODAL", export.EmptyReason);
    }

    [Fact]
    public void MissingKindsOfResultsNameTheCasesThatDidNotRun()
    {
        _cases = [("DEAD", 4), ("MODAL", 1)];
        _selectedCases = ["DEAD"];
        var export = Assert.Single(Read(TableReadMode.Display, Cuts));
        Assert.StartsWith("Analyzed, but there are no results of this kind", export.EmptyReason);
        Assert.Contains("'MODAL'", export.EmptyReason);
    }

    [Theory]
    [InlineData("DEAD", "")]
    [InlineData("", "COMB1")]
    public void AFailureWithoutAKnownReasonStaysAnError(string selectedCase, string selectedCombo)
    {
        _cases = [("DEAD", 4)];
        (_selectedCases, _selectedCombos) = ([selectedCase], [selectedCombo]);
        _tables[Reactions].Flag = false;
        Assert.Equal("table_export_failed", ToolErrors.Code(Assert.Throws<McpException>(() => Read(TableReadMode.Display, Reactions))));
    }

    public void Dispose() => _folder.Delete(true);
}
