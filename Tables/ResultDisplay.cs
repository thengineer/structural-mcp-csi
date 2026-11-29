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
        if (names == null || names.Length < count) throw new McpException($"{operation} returned an incomplete name list.");
        return names.Length == count ? names : names[..count];
    }

    public static ResultSelections ListSelections(cSapModel m) => new(CaseNames(m), ComboNames(m), GroupNames(m));

    // Display selections belong to the model, even for a read-only table query.
    // Restore each change in reverse order, including when a later setting or export fails.
    public static T WithSettings<T>(CsiSession session, ResultOptions options, Func<T> export)
    {
        session.RequireKnownIntegrity();
        var m = session.SapModel;
        var db = m.DatabaseTables;
        var restore = new Stack<Action>();
        return Cleanup.After(() =>
        {
            if (options.Groups != null)
            {
                if (options.Groups.Length == 0) throw new McpException("Supply at least one group or omit groups.");
                Validate(options.Groups.Where(g => !string.Equals(g,"All",StringComparison.OrdinalIgnoreCase)).ToArray(), GroupNames(m), "group");
            }
            if (options.Cases != null || options.Combos != null)
            {
                var cases = options.Cases ?? [];
                var combos = options.Combos ?? [];
                if (cases.Length > 0) Validate(cases, CaseNames(m), "case");
                if (combos.Length > 0) Validate(combos, ComboNames(m), "combination");
                Select(cases, db.GetLoadCasesSelectedForDisplay, db.SetLoadCasesSelectedForDisplay,
                    (ref int count, ref string[] names) => m.LoadCases.GetNameList(ref count, ref names), "cases", restore);
                Select(combos, db.GetLoadCombinationsSelectedForDisplay, db.SetLoadCombinationsSelectedForDisplay,
                    (ref int count, ref string[] names) => m.RespCombo.GetNameList(ref count, ref names), "combinations", restore);
            }
            if (options.Envelope.HasValue)
            {
                if (!Enum.IsDefined(options.Envelope.Value)) throw new McpException("Unknown envelope mode.");
                // Ask CSI for individual steps. A native Max row can discard the identity of
                // the governing time step before the component-wise min/max is computed.
                if (session.InstallationId.StartsWith("etabs-", StringComparison.Ordinal) || session.InstallationId.StartsWith("safe-", StringComparison.Ordinal))
                    SetBuildingSteps(db, restore);
                else SetGeneralSteps(db, restore);
            }
            return export();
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
                string detail = string.Join(", ", errors.Select(ex => ex.Message));
                session.MarkUncertain($"CSI display settings could not be restored: {detail}");
                throw new McpException(detail, new AggregateException(errors));
            }
        }, "CSI display settings could not be restored");
    }

    private static void Validate(string[] requested, string[] available, string kind)
    {
        foreach (string name in requested)
            if (string.IsNullOrWhiteSpace(name) || !available.Contains(name))
                throw new McpException($"Unknown {kind} '{name}'. Use its exact CSI name.");
    }

    private static void Select(string[] requested, GetSelection get, SetSelection set, GetSelection listDefined, string kind, Stack<Action> restore)
    {
        int count = 0;
        string[] old = [];
        int code = get(ref count, ref old);
        // ETABS returns 1 for the current selection when there are no combinations.
        // GetNameList still succeeds in this case, whereas RespCombo.Count can return -99.
        if (code == 1 && requested.Length == 0)
        {
            int defined = 0;
            string[] names = [];
            if (listDefined(ref defined, ref names) == 0 && defined == 0) return;
        }
        Check(code, $"Read selected {kind}");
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
