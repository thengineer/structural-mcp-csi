using CSiAPIv1;
using ModelContextProtocol;
using Moq;
using Xunit;

namespace CsiMcp.Tests;

public class TableExchangeTests : IDisposable
{
    private delegate int ListTables(ref int count, ref string[] keys, ref string[] names, ref int[] types, ref bool[] empty);
    private delegate int ListFields(string key, ref int version, ref int count, ref string[] keys, ref string[] names,
        ref string[] descriptions, ref string[] units, ref bool[] editable);
    private delegate int Export(string key, string group, ref int version, string path, string separator);
    private delegate int Stage(string key, ref int version, ref string[] fields, int rows, ref string[] cells);
    private delegate int Apply(bool fill, ref int fatal, ref int errors, ref int warnings, ref int info, ref string log);

    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("structural-mcp-csi-tests-");
    private readonly Dictionary<string, string> _live = new() { ["First"] = "A,1", ["Second"] = "B" };
    private readonly Dictionary<string, string> _staged = [];
    private readonly Mock<cSapModel> _model = new();
    private readonly CsiSession _session;
    private int _applies;
    private bool _partialApply;
    private Action? _afterStage;
    private Action? _afterApply;
    private int _importErrors;
    private string _importLog = "";
    private string _units = "";

    public TableExchangeTests()
    {
        var app = new Mock<cOAPI>();
        var db = new Mock<cDatabaseTables>();
        app.SetupGet(a => a.SapModel).Returns(_model.Object);
        _model.SetupGet(m => m.DatabaseTables).Returns(db.Object);
        _session = new(app.Object, new("test", "", "", ""), "", OpenMode.ReadWrite, 0);

        db.Setup(d => d.GetAllTables(ref It.Ref<int>.IsAny, ref It.Ref<string[]>.IsAny, ref It.Ref<string[]>.IsAny,
            ref It.Ref<int[]>.IsAny, ref It.Ref<bool[]>.IsAny)).Returns((ListTables)List);
        db.Setup(d => d.GetAllFieldsInTable(It.IsAny<string>(), ref It.Ref<int>.IsAny, ref It.Ref<int>.IsAny,
            ref It.Ref<string[]>.IsAny, ref It.Ref<string[]>.IsAny, ref It.Ref<string[]>.IsAny,
            ref It.Ref<string[]>.IsAny, ref It.Ref<bool[]>.IsAny)).Returns((ListFields)Fields);
        db.Setup(d => d.GetTableForEditingCSVFile(It.IsAny<string>(), "", ref It.Ref<int>.IsAny, It.IsAny<string>(),
            It.IsAny<string>())).Returns((Export)WriteTabFile);
        db.Setup(d => d.SetTableForEditingArray(It.IsAny<string>(), ref It.Ref<int>.IsAny, ref It.Ref<string[]>.IsAny,
            It.IsAny<int>(), ref It.Ref<string[]>.IsAny)).Returns((Stage)StageCells);
        db.Setup(d => d.CancelTableEditing()).Returns(() => { _staged.Clear(); return 0; });
        db.Setup(d => d.ApplyEditedTables(true, ref It.Ref<int>.IsAny, ref It.Ref<int>.IsAny,
            ref It.Ref<int>.IsAny, ref It.Ref<int>.IsAny, ref It.Ref<string>.IsAny)).Returns((Apply)((bool _, ref int _, ref int errors, ref int _, ref int _, ref string log) =>
        {
            _applies++;
            errors = _importErrors;
            log = _importLog;
            foreach (var (key, value) in _staged)
                if (!_partialApply || key == "First") _live[key] = value;
            _afterApply?.Invoke();
            return 0;
        }));
    }

    private int List(ref int count, ref string[] keys, ref string[] names, ref int[] types, ref bool[] empty)
    {
        keys = _live.Keys.ToArray(); names = keys; count = keys.Length; types = [2, 2]; empty = [false, false];
        return 0;
    }

