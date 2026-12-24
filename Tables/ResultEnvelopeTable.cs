using System.Globalization;
using ModelContextProtocol;

namespace CsiMcp;

internal static class ResultEnvelopeTable
{
    private static readonly string[] CaseFields = ["OutputCase","CaseType","StepType","StepNum","StepNumber","StepLabel"];
    private sealed record Extreme(double Number, int Offset, string Text);
    private sealed class Range { public Extreme? Min; public Extreme? Max; }

    public static TableData Reduce(string key, TableData table, ResultOptions options)
    {
        string[] keys = table.FieldKeys;
        int width = keys.Length;
        int Column(string name) => Array.FindIndex(keys, k => k.Equals(name, StringComparison.OrdinalIgnoreCase));
        int caseIndex = Column("OutputCase");
        if (caseIndex < 0) throw new McpException($"invalid_input: '{key}' has no OutputCase field for enveloping.");

        // A station can look exactly like a force value. Use known response columns for
        // common tables and explicit response/location fields for other product schemas.
        string[] standard = key switch
        {
            "Joint Displacements" or "Joint Velocities" or "Joint Accelerations" or "Joint Accelerations - Absolute" =>
                ["Ux","Uy","Uz","Rx","Ry","Rz","U1","U2","U3","R1","R2","R3"],
            "Joint Reactions" or "Base Reactions" => ["FX","FY","FZ","MX","MY","MZ","F1","F2","F3","M1","M2","M3","GlobalFX","GlobalFY","GlobalFZ","GlobalMX","GlobalMY","GlobalMZ"],
            "Element Forces - Frames" or "Element Forces - Beams" or "Element Forces - Columns" or "Element Forces - Braces" or "Story Forces" => ["P","V2","V3","T","M2","M3","VX","VY","MX","MY"],
            "Story Drifts" => ["Drift"],
            _ => []
        };
        int[] Columns(string[] fields)
        {
            if (fields.Distinct(StringComparer.OrdinalIgnoreCase).Count() != fields.Length) throw new McpException($"invalid_input: Repeated field in envelope for '{key}'.");
            return fields.Select(f => Column(f) >= 0 ? Column(f) : throw new McpException($"invalid_input: '{key}' has no field '{f}'.")).ToArray();
        }
        if (standard.Length == 0 && (options.ValueFields == null || options.LocationFields == null))
            throw new McpException($"invalid_input: Specify valueFields and locationFields (use [] for a global result) when enveloping '{key}'.");
        int[] values = options.ValueFields == null ? standard.Select(Column).Where(i => i >= 0).Distinct().ToArray() : Columns(options.ValueFields);
        if (values.Length == 0) throw new McpException($"invalid_input: No numeric response fields selected for '{key}'.");
        var annotations = key switch
        {
            "Story Drifts" => new[] { "Label", "X", "Y", "Z", "Drift/" },
            "Base Reactions" => keys.Where(k => k.Contains("Centroid", StringComparison.OrdinalIgnoreCase)).ToArray(),
            _ => []
        };
        int[] locations = options.LocationFields != null ? Columns(options.LocationFields) :
            Enumerable.Range(0,width).Where(i => !standard.Contains(keys[i], StringComparer.OrdinalIgnoreCase)
                && !CaseFields.Contains(keys[i], StringComparer.OrdinalIgnoreCase) && !annotations.Contains(keys[i]) && !values.Contains(i)).ToArray();
        if (values.Intersect(locations).Any() || values.Concat(locations).Any(i => CaseFields.Contains(keys[i], StringComparer.OrdinalIgnoreCase)))
            throw new McpException("invalid_input: Envelope locations, response fields, and case/step fields must be separate.");
        int[] provenance = CaseFields.Select(Column).Where(i => i >= 0).ToArray();
        string[] outputKeys = [..locations.Select(i => keys[i]), "Field", "Extreme", "Value", ..provenance.Select(i => "Governing" + keys[i])];
        var groups = new Dictionary<(string Identity, int Field),Range>();
        for (int row = 0; row < table.RowCount; row++)
        {
            int offset = row * width;
            // CSI tab exports have already passed the width check, so tabs cannot appear inside cells.
            var identity = locations.Select(i => table.Cells[offset+i]);
            if (options.Envelope == ResultEnvelope.ByCase)
                identity = identity.Concat(provenance.Where(i => i == caseIndex || keys[i] == "CaseType").Select(i => table.Cells[offset+i]));
            string group = string.Join('\t', identity);
            foreach (int col in values)
            {
                string text = table.Cells[offset+col];
                if (text.Length == 0) continue;
                if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) || !double.IsFinite(value))
                    throw new McpException($"invalid_input: '{key}', record {row+2}: '{keys[col]}' has nonnumeric value '{text}'.");
                if (!groups.TryGetValue((group,col), out var range)) groups[(group,col)] = range = new();
                if (range.Min == null || value < range.Min.Number) range.Min = new(value, offset, text);
                if (range.Max == null || value > range.Max.Number) range.Max = new(value, offset, text);
            }
        }
        var cells = new List<string>();
        foreach (var (group,range) in groups)
        {
            void Emit(string extreme, Extreme sample)
            {
                cells.AddRange(locations.Select(i => table.Cells[sample.Offset+i]));
                cells.Add(keys[group.Field]); cells.Add(extreme); cells.Add(sample.Text);
                cells.AddRange(provenance.Select(i => table.Cells[sample.Offset+i]));
            }
            Emit("Min", range.Min!); Emit("Max", range.Max!);
        }
        return new(outputKeys, groups.Count * 2, cells.ToArray());
    }

    public static TableData Union(TableData left, TableData right)
    {
        if (left.RowCount == 0) return right;
        if (right.RowCount == 0) return left;
        if (!left.FieldKeys.SequenceEqual(right.FieldKeys)) throw new McpException("table_export_failed: CSI group exports have different columns.");
        int width = left.FieldKeys.Length;
        var occurrences = new Dictionary<string,int>();
        for (int i = 0; i < left.RowCount; i++)
        {
            var key = string.Join("\t", left.Cells, i*width, width);
            occurrences[key] = occurrences.GetValueOrDefault(key)+1;
        }
        var cells = new List<string>(left.Cells);
        for (int i = 0; i < right.RowCount; i++)
        {
            string key = string.Join("\t", right.Cells, i*width, width);
            if (occurrences.GetValueOrDefault(key) > 0) occurrences[key]--;
            else cells.AddRange(right.Cells.AsSpan(i*width,width).ToArray());
        }
        return new(left.FieldKeys, cells.Count / width, cells.ToArray());
    }
}
