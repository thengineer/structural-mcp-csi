using System.Globalization;
using ModelContextProtocol;

namespace CsiMcp;

internal sealed record NodeRow(double X, double Y, double Z, string Name, string? Restraints)
{
    internal static readonly NodeRow Unreadable = new(double.NaN, double.NaN, double.NaN, "", null);
}
internal sealed record FrameRow(int Row, string I, string J, string Name, string Section, string? Start, string? End);
internal sealed record AreaRow(int Row, string Name, string Section, string[] Points);

internal sealed class GeometryFile
{
    public string Unit { get; private set; } = "";
    public List<NodeRow> Nodes { get; } = [];
    public List<FrameRow> Frames { get; } = [];
    public List<AreaRow> Areas { get; } = [];
    internal static double Metres(string unit) => unit switch
    {
        "inch" => 0.0254, "ft" => 0.3048, "micron" => 1e-6, "mm" => 0.001, "cm" => 0.01, "m" => 1,
        _ => throw new McpException($"invalid_geometry_file: Unknown length unit '{unit}'. Use inch, ft, micron, mm, cm, or m.")
    };

    /// <summary>False when a section marker was not recognized, so the rows and their numbers are incomplete.</summary>
    public bool Complete { get; private set; } = true;

    public static GeometryFile Read(TextReader reader)
    {
        var problems = new RowProblems();
        var geometry = Read(reader, problems);
        problems.ThrowForFile();
        return geometry;
    }

    /// <summary>Reads the whole file and adds every invalid line to <paramref name="problems"/>.</summary>
    public static GeometryFile Read(TextReader reader, RowProblems problems)
    {
        var geometry = new GeometryFile();
        var seen = new HashSet<string>();
        string section = "";
        int lineNumber = 0, units = 0, frames = 0, areas = 0;
        while (reader.ReadLine() is { } line)
        {
            lineNumber++;
            if (line.Length == 0) continue;
            string where = $"Line {lineNumber}: ";
            if (line is "[units]" or "[nodes]" or "[frames]" or "[areas]")
            {
                if (!seen.Add(line)) problems.Add(where, new McpException($"invalid_geometry_file: repeated {line}."));
                section = line;
                continue;
            }
            if (line.StartsWith('[') && line.EndsWith(']') && !line.Contains('\t'))
            {
                problems.Add(where, new McpException($"invalid_geometry_file: Unknown section '{line}'. Use [units], [nodes], [frames] or [areas]."));
                geometry.Complete = false;
                section = line;
                continue;
            }
            string[] f = line.Split('\t');
            int nodes = geometry.Nodes.Count;
            try
            {
                switch (section)
                {
                    case "[units]": units++; break;
                    case "[frames]": frames++; break;
                    case "[areas]": areas++; break;
                    // The marker itself is already reported.
                    case not ("[nodes]" or ""): continue;
                }
                if (f.Any(string.IsNullOrWhiteSpace)) throw new McpException("invalid_geometry_file: Empty fields are invalid. Use _ for defaults.");
                switch (section)
                {
                    case "[units]" when f.Length == 1 && units == 1:
                        Metres(f[0]);
                        geometry.Unit = f[0];
                        break;
                    case "[nodes]" when f.Length == 5:
                        geometry.Nodes.Add(new(Number(f[0]), Number(f[1]), Number(f[2]), Name(f[3]), Mask(f[4])));
                        break;
                    case "[frames]" when f.Length is 4 or 5 or 6:
                        geometry.Frames.Add(new(frames, f[0], f[1], Name(f[2]), Section(f[3]), f.Length == 4 ? null : Mask(f[4]), f.Length == 4 ? null : Mask(f[^1])));
                        break;
                    case "[areas]" when f.Length >= 5:
                        geometry.Areas.Add(new(areas, Name(f[0]), Section(f[1]), f[2..]));
                        break;
                    default: throw new McpException($"invalid_geometry_file: Unexpected field count or section '{section}'. See csi://geometry/schema.");
                }
            }
            catch (McpException ex)
            {
                problems.Add(where, ex);
                // Hold the row's place, so references to later rows are still checked against the right node.
                if (section == "[nodes]" && geometry.Nodes.Count == nodes) geometry.Nodes.Add(NodeRow.Unreadable);
            }
        }
        if (units == 0 || geometry.Nodes.Count + frames + areas == 0)
            problems.Add("", new McpException("invalid_geometry_file: Supply one length unit and at least one geometry record."));
        return geometry;
    }

    public int LocalIndex(string reference)
    {
        if (!int.TryParse(reference, NumberStyles.None, CultureInfo.InvariantCulture, out int n) || n < 1 || n > Nodes.Count)
            throw new McpException($"unknown_object: Unknown local point '{reference}'. Use a nodes row number or @existing-name.");
        return n - 1;
    }

    private static double Number(string value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double n) && double.IsFinite(n)
            ? n : throw new McpException($"invalid_geometry_file: Invalid coordinate '{value}'.");

    private static string? Mask(string value) => value == "_" ? null :
        value.Length == 6 && value.All(c => c is '0' or '1') ? value : throw new McpException($"invalid_geometry_file: Invalid mask '{value}'.");

    private static string Section(string value) => value == "_" ? throw new McpException("invalid_geometry_file: Supply an existing section name.") : Name(value);

    private static string Name(string value)
    {
        if (value == "_") return "";
        if (!value.StartsWith('"')) return value;
        if (value.Length < 3 || !value.EndsWith('"')) throw new McpException($"invalid_geometry_file: Invalid quoted name {value}.");
        string decoded = value[1..^1].Replace("\"\"", "\"");
        if (decoded.Replace("\"", "\"\"") != value[1..^1]) throw new McpException($"invalid_geometry_file: Invalid quoted name {value}.");
        return decoded;
    }

    internal static string EncodeName(string value) => value == "_" || value.Contains('"')
        ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
}