    private int Fields(string key, ref int version, ref int count, ref string[] keys, ref string[] names,
        ref string[] descriptions, ref string[] units, ref bool[] editable)
    {
        version = 1; count = 1; keys = ["Name"]; names = ["Name"]; descriptions = [""]; units = [_units]; editable = [true];
        return 0;
    }

    private int WriteTabFile(string key, string group, ref int version, string path, string separator)
    {
        Assert.Equal("\t", separator);
        version = 1;
        File.WriteAllText(path, "Name\r\n" + _live[key] + "\r\n");
        return 0;
    }

    private int StageCells(string key, ref int version, ref string[] fields, int rows, ref string[] cells)
    {
        Assert.Equal(1, rows);
        _staged[key] = Assert.Single(cells);
        _afterStage?.Invoke();
        return 0;
    }

    [Fact]
    public void BadSecondCsvStagesNothingAndCorrectedBatchAppliesOnce()
    {
        string[] keys = ["First", "Second"];
        var exports = CsiTableExchange.ReadDatabase(_session, _folder.FullName, keys, TableReadMode.ForEditing);
        File.WriteAllText(exports[0].CsvPath, "Name\r\n\"North, 2\"\r\n");
        File.WriteAllText(exports[1].CsvPath, "Name\r\nbad,width\r\n");
        Assert.Throws<McpException>(() => CsiTableExchange.ApplyDatabase(_session, _folder.FullName, keys));
        Assert.Empty(_staged);
        File.WriteAllText(exports[1].CsvPath, "Name\r\nSouth\r\n");
        var result = CsiTableExchange.ApplyDatabase(_session, _folder.FullName, keys);
        Assert.Equal(1, _applies);
        Assert.Equal("North, 2", _live["First"]);
        Assert.Equal(keys, result.VerifiedTableKeys);
        Assert.Empty(result.UnverifiedTableKeys);
        Assert.Equal(ModelIntegrity.Modified, _session.Integrity);
        Assert.True(File.Exists(result.ImportLogPath));
        Assert.Throws<McpException>(() => CsiTableExchange.ApplyDatabase(_session, _folder.FullName, keys));
    }

    [Fact]
    public void AFailureNamesTheTableItHappenedInAndLeavesTheModelStateKnown()
    {
        var call = ToolCall.Current = new ToolCall("apply_database");
        try
        {
            string[] keys = ["First", "Second"];
            var exports = CsiTableExchange.ReadDatabase(_session, _folder.FullName, keys, TableReadMode.ForEditing);
            File.WriteAllText(exports[1].CsvPath, "Name\r\nbad,width\r\n");
            Assert.Throws<McpException>(() => CsiSessions.Recorded(_session, s => CsiTableExchange.ApplyDatabase(s, _folder.FullName, keys)));
            Assert.Equal("Second", call.Table);
            Assert.Equal(ModelIntegrity.Ready, call.ModelState);
            Assert.Null(call.Facts);

            File.WriteAllText(exports[1].CsvPath, "Name\r\nSouth\r\n");
            _partialApply = true;
            CsiSessions.Recorded(_session, s => CsiTableExchange.ApplyDatabase(s, _folder.FullName, keys));
            Assert.Equal("not_verified", call.Facts!.Result);
            Assert.Equal(["Second"], call.Facts.NotVerified!);
            Assert.Equal(ModelIntegrity.Uncertain, call.ModelState);
        }
        finally { ToolCall.Current = null; }
    }

    [Fact]
    public void ChangedTableAndLockedModelRejectEditsBeforeStaging()
    {
        string[] keys = ["First"];
        CsiTableExchange.ReadDatabase(_session, _folder.FullName, keys, TableReadMode.ForEditing);
        _live["First"] = "external change";
        Assert.Contains("changed", Assert.Throws<McpException>(() =>
            CsiTableExchange.ApplyDatabase(_session, _folder.FullName, keys)).Message);
        _model.Setup(m => m.GetModelIsLocked()).Returns(true);
        Assert.Contains("locked=True", Assert.Throws<McpException>(() =>
            CsiTableExchange.ApplyDatabase(_session, _folder.FullName, keys)).Message);
        Assert.Empty(_staged);
    }

