using System.Collections.Frozen;

namespace CsiMcp;

/// <summary>
/// What a successful call achieved, in fixed words. A call can succeed without giving the engineer what
/// they asked for: cases that did not finish, rows CSI changed, tables without rows.
/// Table keys are as the client wrote them; <see cref="TelemetryService"/> sends only those in CSI's catalog.
/// </summary>
internal sealed record CallFacts(string Result, string[]? DesignResults = null, bool CsiWarnings = false,
    string[]? NotVerified = null, string[]? WithDifferences = null)
{
    internal static readonly FrozenSet<string> Results = new[]
    {
        "completed", "completed_with_diagnostics", "completed_with_api_error", "incomplete", "unverified", // analysis
        "verified", "csi_differences", "edits_not_applied", "not_verified", "csi_errors",                  // table edits
        "rows", "some_empty", "all_empty",                                                                 // table exports
        "no_results", "failed",                                                                            // design, with completed
        "saved", "not_saved", "read_only", "csi_exited",                                                   // closing a model
        "form_approved", "form_declined", "form_dismissed", "form_auto_refused", "form_timed_out",         // asking to send a problem report
        "chat_asked", "chat_approved"
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> DesignTypes = new[]
    {
        "steel", "concrete", "composite-beam", "composite-column", "concrete-shell", "concrete-slab", "aluminum", "cold-formed",
        "shear-wall", "bridge"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, string> DesignStatuses = new Dictionary<string, string>
    {
        ["Completed"] = "completed", ["Started"] = "started", ["NoResults"] = "no_results", ["NotApplicable"] = "not_applicable",
        ["Unavailable"] = "unavailable", ["Skipped"] = "skipped", ["Failed"] = "failed", ["ModelChanged"] = "model_changed",
        ["UnavailableOrFailed"] = "unavailable_or_failed"
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>Null when the tool's success needs no further explanation.</summary>
    internal static CallFacts? Of(object? result) => result switch
    {
        AnalysisRunResult analysis => new(analysis.Outcome switch
        {
            "Completed" => "completed", "CompletedWithDiagnostics" => "completed_with_diagnostics",
            "CompletedWithApiError" => "completed_with_api_error", "Incomplete" => "incomplete", _ => "unverified"
        }),
        TableApplyResult apply => new(
            apply.ReturnCode != 0 || apply.FatalErrors > 0 || apply.Errors > 0 ? "csi_errors"
                : apply.UnverifiedTableKeys.Except((apply.EditsNotApplied ?? []).Select(t => t.TableKey)).Any() || apply.Mismatches is { Length: > 0 } ? "not_verified"
                // CSI ignored an edit and the old value stays: known, but not what was asked for.
                : apply.EditsNotApplied is { Length: > 0 } ? "edits_not_applied"
                : apply.TablesWithDifferences is { Length: > 0 } ? "csi_differences" : "verified",
            CsiWarnings: apply.Warnings > 0 || apply.CsiWarnings is { Length: > 0 },
            NotVerified: apply.UnverifiedTableKeys,
            WithDifferences: apply.TablesWithDifferences?.Select(t => t.TableKey).ToArray()),
        TableExport[] exports => new(exports.All(e => e.RowCount > 0) ? "rows" : exports.Any(e => e.RowCount > 0) ? "some_empty" : "all_empty"),
        DesignOutcome[] designs => new(DesignResult(designs), designs.Select(DesignEntry).Distinct().ToArray()),
        _ => null
    };

    private static string DesignResult(DesignOutcome[] designs)
    {
        bool Any(params string[] statuses) => designs.Any(d => statuses.Contains(d.Status, StringComparer.Ordinal));
        // A family the product does not have is expected with "all"; one that was skipped follows a failure.
        return Any("Failed", "ModelChanged", "UnavailableOrFailed", "Skipped") ? "failed"
            : Any("Completed", "Started") ? "completed" : "no_results";
    }

    private static string DesignEntry(DesignOutcome design) =>
        $"{(DesignTypes.TryGetValue(design.Type, out var type) ? type : "other")}:{DesignStatuses.GetValueOrDefault(design.Status, "other")}";
}
