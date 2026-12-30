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
public sealed record TableField(string FieldKey, string DisplayName, string? Units, bool? IsImportable);
public sealed record TableExport(string TableKey, string CsvPath, int RowCount);
public sealed record SkippedImportRows(string TableKey, string[] MissingNames, int SubmittedRows, int ReadBackRows);
public sealed record TableApplyResult(int ReturnCode, int FatalErrors, int Errors, int Warnings,
    int InformationMessages, string ImportLogPath, string[] VerifiedTableKeys, string[] UnverifiedTableKeys, SkippedImportRows[]? SkippedRows = null,
    TableDifference[]? TablesWithDifferences = null, string[]? CsiWarnings = null,
    TableMismatch[]? Mismatches = null, TableAdjustments[]? KnownChanges = null, ApprovalResult? Approval = null);
/// <summary>approved, declined or open: whether the user accepted what CSI did differently, and what to do next.</summary>
public sealed record ApprovalResult(string Status, string Message);
/// <summary>One cell that came back other than submitted, and why, as far as known.</summary>
public sealed record CellDifference(string Row, string Field, string? Units, string Submitted, string ReadBack, string Note);
/// <summary>What does not match in a table. The import log lists every cell.</summary>
public sealed record TableMismatch(string TableKey, int CellCount, CellDifference[] Cells, string[]? MissingRows = null, string? RowOrder = null);
/// <summary>Minor changes CSI is known to make on its own: each value it chose, once per column. The import log lists every cell.</summary>
public sealed record TableAdjustments(string TableKey, int CellCount, CellDifference[] Examples);
/// <summary>A table that holds every submitted row plus rows CSI kept or added on its own.</summary>
public sealed record TableDifference(string TableKey, string[] RowsKeptByCsi, string[] RowsAddedByCsi);

internal sealed record EditSnapshot(Guid SessionId, string CsvPath, string TableKey, int TableVersion,
    string[] FieldKeys, ModelUnits PresentUnits, string BaselineHash);
internal sealed record TableData(string[] FieldKeys, int RowCount, string[] Cells);
