using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CSiAPIv1;
using ModelContextProtocol;

namespace CsiMcp;

internal static class CsiTableExchange
{
    private sealed record PendingTable(string Key, string Path, int Version, TableData Before, TableData Data, TableField[] Fields);

    public static TableExport[] ReadDatabase(CsiSession session, string directory, string[] tableKeys, TableReadMode mode, ResultOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        options = options?.Normalized();
        if (!Enum.IsDefined(mode)) throw new McpException("invalid_input: Unknown table read mode.");
        bool editing = mode == TableReadMode.ForEditing;
        if (editing) session.RequireEditAccess();
        if (editing && options?.Active == true) throw new McpException("invalid_input: Result filters apply to Display exports only.");
        if ((options?.ValueFields != null || options?.LocationFields != null) && options.Envelope is not (ResultEnvelope.AcrossCases or ResultEnvelope.ByCase))
            throw new McpException("invalid_input: valueFields and locationFields require a ByCase or AcrossCases envelope.");
        var empty = ValidateSelection(session, tableKeys, editing);
        if (options?.Active == true)
            return ResultDisplay.WithSettings(session, options, resolved => ExportFiles(session, directory, tableKeys, false, resolved, empty, cancellationToken));
        return ExportFiles(session, directory, tableKeys, editing, null, empty, cancellationToken);
    }

