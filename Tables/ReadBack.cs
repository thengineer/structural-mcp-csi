using System.Globalization;
using System.Text.RegularExpressions;

namespace CsiMcp;

/// <summary>
/// Compares a table read back after an import with what was submitted. Only rounding passes. Changes CSI
/// is known to make are told apart from all others, but the user has to approve both. Values nobody
/// edited count too: an ETABS release once converted units in one direction only, so 2.5 kip/in came
/// back as 2500 kip/in.
/// </summary>
internal static partial class ReadBack
{
    internal const string FilledIn = "filled in by CSI", Rounding = "rounded",
        Recalculated = "recalculated by CSI from the values in this row", NewLabel = "assigned anew by CSI",
        UnitError = "possibly a unit conversion error",
        Untouched = "the edit did not change this value", NotTaken = "CSI did not take the edited value",
        OrderChanged = "rows came back in another order";

    // Membership lists: which rows there are matters, not their order. CSI sorts them.
    private static readonly HashSet<string> OrderFree = new(StringComparer.Ordinal) { "Group Assignments", "Groups 2 - Assignments" };

    private enum Difference { Rounded, Known, Changed }

    /// <summary>What an approval of a known change covers: a recalculated field, or new labels or filled-in cells in general.</summary>
    internal static string KindOf(CellDifference known) => known.Note == Recalculated ? $"{known.Field} {known.Note}" : known.Note;

    internal sealed record Result(CellDifference[] Rounded, CellDifference[] Known, CellDifference[] Mismatches, string[] MissingRows,
        string[] KeptRows, string[] AddedRows, bool OrderDiffers)
    {
        /// <summary>
        /// Adds what is still open from an earlier import. A correction that leaves a changed value alone submits
        /// that value itself and would verify, so <paramref name="original"/> compares with the first import.
        /// </summary>
        internal Result With(Result original, Result open)
        {
            CellDifference[] Still(Func<Result, CellDifference[]> cells)
            {
                var before = cells(open).Select(c => (c.Row, c.Field, c.ReadBack)).ToHashSet();
                var now = Mismatches.Concat(Known).Select(c => (c.Row, c.Field)).ToHashSet();
                return [.. cells(this), .. cells(original).Where(c => before.Contains((c.Row, c.Field, c.ReadBack)) && !now.Contains((c.Row, c.Field)))];
            }
            string[] Rows(Func<Result, string[]> rows) => [.. rows(this).Union(rows(original).Intersect(rows(open)))];
            return new(Rounded, Still(r => r.Known), Still(r => r.Mismatches), Rows(r => r.MissingRows), Rows(r => r.KeptRows), Rows(r => r.AddedRows),
                OrderDiffers || original.OrderDiffers && open.OrderDiffers);
        }

        /// <summary>Every submitted row is in the model with its values. CSI may have kept or added other rows.</summary>
        internal bool SubmittedRowsPresent => Mismatches.Length == 0 && MissingRows.Length == 0 && !OrderDiffers;
        internal bool Verified => SubmittedRowsPresent && KeptRows.Length == 0 && AddedRows.Length == 0;
    }