    [Fact]
    public void PartialApplyMarksSessionUncertainEvenWithSuccessfulReturnCode()
    {
        string[] keys = ["First", "Second"];
        var exports = CsiTableExchange.ReadDatabase(_session, _folder.FullName, keys, TableReadMode.ForEditing);
        File.WriteAllText(exports[0].CsvPath, "Name\r\nNorth\r\n");
        File.WriteAllText(exports[1].CsvPath, "Name\r\nSouth\r\n");
        _partialApply = true;
        var result = CsiTableExchange.ApplyDatabase(_session, _folder.FullName, keys);
        Assert.Equal(0, result.ReturnCode);
        Assert.Equal(new[] { "First" }, result.VerifiedTableKeys);
        Assert.Equal(new[] { "Second" }, result.UnverifiedTableKeys);
        Assert.Equal(ModelIntegrity.Uncertain, _session.Integrity);
        Assert.Contains(result.ImportLogPath, _session.IntegrityDetail);
        var mismatch = Assert.Single(result.Mismatches!);
        Assert.Equal("Second", mismatch.TableKey);
        Assert.Equal(new[] { "South" }, mismatch.MissingRows);
        Assert.Contains("South", File.ReadAllText(result.ImportLogPath));
        Assert.Throws<McpException>(() => CsiTableExchange.ApplyDatabase(_session, _folder.FullName, keys));
        Assert.Equal(1, _applies);
    }

    [Fact]
    public void ABlockedSessionSaysWhichValueCameBackDifferent()
    {
        string[] keys = ["First"];
        _live["First"] = "2.5";
        _units = "kip/in";
        CsiTableExchange.ReadDatabase(_session, _folder.FullName, keys, TableReadMode.ForEditing);
        _afterApply = () => _live["First"] = "2500";
        var result = CsiTableExchange.ApplyDatabase(_session, _folder.FullName, keys);
        Assert.Equal(keys, result.UnverifiedTableKeys);
        string refusal = Assert.Throws<McpException>(() => CsiTableExchange.ApplyDatabase(_session, _folder.FullName, keys)).Message;
        Assert.StartsWith("needs_recovery", refusal);
        Assert.Contains("[kip/in]: submitted '2.5', read back '2500'", refusal);
        Assert.Contains("unit conversion", refusal);
    }

    private TableApplyResult DeleteAllButNorth(string readBack)
    {
        string[] keys = ["First"];
        _live["First"] = "North\r\nStillUsed";
        var exports = CsiTableExchange.ReadDatabase(_session, _folder.FullName, keys, TableReadMode.ForEditing);
        File.WriteAllText(exports[0].CsvPath, "Name\r\nNorth\r\n");
        _afterApply = () => _live["First"] = readBack;
        return CsiTableExchange.ApplyDatabase(_session, _folder.FullName, keys, deleteMissingRows: true);
    }

    [Fact]
    public void RowsCsiKeptOrAddedAreReportedAndTheSessionStaysUsable()
    {
        _importLog = "*** Warning Message 1 ***\r\nCan not delete StillUsed!  It is used in Frame1.\r\n\r\n";
        var result = DeleteAllButNorth("Default-1\r\nNorth\r\nStillUsed");
        Assert.Empty(result.VerifiedTableKeys);
        Assert.Empty(result.UnverifiedTableKeys);
        var difference = Assert.Single(result.TablesWithDifferences!);
        Assert.Equal("First", difference.TableKey);
        Assert.Equal(new[] { "StillUsed" }, difference.RowsKeptByCsi);
        Assert.Equal(new[] { "Default-1" }, difference.RowsAddedByCsi);
        Assert.Equal(new[] { "Can not delete StillUsed!  It is used in Frame1." }, result.CsiWarnings);
        Assert.Equal(ModelIntegrity.Modified, _session.Integrity);
        Assert.Contains("StillUsed", File.ReadAllText(result.ImportLogPath));
    }

