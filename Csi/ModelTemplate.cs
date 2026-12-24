using System.ComponentModel.DataAnnotations;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using CSiAPIv1;
using ModelContextProtocol;

namespace CsiMcp;

// The tool schema only names the template type; the fields stay loose to keep the tool list small.
// From checks them against these records with precise messages, since clients no longer validate them.
public sealed record TemplateArguments
{
    [Required, AllowedValues("blank", "beam", "frame2D", "frame3D", "wall", "solidBlock", "gridOnly", "steelDeck")]
    public string Type { get; init; } = "";

    [JsonExtensionData] public Dictionary<string, JsonElement> Fields { get; init; } = [];
}

public abstract record ModelTemplate
{
    internal static readonly IReadOnlyDictionary<string, Type> Types = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase)
    {
        ["blank"] = typeof(BlankTemplate), ["beam"] = typeof(BeamTemplate), ["frame2D"] = typeof(Frame2DTemplate),
        ["frame3D"] = typeof(Frame3DTemplate), ["wall"] = typeof(WallTemplate), ["solidBlock"] = typeof(SolidBlockTemplate),
        ["gridOnly"] = typeof(GridOnlyTemplate), ["steelDeck"] = typeof(SteelDeckTemplate),
    };

    private static readonly JsonSerializerOptions JsonOptions = new(McpJsonUtilities.DefaultOptions)
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal static ModelTemplate From(TemplateArguments? arguments)
    {
        if (arguments is null || string.IsNullOrWhiteSpace(arguments.Type))
            throw new McpException($"invalid_input: template needs type: {string.Join(", ", Types.Keys)}.");
        string name = Types.Keys.FirstOrDefault(k => k.Equals(arguments.Type, StringComparison.OrdinalIgnoreCase)) ??
            throw new McpException($"invalid_input: Unknown template type '{arguments.Type}'. Use {string.Join(", ", Types.Keys)}.");
        var info = JsonOptions.GetTypeInfo(Types[name]);
        var fields = new JsonObject();
        foreach (var (key, value) in arguments.Fields)
        {
            var property = info.Properties.FirstOrDefault(p => p.Name.Equals(key, StringComparison.OrdinalIgnoreCase)) ??
                throw new McpException(info.Properties.Count == 0 ? $"invalid_input: {name} takes no fields; got '{key}'." :
                    $"invalid_input: {name}: unknown field '{key}'. Fields: {string.Join(", ", info.Properties.Select(p => p.Name))}.");
            try
            {
                if (value.ValueKind == JsonValueKind.Null || value.Deserialize(property.PropertyType, JsonOptions) is null)
                    throw new JsonException();
            }
            catch (JsonException) { throw new McpException($"invalid_input: {name}.{property.Name} must be {Expected(property.PropertyType)}."); }
            fields[property.Name] = JsonNode.Parse(value.GetRawText());
        }
        var required = Types[name].GetConstructors().SelectMany(c => c.GetParameters()).Where(p => !p.HasDefaultValue)
            .Select(p => p.Name!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = info.Properties.Where(p => (p.IsRequired || required.Contains(p.Name)) && !fields.ContainsKey(p.Name))
            .Select(p => p.Name).ToArray();
        if (missing.Length > 0) throw new McpException($"invalid_input: {name} needs {string.Join(", ", missing)}.");
        return (ModelTemplate)fields.Deserialize(info)!;
    }

    private static string Expected(Type type) =>
        type == typeof(int) ? "an integer" : type == typeof(double) ? "a number" : type == typeof(bool) ? "true or false" :
        type.IsEnum ? string.Join(" | ", Enum.GetNames(type)) : "a string";

    internal void CheckProduct(string product)
    {
        if (this is BlankTemplate) return;
        string expected = this is EtabsBuildingTemplate ? "ETABS" : "SAP2000";
        if (!expected.Equals(product, StringComparison.OrdinalIgnoreCase))
            throw new McpException($"wrong_product: This template requires {expected}. The selected installation is {product}.");
    }

    internal abstract int Create(cFile file);

    protected static int Positive(int value, [CallerArgumentExpression(nameof(value))] string field = "") =>
        value > 0 ? value : throw new McpException($"invalid_input: {field} must be a positive integer.");

    protected static double Positive(double value, [CallerArgumentExpression(nameof(value))] string field = "") =>
        double.IsFinite(value) && value > 0 ? value : throw new McpException($"invalid_input: {field} must be a positive, finite length.");

    protected static T Known<T>(T value) where T : struct, Enum =>
        Enum.IsDefined(value) ? value : throw new McpException($"invalid_input: Unknown {typeof(T).Name} value.");

    protected static string Section(string name, [CallerArgumentExpression(nameof(name))] string field = "") =>
        !string.IsNullOrWhiteSpace(name) ? name : throw new McpException($"invalid_input: {field} must be a section name or Default.");
}