    private static TableExport[] ExportFiles(CsiSession session, string directory, string[] tableKeys, bool editing, ResultOptions? options,
        HashSet<string> empty, CancellationToken cancellationToken)
    {
        string folder = Directory.CreateDirectory(Path.GetFullPath(directory)).FullName;
        var exports = new List<TableExport>();
        foreach (string key in tableKeys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fields = TableCatalog.GetLiveFields(session, key);
            string[] groups = options?.Groups is { } chosen && !chosen.Contains("All", StringComparer.OrdinalIgnoreCase)
                ? chosen.Distinct().ToArray() : [""];
            TableData table;
            int version;
            try { table = ExportFromCsi(session, key, fields, editing, out version, groups[0]); }
            catch (McpException ex) when (empty.Contains(key) && ToolErrors.Code(ex) == "table_export_failed")
            {
                // SAP2000 27 returns code 1 for a table without rows, or writes another table (Program Control) to the file.
                throw new McpException($"table_empty: '{key}' has no rows in this model, and {session.Product} cannot export it while it is empty. " +
                    "Leave it out of tableKeys to export the others.", ex);
            }
            foreach (string group in groups.Skip(1))
            {
                cancellationToken.ThrowIfCancellationRequested();
                table = ResultEnvelopeTable.Union(table, ExportFromCsi(session, key, fields, false, out _, group));
            }
            if (options != null && (options.Cases != null || options.Combos != null))
            {
                int caseColumn = Array.IndexOf(table.FieldKeys, "OutputCase");
                if (caseColumn < 0) throw new McpException($"invalid_input: '{key}' has no OutputCase field to verify the requested case/combination selection.");
                var requested = (options.Cases ?? []).Concat(options.Combos ?? []).ToHashSet(StringComparer.Ordinal);
                for (int row = 0; row < table.RowCount; row++)
                {
                    string actual = table.Cells[row * table.FieldKeys.Length + caseColumn];
                    if (!requested.Contains(actual)) throw new McpException($"readback_mismatch: CSI returned unrequested output case '{actual}' in '{key}'.");
                }
            }
            if (options?.Envelope is ResultEnvelope.ByCase or ResultEnvelope.AcrossCases)
                table = ResultEnvelopeTable.Reduce(key, table, options);
            cancellationToken.ThrowIfCancellationRequested();
            string path = CsvPath(folder, session, key);
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var writer = new StreamWriter(temp, false, new UTF8Encoding(false)))
                    TableFileCodec.WriteCsv(writer, table);
                var snapshot = editing ? new EditSnapshot(session.Id, path, key, version, table.FieldKeys,
                    session.GetPresentUnits(), Baseline(table)) : null;
                File.Move(temp, path, true);
                session.ForgetExport(path);
                if (snapshot != null) session.RememberExport(snapshot);
                exports.Add(new(key, path, table.RowCount));
            }
            finally { Cleanup.DeleteTemporaryFile(temp); }
        }
        return exports.ToArray();
    }

    public static TableApplyResult ApplyDatabase(CsiSession session, string directory, string[] tableKeys, CancellationToken cancellationToken = default,
        bool deleteMissingRows = false)
    {
        session.RequireEditAccess();
        cancellationToken.ThrowIfCancellationRequested();
        ValidateSelection(session, tableKeys, true);
        string folder = Path.GetFullPath(directory);
        var units = session.GetPresentUnits();
        var pending = new List<PendingTable>();
        // Finish validation of the entire batch before placing a single row in CSI's edit buffer.
        foreach (string key in tableKeys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ToolCall.WorksOn(key);
            string path = CsvPath(folder, session, key);
            var snapshot = session.GetEditSnapshot(path, key);
            var fields = TableCatalog.GetLiveFields(session, key);
            var current = ExportFromCsi(session, key, fields, true, out int version);
            if (snapshot.TableVersion != version || snapshot.PresentUnits != units || snapshot.BaselineHash != Baseline(current))
                throw new McpException($"export_outdated: '{key}' or its units changed in CSI. Export it again before applying edits.");
            using var file = File.OpenText(path);
            var submitted = TableFileCodec.ReadCsv(key, file, snapshot.FieldKeys);
            // A CSV replaces its whole table, so a row left out is a row deleted. Writing only the
            // new rows is an easy mistake; deleting has to be asked for.
            if (!deleteMissingRows && RowsLeftOut(current, submitted) is { Count: > 0 } leftOut)
            {
                string shown = leftOut.Labels.Length == 0 ? "" :
                    $" ({string.Join(", ", leftOut.Labels.Take(10))}{(leftOut.Labels.Length > 10 ? $" and {leftOut.Labels.Length - 10} more" : "")})";
                throw new McpException($"rows_left_out: '{key}': the CSV leaves out {leftOut.Count} existing row{(leftOut.Count == 1 ? "" : "s")}{shown}, which would delete " +
                    $"{(leftOut.Count == 1 ? "it" : "them")}. Nothing was applied. Keep the exported rows and add or edit, or set deleteMissingRows=true to delete.");
            }
            pending.Add(new(key, path, version, current, submitted, fields));
        }

        ToolCall.WorksOn(null);
        string logPath = Path.Combine(folder, $"csi-import-{Guid.NewGuid():N}.log");
        using var logFile = new StreamWriter(logPath);
        var db = session.SapModel.DatabaseTables;
        int fatal = 0, errors = 0, warnings = 0, info = 0, code;
        string log = "";
        // ApplyEditedTables consumes a process-wide staging list. Clear residual staging
        // from a failed prior call before building this batch in our owned instance.
        try
        {
            CsiSession.Check(db.CancelTableEditing(), "Clear staged table edits");
            foreach (var item in pending)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ToolCall.WorksOn(item.Key);
                int version = item.Version;
                var keys = item.Data.FieldKeys;
                var cells = item.Data.Cells;
                CsiSession.Check(db.SetTableForEditingArray(item.Key, ref version, ref keys, item.Data.RowCount,
                    ref cells), $"Stage {item.Key}");
            }
            ToolCall.WorksOn(null);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (Exception ex)
        {
            Cleanup.TryReport(() => logFile.WriteLine(ex.Message), "Could not write staging failure log");
            try { CsiSession.Check(db.CancelTableEditing(), "Clear staging after failure"); }
            catch (Exception cleanupFailure)
            {
                session.MarkUncertain($"CSI staging could not be cleared: {ToolErrors.Text(cleanupFailure)}");
                throw ToolErrors.Wrap("", new AggregateException(ex, cleanupFailure),
                    $"; CSI staging cleanup failed: {ToolErrors.Text(cleanupFailure)}");
            }
            throw;
        }
        // Once apply begins, a retry needs a fresh export even if the RPC reply is lost.
        foreach (var item in pending) session.ForgetExport(item.Path);
        // After commit begins, finish read-back even if the client cancels. The
        // model may already be changed and its actual outcome must be recorded.
        bool outcomeKnown = false;
        try
        {
            Exception? applyFailure = null;
            try { code = db.ApplyEditedTables(true, ref fatal, ref errors, ref warnings, ref info, ref log); }
            catch (Exception ex)
            {
                applyFailure = ex;
                code = -1;
                logFile.WriteLine($"CSI did not return an apply result: {ex.Message}");
            }
            logFile.WriteLine(log);
            var verified = new List<string>();
            var unverified = new List<string>();
            var skipped = new List<SkippedImportRows>();
            var differences = new List<TableDifference>();
            foreach (var item in pending)
            {
                try
                {
                    var actual = ExportFromCsi(session, item.Key, item.Fields, true, out _);
                    if (Matches(item.Data, actual, item.Fields))
                    {
                        verified.Add(item.Key);
                        continue;
                    }
                    logFile.WriteLine($"Read-back differs for '{item.Key}' (submitted {item.Data.RowCount}, read back {actual.RowCount} rows).");
                    // Rows CSI kept or added on its own leave a known state: every submitted row is in the model.
                    if (ExtraRows(item.Before, item.Data, actual, item.Fields) is { } extra)
                    {
                        logFile.WriteLine($"All submitted rows are present. CSI kept {extra.Kept.Length} row(s) the edit left out: {string.Join(", ", extra.Kept)}. " +
                            $"CSI added {extra.Added.Length} row(s): {string.Join(", ", extra.Added)}.");
                        differences.Add(new(item.Key, Capped(extra.Kept, 10, ""), Capped(extra.Added, 10, "")));
                        continue;
                    }
                    if (item.Key == "Load Pattern Definitions - Auto Seismic - User Coefficient")
                    {
                        var missing = MissingUserCoefficientPatterns(item.Data, actual);
                        if (missing.Length > 0 || actual.RowCount < item.Data.RowCount)
                        {
                            skipped.Add(new(item.Key, missing, item.Data.RowCount, actual.RowCount));
                            logFile.WriteLine($"Potentially skipped user-coefficient patterns: {string.Join(", ", missing)}. Define the Seismic patterns first and use IsAuto=No; see csi://knowledge/table-import-notes.");
                        }
                    }
                }
                catch (Exception ex) { logFile.WriteLine($"Read-back failed for '{item.Key}': {ex.Message}"); }
                unverified.Add(item.Key);
            }
            if (applyFailure != null)
                throw new McpException($"apply_interrupted: CSI apply was interrupted. Verified {verified.Count} of {pending.Count} tables. See {logPath} before retrying.", applyFailure);
            outcomeKnown = code == 0 && fatal == 0 && errors == 0 && unverified.Count == 0;
            if (outcomeKnown) session.MarkModified();
            var messages = ImportWarnings(log);
            return new(code, fatal, errors, warnings, info, logPath, verified.ToArray(), unverified.ToArray(), skipped.ToArray(),
                differences.Count > 0 ? differences.ToArray() : null, messages.Length > 0 ? Capped(messages, 20, " in the import log") : null);
        }
        finally
        {
            if (!outcomeKnown) session.MarkUncertain($"Table apply outcome was not fully verified. See '{logPath}'.");
        }
    }

    /// <summary>
    /// Existing rows that the submitted table no longer contains. With a unique row identifier
    /// (GUID or UniqueName) each one is found exactly, so renamed, edited and reordered rows are
    /// not counted. Without one, only a lower row count is certain; labels that are gone are named.
    /// </summary>
    internal static (int Count, string[] Labels) RowsLeftOut(TableData current, TableData submitted)
    {
        int width = current.FieldKeys.Length, id = IdColumn(current);
        var rows = Enumerable.Range(0, current.RowCount);
        if (id >= 0)
        {
            var ids = rows.Select(row => current.Cells[row * width + id]).ToArray();
            if (ids.All(value => value.Length > 0) && ids.Distinct(StringComparer.Ordinal).Count() == ids.Length)
            {
                var kept = Enumerable.Range(0, submitted.RowCount).Select(row => submitted.Cells[row * width + id]).ToHashSet(StringComparer.Ordinal);
                var gone = RowLabels(current, rows.Where(row => !kept.Contains(ids[row])).ToArray());
                return (gone.Length, gone);
            }
        }
        int fewer = current.RowCount - submitted.RowCount;
        if (fewer <= 0) return (0, []);
        var remaining = RowLabels(submitted, Enumerable.Range(0, submitted.RowCount).ToArray()).ToHashSet(StringComparer.Ordinal);
        return (fewer, RowLabels(current, rows.ToArray()).Where(label => !remaining.Contains(label)).Distinct().ToArray());
    }

    private static string[] RowLabels(TableData table, int[] rows)
    {
        int col = Array.IndexOf(table.FieldKeys, "Name");
        if (col < 0) col = 0;
        return rows.Select(row => table.Cells[row * table.FieldKeys.Length + col] is { Length: > 0 } label ? label : $"row {row + 1}").ToArray();
    }

    internal static string[] MissingUserCoefficientPatterns(TableData expected, TableData actual)
    {
        static IEnumerable<string> Names(TableData data)
        {
            int col = Array.IndexOf(data.FieldKeys, "Name");
            return col < 0 ? [] : Enumerable.Range(0, data.RowCount).Select(row => data.Cells[row * data.FieldKeys.Length + col]).Where(s => !string.IsNullOrWhiteSpace(s));
        }
        return Names(expected).Except(Names(actual), StringComparer.Ordinal).Distinct().ToArray();
    }

    // Returns the requested tables that CSI marks as empty in this model.
    private static HashSet<string> ValidateSelection(CsiSession session, string[] keys, bool editing)
    {
        if (keys.Length == 0 || keys.Any(string.IsNullOrWhiteSpace) || keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != keys.Length)
            throw new McpException("invalid_input: Supply a non-empty list of distinct table keys.");
        int count = 0;
        string[] available = [], names = [];
        int[] importTypes = [];
        bool[] empty = [];
        CsiSession.Check(session.SapModel.DatabaseTables.GetAllTables(ref count, ref available, ref names, ref importTypes,
            ref empty), "List model tables");
        bool locked = editing && session.SapModel.GetModelIsLocked();
        var withoutRows = new HashSet<string>(StringComparer.Ordinal);
        foreach (string key in keys)
        {
            ToolCall.WorksOn(key);
            int i = Array.IndexOf(available, key);
            if (i < 0) throw new McpException($"unknown_table: Unknown model table '{key}'. Use its exact table key; search_table_names finds it.{NameSelection.Hint(key, available)}");
            // CSI import type 2 requires an unlocked model. Type 3 permits both lock states.
            if (editing && !(importTypes[i] == 3 || (importTypes[i] == 2 && !locked)))
                throw new McpException($"table_not_editable: '{key}' cannot be interactively edited (import type {importTypes[i]}, locked={locked}).");
            if (empty is not null && i < empty.Length && empty[i]) withoutRows.Add(key);
        }
        ToolCall.WorksOn(null);
        return withoutRows;
    }

    private static TableData ExportFromCsi(CsiSession session, string key, TableField[] fields, bool editing, out int version, string group = "")
    {
        string path = Path.Combine(Path.GetTempPath(), $"csi-{Guid.NewGuid():N}.tsv");
        try
        {
            version = 0;
            var db = session.SapModel.DatabaseTables;
            string[] allFields = [""];
            int code = editing ? db.GetTableForEditingCSVFile(key, "", ref version, path, "\t")
                : db.GetTableForDisplayCSVFile(key, ref allFields, group, ref version, path, "\t");
            CsiSession.Check(code, $"Export {key}", "table_export_failed");
            if (!File.Exists(path) || new FileInfo(path).Length == 0)
            {
                if (editing) throw new McpException($"table_export_failed: CSI did not supply an editing header for '{key}'.");
                return new(fields.Select(f => f.FieldKey).ToArray(), 0, []);
            }
            using var reader = File.OpenText(path);
            return TableFileCodec.ReadCsiTabExport(key, reader, fields);
        }
        finally { Cleanup.DeleteTemporaryFile(path); }
    }

    // Session-specific names prevent a second open model from overwriting a live editing export.
    private static string CsvPath(string directory, CsiSession session, string key) =>
        Path.Combine(directory, $"{Uri.EscapeDataString(key)}.{session.Id:N}.csv");

    private static string Baseline(TableData table)
    {
        using var hash = SHA256.Create();
        using var stream = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write);
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        // Length-prefixed strings distinguish ["ab","c"] from ["a","bc"], including empty cells.
        writer.Write(table.RowCount);
        writer.Write(table.FieldKeys.Length);
        foreach (string key in table.FieldKeys) writer.Write(key);
        foreach (string cell in table.Cells) writer.Write(cell);
        writer.Flush();
        stream.FlushFinalBlock();
        return Convert.ToHexString(hash.Hash!);
    }

    private static int IdColumn(TableData table) => Array.FindIndex(table.FieldKeys, key => key is "GUID" or "UniqueName");

    private static bool[] MeasuredColumns(TableData table, TableField[] fields) =>
        table.FieldKeys.Select(key => fields.Any(f => f.FieldKey == key && !string.IsNullOrWhiteSpace(f.Units))).ToArray();

    private static bool SameRow(TableData expected, int row, TableData actual, int other, bool[] measured, int skip)
    {
        int width = expected.FieldKeys.Length;
        for (int col = 0; col < width; col++)
        {
            if (col == skip) continue;
            string left = expected.Cells[row * width + col], right = actual.Cells[other * width + col];
            if (left == right) continue;
            // Model labels such as 001 are strings. Only unit-bearing columns get numeric comparison.
            if (!measured[col] || !SameDecimalText(left, right))
                return false;
        }
        return true;
    }

    /// <summary>
    /// For a read-back that failed verification: the read-back rows that no submitted row accounts
    /// for, when every submitted row is present. Null when a submitted row is missing or changed.
    /// CSI leaves such rows behind when it refuses to delete an item that is still referenced.
    /// Row order is ignored; this explains a mismatch and never verifies anything.
    /// </summary>
    internal static int[]? RetainedRows(TableData expected, TableData actual, TableField[] fields)
    {
        if (actual.RowCount <= expected.RowCount || !expected.FieldKeys.SequenceEqual(actual.FieldKeys)) return null;
        int width = expected.FieldKeys.Length, id = IdColumn(expected);
        var measured = MeasuredColumns(expected, fields);
        var unclaimed = Enumerable.Range(0, actual.RowCount).ToList();
        for (int row = 0; row < expected.RowCount; row++)
        {
            // A row added in the edit has no identifier yet, so it matches on every other field.
            int skip = id >= 0 && expected.Cells[row * width + id].Length == 0 ? id : -1;
            int index = unclaimed.FindIndex(other => SameRow(expected, row, actual, other, measured, skip));
            if (index < 0) return null;
            unclaimed.RemoveAt(index);
        }
        return unclaimed.ToArray();
    }

    /// <summary>
    /// For a read-back that holds every submitted row plus others: the other rows, split into
    /// those CSI kept (identical to a row from before the apply) and those CSI added on its own.
    /// Null when the difference is anything else, including a kept row whose content changed.
    /// </summary>
    internal static (string[] Kept, string[] Added)? ExtraRows(TableData before, TableData submitted, TableData actual, TableField[] fields)
    {
        if (!before.FieldKeys.SequenceEqual(actual.FieldKeys) || RetainedRows(submitted, actual, fields) is not { } extra) return null;
        int width = actual.FieldKeys.Length, id = IdColumn(actual);
        var measured = MeasuredColumns(actual, fields);
        if (id < 0)
        {
            // Without an identifier row order can carry meaning, so the submitted rows must still be in order.
            var claimed = Enumerable.Range(0, actual.RowCount).Except(extra).ToArray();
            for (int row = 0; row < submitted.RowCount; row++)
                if (!SameRow(submitted, row, actual, claimed[row], measured, -1)) return null;
        }
        var earlier = Enumerable.Range(0, before.RowCount).ToList();
        var kept = new List<int>();
        var added = new List<int>();
        foreach (int row in extra)
        {
            int index = earlier.FindIndex(old => SameRow(before, old, actual, row, measured, -1));
            if (index >= 0)
            {
                earlier.RemoveAt(index);
                kept.Add(row);
                continue;
            }
            // Same identifier as before but other content: CSI changed a row nobody submitted.
            string key = id >= 0 ? actual.Cells[row * width + id] : "";
            if (key.Length > 0 && earlier.Any(old => before.Cells[old * width + id] == key)) return null;
            added.Add(row);
        }
        return (RowLabels(actual, kept.ToArray()), RowLabels(actual, added.ToArray()));
    }

    private static string[] Capped(string[] items, int limit, string where) =>
        items.Length <= limit ? items : [.. items.Take(limit), $"and {items.Length - limit} more{where}"];

    /// <summary>The warning messages of a CSI import log, each prefixed with its table when CSI names one.</summary>
    internal static string[] ImportWarnings(string log)
    {
        var lines = log.Split('\n').Select(line => line.Trim()).ToArray();
        var found = new List<string>();
        for (int i = 0; i < lines.Length; i++)
        {
            if (!lines[i].StartsWith("*** Warning Message", StringComparison.Ordinal)) continue;
            string table = "";
            var text = new List<string>();
            for (; i + 1 < lines.Length && lines[i + 1].Length > 0 && !lines[i + 1].StartsWith("***", StringComparison.Ordinal); i++)
            {
                const string label = "Table name:";
                if (lines[i + 1].StartsWith(label, StringComparison.Ordinal)) table = lines[i + 1][label.Length..].Trim() + ": ";
                else text.Add(lines[i + 1]);
            }
            if (text.Count > 0) found.Add(table + string.Join(" ", text));
        }
        return found.ToArray();
    }

    internal static bool Matches(TableData expected, TableData actual, TableField[] fields)
    {
        if (expected.RowCount != actual.RowCount || !expected.FieldKeys.SequenceEqual(actual.FieldKeys)) return false;
        int width = expected.FieldKeys.Length;
        var measured = MeasuredColumns(expected, fields);
        // Reorder only when CSI provides a unique row identifier. In other tables row order
        // can carry meaning (for example, points defining a curve).
        int id = IdColumn(expected);
        var byId = new Dictionary<string, int>(StringComparer.Ordinal);
        if (id >= 0)
        {
            for (int row = 0; row < actual.RowCount; row++)
            {
                string value = actual.Cells[row * width + id];
                if (value.Length == 0 || !byId.TryAdd(value, row)) { byId.Clear(); break; }
            }
        }
        bool Same(int row, int other, int skip) => SameRow(expected, row, actual, other, measured, skip);

        if (byId.Count == 0)
        {
            for (int row = 0; row < expected.RowCount; row++)
                if (!Same(row, row, -1)) return false;
            return true;
        }

        // Rows added in the edit have no identifier yet; CSI assigns one on import. Match them
        // against the read-back rows no existing identifier claimed, on every other field.
        var added = new List<int>();
        for (int row = 0; row < expected.RowCount; row++)
        {
            string key = expected.Cells[row * width + id];
            if (key.Length == 0) added.Add(row);
            else if (!byId.Remove(key, out int other) || !Same(row, other, -1)) return false;
        }
        var unclaimed = byId.Values.Order().ToList();
        foreach (int row in added)
        {
            int index = unclaimed.FindIndex(other => Same(row, other, id));
            if (index < 0) return false;
            unclaimed.RemoveAt(index);
        }
        return true;
    }

    private static bool SameDecimalText(string left, string right)
    {
        const NumberStyles style = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
        if (!decimal.TryParse(left, style, CultureInfo.InvariantCulture, out _) ||
            !decimal.TryParse(right, style, CultureInfo.InvariantCulture, out _)) return false;
        // Compare digits after trimming only fractional padding. Parsing values for equality
        // can round distinct, very small values to zero and falsely verify a changed result.
        static string TrimPadding(string value) => value.Contains('.') ? value.TrimEnd('0').TrimEnd('.') : value;
        return TrimPadding(left) == TrimPadding(right);
    }
}
