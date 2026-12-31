using System.Text.RegularExpressions;

namespace CsiMcp;

/// <summary>
/// One error or warning of a CSI import log. A block names the table, field and record where CSI knows them:
/// <code>
/// *** Error Message 1 ***
/// Table name:  LOAD PATTERN DEFINITIONS
/// Field name:  TYPE
/// Record:  2
/// Item Earthquake not recognized; record skipped
/// </code>
/// Measured on ETABS 23.3.2 and SAP2000 27.1.0: the table name and the field's display name come in capitals,
/// records count from 1 in the submitted order, and the values CSI would accept are never listed. What follows
/// a value CSI does not know differs by field and program: the record is skipped (an existing item is then
/// gone), a default is taken, or, as for <c>true</c> in a Yes/No field, another value is stored without a message.
/// </summary>
internal sealed partial record ImportMessage(bool IsError, string? Table, string? Field, int? Record, string Text)
{
    [GeneratedRegex(@"^\*\*\* (Error|Warning) Message \d+ \*\*\*$")]
    private static partial Regex Header();

    internal static ImportMessage[] Read(string log)
    {
        var lines = log.Split('\n').Select(line => line.Trim()).ToArray();
        var found = new List<ImportMessage>();
        for (int i = 0; i < lines.Length; i++)
        {
            if (Header().Match(lines[i]) is not { Success: true } header) continue;
            string? table = null, field = null;
            int? record = null;
            var text = new List<string>();
            for (; i + 1 < lines.Length && lines[i + 1].Length > 0 && !lines[i + 1].StartsWith("***", StringComparison.Ordinal); i++)
            {
                string line = lines[i + 1];
                if (Labeled(line, "Table name:") is { } t) table = t;
                else if (Labeled(line, "Field name:") is { } f) field = f;
                else if (Labeled(line, "Record:") is { } r && int.TryParse(r, out int number)) record = number;
                else text.Add(line);
            }
            if (text.Count > 0) found.Add(new(header.Groups[1].Value == "Error", table, field, record, string.Join(" ", text)));
        }
        return found.ToArray();
    }

    private static string? Labeled(string line, string label) =>
        line.StartsWith(label, StringComparison.Ordinal) ? line[label.Length..].Trim() : null;
}

/// <summary>
/// An import message placed in a submitted table, as far as the table, row and field could be found there.
/// <paramref name="Row"/> counts from 0.
/// </summary>
internal sealed record PlacedMessage(ImportMessage Message, string? TableKey, int? Row, string? RowLabel, TableField? Field, string? Submitted)
{
    internal static PlacedMessage Place(ImportMessage message, IEnumerable<(string Key, TableData Data, TableField[] Fields)> submitted)
    {
        var table = submitted.FirstOrDefault(t => Same(t.Key, message.Table));
        if (table.Key is null) return new(message, null, null, null, null, null);
        var field = table.Fields.FirstOrDefault(f => Same(f.DisplayName, message.Field)) ?? table.Fields.FirstOrDefault(f => Same(f.FieldKey, message.Field));
        int? row = message.Record is { } record && record >= 1 && record <= table.Data.RowCount ? record - 1 : null;
        int column = field is null ? -1 : Array.IndexOf(table.Data.FieldKeys, field.FieldKey);
        return new(message, table.Key, row, row is { } r ? CsiTableExchange.RowLabels(table.Data, [r])[0] : null, field,
            row is { } at && column >= 0 ? table.Data.Cells[at * table.Data.FieldKeys.Length + column] : null);
    }

    /// <summary>A cell left empty is no wrong value: CSI fills in its default and often says so.</summary>
    internal bool AboutEmptyCell => Submitted is { Length: 0 };

    /// <summary>Where it happened, in the words of the submitted table, then CSI's own text.</summary>
    internal string Line(bool withTable = true)
    {
        string? row = Row is { } r ? $"row {r + 1}" + (RowLabel is { } label && label != $"row {r + 1}" ? $" ({label})" : "")
            : Message.Record is { } record ? $"record {record}" : null;
        string? field = Field is null ? Message.Field : Field.FieldKey + (Submitted is null ? "" : $" '{Submitted}'");
        string where = string.Join(", ", new[] { withTable ? TableKey ?? Message.Table : null, row, field }.Where(part => part is not null));
        return where.Length == 0 ? Message.Text : $"{where}: {Message.Text}";
    }

    private static bool Same(string? name, string? logged) => logged is not null && string.Equals(name, logged, StringComparison.OrdinalIgnoreCase);
}