    [Fact]
    public void KeptRowsDoNotExcuseAMissingSubmittedRow()
    {
        var result = DeleteAllButNorth("Other\r\nStillUsed");
        Assert.Equal(new[] { "First" }, result.UnverifiedTableKeys);
        Assert.Null(result.TablesWithDifferences);
        Assert.Equal(ModelIntegrity.Uncertain, _session.Integrity);
    }

    [Fact]
    public void KeptRowsWithImportErrorsStillNeedRecovery()
    {
        _importErrors = 1;
        var result = DeleteAllButNorth("North\r\nStillUsed");
        Assert.Single(result.TablesWithDifferences!);
        Assert.Equal(ModelIntegrity.Uncertain, _session.Integrity);
    }

    [Fact]
    public void CsvThatLeavesOutExistingRowsNeedsAnExplicitDelete()
    {
        string[] keys = ["First", "Second"];
        _live["First"] = "W14X90\r\nW16X40";
        var exports = CsiTableExchange.ReadDatabase(_session, _folder.FullName, keys, TableReadMode.ForEditing);
        File.WriteAllText(exports[0].CsvPath, "Name\r\nW14X90\r\n");
        var error = Assert.Throws<McpException>(() => CsiTableExchange.ApplyDatabase(_session, _folder.FullName, keys));
        Assert.Contains("'First'", error.Message);
        Assert.Contains("W16X40", error.Message);
        Assert.Contains("deleteMissingRows", error.Message);
        // Nothing was staged or applied, and the export is still good for a corrected attempt.
        Assert.Empty(_staged);
        Assert.Equal(0, _applies);
        Assert.Equal(ModelIntegrity.Ready, _session.Integrity);
        var result = CsiTableExchange.ApplyDatabase(_session, _folder.FullName, keys, deleteMissingRows: true);
        Assert.Equal(keys, result.VerifiedTableKeys);
        Assert.Equal("W14X90", _live["First"]);
    }

    [Fact]
    public void CancellationAfterStagingClearsBufferWithoutCommitting()
    {
        string[] keys = ["First", "Second"];
        var exports = CsiTableExchange.ReadDatabase(_session, _folder.FullName, keys, TableReadMode.ForEditing);
        File.WriteAllText(exports[0].CsvPath, "Name\r\nNorth\r\n");
        using var cancellation = new CancellationTokenSource();
        _afterStage = cancellation.Cancel;
        Assert.Throws<OperationCanceledException>(() => CsiTableExchange.ApplyDatabase(_session, _folder.FullName, keys, cancellation.Token));
        Assert.Empty(_staged);
        Assert.Equal(0, _applies);
        Assert.Equal(ModelIntegrity.Ready, _session.Integrity);
        Assert.Equal("A,1", _live["First"]);
    }

    [Fact]
    public void CancellationDuringApplyDoesNotSkipReadback()
    {
        string[] keys = ["First"];
        var exports = CsiTableExchange.ReadDatabase(_session, _folder.FullName, keys, TableReadMode.ForEditing);
        File.WriteAllText(exports[0].CsvPath, "Name\r\nNorth\r\n");
        using var cancellation = new CancellationTokenSource();
        _afterApply = cancellation.Cancel;
        var result = CsiTableExchange.ApplyDatabase(_session, _folder.FullName, keys, cancellation.Token);
        Assert.True(cancellation.IsCancellationRequested);
        Assert.Equal(keys, result.VerifiedTableKeys);
        Assert.Equal(ModelIntegrity.Modified, _session.Integrity);
    }

    public void Dispose()
    {
        // This directory belongs exclusively to this test's CSI export fixture.
        foreach (var file in _folder.EnumerateFiles()) file.Delete();
        _folder.Delete();
    }
}
