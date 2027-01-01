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
    private readonly Mock<cOAPI> _app = new();
    private readonly CsiSession _session;
    private int _applies;
    private bool _partialApply;
    private Action? _afterStage;
    private Action? _afterApply;
    private int _importErrors;
    private string _importLog = "";
    private string _units = "", _field = "Name", _description = "";

    public TableExchangeTests()
    {
        var db = new Mock<cDatabaseTables>();
        _app.SetupGet(a => a.SapModel).Returns(_model.Object);
        _model.SetupGet(m => m.DatabaseTables).Returns(db.Object);
        _session = new(_app.Object, new("test", "", "", ""), "", OpenMode.ReadWrite, 0);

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
        version = 1; count = 1; keys = [_field]; names = [_field]; descriptions = [_description]; units = [_units]; editable = [true];
        return 0;
    }

    private int WriteTabFile(string key, string group, ref int version, string path, string separator)
    {
        Assert.Equal("\t", separator);
        version = 1;
        File.WriteAllText(path, _field + "\r\n" + _live[key] + "\r\n");
        return 0;
    }

    private int StageCells(string key, ref int version, ref string[] fields, int rows, ref string[] cells)
    {
        Assert.Equal(rows, cells.Length);
        _staged[key] = string.Join("\r\n", cells);
        _afterStage?.Invoke();
        return 0;
    }

    [Theory]
    [InlineData(TableReadMode.Display)]
    [InlineData(TableReadMode.ForEditing)]
    public void TablesAreReadAndAppliedOnlyInAnAbsoluteFolder(TableReadMode mode)
    {
        string name = Path.GetRandomFileName();
        string[] keys = ["First"];
        var error = Assert.Throws<McpException>(() => CsiTableExchange.ReadDatabase(_session, name, keys, mode));
        Assert.StartsWith($"invalid_path: '{name}' is not an absolute path.", error.Message);
        Assert.False(Directory.Exists(name));
        error = Assert.Throws<McpException>(() => CsiTableExchange.ApplyDatabase(_session, name, keys));
        Assert.StartsWith($"invalid_path: '{name}' is not an absolute path.", error.Message);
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
            Assert.Equal("edits_not_applied", call.Facts!.Result);
            Assert.Equal(["Second"], call.Facts.NotVerified!);
            Assert.Equal(ModelIntegrity.Modified, call.ModelState);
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
    public void ATableCsiDidNotApplyIsReportedAndWorkGoesOn()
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
        // The second table is as it was before the import. That is a known state and nothing to approve.
        var ignored = Assert.Single(result.EditsNotApplied!);
        Assert.Equal(("Second", 1), (ignored.TableKey, ignored.CellCount));
        var cell = Assert.Single(ignored.Cells);
        Assert.Equal(("Name", "South", "B", ReadBack.NotTaken + ReadBack.OldStays), (cell.Field, cell.Submitted, cell.ReadBack, cell.Note));
        Assert.Null(result.Mismatches);
        Assert.Null(result.Approval);
        Assert.Equal(ModelIntegrity.Modified, _session.Integrity);
        Assert.Null(_session.IntegrityDetail);
        _session.RequireEditAccess();
        Assert.Contains("'Second': NOT APPLIED South, Name: submitted 'South', read back 'B'", File.ReadAllText(result.ImportLogPath));
        Assert.Throws<McpException>(() => CsiTableExchange.ApplyDatabase(_session, _folder.FullName, keys));
        Assert.Equal(1, _applies);
    }

    [Fact]
    public void AChangedValueStaysOpenUntilTheUserApprovesItOrItIsCorrected()
    {
        string[] keys = ["First"];
        var result = ApplyWithUnitError();
        Assert.Equal(keys, result.UnverifiedTableKeys);
        Assert.Equal("open", result.Approval!.Status);
        Assert.Contains("[kip/in]: 2.5 → 2500 (", result.Approval.Message);
        Assert.Contains("unit conversion", result.Approval.Message);
        // The import result asks nobody yet: the agent corrects what it can, and approve_changes asks the user.
        Assert.StartsWith("The model now waits for the user's approval", result.Approval.Message);
        Assert.Contains("call approve_changes with one sentence on what you did: it asks the user", result.Approval.Message);
        Assert.DoesNotContain("Keep these values?", result.Approval.Message);
        Assert.False(_session.ToApprove()!.AskedInChat);
        // Nothing that saves, analyzes or closes the model goes through, above all not saving it and opening it again, and not dropping it.
        foreach (Action refused in new Action[] { () => _session.RequireEditAccess(), () => _session.RunAnalysis(), () => _session.Save(), () => _session.Close(true),
            () => _session.Close(), () => _session.Close(false) })
            Assert.StartsWith("approval_required", Assert.Throws<McpException>(refused).Message);

        // Every table stays open for edits, so that a solution can be finished before the user is asked. The user sees which tables it touched.
        var other = CsiTableExchange.ReadDatabase(_session, _folder.FullName, ["Second"], TableReadMode.ForEditing);
        File.WriteAllText(other[0].CsvPath, "Name\r\nC\r\n");
        var elsewhere = CsiTableExchange.ApplyDatabase(_session, _folder.FullName, ["Second"]);
        Assert.Equal(["Second"], elsewhere.VerifiedTableKeys);
        Assert.Equal(ModelIntegrity.NeedsApproval, _session.Integrity);
        string[] text = _session.ToApprove()!.Text(AssistantName.Unknown, "Done.").Split('\n');
        Assert.Equal("\"First\", 2.5, \"Name\" [kip/in]: 2.5 --> 2500 --> 2500 (AI assistant-->-->current)", text[1]);
        Assert.Equal(["Also changed since then:", "* \"Second\" (1 row)"], text[^2..]);

        // Importing the wrong value again verifies in itself, but does not settle it.
        CsiTableExchange.ReadDatabase(_session, _folder.FullName, keys, TableReadMode.ForEditing);
        var again = CsiTableExchange.ApplyDatabase(_session, _folder.FullName, keys);
        Assert.Equal(ModelIntegrity.NeedsApproval, _session.Integrity);
        Assert.Contains("2.5 → 2500", again.Approval!.Message);

        // A correction CSI ignores does not settle it either.
        _afterApply = () => _live["First"] = "2500";
        var ignored = CsiTableExchange.ReadDatabase(_session, _folder.FullName, keys, TableReadMode.ForEditing);
        File.WriteAllText(ignored[0].CsvPath, "Name\r\n3\r\n");
        again = CsiTableExchange.ApplyDatabase(_session, _folder.FullName, keys);
        Assert.Equal(ModelIntegrity.NeedsApproval, _session.Integrity);
        Assert.Contains("2.5 → 2500", again.Approval!.Message);

        _afterApply = null;
        var export = CsiTableExchange.ReadDatabase(_session, _folder.FullName, keys, TableReadMode.ForEditing);
        File.WriteAllText(export[0].CsvPath, "Name\r\n2.5\r\n");
        Assert.Null(CsiTableExchange.ApplyDatabase(_session, _folder.FullName, keys).Approval);
        Assert.Equal(ModelIntegrity.Modified, _session.Integrity);
        Assert.Null(_session.IntegrityDetail);
        Assert.Null(_session.Open);
    }

    [Fact]
    public void ARowThatIsRemovedInPlaceOfACorrectionStillNeedsTheUser()
    {
        _live["First"] = "2.5\r\n7";
        _units = "kip/in";
        CsiTableExchange.ReadDatabase(_session, _folder.FullName, ["First"], TableReadMode.ForEditing);
        _afterApply = () => _live["First"] = "2500\r\n7";
        Assert.Equal("open", CsiTableExchange.ApplyDatabase(_session, _folder.FullName, ["First"]).Approval!.Status);
        _afterApply = null;
        var export = CsiTableExchange.ReadDatabase(_session, _folder.FullName, ["First"], TableReadMode.ForEditing);
        File.WriteAllText(export[0].CsvPath, "Name\r\n7\r\n");
        var removed = CsiTableExchange.ApplyDatabase(_session, _folder.FullName, ["First"], deleteMissingRows: true);
        // The import itself is as submitted. What the program did to the row that is gone is still the user's to see.
        Assert.Equal(["First"], removed.VerifiedTableKeys);
        Assert.Null(removed.Mismatches);
        Assert.Equal("open", removed.Approval!.Status);
        Assert.Equal(ModelIntegrity.NeedsApproval, _session.Integrity);
        Assert.Contains("\"First\", 2.5, \"Name\" [kip/in]: 2.5 --> 2500 --> row removed (AI assistant-->-->current)", _session.ToApprove()!.Text(AssistantName.Unknown, "Done."));
        Assert.StartsWith("approval_required", Assert.Throws<McpException>(() => _session.Close(false)).Message);
    }

    [Fact]
    public void OnlyTheUserClosesAModelThatWaitsForTheirApproval()
    {
        ApplyWithUnitError();
        Assert.Contains("Only the user can close this model", Assert.Throws<McpException>(() => _session.Close(false)).Message);
        _app.Verify(a => a.ApplicationExit(It.IsAny<bool>()), Times.Never());
        // Past the approval, closing goes on to its usual checks. This test double has no model file.
        Assert.StartsWith("model_path_mismatch", Assert.Throws<McpException>(() => _session.Close(false, closedByUser: true)).Message);
    }

    [Fact]
    public void AMinorChangeIsFlaggedWithBothValuesAndTheSessionStaysUsable()
    {
        _field = "Color";
        _units = "-"; // so the only column is not taken for the row's name
        _live["First"] = "Red";
        CsiTableExchange.ReadDatabase(_session, _folder.FullName, ["First"], TableReadMode.ForEditing);
        _afterApply = () => _live["First"] = "Blue";
        var result = CsiTableExchange.ApplyDatabase(_session, _folder.FullName, ["First"]);
        var change = Assert.Single(Assert.Single(result.KnownChanges!).Fields);
        Assert.Equal(("Color", ReadBack.NewLabel, 1), (change.Field, change.Note, change.CellCount));
        Assert.EndsWith(": Red → Blue", Assert.Single(change.Examples));
        Assert.Null(result.Approval);
        Assert.Null(result.Mismatches);
        Assert.Equal(ModelIntegrity.Modified, _session.Integrity);
        _session.RequireEditAccess();
    }

    [Fact]
    public void AnApprovalCoversOnlyTheDifferencesItWasGivenFor()
    {
        string log = ApplyWithUnitError().ImportLogPath;
        var first = _session.ToApprove()!;
        CsiTableExchange.ReadDatabase(_session, _folder.FullName, ["First"], TableReadMode.ForEditing);
        _afterApply = () => _live["First"] = "2500000";
        CsiTableExchange.ApplyDatabase(_session, _folder.FullName, ["First"]);
        Assert.False(_session.Approve(first, "late"));
        Assert.Equal(ModelIntegrity.NeedsApproval, _session.Integrity);
        Assert.True(_session.Approve(_session.ToApprove()!, "Approved in a test"));
        Assert.Equal(ModelIntegrity.Modified, _session.Integrity);
        Assert.DoesNotContain("Approved", File.ReadAllText(log));
        Assert.Contains(_folder.EnumerateFiles("*.log"), file => File.ReadAllText(file.FullName).Contains("Approved in a test"));
        _session.RequireEditAccess();
    }

    [Fact]
    public void AnUnknownStateIsSavedOnlyAfterApproval()
    {
        _session.MarkUncertain("The import was interrupted.");
        Assert.StartsWith("approval_required", Assert.Throws<McpException>(() => _session.Close(true)).Message);
        var question = _session.ToApprove()!;
        Assert.Contains("The import was interrupted.", question.SaveQuestion);
        Assert.True(_session.Approve(question, "yes"));
        // Approving the save does not make the state known.
        Assert.StartsWith("needs_recovery", Assert.Throws<McpException>(() => _session.RequireEditAccess()).Message);
        Assert.Null(_session.ToApprove());
        _session.MarkUncertain("Something else failed.");
        Assert.StartsWith("approval_required", Assert.Throws<McpException>(() => _session.Close(true)).Message);
    }

    private TableApplyResult ApplyWithUnitError()
    {
        _live["First"] = "2.5";
        _units = "kip/in";
        CsiTableExchange.ReadDatabase(_session, _folder.FullName, ["First"], TableReadMode.ForEditing);
        _afterApply = () => _live["First"] = "2500";
        return CsiTableExchange.ApplyDatabase(_session, _folder.FullName, ["First"]);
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
    public void RowsCsiKeptOrAddedAreFlaggedAndTheSessionStaysUsable()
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
        Assert.Null(result.Approval);
        Assert.Equal(ModelIntegrity.Modified, _session.Integrity);
        Assert.Contains("StillUsed", File.ReadAllText(result.ImportLogPath));
    }

    [Fact]
    public void ManyRowsOfOneNameAndManyFilledInValuesStayShort()
    {
        _live["First"] = "North";
        CsiTableExchange.ReadDatabase(_session, _folder.FullName, ["First"], TableReadMode.ForEditing);
        _afterApply = () => _live["First"] = "North" + string.Concat(Enumerable.Repeat("\r\nW000", 212));
        var difference = Assert.Single(CsiTableExchange.ApplyDatabase(_session, _folder.FullName, ["First"]).TablesWithDifferences!);
        Assert.Equal(new[] { "W000 (212 rows)" }, difference.RowsAddedByCsi);
    }

    [Fact]
    public void AListInAnotherOrderIsOnlyLogged()
    {
        _live["First"] = "North";
        var export = CsiTableExchange.ReadDatabase(_session, _folder.FullName, ["First"], TableReadMode.ForEditing);
        File.WriteAllText(export[0].CsvPath, "Name\r\nNorth\r\nEast\r\n");
        _afterApply = () => _live["First"] = "East\r\nNorth";
        var result = CsiTableExchange.ApplyDatabase(_session, _folder.FullName, ["First"]);
        Assert.Equal(new[] { "First" }, result.VerifiedTableKeys);
        Assert.Null(result.Approval);
        Assert.Contains("the list came back in another order", File.ReadAllText(result.ImportLogPath));
    }

    [Fact]
    public void KeptRowsDoNotExcuseAMissingSubmittedRow()
    {
        var result = DeleteAllButNorth("Other\r\nStillUsed");
        Assert.Equal(new[] { "First" }, result.UnverifiedTableKeys);
        Assert.Null(result.TablesWithDifferences);
        Assert.Contains("not in the model: North", result.Approval!.Message);
        Assert.Equal(ModelIntegrity.NeedsApproval, _session.Integrity);
    }

    [Fact]
    public void ImportErrorsLeaveAKnownOutcomeOnceEveryTableWasReadBack()
    {
        // CSI counts an error for a single record and returns 0. What became of the record is in the read-back.
        _importErrors = 1;
        var result = DeleteAllButNorth("North\r\nStillUsed");
        Assert.Equal(1, result.Errors);
        Assert.Single(result.TablesWithDifferences!);
        Assert.Null(result.Approval);
        Assert.Equal(ModelIntegrity.Modified, _session.Integrity);
    }

    private static string ErrorLog(string field, int record, string text) =>
        $"*** Error Message 1 ***\r\nTable name:  FIRST\r\nField name:  {field}\r\nRecord:  {record}\r\n{text}\r\n\r\nFirst Table:  1 of 2 records successfully read\r\n";

    private TableApplyResult ApplyRows(string field, string live, string submitted, string readBack, string description)
    {
        (_field, _description, _live["First"]) = (field, description, live);
        var exports = CsiTableExchange.ReadDatabase(_session, _folder.FullName, ["First"], TableReadMode.ForEditing);
        File.WriteAllText(exports[0].CsvPath, $"{field}\r\n{submitted}\r\n");
        _afterApply = () => _live["First"] = readBack;
        return CsiTableExchange.ApplyDatabase(_session, _folder.FullName, ["First"]);
    }

    [Fact]
    public void ANewRowCsiSkippedIsReportedWithCsisDescriptionOfTheFieldAndNeedsNoApproval()
    {
        // ETABS 23.3.2 skips a group assignment of the type Frame with return code 0. Its description of the field names Line.
        const string description = "This is one of the following incating the object type: Point, Line, Area, Link, Tendon, Strip.";
        _importErrors = 1;
        _importLog = ErrorLog("OBJECTTYPE", 2, "Item Frame not recognized; record skipped");
        var result = ApplyRows("ObjectType", "Line", "Line\r\nFrame", "Line", description);
        Assert.Equal(new[] { "First, row 2 (Frame), ObjectType 'Frame': Item Frame not recognized; record skipped" }, result.CsiErrors);
        Assert.Null(result.CsiWarnings);
        Assert.Equal(new FieldDescription("First", "ObjectType", description), Assert.Single(result.FieldDescriptions!));
        var notAdded = Assert.Single(result.RowsNotAdded!);
        Assert.Equal(("First", "row 2 (Frame)"), (notAdded.TableKey, Assert.Single(notAdded.Rows)));
        // The model is as it was for that row: no major difference, nothing to approve, and work goes on.
        Assert.Null(result.Mismatches);
        Assert.Empty(result.VerifiedTableKeys);
        Assert.Empty(result.UnverifiedTableKeys);
        Assert.Null(result.Approval);
        Assert.Equal(ModelIntegrity.Modified, _session.Integrity);
        _session.RequireEditAccess();
        Assert.Contains("New rows CSI reported and did not add: row 2 (Frame)", File.ReadAllText(result.ImportLogPath));
    }

    [Fact]
    public void ARowThatIsGoneAfterCsiSkippedItNeedsApprovalAndTheQuestionQuotesCsi()
    {
        // ETABS 23.3.2 deletes an existing load pattern whose new type it does not know.
        _importErrors = 1;
        _importLog = ErrorLog("TYPE", 2, "Item Earthquake not recognized; record skipped");
        var result = ApplyRows("Type", "Dead\r\nLive", "Dead\r\nEarthquake", "Dead", "This is one of the following load pattern types:  Dead, Live, Seismic");
        Assert.Equal(new[] { "Earthquake" }, Assert.Single(result.Mismatches!).MissingRows);
        Assert.Null(result.RowsNotAdded);
        Assert.Single(result.CsiErrors!);
        Assert.Single(result.FieldDescriptions!);
        Assert.Equal("open", result.Approval!.Status);
        Assert.Contains("Rows that are not in the model: Earthquake", result.Approval.Message);
        Assert.Contains("reported: row 2 (Earthquake), Type 'Earthquake': Item Earthquake not recognized; record skipped", result.Approval.Message);
        Assert.Equal(ModelIntegrity.NeedsApproval, _session.Integrity);
    }

    [Fact]
    public void AValueCsiReplacedWithoutAMessageComesWithCsisDescriptionOfTheField()
    {
        // ETABS 23.3.2 and SAP2000 27.1.0 store No for true, 1 and On in a Yes/No field and report nothing.
        const string description = "This item is Yes if the group is specified to be used for selection.  Otherwise it is No.";
        _units = "-"; // so the only column is not taken for the row's name
        var result = ApplyRows("Selection", "Yes", "true", "No", description);
        var cell = Assert.Single(Assert.Single(result.Mismatches!).Cells);
        Assert.Equal(("true", "No", ReadBack.NotTaken + ReadBack.OtherStored), (cell.Submitted, cell.ReadBack, cell.Note));
        Assert.Equal(description, Assert.Single(result.FieldDescriptions!).Description);
        Assert.Null(result.CsiErrors);
        Assert.Equal("open", result.Approval!.Status);
        Assert.Equal(ModelIntegrity.NeedsApproval, _session.Integrity);
    }

    [Fact]
    public void ACellLeftEmptyIsNoWrongValueToDescribe()
    {
        // SAP2000 27.1.0 warns "Color field is blank; default value is used" for a group added by its name only.
        _importLog = "*** Warning Message 1 ***\r\nTable name:  FIRST\r\nField name:  COLOR\r\nRecord:  1\r\nColor field is blank; default value is used\r\n\r\n";
        _units = "-";
        var result = ApplyRows("Color", "Red", "\"\"", "Green", "This is either a defined color or an Integer representation of the color.");
        Assert.Equal(new[] { "First, row 1, Color '': Color field is blank; default value is used" }, result.CsiWarnings);
        Assert.Equal(("", "Green"), (Assert.Single(Assert.Single(result.Mismatches!).Cells).Submitted, result.Mismatches![0].Cells[0].ReadBack));
        Assert.Null(result.FieldDescriptions);
        Assert.DoesNotContain("reported", result.Approval!.Message);
    }

    [Fact]
    public void LiveFieldsCarryCsisDescription()
    {
        _description = "This item is Yes if the group is specified to be used for selection.  Otherwise it is No.";
        Assert.Equal(_description, Assert.Single(TableCatalog.GetLiveFields(_session, "First")).Description);
        _description = " ";
        Assert.Null(Assert.Single(TableCatalog.GetLiveFields(_session, "First")).Description);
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
