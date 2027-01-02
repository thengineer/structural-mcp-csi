using System.Globalization;
using System.Text.RegularExpressions;

namespace CsiMcp;

/// <summary>
/// Compares a table read back after an import with what was submitted. Rounding passes. Minor
/// changes CSI is known to make are flagged, and so is an edit CSI ignored, which leaves the old value
/// in the model. The user has to approve every other difference. Values nobody edited count too: an
/// ETABS release once converted units in one direction only, so 2.5 kip/in came back as 2500 kip/in.
/// </summary>
internal static partial class ReadBack
{
    internal const string FilledIn = "filled in by CSI", Rounding = "same six digits", Capitals = "other capitalization",
        Recalculated = "recalculated by CSI from the values in this row", NewLabel = "assigned anew by CSI",
        StoredOnce = "stored once for the whole record", InternalId = "internal ID, which CSI sets as it likes", UnitError = "possibly a unit conversion error",
        Untouched = "the edit did not change this value", NotTaken = "CSI did not take the edited value",
        NotReturned = "CSI does not return this column, so the value cannot be checked",
        OldStays = "; the old value stays", OtherStored = "; it stored another one", NothingStored = "; the cell is empty";

    /// <summary>Which rows changed places, for the user. Records are named by their first column; without one the whole table counts.</summary>
    internal static string OrderText(string[] records) =>
        records is [""] ? "The rows came back in another order"
        : $"The rows of {string.Join(", ", records.Take(10).Select(r => $"'{r}'"))}{(records.Length > 10 ? $" and {records.Length - 10} more" : "")} came back in another order";

    // Stories have a GUID each, but their order sets their elevations.
    private static readonly HashSet<string> Ordered = new(StringComparer.Ordinal) { "Story Definitions" };

    // Membership lists: which rows there are matters, not their order. CSI sorts them.
    private static readonly HashSet<string> OrderFree = new(StringComparer.Ordinal) { "Group Assignments", "Groups 2 - Assignments" };

    private enum Difference { Rounded, Known, NotApplied, Changed }

    internal sealed record Result(CellDifference[] Rounded, CellDifference[] Known, CellDifference[] Mismatches, string[] MissingRows,
        string[] KeptRows, string[] AddedRows, string[] ReorderedRecords)
    {
        /// <summary>CSI lists the records in another order than submitted. Each one kept its own rows in order, so nothing changed.</summary>
        internal bool ListedInOtherOrder { get; init; }

        /// <summary>Edits CSI ignored: the cell holds the value it had before the import, so the model did not change there.</summary>
        internal CellDifference[] NotApplied { get; init; } = [];

        /// <summary>
        /// Adds what still needs approval from an earlier import. A correction that leaves a changed value alone submits
        /// that value itself and would verify, so <paramref name="original"/> compares with the first import.
        /// </summary>
        internal Result With(Result original, Result open)
        {
            var before = open.Mismatches.Select(c => (c.Row, c.Field, c.ReadBack)).ToHashSet();
            var now = Mismatches.Select(c => (c.Row, c.Field, c.ReadBack)).ToHashSet();
            var stillOpen = original.Mismatches.Where(c => before.Contains((c.Row, c.Field, c.ReadBack)) && !now.Contains((c.Row, c.Field, c.ReadBack))).ToArray();
            // A row that held a changed value and is gone now was worked around, not corrected: the user sees what became of it.
            var gone = open.Mismatches.Concat(open.RowGone).Where(c => original.MissingRows.Contains(c.Row)).DistinctBy(c => (c.Row, c.Field)).ToArray();
            return this with
            {
                Mismatches = [.. Mismatches, .. stillOpen],
                RowGone = gone,
                // A correction CSI ignored leaves the open value in place. It is listed once, as what it is: still open.
                NotApplied = [.. NotApplied.Where(c => !stillOpen.Any(o => (o.Row, o.Field) == (c.Row, c.Field)))],
                MissingRows = [.. MissingRows.Union(original.MissingRows.Intersect(open.MissingRows)).Where(row => !gone.Any(c => c.Row == row))],
                ReorderedRecords = [.. ReorderedRecords.Union(original.ReorderedRecords.Intersect(open.ReorderedRecords))]
            };
        }

        /// <summary>Values CSI had changed in rows that are no longer in the model. Each one as it was found: submitted, and what CSI stored.</summary>
        internal CellDifference[] RowGone { get; init; } = [];

        /// <summary>New rows CSI said it skipped. The model is as before for them, so they are reported and need no approval.</summary>
        internal string[] NotAddedRows { get; init; } = [];

        /// <summary>CSI changed or lost something, which the user has to approve.</summary>
        internal bool NeedsApproval => SubmittedDiffers || RowGone.Length > 0;
        /// <summary>The model does not hold what this import submitted.</summary>
        internal bool SubmittedDiffers => Mismatches.Length > 0 || MissingRows.Length > 0 || ReorderedRecords.Length > 0;
        /// <summary>Every submitted row is in the model with its values. CSI may have kept or added other rows.</summary>
        internal bool SubmittedRowsPresent => !SubmittedDiffers && NotAddedRows.Length == 0;
        internal bool Verified => SubmittedRowsPresent && KeptRows.Length == 0 && AddedRows.Length == 0 && NotApplied.Length == 0;
    }

