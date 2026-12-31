using System.Text.Json.Serialization;

namespace CsiMcp;

[JsonConverter(typeof(JsonStringEnumConverter<OpenMode>))]
public enum OpenMode { ReadOnly, ReadOnlyWithAnalysis, ReadWrite }

[JsonConverter(typeof(JsonStringEnumConverter<TableReadMode>))]
public enum TableReadMode { Display, ForEditing }

// Run: the case's Run / Do Not Run flag; null when CSI does not report it.
public sealed record AnalysisCaseStatus(string CaseName, string Status, bool? Run = null);
public sealed record ResultSelections(string[] Cases, string[] Combos, string[] Groups);
public sealed record TableInfo(string TableKey, string DisplayName);
/// <summary>Description: CSI's own text about the field, from an open model. It names the allowed values where CSI documents them.</summary>
public sealed record TableField(string FieldKey, string DisplayName, string? Units, bool? IsImportable, string? Description = null);
// EmptyReason: why a Display export has no rows; null when it has rows or the reason is not known.
public sealed record TableExport(string TableKey, string CsvPath, int RowCount, string? EmptyReason = null);
public sealed record SkippedImportRows(string TableKey, string[] MissingNames, int SubmittedRows, int ReadBackRows);
public sealed record TableApplyResult(int ReturnCode, int FatalErrors, int Errors, int Warnings,
    int InformationMessages, string ImportLogPath, string[] VerifiedTableKeys, string[] UnverifiedTableKeys, SkippedImportRows[]? SkippedRows = null,
    TableDifference[]? TablesWithDifferences = null, string[]? CsiWarnings = null,
    TableMismatch[]? Mismatches = null, TableAdjustments[]? KnownChanges = null, ApprovalResult? Approval = null,
    TableEditsNotApplied[]? EditsNotApplied = null,
    string[]? CsiErrors = null, FieldDescription[]? FieldDescriptions = null, RowsNotAdded[]? RowsNotAdded = null);
/// <summary>Edits CSI ignored: these cells still hold the value from before the import. The import log lists every cell.</summary>
public sealed record TableEditsNotApplied(string TableKey, int CellCount, CellDifference[] Cells);
/// <summary>CSI's own description of a field whose value it did not take. It names the allowed values where CSI documents them.</summary>
public sealed record FieldDescription(string TableKey, string Field, string Description);
/// <summary>New rows CSI said it skipped. The model is as before for them, so they need no approval. CsiErrors says why.</summary>
public sealed record RowsNotAdded(string TableKey, string[] Rows);
/// <summary>approved, declined or open: whether the user accepted what CSI did differently, and what to do next.</summary>
public sealed record ApprovalResult(string Status, string Message);
/// <summary>One cell that came back other than submitted, and why, as far as known.</summary>
public sealed record CellDifference(string Row, string Field, string? Units, string Submitted, string ReadBack, string Note);
/// <summary>What does not match in a table. The import log lists every cell.</summary>
public sealed record TableMismatch(string TableKey, int CellCount, CellDifference[] Cells, string[]? MissingRows = null, string? RowOrder = null);
/// <summary>Minor changes CSI is known to make on its own. The import log lists every cell.</summary>
public sealed record TableAdjustments(string TableKey, int CellCount, FieldAdjustments[] Fields);
/// <summary>What CSI did in one column and why, with a few of the values as "row: submitted → now in the model".</summary>
public sealed record FieldAdjustments(string Field, string? Units, string Note, int CellCount, string[] Examples);
/// <summary>A table that holds every submitted row CSI did not refuse, plus rows CSI kept or added on its own.</summary>
public sealed record TableDifference(string TableKey, string[] RowsKeptByCsi, string[] RowsAddedByCsi);

internal sealed record EditSnapshot(Guid SessionId, string CsvPath, string TableKey, int TableVersion,
    string[] FieldKeys, ModelUnits PresentUnits, string BaselineHash);
internal sealed record TableData(string[] FieldKeys, int RowCount, string[] Cells);