public sealed record BlankTemplate : ModelTemplate
{
    internal override int Create(cFile file) => file.NewBlank();
}

public sealed record BeamTemplate(int Spans, double SpanLength, bool Restraint = true, string Beam = "Default") : ModelTemplate
{
    internal override int Create(cFile file) =>
        file.NewBeam(Positive(Spans), Positive(SpanLength), Restraint, Section(Beam));
}

public sealed record Frame2DTemplate(FrameType2D FrameType, int Stories, double StoryHeight, int Bays,
    double BayWidth, bool Restraint = true, string Beam = "Default", string Column = "Default",
    string Brace = "Default") : ModelTemplate
{
    internal override int Create(cFile file) =>
        file.New2DFrame(Known(FrameType).ToCsi(), Positive(Stories), Positive(StoryHeight), Positive(Bays),
            Positive(BayWidth), Restraint, Section(Beam), Section(Column), Section(Brace));
}

public sealed record Frame3DTemplate(FrameType3D FrameType, int Stories, double StoryHeight,
    int BaysX, double BayWidthX, int BaysY, double BayWidthY, bool Restraint = true,
    string Beam = "Default", string Column = "Default", string Area = "Default",
    int DivisionsX = 4, int DivisionsY = 4) : ModelTemplate
{
    internal override int Create(cFile file) =>
        file.New3DFrame(Known(FrameType).ToCsi(), Positive(Stories), Positive(StoryHeight), Positive(BaysX),
            Positive(BayWidthX), Positive(BaysY), Positive(BayWidthY), Restraint, Section(Beam),
            Section(Column), Section(Area), Positive(DivisionsX), Positive(DivisionsY));
}

public sealed record WallTemplate(int DivisionsX, double DivisionWidthX, int DivisionsZ,
    double DivisionWidthZ, bool Restraint = true, string Area = "Default") : ModelTemplate
{
    internal override int Create(cFile file) =>
        file.NewWall(Positive(DivisionsX), Positive(DivisionWidthX), Positive(DivisionsZ),
            Positive(DivisionWidthZ), Restraint, Section(Area));
}

public sealed record SolidBlockTemplate(double WidthX, double WidthY, double Height, bool Restraint = true,
    string Solid = "Default", int DivisionsX = 5, int DivisionsY = 8, int DivisionsZ = 10) : ModelTemplate
{
    internal override int Create(cFile file) =>
        file.NewSolidBlock(Positive(WidthX), Positive(WidthY), Positive(Height), Restraint, Section(Solid),
            Positive(DivisionsX), Positive(DivisionsY), Positive(DivisionsZ));
}

public abstract record EtabsBuildingTemplate : ModelTemplate
{
    public required int Stories { get; init; }
    public required double TypicalStoryHeight { get; init; }
    public required double BottomStoryHeight { get; init; }
    public required int GridLinesX { get; init; }
    public required int GridLinesY { get; init; }
    public required double SpacingX { get; init; }
    public required double SpacingY { get; init; }

    internal override int Create(cFile file)
    {
        // Both ETABS constructors take the same layout. The counts refer to grid lines.
        Func<int, double, double, int, int, double, double, int> create =
            this is GridOnlyTemplate ? file.NewGridOnly : file.NewSteelDeck;
        return create(Positive(Stories), Positive(TypicalStoryHeight), Positive(BottomStoryHeight),
            Positive(GridLinesX), Positive(GridLinesY), Positive(SpacingX), Positive(SpacingY));
    }
}

public sealed record GridOnlyTemplate : EtabsBuildingTemplate;
public sealed record SteelDeckTemplate : EtabsBuildingTemplate;