    /// <param name="refused">Submitted rows, counted from 0, that CSI's import log names in an error or warning.</param>
    internal static Result Compare(string tableKey, TableData before, TableData submitted, TableData actual, TableField[] fields,
        IReadOnlySet<int>? refused = null)
    {
        // An empty table has no fixed header: SAP2000 27 gives Joint Coordinates fewer columns once it has rows.
        // A column missing on one side counts as blank there, so a value in it still shows up as a difference.
        string[] returned = actual.FieldKeys;
        if (before.RowCount == 0 || actual.RowCount == 0)
        {
            string[] columns = submitted.FieldKeys.Union(actual.FieldKeys).ToArray();
            (before, submitted, actual) = (WithColumns(before, columns), WithColumns(submitted, columns), WithColumns(actual, columns));
        }
        if (!submitted.FieldKeys.SequenceEqual(actual.FieldKeys) || !before.FieldKeys.SequenceEqual(actual.FieldKeys))
            return new([], [], [new("(all rows)", "(columns)", null, string.Join(", ", submitted.FieldKeys), string.Join(", ", actual.FieldKeys), "the table has other columns")], [], [], [], []);
        Row[] sent = Row.Of(submitted), back = Row.Of(actual), old = Row.Of(before);
        var table = new Comparison(submitted.FieldKeys, fields, old, sent, back);
        // A table of settings has one row, whose first column can be the setting that was edited. A row with another GUID
        // than the old one, or with none, is not that row: it is a new one that takes its place.
        bool single = sent.Length == 1 && back.Length == 1 && old.Length == 1 && table.SameRow(old[0], sent[0]);
        // The rows as they were exported, to tell an edited cell from one nobody touched.
        var origin = single ? new() { [sent[0]] = old[0] } : Pair(table, sent, old, (_, _) => false).Pairs;
        var (pairs, unmatched) = single ? (new() { [sent[0]] = back[0] }, []) : Pair(table, sent, back, (row, other) => table.Differences(origin.GetValueOrDefault(row), row, other).All(d => d.Kind != Difference.Changed));

        var rounded = new List<CellDifference>();
        var known = new List<CellDifference>();
        var mismatches = new List<CellDifference>();
        var notApplied = new List<CellDifference>();
        foreach (var row in sent)
            if (pairs.TryGetValue(row, out var other))
                foreach (var (difference, kind) in table.Differences(origin.GetValueOrDefault(row), row, other))
                    (kind switch { Difference.Rounded => rounded, Difference.Known => known, Difference.NotApplied => notApplied, _ => mismatches }).Add(difference);

        // Rows CSI left as they were are kept; rows with a new name are its own. A row that existed before
        // and came back with other values is neither: CSI changed something nobody submitted.
        var kept = new List<string>();
        var added = new List<string>();
        var sources = origin.Values.ToHashSet();
        var leftOut = Pair(table, unmatched, old.Where(row => !sources.Contains(row)).ToArray(), (row, other) => table.Same(row, other)).Pairs;
        foreach (var row in unmatched)
        {
            if (!leftOut.TryGetValue(row, out var earlier)) added.Add(row.Label);
            else if (table.Differences(earlier, earlier, row).Where(d => d.Kind == Difference.Changed).Select(d => d.Cell).ToArray() is { Length: > 0 } changed) mismatches.AddRange(changed);
            else kept.Add(row.Label);
        }

        // CSI lists records in its own order, often by name. That moves whole records, so only rows that changed places within one count. Rows
        // without a first column belong to the one above, so there the order of the whole table counts.
        bool orderMatters = Ordered.Contains(tableKey) || !OrderFree.Contains(tableKey) && !table.HasIdentifier(back);
        bool whole = Ordered.Contains(tableKey) || sent.Any(row => row.Cells[0].Length == 0);
        var last = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var reordered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int previous = -1;
        bool listMoved = false;
        foreach (var row in sent)
            if (pairs.TryGetValue(row, out var other))
            {
                string record = whole ? "" : table.GroupOf(row);
                if (other.Index < last.GetValueOrDefault(record, -1)) reordered.Add(record);
                last[record] = other.Index;
                listMoved |= other.Index < previous;
                previous = other.Index;
            }
        // A new row that CSI reported and did not add leaves the model as it was. Every other absent row is a loss:
        // it existed before, or CSI dropped it without a word. Where the edit left out a row, a "new" row can be
        // that row under another name, so nothing counts as merely not added there.
        var absent = sent.Where(row => !pairs.ContainsKey(row)).ToArray();
        bool nothingLeftOut = old.All(sources.Contains);
        var notAdded = absent.Where(row => nothingLeftOut && refused?.Contains(row.Index) == true && !origin.ContainsKey(row)).ToArray();
        return new(rounded.ToArray(), known.ToArray(), mismatches.Select(m => returned.Contains(m.Field) ? m : m with { Note = NotReturned }).ToArray(), absent.Except(notAdded).Select(row => row.Name).ToArray(),
            kept.ToArray(), added.ToArray(), orderMatters ? reordered.ToArray() : [])
        {
            ListedInOtherOrder = listMoved,
            NotApplied = notApplied.ToArray(),
            // With the row's place in the submitted table, as CSI's own messages count it.
            NotAddedRows = notAdded.Select(row => row.Label == $"row {row.Index + 1}" ? row.Label : $"row {row.Index + 1} ({row.Label})").ToArray()
        };
    }

