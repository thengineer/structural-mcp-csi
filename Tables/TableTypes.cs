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
    TableDifference[]? TablesWithDifferences = null, string[]? CsiWarnings = null);
/// <summary>A table that holds every submitted row plus rows CSI kept or added on its own.</summary>
public sealed record TableDifference(string TableKey, string[] RowsKeptByCsi, string[] RowsAddedByCsi);

internal sealed record EditSnapshot(Guid SessionId, string CsvPath, string TableKey, int TableVersion,
    string[] FieldKeys, ModelUnits PresentUnits, string BaselineHash);
internal sealed record TableData(string[] FieldKeys, int RowCount, string[] Cells);
