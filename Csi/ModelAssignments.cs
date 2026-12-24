using CSiAPIv1;
using ModelContextProtocol;
using System.Text.Json.Serialization;

namespace CsiMcp;

public sealed record StoryDefinition(string Name, double Height);
public sealed record StoryLevel(string Name, double Height, double Elevation);
public sealed record StoryLayout(double BaseElevation, StoryLevel[] Stories);

[JsonConverter(typeof(JsonStringEnumConverter<FrameDesignProcedure>))]
public enum FrameDesignProcedure { ProgramDetermined = 0, SteelFrame = 1, ConcreteFrame = 2, CompositeBeam = 3, SteelJoist = 4, NoDesign = 7, CompositeColumn = 13 }
public sealed record FrameProcedureAssignment(string Frame, FrameDesignProcedure Procedure);

// ETABS 23 AISC 360-22 API item numbers, not generic CSI table column indexes.
[JsonConverter(typeof(JsonStringEnumConverter<SteelOverwriteItem>))]
public enum SteelOverwriteItem
{
    ConsiderDeflection = 11, DeflectionCheckType = 12, DeadDeflectionRatio = 13,
    SuperDeadPlusLiveDeflectionRatio = 14, LiveDeflectionRatio = 15, TotalDeflectionRatio = 16,
    TotalMinusCamberDeflectionRatio = 17, DeadDeflectionAbsolute = 18, SuperDeadPlusLiveDeflectionAbsolute = 19,
    LiveDeflectionAbsolute = 20, TotalDeflectionAbsolute = 21, TotalMinusCamberDeflectionAbsolute = 22,
    Camber = 23, NetAreaRatio = 24, LiveLoadReductionFactor = 25, UnbracedMajorRatio = 26,
    UnbracedMinorRatio = 27, UnbracedLtbRatio = 28, K1Major = 29, K1Minor = 30, K2Major = 31,
    K2Minor = 32, KLtb = 33, CmMajor = 34, CmMinor = 35, Cb = 36, B1Major = 37,
    B1Minor = 38, B2Major = 39, B2Minor = 40, DemandCapacityLimit = 51
}
public sealed record SteelOverwrite(SteelOverwriteItem Item, double Value);
public sealed record SteelOverwriteResult(string Frame, SteelOverwriteItem Item, double Value, bool ProgramDetermined);