    private static TableData WithColumns(TableData table, string[] columns)
    {
        int width = table.FieldKeys.Length;
        int[] sources = columns.Select(key => Array.IndexOf(table.FieldKeys, key)).ToArray();
        return new(columns, table.RowCount, Enumerable.Range(0, table.RowCount)
            .SelectMany(row => sources.Select(i => i < 0 ? "" : table.Cells[row * width + i])).ToArray());
    }

    // Per table, for large ones in which nothing fits, as after a wrong unit conversion. The rest is paired in order.
    private const int SearchLimit = 500_000;

    /// <param name="Name">The row's label, with its place in the table where several rows share the label.</param>
    private sealed record Row(int Index, ArraySegment<string> Cells, string Label, string Name)
    {
        internal static Row[] Of(TableData data)
        {
            int width = data.FieldKeys.Length, column = Math.Max(Array.IndexOf(data.FieldKeys, "Name"), 0);
            var labels = Enumerable.Range(0, data.RowCount).Select(row => data.Cells[row * width + column]).ToArray();
            var shared = labels.GroupBy(label => label, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
            return labels.Select((label, row) => new Row(row, new ArraySegment<string>(data.Cells, row * width, width), label.Length > 0 ? label : $"row {row + 1}",
                label.Length == 0 ? $"row {row + 1}" : shared[label] > 1 ? $"{label} (row {row + 1})" : label)).ToArray();
        }

        public bool Equals(Row? other) => ReferenceEquals(this, other);
        public override int GetHashCode() => Index;
    }

