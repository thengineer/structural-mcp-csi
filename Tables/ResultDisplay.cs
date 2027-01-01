using System.Text.Json.Serialization;
using CSiAPIv1;
using ModelContextProtocol;
using static CsiMcp.CsiSession;

namespace CsiMcp;

[JsonConverter(typeof(JsonStringEnumConverter<ResultEnvelope>))]
public enum ResultEnvelope { None, ByCase, AcrossCases }

internal sealed record ResultOptions(string[]? Cases, string[]? Combos, string[]? Groups,
    ResultEnvelope? Envelope, string[]? ValueFields, string[]? LocationFields)
{
    public bool Active => Cases != null || Combos != null || Groups != null || Envelope != null || ValueFields != null || LocationFields != null;

    /// <summary>
    /// Reads an empty list as "not given", so a client that sends [] for an unused filter leaves
    /// the model's own selection alone. Cases and combinations count together: naming either one
    /// still deselects the other.
    /// </summary>
    public ResultOptions Normalized() => this with
    {
        Cases = Cases is { Length: > 0 } || Combos is { Length: > 0 } ? Cases : null,
        Combos = Cases is { Length: > 0 } || Combos is { Length: > 0 } ? Combos : null,
        Groups = Groups is { Length: > 0 } ? Groups : null
    };
}

internal static class ResultDisplay
{
    private delegate int GetSelection(ref int count, ref string[] names);
    private delegate int SetSelection(ref string[] names);

    private static string[] CaseNames(cSapModel m) => Names(
        (ref int n, ref string[] keys) => m.LoadCases.GetNameList(ref n, ref keys), "List load cases");
    private static string[] ComboNames(cSapModel m) => Names(m.RespCombo.GetNameList, "List load combinations");
    private static string[] GroupNames(cSapModel m)
    {
        var groups = Names(m.GroupDef.GetNameList, "List groups");
        // CSI accepts the built-in All selector even when GetNameList omits it.
        return groups.Contains("All", StringComparer.OrdinalIgnoreCase) ? groups : ["All", .. groups];
    }

    private static string[] Names(GetSelection get, string operation)
    {
        int count = 0;
        string[] names = [];
        Check(get(ref count, ref names), operation);
        if (count == 0) return [];
        if (names == null || names.Length < count) throw new McpException($"csi_error: {operation} returned an incomplete name list.");
        return names.Length == count ? names : names[..count];
    }

    public static ResultSelections ListSelections(cSapModel m) => new(CaseNames(m), ComboNames(m), GroupNames(m));

    // Display selections belong to the model, even for a read-only table query.
    // Restore each change in reverse order, including when a later setting or export fails.
    // The export receives the options with case and combination patterns resolved to model names.
    public static T WithSettings<T>(CsiSession session, ResultOptions options, Func<ResultOptions, T> export)
    {
        session.RequireKnownIntegrity();
        var m = session.SapModel;
        var db = m.DatabaseTables;
        var restore = new Stack<Action>();
        return Cleanup.After(() =>
        {
            if (options.Groups != null)
            {
                if (options.Groups.Length == 0) throw new McpException("invalid_input: Supply at least one group or omit groups.");
                Validate(options.Groups.Where(g => !string.Equals(g,"All",StringComparison.OrdinalIgnoreCase)).ToArray(), GroupNames(m), "group");
            }
            if (options.Cases != null || options.Combos != null)
            {
                var cases = options.Cases ?? [];
                var combos = options.Combos ?? [];
                if (cases.Length > 0) cases = NameSelection.Resolve(cases, CaseNames(m), "case");
                if (combos.Length > 0) combos = NameSelection.Resolve(combos, ComboNames(m), "combination");
                options = options with { Cases = cases, Combos = combos };
                RequireResults(session, cases, combos);
                Select(cases, db.GetLoadCasesSelectedForDisplay, db.SetLoadCasesSelectedForDisplay, "cases", restore);
                Select(combos, db.GetLoadCombinationsSelectedForDisplay, db.SetLoadCombinationsSelectedForDisplay, "combinations", restore);
            }
            if (options.Envelope.HasValue)
            {
                if (!Enum.IsDefined(options.Envelope.Value)) throw new McpException("invalid_input: Unknown envelope mode.");
                // Ask CSI for individual steps. A native Max row can discard the identity of
                // the governing time step before the component-wise min/max is computed.
                if (session.InstallationId.StartsWith("etabs-", StringComparison.Ordinal) || session.InstallationId.StartsWith("safe-", StringComparison.Ordinal))
                    SetBuildingSteps(db, restore);
                else SetGeneralSteps(db, restore);
            }
            return export(options);
        }, () =>
        {
            var errors = new List<Exception>();
            foreach (var reset in restore)
            {
                try { reset(); }
                catch (Exception ex) { errors.Add(ex); }
            }
            if (errors.Count > 0)
            {
                string detail = string.Join(", ", errors.Select(ToolErrors.Text));
                session.MarkUncertain($"CSI display settings could not be restored: {detail}");
                throw ToolErrors.Wrap("", new AggregateException(errors), errors.Count > 1 ? $" Also: {string.Join(", ", errors.Skip(1).Select(ToolErrors.Text))}" : "");
            }
        }, "CSI display settings could not be restored");
    }

