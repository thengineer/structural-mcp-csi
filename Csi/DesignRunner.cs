using CSiAPIv1;
using ModelContextProtocol;

namespace CsiMcp;

public sealed record DesignOutcome(string Type, string Status, int? ReturnCode, string? Detail);

internal static class DesignRunner
{
    // The cross-product API exposes distinct entry points. Probe them independently:
    // a family can be unavailable in this product, or have no members in this model.
    public static DesignOutcome[] Run(CsiSession session, string[] types, string[]? stories = null, CancellationToken cancellationToken = default)
    {
        session.RequireEditAccess();
        cancellationToken.ThrowIfCancellationRequested();
        var m = session.SapModel;
        bool etabs = session.InstallationId.StartsWith("etabs-", StringComparison.Ordinal);
        int StartSlab()
        {
            if (!etabs) return m.DesignConcreteSlab.StartSlabDesign();
            // ETABS silently reuses the previous story scope. Set it explicitly before
            // each run and restore the user's selection while the same EDB is still open.
            string[] previous = SlabStoryDialog.Configure(session.ProcessId, stories);
            return Cleanup.After(m.DesignConcreteSlab.StartSlabDesign, () =>
            {
                session.CheckModelPath(allowEtabsTextBackup: true);
                SlabStoryDialog.Configure(session.ProcessId, previous);
            }, "Could not restore slab story selection");
        }
        var runners = new Dictionary<string, (Func<int> Start, Func<bool>? HasResults)>(StringComparer.OrdinalIgnoreCase)
        {
            ["steel"] = (() => m.DesignSteel.StartDesign(), () => m.DesignSteel.GetResultsAvailable()),
            ["concrete"] = (() => m.DesignConcrete.StartDesign(), () => m.DesignConcrete.GetResultsAvailable()),
            ["composite-beam"] = (() => m.DesignCompositeBeam.StartDesign(), () => m.DesignCompositeBeam.GetResultsAvailable()),
            ["composite-column"] = (() => m.DesignCompositeColumn.StartDesign(), () => m.DesignCompositeColumn.GetResultsAvailable()),
            ["concrete-shell"] = (() => m.DesignConcreteShell.StartDesign(), null),
            ["aluminum"] = (() => m.DesignAluminum.StartDesign(), () => m.DesignAluminum.GetResultsAvailable()),
            ["cold-formed"] = (() => m.DesignColdFormed.StartDesign(), () => m.DesignColdFormed.GetResultsAvailable()),
            ["concrete-slab"] = (StartSlab, null)
        };
        if (types.Length == 0 || types.Any(string.IsNullOrWhiteSpace)) throw new McpException("invalid_input: Supply a design family or all.");
        if (types.Any(t => t.Equals("all", StringComparison.OrdinalIgnoreCase)))
        {
            if (types.Length != 1) throw new McpException("invalid_input: Use all by itself.");
            // These product families exist in the shared API but expose no start method.
            // Include them in "all" so a caller can see which checks it did not run.
            types = session.InstallationId.Split('-')[0] switch
            {
                "etabs" => [.. runners.Keys, "shear-wall"],
                "csibridge" => [.. runners.Keys, "bridge"],
                _ => runners.Keys.ToArray()
            };
        }
        if (stories != null)
        {
            if (!etabs || !types.Contains("concrete-slab", StringComparer.OrdinalIgnoreCase))
                throw new McpException("invalid_input: stories applies to ETABS concrete-slab design. Include concrete-slab or all.");
            if (stories.Length == 0 || stories.Any(string.IsNullOrWhiteSpace) || stories.Distinct().Count() != stories.Length)
                throw new McpException("invalid_input: Supply a nonempty list of distinct story names, or omit stories to select all.");
            SlabStoryDialog.MatchStories(stories, session.GetStoryNames());
        }
        var outcomes = new List<DesignOutcome>();
        foreach (string type in types.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!runners.TryGetValue(type, out var design))
            {
                outcomes.Add(new(type, "Unavailable", null, "No start method for this family in CSiAPIv1."));
                continue;
            }
            if (session.Integrity == ModelIntegrity.Uncertain)
            {
                outcomes.Add(new(type, "Skipped", null, "A previous design needs recovery before further changes."));
                continue;
            }
            bool started = false;
            try
            {
                session.CheckModelPath();
                if (etabs && type.Equals("concrete-slab", StringComparison.OrdinalIgnoreCase) && !HasFloor(m.AreaObj))
                {
                    outcomes.Add(new(type, "NotApplicable", null, "The model has no floor area objects."));
                    continue;
                }
                cancellationToken.ThrowIfCancellationRequested();
                started = true;
                int code = design.Start();
                if (code == -99)
                    outcomes.Add(new(type, "Unavailable", code, "The active product does not implement this design entry point."));
                else if (code != 0)
                {
                    session.MarkUncertain($"{type} design failed (CSI return code {code}).");
                    outcomes.Add(new(type, "Failed", code, "CSI did not complete this design."));
                }
                else
                {
                    try { session.CheckModelPath(); }
                    catch (McpException ex)
                    {
                        session.MarkUncertain(ToolErrors.Text(ex));
                        outcomes.Add(new(type, "ModelChanged", code, ToolErrors.Text(ex)));
                        continue;
                    }
                    bool hasResults = design.HasResults?.Invoke() ?? true;
                    session.MarkModified();
                    outcomes.Add(!hasResults ? new(type, "NoResults", code, "CSI returned success but reports no design results.")
                        : design.HasResults == null ? new(type, "Started", code, "CSI accepted the request; no results-available query is exposed for this family.")
                            : new(type, "Completed", code, null));
                }
            }
            catch (OperationCanceledException) when (!started) { throw; }
            catch (Exception ex)
            {
                if (started) session.MarkUncertain($"{type} design outcome could not be verified: {ToolErrors.Text(ex)}");
                outcomes.Add(new(type, "UnavailableOrFailed", null, ToolErrors.Text(ex)));
            }
        }
        return outcomes.ToArray();
    }

    // Some ETABS versions enter the slab dialog on a frame-only model and can then exit.
    // Use the floor orientation assigned by CSI to determine whether the procedure applies.
    private static bool HasFloor(cAreaObj areas)
    {
        if (areas.Count() == 0) return false;
        int count = 0;
        string[] names = [];
        CsiSession.Check(areas.GetNameList(ref count, ref names), "List areas for slab design");
        foreach (string name in names.Take(count))
        {
            eAreaDesignOrientation orientation = default;
            CsiSession.Check(areas.GetDesignOrientation(name, ref orientation), $"Read design orientation of {name}");
            if (orientation == eAreaDesignOrientation.Floor) return true;
        }
        return false;
    }
}