    /// <summary>
    /// Finds each row's counterpart: by GUID or unique name, then by the first column. Rows that share a
    /// first column (points of a curve, loads on a frame) go to the first one that fits, then in order.
    /// </summary>
    private static (Dictionary<Row, Row> Pairs, Row[] Unmatched) Pair(Comparison table, Row[] rows, Row[] others, Func<Row, Row, bool> fits)
    {
        var pairs = new Dictionary<Row, Row>();
        var free = new HashSet<Row>(others);
        foreach (int column in table.Identifiers)
        {
            var left = Unique(rows.Where(row => !pairs.ContainsKey(row)), column);
            var right = Unique(others.Where(free.Contains), column);
            foreach (var (key, row) in left)
                if (right.TryGetValue(key, out var other) && free.Remove(other)) pairs[row] = other;
        }
        // Identical rows next: a long membership list in another order must not be searched row by row.
        var identical = others.Where(free.Contains).GroupBy(row => string.Join<string>('\u001f', row.Cells), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => new Queue<Row>(g), StringComparer.Ordinal);
        foreach (var row in rows.Where(row => !pairs.ContainsKey(row)))
            if (identical.GetValueOrDefault(string.Join<string>('\u001f', row.Cells)) is { Count: > 0 } same)
            {
                pairs[row] = same.Dequeue();
                free.Remove(pairs[row]);
            }
        var groups = others.Where(free.Contains).GroupBy(table.GroupOf, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => new LinkedList<Row>(g), StringComparer.OrdinalIgnoreCase);
        var waiting = new List<Row>();
        int searched = 0;
        foreach (var row in rows.Where(row => !pairs.ContainsKey(row)))
        {
            LinkedListNode<Row>? node = groups.GetValueOrDefault(table.GroupOf(row))?.First;
            while (node is not null && !table.Same(row, node.Value) && !fits(row, node.Value)) node = ++searched < SearchLimit ? node.Next : null;
            if (node is null) { waiting.Add(row); continue; }
            Take(row, node);
        }
        foreach (var row in waiting)
            if (groups.GetValueOrDefault(table.GroupOf(row))?.First is { } node) Take(row, node);
        return (pairs, others.Where(free.Contains).ToArray());

        void Take(Row row, LinkedListNode<Row> node)
        {
            pairs[row] = node.Value;
            free.Remove(node.Value);
            node.List!.Remove(node);
        }
    }