internal static class ModelAssignments
{
    internal static StoryLayout SetStories(CsiSession session, double baseElevation, StoryDefinition[] stories)
    {
        session.RequireEditAccess();
        if (!session.Product.Equals("ETABS", StringComparison.OrdinalIgnoreCase)) throw new McpException("wrong_product: Story definitions require ETABS.");
        if (session.SapModel.GetModelIsLocked()) throw new McpException("model_locked: Unlock the model before setting stories.");
        if (!double.IsFinite(baseElevation) || stories.Length == 0 || stories.Any(s => s == null ||
            string.IsNullOrWhiteSpace(s.Name) || s.Name.Equals("Base", StringComparison.OrdinalIgnoreCase) || !double.IsFinite(s.Height) || s.Height <= 0) ||
            stories.Select(s => s.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != stories.Length)
            throw new McpException("invalid_input: Provide a finite base elevation and distinct, non-Base story names with positive finite heights, bottom to top.");
        var model = session.SapModel;
        if (model.FrameObj.Count() != 0 || model.AreaObj.Count() != 0 || model.PointObj.Count() != 0)
            throw new McpException("model_not_empty: Set story layout before adding geometry; replacing existing stories can relocate objects.");
        int n = stories.Length;
        string[] names = stories.Select(s => s.Name).ToArray(), similar = Enumerable.Repeat("", n).ToArray();
        double[] heights = stories.Select(s => s.Height).ToArray(), spliceHeight = new double[n];
        bool[] masters = Enumerable.Repeat(true, n).ToArray(), spliceAbove = new bool[n];
        int[] colors = new int[n];
        try
        {
            CsiSession.Check(model.Story.SetStories_2(baseElevation, n, ref names, ref heights, ref masters, ref similar,
                ref spliceAbove, ref spliceHeight, ref colors), "Set ETABS stories");
            double actualBase = 0; int count = 0;
            double[] elevations = [];
            CsiSession.Check(model.Story.GetStories_2(ref actualBase, ref count, ref names, ref elevations, ref heights,
                ref masters, ref similar, ref spliceAbove, ref spliceHeight, ref colors), "Read ETABS stories");
            double elevation = baseElevation;
            var levels = new List<StoryLevel>();
            if (!Near(baseElevation, actualBase) || count != n) throw new McpException("readback_mismatch: Story count or base elevation did not match.");
            foreach (var story in stories)
            {
                elevation += story.Height;
                int i = Array.IndexOf(names, story.Name);
                if (i < 0 || !Near(heights[i], story.Height) || !Near(elevations[i], elevation) || !masters[i])
                    throw new McpException($"readback_mismatch: Story '{story.Name}' did not match the requested layout.");
                levels.Add(new(names[i], heights[i], elevations[i]));
            }
            session.InvalidateExports(); session.MarkModified();
            return new(actualBase, levels.ToArray());
        }
        catch (Exception ex) { session.MarkUncertain($"Story replacement could not be verified: {ToolErrors.Text(ex)}"); throw; }
    }

    internal static FrameProcedureAssignment[] SetDesignProcedure(CsiSession session, string[] frames, FrameDesignProcedure procedure)
    {
        session.RequireEditAccess();
        if (!session.Product.Equals("ETABS", StringComparison.OrdinalIgnoreCase)) throw new McpException("wrong_product: These design procedure values are specific to ETABS.");
        if (!Enum.IsDefined(procedure)) throw new McpException("invalid_input: Unknown frame design procedure.");
        ValidateFrames(session, frames);
        var api = session.SapModel.FrameObj;
        try
        {
            var results = new List<FrameProcedureAssignment>();
            foreach (string frame in frames)
            {
                CsiSession.Check(api.SetDesignProcedure(frame, (int)procedure, eItemType.Objects), $"Set design procedure on {frame}");
                int actual = 0;
                CsiSession.Check(api.GetDesignProcedure(frame, ref actual), $"Read design procedure on {frame}");
                if (actual != (int)procedure) throw new McpException($"readback_mismatch: Frame '{frame}' returned procedure {actual}, expected {(int)procedure}.");
                results.Add(new(frame, (FrameDesignProcedure)actual));
            }
            session.InvalidateExports(); session.MarkModified(); return results.ToArray();
        }
        catch (Exception ex) { session.MarkUncertain($"Design procedure assignment could not be verified: {ToolErrors.Text(ex)}"); throw; }
    }

    internal static SteelOverwriteResult[] SetSteelOverwrites(CsiSession session, string[] frames, SteelOverwrite[] overwrites)
    {
        session.RequireEditAccess();
        ValidateFrames(session, frames);
        if (overwrites.Length == 0 || overwrites.Any(o => o == null || !Enum.IsDefined(o.Item) || !double.IsFinite(o.Value) || o.Value < 0 ||
            (o.Item == SteelOverwriteItem.ConsiderDeflection && o.Value is not (0 or 1 or 2)) ||
            (o.Item == SteelOverwriteItem.DeflectionCheckType && o.Value is not (0 or 1 or 2 or 3))) ||
            overwrites.Select(o => o.Item).Distinct().Count() != overwrites.Length)
            throw new McpException("invalid_input: Supply distinct valid overwrite items and nonnegative finite values. ConsiderDeflection: 0 default, 1 no, 2 yes. DeflectionCheckType: 0 default, 1 ratio, 2 absolute, 3 both.");
        string code = "";
        CsiSession.Check(session.SapModel.DesignSteel.GetCode(ref code), "Read steel design code");
        if (!code.Contains("AISC", StringComparison.OrdinalIgnoreCase) || !code.Contains("360-22", StringComparison.Ordinal))
            throw new McpException($"wrong_design_code: This tool requires AISC 360-22; active steel design code is '{code}'.");
        var api = session.SapModel.DesignSteel.AISC360_22;
        // Preflight every pair, including product-specific availability, before writing.
        foreach (string frame in frames)
            foreach (var item in overwrites)
            { double value = 0; bool program = false; CsiSession.Check(api.GetOverwrite(frame, (int)item.Item, ref value, ref program), $"Read {item.Item} on {frame}"); }
        try
        {
            var results = new List<SteelOverwriteResult>();
            foreach (string frame in frames)
                foreach (var item in overwrites)
                {
                    CsiSession.Check(api.SetOverwrite(frame, (int)item.Item, item.Value, eItemType.Objects), $"Set {item.Item} on {frame}");
                    double actual = 0; bool program = false;
                    CsiSession.Check(api.GetOverwrite(frame, (int)item.Item, ref actual, ref program), $"Read {item.Item} on {frame}");
                    if (!Near(actual, item.Value) && !(item.Value == 0 && program && (int)item.Item is not (>= 13 and <= 23)))
                        throw new McpException($"readback_mismatch: Frame '{frame}' {item.Item} read back {actual}, expected {item.Value}.");
                    results.Add(new(frame, item.Item, actual, program));
                }
            session.InvalidateExports(); session.MarkModified(); return results.ToArray();
        }
        catch (Exception ex) { session.MarkUncertain($"Steel design overwrites could not be verified: {ToolErrors.Text(ex)}"); throw; }
    }

    private static bool Near(double a, double b) => Math.Abs(a - b) <= 1e-9 * Math.Max(1, Math.Abs(b));
    private static void ValidateFrames(CsiSession session, string[] frames)
    {
        if (frames.Length == 0 || frames.Any(string.IsNullOrWhiteSpace) || frames.Distinct().Count() != frames.Length)
            throw new McpException("invalid_input: Supply distinct exact frame names.");
        int count = 0; string[] names = [];
        CsiSession.Check(session.SapModel.FrameObj.GetNameList(ref count, ref names), "List frames");
        var known = (names ?? []).Take(count).ToHashSet(StringComparer.Ordinal);
        foreach (string frame in frames) if (!known.Contains(frame)) throw new McpException($"unknown_object: Unknown frame '{frame}'.{NameSelection.Hint(frame, known)}");
    }
}
