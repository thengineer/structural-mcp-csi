using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using CSiAPIv1;
using ModelContextProtocol;

namespace CsiMcp;

// The same records drive JSON binding, the published tool schema and the native API call.
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(BlankTemplate), "blank")]
[JsonDerivedType(typeof(BeamTemplate), "beam")]
[JsonDerivedType(typeof(Frame2DTemplate), "frame2D")]
[JsonDerivedType(typeof(Frame3DTemplate), "frame3D")]
[JsonDerivedType(typeof(WallTemplate), "wall")]
[JsonDerivedType(typeof(SolidBlockTemplate), "solidBlock")]
[JsonDerivedType(typeof(GridOnlyTemplate), "gridOnly")]
[JsonDerivedType(typeof(SteelDeckTemplate), "steelDeck")]
public abstract record ModelTemplate
{
    internal void CheckProduct(string product)
    {
        if (this is BlankTemplate) return;
        string expected = this is EtabsBuildingTemplate ? "ETABS" : "SAP2000";
        if (!expected.Equals(product, StringComparison.OrdinalIgnoreCase))
            throw new McpException($"This template requires {expected}. The selected installation is {product}.");
    }

    internal abstract int Create(cFile file);

    protected static int Positive(int value, [CallerArgumentExpression(nameof(value))] string field = "") =>
        value > 0 ? value : throw new McpException($"{field} must be a positive integer.");

    protected static double Positive(double value, [CallerArgumentExpression(nameof(value))] string field = "") =>
        double.IsFinite(value) && value > 0 ? value : throw new McpException($"{field} must be a positive, finite length.");

    protected static T Known<T>(T value) where T : struct, Enum =>
        Enum.IsDefined(value) ? value : throw new McpException($"Unknown {typeof(T).Name} value.");

    protected static string Section(string name, [CallerArgumentExpression(nameof(name))] string field = "") =>
        !string.IsNullOrWhiteSpace(name) ? name : throw new McpException($"{field} must be a section name or Default.");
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