    private static Dictionary<string, Row> Unique(IEnumerable<Row> rows, int column) =>
        rows.Where(row => row.Cells[column].Length > 0).GroupBy(row => row.Cells[column], StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

    private enum Kind { Label, Unknown, Measured }

    [GeneratedRegex("Name|Label|Unique|Story|Group|Section|Sect|Material|Pattern|LoadPat|Case|Combo|GUID|Notes")]
    private static partial Regex LabelColumn();

    private sealed class Comparison
    {
        private readonly string[] _keys;
        private readonly Kind[] _kinds;
        private readonly string?[] _units;
        private readonly HashSet<(string Record, int Column)> _storedOnce;

        internal Comparison(string[] keys, TableField[] fields, Row[] old, Row[] sent, Row[] back)
        {
            _keys = keys;
            _kinds = keys.Select((key, i) => fields.Any(f => f.FieldKey == key && !string.IsNullOrWhiteSpace(f.Units)) ? Kind.Measured
                : i == 0 || LabelColumn().IsMatch(key) ? Kind.Label : Kind.Unknown).ToArray();
            _units = keys.Select(key => fields.FirstOrDefault(f => f.FieldKey == key)?.Units is { Length: > 0 } units ? units : null).ToArray();
            Identifiers = [.. new[] { "GUID", "UniqueName" }.Select(key => Array.IndexOf(keys, key)).Where(i => i >= 0)];
            _storedOnce = HasIdentifier(back) ? [] : StoredOncePerRecord(old, sent, back).ToHashSet();
        }

        internal int[] Identifiers { get; }

        /// <summary>
        /// CSI shows a value that belongs to a whole record, as the damping of a spectrum, on the record's first row only. Writing it
        /// on every row loses nothing. This holds only if the rows agree on it and no record in the table has a value there further down.
        /// </summary>
        private IEnumerable<(string Record, int Column)> StoredOncePerRecord(Row[] old, Row[] sent, Row[] back)
        {
            if (_kinds.Length == 0 || _kinds[0] == Kind.Measured) yield break;
            Row[][] Records(Row[] rows) => rows.GroupBy(GroupOf, StringComparer.OrdinalIgnoreCase).Select(g => g.ToArray()).ToArray();
            var stored = Records(back);
            var shownOnce = Enumerable.Range(1, Math.Max(_keys.Length - 1, 0)).Where(i => stored.Concat(Records(old)).All(rows => rows.Skip(1).All(row => row.Cells[i].Length == 0))).ToArray();
            if (shownOnce.Length == 0) yield break;
            var first = stored.ToDictionary(rows => GroupOf(rows[0]), rows => rows[0], StringComparer.OrdinalIgnoreCase);
            foreach (var rows in Records(sent).Where(rows => rows.Length > 1 && GroupOf(rows[0]).Length > 0))
                if (first.TryGetValue(GroupOf(rows[0]), out var kept))
                    foreach (int i in shownOnce)
                        if (kept.Cells[i].Length > 0 && rows.All(row => row.Cells[i].Length > 0 && (SameValue(row.Cells[i], kept.Cells[i], _kinds[i]) || Rounded(row.Cells[i], kept.Cells[i], _kinds[i]))))
                            yield return (GroupOf(rows[0]).ToUpperInvariant(), i);
        }

        internal bool HasIdentifier(Row[] rows) => Identifiers.Any(column => Unique(rows, column).Count == rows.Length);

        /// <summary>Whether a submitted row is the exported one, going by GUID or unique name. Where the exported row has neither, nothing tells them apart.</summary>
        internal bool SameRow(Row exported, Row submitted)
        {
            var known = Identifiers.Where(column => exported.Cells[column].Length > 0).ToArray();
            return known.Length == 0 || known.Any(column => exported.Cells[column].Equals(submitted.Cells[column], StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>The label rows are matched by. A measured first column is no label: its value may be what changed.</summary>
        internal string GroupOf(Row row) => _kinds[0] == Kind.Measured ? "" : row.Cells[0];

        internal bool Same(Row row, Row other)
        {
            for (int i = 0; i < _keys.Length; i++)
                if (!SameValue(row.Cells[i], other.Cells[i], _kinds[i])) return false;
            return true;
        }

        /// <param name="before">The row as exported, or null for a row the edit added.</param>
        internal IEnumerable<(CellDifference Cell, Difference Kind)> Differences(Row? before, Row sent, Row back)
        {
            bool edited = before is null || !Same(before, sent);
            for (int i = 0; i < _keys.Length; i++)
            {
                string left = sent.Cells[i], right = back.Cells[i];
                if (SameValue(left, right, _kinds[i])) continue;
                // A GUID is the program's own ID of a row and says nothing about the model. The server matches rows by it and judges nothing by it.
                if (_keys[i] == "GUID")
                {
                    yield return (new(sent.Name, _keys[i], null, left, right, InternalId), Difference.Rounded);
                    continue;
                }
                bool touched = before is null || before.Cells[i] != left;
                string? reason =
                    // An emptied cell that has its old value again was not taken.
                    left.Length == 0 ? edited && !(touched && before is not null) ? FilledIn : null
                    : Rounded(left, right, _kinds[i]) ? Rounding
                    // CSI programs do not tell "snow" from "Snow" and store their own spelling.
                    : left.Equals(right, StringComparison.OrdinalIgnoreCase) ? Capitals
                    : right.Length == 0 && _storedOnce.Contains((GroupOf(sent).ToUpperInvariant(), i)) ? StoredOnce
                    : touched ? null
                    : _keys[i] == "Color" && right.Length > 0 ? NewLabel
                    : Follows(_keys[i], edited, before!, sent, back) ? Recalculated : null;
                // The cell is as it was before the import: nothing in the model changed, so there is nothing to approve.
                bool ignored = reason is null && touched && before is not null && SameValue(before.Cells[i], right, _kinds[i]);
                string note = reason ?? (ignored ? NotTaken + OldStays
                    : (!touched ? Untouched : NotTaken + (right.Length == 0 ? NothingStored : OtherStored)) + Factor(left, right));
                yield return (new(sent.Name, _keys[i], _units[i], left, right, note),
                    ignored ? Difference.NotApplied : reason is null ? Difference.Changed : reason is Rounding or Capitals ? Difference.Rounded : Difference.Known);
            }
        }

        /// <summary>Values CSI derives from others in the row. Checked by calculation, not taken on trust.</summary>
        private bool Follows(string key, bool edited, Row before, Row sent, Row back)
        {
            double? Value(Row row, string column) => Array.IndexOf(_keys, column) is >= 0 and var i && Number(row.Cells[i]) is { } value ? value : null;
            return key switch
            {
                "G12" => edited && Close(Value(back, "G12"), Value(sent, "E1") / (2 * (1 + Value(sent, "U12")))),
                "UnitMass" => edited && Close(Value(back, "UnitMass"), Value(before, "UnitMass") / Value(before, "UnitWeight") * Value(sent, "UnitWeight")),
                _ => false
            };
        }
    }

    // CSI writes 12 as 12.000000000000002 and 0.0000868 as 8.68E-05. That is the same number.
    private static bool SameValue(string left, string right, Kind kind) =>
        left == right || Comparable(left, right, kind) && Agree(Number(left), Number(right), 1e-12);

    /// <summary>
    /// Both numbers are the same when rounded to six digits. CSI rounds, and recalculates a unit mass with
    /// slightly other constants, which changes its eighth digit. 0.354 and 0.35 are two values.
    /// </summary>
    private static bool Rounded(string left, string right, Kind kind)
    {
        if (!Comparable(left, right, kind) || Number(left) is not { } a || Number(right) is not { } b || a == 0 || b == 0) return false;
        double sixthDigit = Math.Pow(10, Math.Floor(Math.Log10(Math.Max(Math.Abs(a), Math.Abs(b)))) - 5);
        return Math.Abs(a - b) <= sixthDigit / 2 * (1 + 1e-6);
    }

    // 001 and 1 are two labels, and so are 1.10 and 1.1. A column without units may hold factors or labels, so only decimals count as numbers there.
    private static bool Comparable(string left, string right, Kind kind) => kind == Kind.Measured || kind == Kind.Unknown && (left.Contains('.') || right.Contains('.'));

    private static bool Close(double? left, double? right) => Agree(left, right, 1e-6);

    // Relative, so a small value cannot vanish: nothing but zero agrees with zero.
    private static bool Agree(double? left, double? right, double tolerance) => left is { } a && right is { } b &&
        (a == b || Math.Abs(a - b) <= tolerance * Math.Min(Math.Abs(a), Math.Abs(b)));

    private static double? Number(string text) =>
        double.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out double value)
        && double.IsFinite(value) && (value != 0 || text.All(c => c is '0' or '.' or '-' or '+' or 'E' or 'e')) ? value : null;

    private static string Factor(string left, string right)
    {
        if (Number(left) is not { } a || Number(right) is not { } b || a == 0 || b == 0) return "";
        double factor = Math.Abs(b / a);
        foreach (double unit in new[] { 10, 100, 1000, 1e6, 12, 144, 1728, 25.4, 304.8, 0.3048, 0.0254, 4.4482216, 4448.2216, 6.8947573, 47.880259, 0.45359237, 9.80665, 386.0886 })
            if (Close(factor, unit) || Close(factor, 1 / unit))
                return string.Create(CultureInfo.InvariantCulture, $"; it is {(b / a):G6} times the submitted value, {UnitError}");
        return "";
    }
}
