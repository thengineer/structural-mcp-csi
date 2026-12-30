namespace CsiMcp;

/// <summary>A table whose read-back needs the user's approval, with the import it is measured against.</summary>
internal sealed record OpenTable(string Key, TableData Before, TableData Submitted, TableField[] Fields, ReadBack.Result Check);

/// <summary>
/// What CSI did differently and the user has not approved yet, with the question to ask. An approval is
/// for exactly this object: later differences are a new one.
/// </summary>
internal sealed class OpenDifferences(string question, string keep, string refuse, OpenTable[] tables, string[] kinds, string? logPath)
{
    internal string Question => question;
    internal string Keep => keep;
    internal string Refuse => refuse;
    internal OpenTable[] Tables => tables;
    /// <summary>Known CSI behavior in here. Approved once, it is reported but not asked about again in this session.</summary>
    internal string[] Kinds => kinds;
    internal string? LogPath => logPath;
    /// <summary>The question went to the chat, so an answer from there counts. Otherwise only the form does.</summary>
    internal bool AskedInChat { get; set; }

    private const int ShownCells = 3, ShownGroups = 12, ShownNames = 10;

    internal static OpenDifferences InTables(string product, OpenTable[] tables, Func<string, bool> kindApproved, string logPath)
    {
        var lines = new List<string> { $"{product} did not store this table edit exactly as submitted (submitted → now in the model)." };
        var kinds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var table in tables)
        {
            lines.Add($"\"{table.Key}\":");
            var check = table.Check;
            // A possible unit error first, so it cannot hide below harmless changes.
            var changed = check.Mismatches.GroupBy(cell => (cell.Field, cell.Note))
                .OrderByDescending(g => g.Key.Note.Contains(ReadBack.UnitError, StringComparison.Ordinal)).ToArray();
            foreach (var group in changed.Take(ShownGroups))
            {
                foreach (var cell in group.Take(ShownCells)) lines.Add($"- {Change(cell)} ({cell.Note})");
                if (group.Count() > ShownCells) lines.Add($"- {group.Key.Field}: {group.Count() - ShownCells} more rows ({group.Key.Note})");
            }
            if (changed.Length > ShownGroups) lines.Add($"- {changed.Skip(ShownGroups).Sum(g => g.Count())} more changed values in {changed.Skip(ShownGroups).Select(g => g.Key.Field).Distinct().Count()} other fields");
            if (check.MissingRows.Length > 0) lines.Add($"- Rows that are not in the model: {Names(check.MissingRows)}");
            if (check.KeptRows.Length > 0) lines.Add($"- Rows you deleted that {product} kept: {Names(check.KeptRows)}");
            if (check.AddedRows.Length > 0) lines.Add($"- Rows {product} added on its own: {Names(check.AddedRows)}");
            if (check.OrderDiffers) lines.Add($"- The {ReadBack.OrderChanged}, which can change their meaning");
            foreach (var group in check.Known.GroupBy(ReadBack.KindOf).Where(g => !kindApproved(g.Key)))
            {
                kinds.Add(group.Key);
                string fields = Names(group.Select(cell => cell.Field).Distinct().ToArray());
                lines.Add($"- {group.Count()} value{(group.Count() == 1 ? "" : "s")} {group.First().Note} ({fields}), such as {Change(group.First())}");
            }
        }
        lines.Add($"Every difference is listed in {logPath}");
        lines.Add("Keep these values?");
        return new(string.Join("\n", lines), "Keep", "Don't keep", tables, kinds.ToArray(), logPath);
    }

    internal static OpenDifferences UnknownState(string? detail) => new(
        $"It could not be verified what this model now contains: {detail}\nSave it as it is? This overwrites the model file.",
        "Save", "Don't save", [], [], null);

    private static string Change(CellDifference cell) =>
        $"{cell.Row}, {cell.Field}{(cell.Units is null ? "" : $" [{cell.Units}]")}: {Shown(cell.Submitted)} → {Shown(cell.ReadBack)}";

    private static string Shown(string value) => value.Length == 0 ? "(empty)" : value;

    private static string Names(string[] names) =>
        string.Join(", ", names.Take(ShownNames)) + (names.Length > ShownNames ? $" and {names.Length - ShownNames} more" : "");
}
