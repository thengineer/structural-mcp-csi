using System.Globalization;

namespace CsiMcp;

/// <summary>A table whose read-back needs the user's approval, with the import it is measured against.</summary>
internal sealed record OpenTable(string Key, TableData Before, TableData Submitted, TableField[] Fields, ReadBack.Result Check)
{
    /// <summary>Every value as it was when the program changed it: what was set first, and what the program made of it.</summary>
    internal CellDifference[] Found { get; init; } = Check.Mismatches;

    /// <summary>Takes a later check. A value that was changed before keeps what was set first.</summary>
    internal OpenTable Now(ReadBack.Result check) => this with
    {
        Check = check,
        Found = [.. Found, .. check.Mismatches.Where(cell => !Found.Any(found => (found.Row, found.Field) == (cell.Row, cell.Field)))]
    };
}

/// <summary>A table that was edited while an approval was open: as it was before the first of these edits, and as it is now.</summary>
internal sealed record LaterTable(string Key, TableData Before, TableData Now)
{
    /// <summary>Rows that were changed, added or removed.</summary>
    internal int ChangedRows
    {
        get
        {
            var before = Rows(Before).GroupBy(row => row, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            int added = 0;
            foreach (string row in Rows(Now))
                if (before.GetValueOrDefault(row) > 0) before[row]--;
                else added++;
            return Math.Max(added, before.Values.Sum());
        }
    }

    private static IEnumerable<string> Rows(TableData table)
    {
        int width = table.FieldKeys.Length;
        return Enumerable.Range(0, table.RowCount).Select(row => string.Join<string>('\u001f', new ArraySegment<string>(table.Cells, row * width, width)));
    }
}

/// <summary>
/// What the program did differently and the user has not approved yet, with the text to show them. An approval is
/// for exactly this object: later differences are a new one.
/// </summary>
internal sealed class OpenDifferences
{
    private readonly string? _formQuestion, _chatQuestion;

    private OpenDifferences(string product, string details, OpenTable[] tables, string? logPath, LaterTable[] later, string? formQuestion = null, string? chatQuestion = null) =>
        (Product, Details, Tables, LogPath, Later, _formQuestion, _chatQuestion) = (product, details, tables, logPath, later, formQuestion, chatQuestion);

    internal string Product { get; }
    /// <summary>For the agent: every difference with the reason, as far as known.</summary>
    internal string Details { get; }
    internal OpenTable[] Tables { get; }
    internal string? LogPath { get; }
    /// <summary>Tables edited since the program changed a value, so the user sees what the fix touched.</summary>
    internal LaterTable[] Later { get; }
    /// <summary>Not about values: whether to save a model whose state is unknown.</summary>
    internal bool IsSaveQuestion => _formQuestion is not null;
    internal string SaveQuestion => $"{Details}\n{_chatQuestion}";
    /// <summary>The question first, because clients cut long forms off.</summary>
    internal string SaveForm => $"{_formQuestion}\n{Details}";
    /// <summary>The question went to the chat, so an answer from there counts. Otherwise only the form does.</summary>
    internal bool AskedInChat { get; set; }
    /// <summary>A form for this was shown and never came back: the client ended the call first, or it is still waiting.</summary>
    internal bool FormPending { get; set; }

    private const int ShownCells = 3, ShownGroups = 12, ShownNames = 10, ShownMessages = 5, ShownLines = 12;
    internal const string RowRemoved = "row removed";

    /// <param name="reported">What CSI's import log says, so the agent sees why a value or row was not taken.</param>
    /// <param name="later">Tables edited since the first of these differences was found.</param>
    internal static OpenDifferences InTables(string product, OpenTable[] tables, string logPath, PlacedMessage[]? reported = null, LaterTable[]? later = null)
    {
        var lines = new List<string> { $"{product} did not store this table edit exactly as submitted (submitted → now in the model)." };
        foreach (var table in tables)
        {
            lines.Add($"\"{table.Key}\":");
            var check = table.Check;
            // A possible unit error first, so it cannot hide below the others.
            var changed = check.Mismatches.GroupBy(cell => (cell.Field, cell.Note))
                .OrderByDescending(g => g.Key.Note.Contains(ReadBack.UnitError, StringComparison.Ordinal)).ToArray();
            foreach (var group in changed.Take(ShownGroups))
            {
                foreach (var cell in group.Take(ShownCells)) lines.Add($"- {Change(cell)} ({cell.Note})");
                if (group.Count() > ShownCells) lines.Add($"- {group.Key.Field}: {group.Count() - ShownCells} more rows ({group.Key.Note})");
            }
            if (changed.Length > ShownGroups) lines.Add($"- {changed.Skip(ShownGroups).Sum(g => g.Count())} more changed values in {changed.Skip(ShownGroups).Select(g => g.Key.Field).Distinct().Count()} other fields");
            foreach (var cell in check.RowGone.Take(ShownNames)) lines.Add($"- {cell.Row}, {cell.Field}: the row is gone. It held {Shown(cell.ReadBack)} where {Shown(cell.Submitted)} was submitted");
            if (check.MissingRows.Length > 0) lines.Add($"- Rows that are not in the model: {Names(check.MissingRows)}");
            if (check.ReorderedRecords.Length > 0) lines.Add($"- {ReadBack.OrderText(check.ReorderedRecords)}, which can change their meaning");
            if (check.NotAddedRows.Length > 0) lines.Add($"- New rows {product} did not add: {Names(check.NotAddedRows)}");
            var said = (reported ?? []).Where(m => m.TableKey == table.Key && !m.AboutEmptyCell).ToArray();
            foreach (var message in said.Take(ShownMessages)) lines.Add($"- {product} reported: {message.Line(withTable: false)}");
            if (said.Length > ShownMessages) lines.Add($"- {product} reported {said.Length - ShownMessages} more messages");
        }
        lines.Add($"Every difference is listed in {logPath}");
        return new(product, string.Join("\n", lines), tables, logPath, later ?? []);
    }