    internal static Result Compare(string tableKey, TableData before, TableData submitted, TableData actual, TableField[] fields)
    {
        if (!submitted.FieldKeys.SequenceEqual(actual.FieldKeys) || !before.FieldKeys.SequenceEqual(actual.FieldKeys))
            return new([], [], [new("(all rows)", "(columns)", null, string.Join(", ", submitted.FieldKeys), string.Join(", ", actual.FieldKeys), "the table has other columns")], [], [], [], false);
        var table = new Comparison(submitted.FieldKeys, fields);
        Row[] sent = Row.Of(submitted), back = Row.Of(actual), old = Row.Of(before);
        // The rows as they were exported, to tell an edited cell from one nobody touched.
        var origin = Pair(table, sent, old, (_, _) => false).Pairs;
        var (pairs, unmatched) = Pair(table, sent, back, (row, other) => table.Differences(origin.GetValueOrDefault(row), row, other).All(d => d.Kind != Difference.Changed));

        var rounded = new List<CellDifference>();
        var known = new List<CellDifference>();
        var mismatches = new List<CellDifference>();
        foreach (var row in sent)
            if (pairs.TryGetValue(row, out var other))
                foreach (var (difference, kind) in table.Differences(origin.GetValueOrDefault(row), row, other))
                    (kind switch { Difference.Rounded => rounded, Difference.Known => known, _ => mismatches }).Add(difference);

        // Rows CSI left as they were are kept; rows with a new name are its own. A row that existed before
        // and came back with other values is neither: CSI changed something nobody submitted.
        var kept = new List<string>();
        var added = new List<string>();
        var sources = origin.Values.ToHashSet();
        var leftOut = Pair(table, unmatched, old.Where(row => !sources.Contains(row)).ToArray(), (row, other) => table.Same(row, other)).Pairs;
        foreach (var row in unmatched)
        {
            if (!leftOut.TryGetValue(row, out var earlier)) added.Add(table.Label(row));
            else if (table.Differences(earlier, earlier, row).Where(d => d.Kind == Difference.Changed).Select(d => d.Cell).ToArray() is { Length: > 0 } changed) mismatches.AddRange(changed);
            else kept.Add(table.Label(row));
        }

        bool orderMatters = !OrderFree.Contains(tableKey) && !table.HasIdentifier(back);
        int last = -1;
        bool moved = false;
        foreach (var row in sent)
            if (pairs.TryGetValue(row, out var other))
            {
                moved |= other.Index < last;
                last = other.Index;
            }
        return new(rounded.ToArray(), known.ToArray(), mismatches.ToArray(), sent.Where(row => !pairs.ContainsKey(row)).Select(table.Label).ToArray(),
            kept.ToArray(), added.ToArray(), orderMatters && moved);
    }

    // Per table, for large ones in which nothing fits, as after a wrong unit conversion. The rest is paired in order.
    private const int SearchLimit = 500_000;

    private sealed record Row(int Index, ArraySegment<string> Cells)
    {
        internal static Row[] Of(TableData data) => Enumerable.Range(0, data.RowCount)
            .Select(row => new Row(row, new ArraySegment<string>(data.Cells, row * data.FieldKeys.Length, data.FieldKeys.Length))).ToArray();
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
        var identical = others.Where(free.Contains).GroupBy(row => string.Join('\u001f', row.Cells), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => new Queue<Row>(g), StringComparer.Ordinal);
        foreach (var row in rows.Where(row => !pairs.ContainsKey(row)))
            if (identical.GetValueOrDefault(string.Join('\u001f', row.Cells)) is { Count: > 0 } same)
            {
                pairs[row] = same.Dequeue();
                free.Remove(pairs[row]);
            }
        var groups = others.Where(free.Contains).GroupBy(table.GroupOf, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => new LinkedList<Row>(g), StringComparer.Ordinal);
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
        rows.Where(row => row.Cells[column].Length > 0).GroupBy(row => row.Cells[column], StringComparer.Ordinal)
            .Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

    private enum Kind { Label, Unknown, Measured }

    [GeneratedRegex("Name|Label|Unique|Story|Group|Section|Sect|Material|Pattern|LoadPat|Case|Combo|GUID|Notes")]
    private static partial Regex LabelColumn();

    private sealed class Comparison(string[] keys, TableField[] fields)
    {
        private readonly Kind[] _kinds = keys.Select((key, i) => fields.Any(f => f.FieldKey == key && !string.IsNullOrWhiteSpace(f.Units)) ? Kind.Measured
            : i == 0 || LabelColumn().IsMatch(key) ? Kind.Label : Kind.Unknown).ToArray();
        private readonly string?[] _units = keys.Select(key => fields.FirstOrDefault(f => f.FieldKey == key)?.Units is { Length: > 0 } units ? units : null).ToArray();

        internal int[] Identifiers { get; } = [.. new[] { "GUID", "UniqueName" }.Select(key => Array.IndexOf(keys, key)).Where(i => i >= 0)];

