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
        directory = ToolPath.Absolute(directory, "folder for the CSV files");
        bool editing = mode == TableReadMode.ForEditing;
        if (editing) session.RequireEditAccess(tables: true);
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
        string folder = Directory.CreateDirectory(directory).FullName;
        var exports = new List<TableExport>();
        foreach (string key in tableKeys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fields = TableCatalog.GetLiveFields(session, key, out int fieldsVersion);
            string[] groups = options?.Groups is { } chosen && !chosen.Contains("All", StringComparer.OrdinalIgnoreCase)
                ? chosen.Distinct().ToArray() : [""];
            TableData table;
            int version;
            string? emptyReason = null;
            try
            {
                table = ExportOrEmpty(session, key, fields, fieldsVersion, editing, () => empty.Contains(key), out version, groups[0]);
                foreach (string group in groups.Skip(1))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    table = ResultEnvelopeTable.Union(table, ExportOrEmpty(session, key, fields, fieldsVersion, false, () => empty.Contains(key), out _, group));
                }
            }
            // With no finished case selected for display, CSI does not flag a result table as empty but fails to export it.
            catch (McpException ex) when (!editing && ToolErrors.Code(ex) == "table_export_failed" &&
                (emptyReason = ResultDisplay.EmptyReason(session, fields, empty.Contains(key), options)) != null)
            {
                table = WithoutRows(fields, false);
                version = fieldsVersion;
            }
            if (!editing && table.RowCount == 0) emptyReason ??= ResultDisplay.EmptyReason(session, fields, empty.Contains(key), options);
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
                exports.Add(new(key, path, table.RowCount, emptyReason));
            }
            finally { Cleanup.DeleteTemporaryFile(temp); }
        }
        return exports.ToArray();
    }

    public static TableApplyResult ApplyDatabase(CsiSession session, string directory, string[] tableKeys, CancellationToken cancellationToken = default,
        bool deleteMissingRows = false)
    {
        session.RequireEditAccess(tables: true);
        // While an approval is open every table can be edited, so that a solution can be finished before the user is asked.
        var earlier = session.Open?.Tables ?? [];
        var later = (session.Open?.Later ?? []).ToDictionary(table => table.Key);
        cancellationToken.ThrowIfCancellationRequested();
        var empty = ValidateSelection(session, tableKeys, true);
        string folder = ToolPath.Absolute(directory, "folder with the CSV files");
        var units = session.GetPresentUnits();
        var pending = new List<PendingTable>();
        // Finish validation of the entire batch before placing a single row in CSI's edit buffer.
        foreach (string key in tableKeys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ToolCall.WorksOn(key);
            string path = CsvPath(folder, session, key);
            var snapshot = session.GetEditSnapshot(path, key);
            var fields = TableCatalog.GetLiveFields(session, key, out int fieldsVersion);
            var current = ExportOrEmpty(session, key, fields, fieldsVersion, true, () => empty.Contains(key), out int version);
            if (snapshot.TableVersion != version || snapshot.PresentUnits != units || snapshot.BaselineHash != Baseline(current))
                throw new McpException($"export_outdated: '{key}' or its units changed in CSI. Export it again before applying edits.");
            if (current.RowCount == 0) current = current with { FieldKeys = snapshot.FieldKeys };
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
        string firstMismatch = "";
        var open = new List<OpenTable>();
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
            // CSI's own errors and warnings, placed in the submitted tables.
            var reported = ImportMessage.Read(log).Select(message => PlacedMessage.Place(message, pending.Select(p => (p.Key, p.Data, p.Fields)))).ToArray();
            // Fields whose value CSI did not take, to return what CSI says about them.
            var notTaken = new List<(string Table, TableField Field)>();
            notTaken.AddRange(reported.Where(m => m.TableKey is not null && m.Field is not null && !m.AboutEmptyCell).Select(m => (m.TableKey!, m.Field!)));
            var verified = new List<string>();
            var unverified = new List<string>();
            var skipped = new List<SkippedImportRows>();
            var differences = new List<TableDifference>();
            var adjusted = new List<TableAdjustments>();
            var mismatches = new List<TableMismatch>();
            var notApplied = new List<TableEditsNotApplied>();
            var notAdded = new List<RowsNotAdded>();
            bool allRead = true;
            foreach (var item in pending)
            {
                try
                {
                    var actual = ExportOrEmpty(session, item.Key, item.Fields, item.Version, true, () => ListTables(session).Empty.Contains(item.Key), out _);
                    var refused = reported.Where(m => m.TableKey == item.Key && m.Row is not null).Select(m => m.Row!.Value).ToHashSet();
                    var check = ReadBack.Compare(item.Key, item.Before, item.Data, actual, item.Fields, refused);
                    var first = earlier.FirstOrDefault(t => t.Key == item.Key);
                    if (first is not null) check = check.With(ReadBack.Compare(item.Key, first.Before, first.Submitted, actual, item.Fields), first.Check);
                    notTaken.AddRange(check.Mismatches.Concat(check.NotApplied).Where(cell => cell.Submitted.Length > 0 && cell.Note.StartsWith(ReadBack.NotTaken, StringComparison.Ordinal))
                        .Select(cell => item.Fields.FirstOrDefault(f => f.FieldKey == cell.Field)).OfType<TableField>().Select(field => (item.Key, field)));
                    if (check.NeedsApproval)
                        open.Add(first is null ? new(item.Key, item.Before, item.Data, item.Fields, check) : first.Now(check));
                    if (earlier.Length > 0) later[item.Key] = new(item.Key, later.GetValueOrDefault(item.Key)?.Before ?? item.Before, actual);
                    foreach (var cell in check.Rounded.Concat(check.Known)) logFile.WriteLine($"'{item.Key}': {Line(cell)}");
                    foreach (var cell in check.Mismatches) logFile.WriteLine($"'{item.Key}': MISMATCH {Line(cell)}");
                    foreach (var cell in check.NotApplied) logFile.WriteLine($"'{item.Key}': NOT APPLIED {Line(cell)}");
                    if (check.ListedInOtherOrder) logFile.WriteLine($"'{item.Key}': the list came back in another order.");
                    if (check.Known.Length > 0) adjusted.Add(Shown(item.Key, check.Known));
                    if (check.Verified)
                    {
                        verified.Add(item.Key);
                        continue;
                    }
                    logFile.WriteLine($"Read-back differs for '{item.Key}' (submitted {item.Data.RowCount}, read back {actual.RowCount} rows).");
                    if (check.NotAddedRows.Length > 0)
                    {
                        logFile.WriteLine($"New rows CSI reported and did not add: {string.Join(", ", check.NotAddedRows)}.");
                        notAdded.Add(new(item.Key, Capped(check.NotAddedRows, 10, "")));
                    }
                    // Rows CSI kept or added on its own leave a known state: every submitted row CSI did not refuse is in the model.
                    if (check.KeptRows.Length + check.AddedRows.Length > 0 && !check.SubmittedDiffers)
                    {
                        logFile.WriteLine($"All submitted rows are present. CSI kept {check.KeptRows.Length} row(s) the edit left out: {string.Join(", ", check.KeptRows)}. " +
                            $"CSI added {check.AddedRows.Length} row(s): {string.Join(", ", check.AddedRows)}.");
                        differences.Add(new(item.Key, Capped(Counted(check.KeptRows), 10, ""), Capped(Counted(check.AddedRows), 10, "")));
                    }
                    // An edit CSI ignored leaves a known state too, the one from before. The table is not as submitted, so it does not verify.
                    if (check.NotApplied.Length > 0)
                    {
                        logFile.WriteLine($"CSI did not apply {check.NotApplied.Length} edit(s) in '{item.Key}'. These cells hold the values from before the import.");
                        notApplied.Add(new(item.Key, check.NotApplied.Length, check.NotApplied.Take(ShownCells).ToArray()));
                    }
                    if (!check.SubmittedDiffers)
                    {
                        if (check.NotApplied.Length > 0) unverified.Add(item.Key);
                        continue;
                    }
                    if (check.MissingRows.Length > 0) logFile.WriteLine($"Submitted rows not in the model: {string.Join(", ", check.MissingRows)}.");
                    string? order = check.ReorderedRecords.Length > 0 ? ReadBack.OrderText(check.ReorderedRecords) : null;
                    if (order is not null) logFile.WriteLine($"'{item.Key}': {order}, which can change their meaning.");
                    if (firstMismatch.Length == 0)
                        firstMismatch = $" '{item.Key}': " + (check.Mismatches.Length > 0
                            ? $"{Line(check.Mismatches[0])}{(check.Mismatches.Length > 1 ? $", and {check.Mismatches.Length - 1} more" : "")}."
                            : check.MissingRows.Length > 0 ? $"submitted rows are missing: {string.Join(", ", Capped(check.MissingRows, 10, ""))}." : $"{order}.");
                    mismatches.Add(new(item.Key, check.Mismatches.Length, check.Mismatches.Take(ShownCells).ToArray(),
                        check.MissingRows.Length > 0 ? Capped(check.MissingRows, 10, "") : null, order));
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
                catch (Exception ex)
                {
                    allRead = false;
                    logFile.WriteLine($"Read-back failed for '{item.Key}': {ex.Message}");
                }
                unverified.Add(item.Key);
            }
            if (applyFailure != null)
                throw new McpException($"apply_interrupted: CSI apply was interrupted. Verified {verified.Count} of {pending.Count} tables. See {logPath} before retrying.", applyFailure);
            // Tables this correction left out can have changed along with the corrected ones.
            foreach (var table in earlier.Where(t => !tableKeys.Contains(t.Key)))
            {
                try
                {
                    var check = ReadBack.Compare(table.Key, table.Before, table.Submitted,
                        ExportOrEmpty(session, table.Key, table.Fields, 0, true, () => ListTables(session).Empty.Contains(table.Key), out _), table.Fields);
                    check = check.With(check, table.Check);
                    if (check.NeedsApproval) open.Add(table.Now(check));
                }
                catch (Exception ex)
                {
                    allRead = false;
                    logFile.WriteLine($"Read-back failed for '{table.Key}': {ex.Message}");
                }
            }
            // The outcome is known once every table could be read back, also after errors CSI reports for single
            // records: the read-back shows what became of them. Major differences are then for the user to judge.
            outcomeKnown = allRead && code == 0 && fatal == 0;
            ApprovalResult? approval = null;
            if (outcomeKnown && open.Count > 0)
            {
                var question = OpenDifferences.InTables(session.Product, open.ToArray(), logPath, reported, later.Values.ToArray());
                session.AwaitApproval(question);
                approval = ChangeApproval.AfterImport(question);
            }
            else if (outcomeKnown) session.MarkModified();
            string[] warningLines = reported.Where(m => !m.Message.IsError).Select(m => m.Line()).ToArray();
            string[] errorLines = reported.Where(m => m.Message.IsError).Select(m => m.Line()).ToArray();
            var descriptions = notTaken.Where(f => f.Field.Description is not null).DistinctBy(f => (f.Table, f.Field.FieldKey))
                .Select(f => new FieldDescription(f.Table, f.Field.FieldKey, f.Field.Description!)).Take(ShownDescriptions).ToArray();
            return new(code, fatal, errors, warnings, info, logPath, verified.ToArray(), unverified.ToArray(), skipped.ToArray(),
                differences.Count > 0 ? differences.ToArray() : null, warningLines.Length > 0 ? Capped(warningLines, 20, " in the import log") : null,
                mismatches.Count > 0 ? mismatches.ToArray() : null, adjusted.Count > 0 ? adjusted.ToArray() : null, approval,
                notApplied.Count > 0 ? notApplied.ToArray() : null,
                errorLines.Length > 0 ? Capped(errorLines, 20, " in the import log") : null, descriptions.Length > 0 ? descriptions : null,
                notAdded.Count > 0 ? notAdded.ToArray() : null);
        }
        finally
        {
            if (!outcomeKnown) session.MarkUncertain($"Table apply outcome was not fully verified.{firstMismatch} See '{logPath}'.");
        }
    }

    /// <summary>
    /// Existing rows that the submitted table no longer contains. With a unique row identifier
    /// (GUID or UniqueName) each one is found exactly, so renamed, edited and reordered rows are
    /// not counted. Without one, only a lower row count is certain; labels that are gone are named.
    /// A GUID is the program's internal ID, which nobody should have to keep: where each row has its
    /// own name, a row whose GUID is gone or rewritten is still there if a new row has its name.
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
                var names = RowLabels(current, rows.ToArray());
                var known = ids.ToHashSet(StringComparer.Ordinal);
                var renewed = current.FieldKeys[id] != "GUID" || names.Distinct(StringComparer.Ordinal).Count() != names.Length ? []
                    : RowLabels(submitted, Enumerable.Range(0, submitted.RowCount).Where(row => !known.Contains(submitted.Cells[row * width + id])).ToArray()).ToHashSet(StringComparer.Ordinal);
                var gone = rows.Where(row => !kept.Contains(ids[row]) && !renewed.Contains(names[row])).Select(row => names[row]).ToArray();
                return (gone.Length, gone);
            }
        }
        int fewer = current.RowCount - submitted.RowCount;
        if (fewer <= 0) return (0, []);
        var remaining = RowLabels(submitted, Enumerable.Range(0, submitted.RowCount).ToArray()).ToHashSet(StringComparer.Ordinal);
        return (fewer, RowLabels(current, rows.ToArray()).Where(label => !remaining.Contains(label)).Distinct().ToArray());
    }

    internal static string[] RowLabels(TableData table, int[] rows)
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
        return Names(expected).Except(Names(actual), StringComparer.OrdinalIgnoreCase).Distinct().ToArray();
    }

    // Returns the requested tables that CSI marks as empty in this model.
    private static HashSet<string> ValidateSelection(CsiSession session, string[] keys, bool editing)
    {
        if (keys.Length == 0 || keys.Any(string.IsNullOrWhiteSpace) || keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != keys.Length)
            throw new McpException("invalid_input: Supply a non-empty list of distinct table keys.");
        var (available, importTypes, empty) = ListTables(session);
        bool locked = editing && session.SapModel.GetModelIsLocked();
        foreach (string key in keys)
        {
            ToolCall.WorksOn(key);
            int i = Array.IndexOf(available, key);
            if (i < 0) throw new McpException($"unknown_table: Unknown model table '{key}'. Use its exact table key; search_table_names finds it.{NameSelection.Hint(key, available)}");
            // CSI import type 2 requires an unlocked model. Type 3 permits both lock states.
            if (editing && !(importTypes[i] == 3 || (importTypes[i] == 2 && !locked)))
                throw new McpException($"table_not_editable: '{key}' cannot be interactively edited (import type {importTypes[i]}, locked={locked}).");
        }
        ToolCall.WorksOn(null);
        return empty;
    }

    private static (string[] Keys, int[] ImportTypes, HashSet<string> Empty) ListTables(CsiSession session)
    {
        int count = 0;
        string[] keys = [], names = [];
        int[] importTypes = [];
        bool[] empty = [];
        CsiSession.Check(session.SapModel.DatabaseTables.GetAllTables(ref count, ref keys, ref names, ref importTypes,
            ref empty), "List model tables");
        return (keys, importTypes, keys.Where((_, i) => empty is not null && i < empty.Length && empty[i]).ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>
    /// Exports a table, or returns its columns without rows when it is empty and CSI cannot export it.
    /// SAP2000 27 returns code 1 for a table without rows, or supplies another table (Program Control).
    /// Neither sign is enough alone: ETABS 23 flags design preferences as empty and still exports their rows.
    /// </summary>
    private static TableData ExportOrEmpty(CsiSession session, string key, TableField[] fields, int fieldsVersion, bool editing,
        Func<bool> flaggedEmpty, out int version, string group = "")
    {
        try { return ExportFromCsi(session, key, fields, editing, out version, group); }
        catch (McpException ex) when (ToolErrors.Code(ex) == "table_export_failed" && flaggedEmpty())
        {
            version = fieldsVersion;
            return WithoutRows(fields, editing);
        }
    }

    // CSI's editing exports contain the importable fields in the order of its field list.
    private static TableData WithoutRows(TableField[] fields, bool editing) =>
        new(fields.Where(f => !editing || f.IsImportable == true).Select(f => f.FieldKey).ToArray(), 0, []);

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
        // An empty table has no fixed header: SAP2000 27 may refuse one export of it and answer the next.
        if (table.RowCount == 0) return "";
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

    private const int ShownCells = 20, ShownExamples = 3, ShownDescriptions = 12;

    private static string Line(CellDifference cell) =>
        $"{cell.Row}, {cell.Field}{(cell.Units is null ? "" : $" [{cell.Units}]")}: submitted '{cell.Submitted}', read back '{cell.ReadBack}' ({cell.Note})";

    // A few values per column. New colors and IDs differ in each row and say nothing, so one is enough there.
    private static TableAdjustments Shown(string key, CellDifference[] cells) =>
        new(key, cells.Length, cells.GroupBy(cell => (cell.Field, cell.Units, cell.Note)).Take(ShownCells).Select(g => new FieldAdjustments(g.Key.Field, g.Key.Units, g.Key.Note, g.Count(),
            g.DistinctBy(cell => (cell.Submitted, cell.ReadBack)).Take(g.Key.Field is "GUID" or "Color" ? 1 : ShownExamples)
                .Select(cell => $"{cell.Row}: {OpenDifferences.Values(cell)}").ToArray())).ToArray());

    /// <summary>Each name once, with the number of rows that share it.</summary>
    private static string[] Counted(string[] names) =>
        names.GroupBy(name => name).Select(g => g.Count() == 1 ? g.Key : $"{g.Key} ({g.Count()} rows)").ToArray();

    private static string[] Capped(string[] items, int limit, string where) =>
        items.Length <= limit ? items : [.. items.Take(limit), $"and {items.Length - limit} more{where}"];
}