    internal static OpenDifferences UnknownState(string? detail) => new("", $"It could not be verified what this model now contains: {detail}", [], null, [],
        "Save this model as it is? Accept = save and overwrite the model file. Decline = do not save.",
        "Save it as it is? This overwrites the model file.");

    /// <summary>
    /// What the user reads, in the form and in the chat. One line per value: what was set first, what the program made of it, and what
    /// the model holds now. The values come first, because Claude Code shows three lines of a form.
    /// </summary>
    /// <param name="note">What the agent says it did about it.</param>
    internal string Text(AssistantName who, string? note)
    {
        string legend = $"({who.Short}-->{Product}-->current)";
        var values = new List<string>();
        foreach (var table in Tables)
        {
            var found = table.Found.ToLookup(cell => (cell.Row, cell.Field));
            CellDifference First(CellDifference cell) => found[(cell.Row, cell.Field)].FirstOrDefault() ?? cell;
            string Where(CellDifference cell) => $"\"{table.Key}\", {cell.Row}, \"{cell.Field}\"{(cell.Units is null ? "" : $" [{cell.Units}]")}";
            foreach (var cell in table.Check.Mismatches.OrderByDescending(cell => cell.Note.Contains(ReadBack.UnitError, StringComparison.Ordinal)))
                values.Add($"{Where(cell)}: {Six(First(cell).Submitted)} --> {Six(First(cell).ReadBack)} --> {Six(cell.ReadBack)} {legend}");
            foreach (var cell in table.Check.RowGone)
                values.Add($"{Where(cell)}: {Six(First(cell).Submitted)} --> {Six(First(cell).ReadBack)} --> {RowRemoved} {legend}");
            foreach (string row in table.Check.MissingRows) values.Add($"\"{table.Key}\", {row}: the row is not in the model");
            if (table.Check.ReorderedRecords.Length > 0) values.Add($"\"{table.Key}\": {ReadBack.OrderText(table.Check.ReorderedRecords)}");
        }
        var lines = new List<string> { $"{Product} did not accept a value {who.Name} set. Verify what {who.Name} did to fix it." };
        lines.AddRange(values.Take(ShownLines));
        if (values.Count > ShownLines) lines.Add($"and {values.Count - ShownLines} more");
        if (!string.IsNullOrWhiteSpace(note)) lines.Add($"{who.Start}'s note: {OneLine(note)}");
        var touched = Later.Select(table => (table.Key, Rows: table.ChangedRows)).Where(table => table.Rows > 0).ToArray();
        if (touched.Length > 0) lines.Add("Also changed since then:");
        foreach (var (key, rows) in touched) lines.Add($"* \"{key}\" ({rows} row{(rows == 1 ? "" : "s")})");
        return string.Join("\n", lines);
    }

    private static string OneLine(string text)
    {
        string line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length > 300 ? line[..300] + "…" : line;
    }

    private static string Change(CellDifference cell) => $"{cell.Row}, {cell.Field}{(cell.Units is null ? "" : $" [{cell.Units}]")}: {Values(cell)}";

    internal static string Values(CellDifference cell) => $"{Shown(cell.Submitted)} → {Shown(cell.ReadBack)}";

    private static string Shown(string value) => value.Length == 0 ? "(empty)" : value;

    /// <summary>A number with six significant digits and without an exponent; any other value as it is.</summary>
    internal static string Six(string value)
    {
        if (value.Length == 0) return "(empty)";
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) || !double.IsFinite(number)) return value;
        double rounded = double.Parse(number.ToString("G6", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        return rounded.ToString("0.####################", CultureInfo.InvariantCulture);
    }

    private static string Names(string[] names) =>
        string.Join(", ", names.Take(ShownNames)) + (names.Length > ShownNames ? $" and {names.Length - ShownNames} more" : "");
}
