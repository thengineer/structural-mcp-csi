using System.Globalization;
using CsvHelper;
using CsvHelper.Configuration;
using ModelContextProtocol;

namespace CsiMcp;

internal static class TableFileCodec
{
    public static TableData ReadCsiTabExport(string tableKey, TextReader input, TableField[] availableFields)
    {
        string? header = input.ReadLine();
        // The file API may prefix its field header with a CSI table title.
        if (header?.StartsWith("TABLE: ", StringComparison.OrdinalIgnoreCase) == true)
            header = input.ReadLine();
        if (header is null) throw new McpException($"table_export_failed: CSI did not supply a field header for '{tableKey}'.");

        string Resolve(string column)
        {
            var byKey = availableFields.Where(f => f.FieldKey == column).ToArray();
            var matches = byKey.Length > 0 ? byKey : availableFields.Where(f => f.DisplayName == column).ToArray();
            if (matches.Length != 1)
                throw new McpException($"table_export_failed: '{tableKey}' has an unknown or ambiguous exported column '{column}'.");
            return matches[0].FieldKey;
        }

        string[] keys = header.Split('\t').Select(Resolve).ToArray();
        if (keys.Distinct().Count() != keys.Length) throw new McpException($"table_export_failed: Duplicate exported columns in '{tableKey}'.");
        var cells = new List<string>();
        int rows = 0;
        while (input.ReadLine() is { } line)
        {
            // CSI emits literal delimiters without CSV quoting. Splitting on tab preserves
            // commas, quote characters, and trailing empty fields. A stray tab fails the width check.
            string[] row = line.Split('\t');
            RequireWidth(tableKey, rows + 2, keys.Length, row.Length);
            cells.AddRange(row);
            rows++;
        }
        return new(keys, rows, cells.ToArray());
    }

    private static void RequireWidth(string key, int row, int expected, int actual)
    {
        if (expected != actual)
            throw new McpException($"invalid_table_file: '{key}', record {row}: expected {expected} columns, found {actual}.");
    }

    public static void WriteCsv(TextWriter output, TableData table)
    {
        using var csv = new CsvWriter(output, CultureInfo.InvariantCulture, leaveOpen: true);
        foreach (string key in table.FieldKeys) csv.WriteField(key);
        csv.NextRecord();
        for (int row = 0; row < table.RowCount; row++)
        {
            for (int i = 0; i < table.FieldKeys.Length; i++)
                csv.WriteField(table.Cells[row * table.FieldKeys.Length + i]);
            csv.NextRecord();
        }
    }

    public static TableData ReadCsv(string tableKey, TextReader input, string[] expectedFieldKeys)
    {
        var config = new CsvConfiguration(CultureInfo.InvariantCulture)
        {
            IgnoreBlankLines = false,
            ExceptionMessagesContainRawData = false,
            BadDataFound = args => throw new McpException($"invalid_table_file: '{tableKey}', record {args.Context.Parser!.Row}: invalid CSV quoting.")
        };
        using var csv = new CsvReader(input, config, leaveOpen: true);
        if (!csv.Read() || !csv.Parser.Record!.SequenceEqual(expectedFieldKeys))
            throw new McpException($"invalid_table_file: '{tableKey}': CSV header differs from the editing export. Keep field keys and order.");
        var cells = new List<string>();
        int count = 0;
        while (csv.Read())
        {
            string[] record = csv.Parser.Record!;
            RequireWidth(tableKey, csv.Parser.Row, expectedFieldKeys.Length, record.Length);
            cells.AddRange(record);
            count++;
        }
        return new(expectedFieldKeys, count, cells.ToArray());
    }
}