    // An export of cases that never ran is empty or fails inside CSI with a bare return code.
    // Say why instead. A case that did not finish keeps the results of its completed steps.
    private static void RequireResults(CsiSession session, string[] cases, string[] combos)
    {
        if (cases.Length == 0 || combos.Length > 0) return;
        AnalysisCaseStatus[] statuses;
        try { statuses = session.ReadCaseStatus(); }
        catch (Exception) { return; /* CSI decides when the status is unavailable. */ }
        var idle = cases.Select(name => statuses.FirstOrDefault(s => s.CaseName == name))
            .Where(s => s?.Status is "Not run" or "Could not start").ToArray();
        if (idle.Length < cases.Length) return;
        throw new McpException("no_results: No results: " + string.Join(", ", idle.Select(s => $"'{s!.CaseName}' ({s.Status})")) +
            ". Run with run_analysis first.");
    }

    /// <summary>
    /// Why a Display export has no rows, or null when that is not known. CSI flags result tables as
    /// empty until an analysis finishes. Afterwards it no longer does, even if none of the cases
    /// selected for display has results, and then exports nothing.
    /// </summary>
    internal static string? EmptyReason(CsiSession session, TableField[] fields, bool flaggedEmpty, ResultOptions? options)
    {
        AnalysisCaseStatus[] statuses;
        try { statuses = session.ReadCaseStatus(); }
        catch (Exception) { return null; }
        // A case that did not finish keeps the results of its completed steps.
        var available = statuses.Where(s => s.Status is "Finished" or "Not finished").Select(s => s.CaseName).ToArray();
        var idle = statuses.Where(s => s.Status is "Not run" or "Could not start").Select(s => s.CaseName).ToArray();
        if (!fields.Any(f => f.FieldKey == "OutputCase"))
            return !flaggedEmpty ? null : "The model has no data of this kind." +
                (available.Length == 0 ? " Some tables fill only after an analysis, and no load case has results yet." : "");
        if (available.Length == 0) return "Not analyzed: no load case has results. Run run_analysis first.";
        if (flaggedEmpty)
            return "Analyzed, but there are no results of this kind. What they need may not be defined in the model" +
                (idle.Length > 0 ? $", or they may need a case that was not run: {Listed(idle)}." : ".");
        if (options?.Cases != null || options?.Combos != null) return null;
        try
        {
            var db = session.SapModel.DatabaseTables;
            // A combination can have results without any of its cases being selected.
            if (Selected(db.GetLoadCombinationsSelectedForDisplay).Length > 0) return null;
            return Selected(db.GetLoadCasesSelectedForDisplay).Intersect(available).Any() ? null :
                $"No case with results is selected for display. Pass cases to choose: {Listed(available)}.";
        }
        catch (Exception) { return null; }
    }

