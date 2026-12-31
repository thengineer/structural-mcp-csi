namespace CsiMcp;

/// <summary>A table whose read-back needs the user's approval, with the import it is measured against.</summary>
internal sealed record OpenTable(string Key, TableData Before, TableData Submitted, TableField[] Fields, ReadBack.Result Check);

/// <summary>
/// What CSI did differently and the user has not approved yet, with the question to ask. An approval is
/// for exactly this object: later differences are a new one.
/// </summary>
/// <param name="formQuestion">Comes first in the form, because clients cut long forms off. Names what the client's Accept and Decline do.</param>
/// <param name="chatQuestion">Comes last in the chat, where there are no buttons.</param>
internal sealed class OpenDifferences(string details, string formQuestion, string chatQuestion, OpenTable[] tables, string? logPath)
{
    internal string Details => details;
    internal string Question => $"{details}\n{chatQuestion}";
    internal string FormText => $"{formQuestion}\n{details}";
    internal OpenTable[] Tables => tables;
    internal string? LogPath => logPath;
    /// <summary>The question went to the chat, so an answer from there counts. Otherwise only the form does.</summary>
    internal bool AskedInChat { get; set; }
    /// <summary>A form for this was shown and never came back: the client ended the call first, or it is still waiting.</summary>
    internal bool FormPending { get; set; }

    private const int ShownCells = 3, ShownGroups = 12, ShownNames = 10, ShownMessages = 5;

    /// <param name="reported">What CSI's import log says, so the user sees why a value or row was not taken.</param>
    internal static OpenDifferences InTables(string product, OpenTable[] tables, string logPath, PlacedMessage[]? reported = null)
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
            if (check.MissingRows.Length > 0) lines.Add($"- Rows that are not in the model: {Names(check.MissingRows)}");
            if (check.ReorderedRecords.Length > 0) lines.Add($"- {ReadBack.OrderText(check.ReorderedRecords)}, which can change their meaning");
            if (check.NotAddedRows.Length > 0) lines.Add($"- New rows {product} did not add: {Names(check.NotAddedRows)}");
            var said = (reported ?? []).Where(m => m.TableKey == table.Key && !m.AboutEmptyCell).ToArray();
            foreach (var message in said.Take(ShownMessages)) lines.Add($"- {product} reported: {message.Line(withTable: false)}");
            if (said.Length > ShownMessages) lines.Add($"- {product} reported {said.Length - ShownMessages} more messages");
        }
        lines.Add($"Every difference is listed in {logPath}");
        return new(string.Join("\n", lines), $"Keep what {product} changed? Accept = keep it. Decline = do not keep it.", "Keep these values?", tables, logPath);
    }

    internal static OpenDifferences UnknownState(string? detail) => new(
        $"It could not be verified what this model now contains: {detail}",
        "Save this model as it is? Accept = save and overwrite the model file. Decline = do not save.",
        "Save it as it is? This overwrites the model file.", [], null);

    private static string Change(CellDifference cell) => $"{cell.Row}, {cell.Field}{(cell.Units is null ? "" : $" [{cell.Units}]")}: {Values(cell)}";

    internal static string Values(CellDifference cell) => $"{Shown(cell.Submitted)} → {Shown(cell.ReadBack)}";

    private static string Shown(string value) => value.Length == 0 ? "(empty)" : value;

    private static string Names(string[] names) =>
        string.Join(", ", names.Take(ShownNames)) + (names.Length > ShownNames ? $" and {names.Length - ShownNames} more" : "");
}