        internal bool HasIdentifier(Row[] rows) => Identifiers.Any(column => Unique(rows, column).Count == rows.Length);

        /// <summary>The label rows are matched by. A measured first column is no label: its value may be what changed.</summary>
        internal string GroupOf(Row row) => _kinds[0] == Kind.Measured ? "" : row.Cells[0];

        internal string Label(Row row)
        {
            int column = Array.IndexOf(keys, "Name");
            return row.Cells[Math.Max(column, 0)] is { Length: > 0 } label ? label : $"row {row.Index + 1}";
        }

        internal bool Same(Row row, Row other)
        {
            for (int i = 0; i < keys.Length; i++)
                if (!SameValue(row.Cells[i], other.Cells[i], _kinds[i])) return false;
            return true;
        }

        /// <param name="before">The row as exported, or null for a row the edit added.</param>
        internal IEnumerable<(CellDifference Cell, Difference Kind)> Differences(Row? before, Row sent, Row back)
        {
            bool edited = before is null || !Same(before, sent);
            for (int i = 0; i < keys.Length; i++)
            {
                string left = sent.Cells[i], right = back.Cells[i];
                if (SameValue(left, right, _kinds[i])) continue;
                bool touched = before is null || before.Cells[i] != left;
                string? reason =
                    // An emptied cell that has its old value again was not taken.
                    left.Length == 0 ? edited && !(touched && before is not null) ? FilledIn : null
                    : Rounded(left, right, _kinds[i]) ? Rounding
                    : touched ? null
                    : keys[i] is "GUID" or "Color" && right.Length > 0 ? NewLabel
                    : Follows(keys[i], edited, before!, sent, back) ? Recalculated : null;
                string note = reason ?? (touched ? NotTaken : Untouched) + Factor(left, right);
                yield return (new(Label(sent), keys[i], _units[i], left, right, note),
                    reason is null ? Difference.Changed : reason == Rounding ? Difference.Rounded : Difference.Known);
            }
        }

        /// <summary>Values CSI derives from others in the row. Checked by calculation, not taken on trust.</summary>
        private bool Follows(string key, bool edited, Row before, Row sent, Row back)
        {
            double? Value(Row row, string column) => Array.IndexOf(keys, column) is >= 0 and var i && Number(row.Cells[i]) is { } value ? value : null;
            return key switch
            {
                "G12" => edited && Close(Value(back, "G12"), Value(sent, "E1") / (2 * (1 + Value(sent, "U12")))),
                // ETABS 23 also recalculates it in rows nobody edited, which changes the eighth digit.
                "UnitMass" => Close(Value(back, "UnitMass"), Value(before, "UnitMass") / Value(before, "UnitWeight") * Value(sent, "UnitWeight")),
                _ => false
            };
        }
    }

    // CSI writes 12 as 12.000000000000002 and 0.0000868 as 8.68E-05. That is the same number.
    private static bool SameValue(string left, string right, Kind kind) =>
        left == right || Comparable(left, right, kind) && Agree(Number(left), Number(right), 1e-12);

    /// <summary>
    /// One number is the other one rounded, whichever was written shorter. At least six digits have to agree:
    /// 0.354 rounds to 0.35 and 3.4 to 3, but those are other values.
    /// </summary>
    private static bool Rounded(string left, string right, Kind kind)
    {
        if (!Comparable(left, right, kind) || Number(left) is not { } a || Number(right) is not { } b || a == 0 || b == 0) return false;
        int digits = Digits(left), other = Digits(right);
        double shorter = Math.Abs(digits <= other ? a : b);
        double lastPlace = Math.Pow(10, Math.Floor(Math.Log10(shorter)) + 1 - Math.Max(6, Math.Min(digits, other)));
        return Math.Abs(a - b) <= lastPlace / 2 * (1 + 1e-6);
    }

    private static int Digits(string number) => number.Split('e', 'E')[0].Where(char.IsAsciiDigit).SkipWhile(c => c == '0').Count();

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