    private static string Listed(string[] names) =>
        string.Join(", ", names.Take(20).Select(n => $"'{n}'")) + (names.Length > 20 ? $" and {names.Length - 20} more" : "");

    private static string[] Selected(GetSelection get)
    {
        int count = 0;
        string[] names = [];
        int code = get(ref count, ref names);
        // ETABS 23 returns 1 when nothing is selected, sometimes with blank names.
        if (code != 1) Check(code, "Read display selection");
        return (names ?? []).Where(n => !string.IsNullOrWhiteSpace(n)).ToArray();
    }

    private static void Validate(string[] requested, string[] available, string kind)
    {
        foreach (string name in requested)
            if (string.IsNullOrWhiteSpace(name) || !available.Contains(name))
                throw new McpException($"unknown_group: Unknown {kind} '{name}'. Use its exact CSI name.{NameSelection.Hint(name, available)}");
    }

    private static void Select(string[] requested, GetSelection get, SetSelection set, string kind, Stack<Action> restore)
    {
        int count = 0;
        string[] old = [];
        int code = get(ref count, ref old);
        // ETABS 23 returns 1 and no names when nothing is selected for display, whether or not
        // any cases or combinations are defined. That is a state to restore, not a failure.
        if (code == 1 && count == 0)
        {
            if (requested.Length == 0) return;
        }
        else Check(code, $"Read selected {kind}");
        // The CSI setter uses a single blank string to deselect every item.
        string[] original = count > 0 ? old.Take(count).ToArray() : [""];
        restore.Push(() => Check(set(ref original), $"Restore selected {kind}"));
        string[] next = requested.Length == 0 ? [""] : requested.Distinct().ToArray();
        Check(set(ref next), $"Select {kind}");
    }

    private static void SetBuildingSteps(cDatabaseTables db, Stack<Action> restore)
    {
        bool userLocation = false, modes = false, buckling = false;
        double x = 0, y = 0, z = 0;
        int m1 = 0, m2 = 0, b1 = 0, b2 = 0, multi = 0, nonlinear = 0, modal = 0, direct = 0, combo = 0;
        Check(db.GetOutputOptionsForDisplay(ref userLocation, ref x, ref y, ref z, ref modes, ref m1, ref m2,
            ref buckling, ref b1, ref b2, ref multi, ref nonlinear, ref modal, ref direct, ref combo), "Read display step options");
        restore.Push(() => Check(db.SetOutputOptionsForDisplay(userLocation, x,y,z, modes,m1,m2, buckling,b1,b2,
            multi,nonlinear,modal,direct,combo), "Restore display step options"));
        Check(db.SetOutputOptionsForDisplay(userLocation, x,y,z, true,m1,m2, true,b1,b2, 2,2,2,2,2), "Select step-by-step display");
    }

    private static void SetGeneralSteps(cDatabaseTables db, Stack<Action> restore)
    {
        bool modes = false, buckling = false;
        double x = 0, y = 0, z = 0;
        int m1 = 0, m2 = 0, b1 = 0, b2 = 0, modal = 0, direct = 0, nonlinear = 0, multi = 0,
            steady = 0, phase = 0, psd = 0, combo = 0, bridge = 0;
        Check(db.GetTableOutputOptionsForDisplay(ref x, ref y, ref z, ref modes, ref m1, ref m2, ref buckling,
            ref b1, ref b2, ref modal, ref direct, ref nonlinear, ref multi, ref steady, ref phase, ref psd, ref combo,
            ref bridge), "Read display step options");
        restore.Push(() => Check(db.SetTableOutputOptionsForDisplay(x,y,z, modes,m1,m2, buckling,b1,b2, modal,direct,
            nonlinear,multi,steady,phase,psd,combo,bridge), "Restore display step options"));
        Check(db.SetTableOutputOptionsForDisplay(x,y,z, true,m1,m2, true,b1,b2, 2,2,2,2,steady,phase,psd,2,bridge),
            "Select step-by-step display");
    }
}
