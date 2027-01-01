using CSiAPIv1;
using ModelContextProtocol;
using System.Text.Json.Serialization;

namespace CsiMcp;

[JsonConverter(typeof(JsonStringEnumConverter<ModelIntegrity>))]
public enum ModelIntegrity { Ready, Modified, NeedsApproval, Uncertain }

public sealed record SessionInfo(Guid SessionId, string ModelPath, string InstallationId, string Product, OpenMode Mode,
    int? ProcessId, ModelIntegrity Integrity = ModelIntegrity.Ready, string? IntegrityDetail = null, bool IsStale = false);
public sealed record ModelUnits(string Force, string Length, string Temperature);
/// <summary>What opening or creating a model returns: the session, and the units its values are in from now on.</summary>
public sealed record OpenedModel(Guid SessionId, ModelUnits Units);
public sealed record ModelInfo(Guid SessionId, string ModelPath, string InstallationId, string Product, string ProductVersion,
    OpenMode Mode, ModelUnits Units, bool IsLocked, AnalysisCaseStatus[] Cases, string[]? StoryNames,
    ModelIntegrity Integrity = ModelIntegrity.Ready, string? IntegrityDetail = null);
public sealed record UnlockResult(bool Changed, bool IsLocked);
/// <summary>ProgramExited is null when the server could not tell which process belonged to the session.</summary>
public sealed record CloseResult(bool Saved, int? ProcessId, bool? ProgramExited, string? Warning = null);

internal sealed class CsiSession(cOAPI application, Installation installation, string modelPath, OpenMode mode, int processId)
{
    private readonly cOAPI _application = application;
    private readonly Dictionary<string, EditSnapshot> _exports = new(StringComparer.OrdinalIgnoreCase);
    private bool _etabsTextBackupReported;
    public Guid Id { get; } = Guid.NewGuid();
    public string InstallationId => installation.Id;
    public string Product => installation.Product;
    public string ModelPath { get; private set; } = modelPath;
    public OpenMode Mode { get; private set; } = mode;
    public int ProcessId => processId;
    public cSapModel SapModel { get; private set; } = application.SapModel;
    public ModelIntegrity Integrity { get; private set; }
    public string? IntegrityDetail { get; private set; }
    internal Installation Installation => installation;
    private readonly DateTime? _processStarted = InstanceLimit.ProcessStartTime(processId);
    internal bool IsStale => ProcessId != 0 && InstanceLimit.HasExited(ProcessId, _processStarted);

    internal void InvalidateExports() => _exports.Clear();

    internal void Save()
    {
        RequireEditAccess();
        CheckModelPath();
        Check(SapModel.File.Save(ModelPath), $"Save {ModelPath}", "save_failed");
        CheckModelPath(allowEtabsTextBackup: true);
    }

    /// <summary>Sets the units the API's values are in and checks that the program took them.</summary>
    internal static void SetUnits(cSapModel model, eUnits units)
    {
        if (!Enum.IsDefined(units)) throw new McpException("invalid_input: Unknown CSI unit system.");
        Check(model.SetPresentUnits(units), "Set present units");
        if (model.GetPresentUnits() != units) throw new McpException("readback_mismatch: CSI did not retain requested present units.");
    }

    internal ModelUnits SetPresentUnits(eUnits units)
    {
        // Open differences are compared again in the units they were found in.
        RequireApproved();
        try { SetUnits(SapModel, units); }
        finally { InvalidateExports(); }
        return GetPresentUnits();
    }

    internal void SwitchModel(string path, OpenMode mode, bool saveChanges, ModelOpenPlan plan, eUnits units = eUnits.N_m_C)
    {
        CheckModelPath();
        if (saveChanges && Mode != OpenMode.ReadWrite) throw new McpException("read_only_session: Explicit save requires ReadWrite.");
        if (saveChanges) RequireSavable();
        // Switching away closes the model, which is the user's to do while it waits for their approval.
        if (Integrity == ModelIntegrity.NeedsApproval) RequireApproved();
        using var launch = new LaunchTrace($"{ToolCall.Current?.Tool} {InstallationId} '{ModelPath}' to '{path}' {mode}, session {Id}");
        launch.Step("check_version", "version_check_failed", "Read running CSI version", () =>
        {
            string versionText = ""; double versionNumber = 0;
            Check(SapModel.GetVersion(ref versionText, ref versionNumber), "Read running CSI version");
            if (!Version.TryParse(versionText, out var running) || running.Build < 0 || running.ToString(3) != plan.Target.ToString(3) ||
                (running.Revision >= 0 && plan.Target.Revision >= 0 && running != plan.Target))
                throw new McpException($"version_mismatch: Running CSI version '{versionText}' does not match the destination version {plan.Target}.");
        });
        if (saveChanges) launch.Step("save", "save_failed", $"Save {ModelPath}", () =>
        {
            Check(SapModel.File.Save(ModelPath), $"Save {ModelPath}");
            CheckModelPath(allowEtabsTextBackup: true);
        });
        try
        {
            // Restrict switching to same-version files. Prevent an implicit upgrade.
            launch.Step("open_file", "open_failed", $"Open '{path}' in existing CSI instance", () =>
            {
                using var input = File.OpenRead(path);
                plan.CheckHeader(ModelFileVersion.Read(input, path));
                Check(SapModel.File.OpenFile(path), $"Open '{path}' in existing CSI instance");
                SapModel = _application.SapModel;
            });
            ModelPath = path;
            Mode = mode;
            _etabsTextBackupReported = false;
            launch.Step("check_path", "model_path_mismatch", "Check the open model's path", () => CheckModelPath());
            SetUnits(SapModel, units);
            InvalidateExports();
            _lastAnalysis = null;
            Integrity = ModelIntegrity.Ready;
            IntegrityDetail = null;
            Open = null;
            _saveApproved = false;
        }
        catch (Exception ex)
        {
            MarkUncertain($"Model switch outcome could not be verified: {ToolErrors.WithoutCode(ex.Message)}");
            throw;
        }
    }

    internal void MarkModified(bool preserveAnalysis = false)
    {
        if (!preserveAnalysis) _lastAnalysis = null;
        if (Integrity == ModelIntegrity.Uncertain) return;
        // Coming from NeedsApproval, only a correction that settled every difference gets here.
        Open = null;
        IntegrityDetail = null;
        Integrity = ModelIntegrity.Modified;
    }

    internal void MarkUncertain(string detail)
    {
        if (!detail.StartsWith("Analysis outcome", StringComparison.Ordinal)) _lastAnalysis = null;
        IntegrityDetail = IntegrityDetail is null ? detail : Integrity == ModelIntegrity.NeedsApproval ? $"{detail} Before that: {IntegrityDetail}" : IntegrityDetail;
        Integrity = ModelIntegrity.Uncertain;
        Open = null;
        _saveQuestion = null;
        _saveApproved = false;
        _exports.Clear();
    }

    /// <summary>What CSI did differently and the user has not approved. Set only while <see cref="ModelIntegrity.NeedsApproval"/>.</summary>
    internal OpenDifferences? Open { get; private set; }
    private bool _saveApproved;
    private OpenDifferences? _saveQuestion;

    internal void AwaitApproval(OpenDifferences open)
    {
        _lastAnalysis = null;
        Open = open;
        Integrity = ModelIntegrity.NeedsApproval;
        IntegrityDetail = $"This model is waiting for the user's approval: {Product} did not accept values in {string.Join(", ", open.Tables.Select(t => $"'{t.Key}'"))}. See '{open.LogPath}'.";
    }

    /// <summary>What the user can approve: open differences, or saving a model whose state is unknown. Null when there is nothing.</summary>
    internal OpenDifferences? ToApprove() => Integrity switch
    {
        ModelIntegrity.NeedsApproval => Open,
        ModelIntegrity.Uncertain when Mode == OpenMode.ReadWrite && !_saveApproved => _saveQuestion ??= OpenDifferences.UnknownState(IntegrityDetail),
        _ => null
    };

    /// <summary>False if something else is open by now, which this approval does not cover.</summary>
    internal bool Approve(OpenDifferences approved, string how)
    {
        if (!ReferenceEquals(approved, ToApprove())) return false;
        if (Integrity == ModelIntegrity.Uncertain) return _saveApproved = true;
        Open = null;
        Integrity = ModelIntegrity.Modified;
        IntegrityDetail = null;
        if (approved.LogPath is { } log)
            Cleanup.TryReport(() => File.AppendAllText(log, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {how}:{Environment.NewLine}{approved.Details}{Environment.NewLine}"), "Could not log the approval");
        return true;
    }

    /// <summary>Refuses what has to wait for the user: everything but table edits, which stay open so that a solution can be finished first.</summary>
    internal void RequireApproved()
    {
        RequireKnownIntegrity();
        if (Integrity != ModelIntegrity.NeedsApproval) return;
        throw new McpException($"approval_required: {IntegrityDetail} Until then saving, analysis, design, closing and every edit other than a table edit are refused. " +
            "Fix the value through the tables (read_database ForEditing, then apply_database), or call approve_changes with one sentence on what you did: it asks the user.");
    }

    // Saving and reopening would otherwise turn an unapproved change into a clean model.
    private void RequireSavable()
    {
        if (Integrity == ModelIntegrity.Uncertain && !_saveApproved)
            throw new McpException($"approval_required: Not saved. {IntegrityDetail} Only the user can decide to save this state: call approve_changes, then save. saveChanges=false discards all unsaved changes; ask the user first.");
        if (Integrity == ModelIntegrity.NeedsApproval) RequireApproved();
    }

    internal void RequireKnownIntegrity()
    {
        if (Integrity == ModelIntegrity.Uncertain)
            throw new McpException($"needs_recovery: Session {Id} needs recovery: {IntegrityDetail} Inspect the model before further changes. Use show_model_for_recovery, then let the user decide: approve_changes to save this state, or close_model with saveChanges=false.");
    }

    internal static void Check(int code, string operation, string? errorCode = null)
    {
        if (code != 0) throw new McpException($"{(errorCode is null ? "" : errorCode + ": ")}{operation} failed (CSI return code {code}).");
    }

    public void CheckModelPath(bool allowEtabsTextBackup = false)
    {
        // A user can open a different model in a visible window between tool calls.
        string actual = SapModel.GetModelFilename(true);
        var same = StringComparer.OrdinalIgnoreCase;
        if (!string.IsNullOrWhiteSpace(actual) && same.Equals(Path.GetFullPath(actual), ModelPath))
        {
            _etabsTextBackupReported = false;
            return;
        }
        // ETABS 23 can report its text backup after the first save or slab design.
        // Check the native filename and directory as well before accepting this alias.
        if ((allowEtabsTextBackup || _etabsTextBackupReported) && InstallationId.StartsWith("etabs-", StringComparison.Ordinal) &&
            same.Equals(actual, Path.ChangeExtension(ModelPath, ".$et")) &&
            same.Equals(SapModel.GetModelFilename(false), Path.GetFileName(ModelPath)))
        {
            string directory = SapModel.GetModelFilepath();
            if (Path.IsPathFullyQualified(directory) && same.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)),
                Path.GetDirectoryName(ModelPath)))
            {
                _etabsTextBackupReported = true;
                return;
            }
        }
        throw new McpException($"model_path_mismatch: Session {Id} expected '{ModelPath}', but CSI reports '{actual}'.");
    }

    /// <param name="tables">A table edit, which stays possible while the model waits for the user's approval.</param>
    public void RequireEditAccess(bool tables = false)
    {
        if (Mode != OpenMode.ReadWrite) throw new McpException($"read_only_session: This operation requires ReadWrite. This session is {Mode}.");
        if (tables) RequireKnownIntegrity();
        else RequireApproved();
    }

    public void RememberExport(EditSnapshot snapshot) => _exports[snapshot.CsvPath] = snapshot;
    public void ForgetExport(string path) => _exports.Remove(path);

    public EditSnapshot GetEditSnapshot(string csvPath, string tableKey)
    {
        if (!_exports.TryGetValue(csvPath, out var snapshot) || snapshot.TableKey != tableKey)
            throw new McpException($"export_required: Export '{tableKey}' to this directory with ForEditing in this session first.");
        return snapshot;
    }

    private sealed record AnalysisAttempt(string Path, LogStamp? Before, bool BaselineKnown, int? Code, string[]? Requested, string? Error,
        AnalysisMessage[]? BeforeMessages);
    private AnalysisAttempt? _lastAnalysis;

    private (string[] Names, bool[] Flags) ReadRunFlags()
    {
        int count = 0; string[] names = []; bool[] flags = [];
        Check(SapModel.Analyze.GetRunCaseFlag(ref count, ref names, ref flags), "Read analysis run flags");
        if (count == 0) return ([], []);
        if (names == null || flags == null || names.Length < count || flags.Length < count)
            throw new McpException("csi_error: CSI returned incomplete analysis run flags.");
        return (names[..count], flags[..count]);
    }

    // Returns what could not be restored, or null. Tries every flag even after a failure.
    private string? RestoreRunFlags(List<(string Name, bool Run)> changed)
    {
        var failed = new List<string>();
        for (int i = changed.Count - 1; i >= 0; i--)
        {
            try { Check(SapModel.Analyze.SetRunCaseFlag(changed[i].Name, changed[i].Run, false), "Restore"); }
            catch (Exception ex) { failed.Add($"'{changed[i].Name}' to {(changed[i].Run ? "Run" : "Do Not Run")} ({ToolErrors.Text(ex)})"); }
        }
        return failed.Count == 0 ? null : $"Run flags could not be restored: {string.Join(", ", failed)}.";
    }

    /// <summary>
    /// Runs the cases the model has flagged, or only <paramref name="cases"/> (names or * patterns).
    /// A chosen subset is set through the model's run flags, which are put back after the run.
    /// </summary>
    public AnalysisRunResult RunAnalysis(string[]? cases = null)
    {
        if (Mode == OpenMode.ReadOnly) throw new McpException("read_only_session: ReadOnly sessions cannot run analysis.");
        RequireApproved();
        // An empty list means the same as none: run what the model has flagged.
        if (cases is { Length: 0 }) cases = null;
        string[]? chosen = null;
        var changed = new List<(string Name, bool Run)>();
        if (cases != null)
        {
            var (names, flags) = ReadRunFlags();
            chosen = NameSelection.Resolve(cases, names, "case");
            try
            {
                for (int i = 0; i < names.Length; i++)
                {
                    bool run = chosen.Contains(names[i]);
                    if (flags[i] == run) continue;
                    Check(SapModel.Analyze.SetRunCaseFlag(names[i], run, false), $"Set run flag of '{names[i]}'");
                    changed.Add((names[i], flags[i]));
                }
            }
            catch (Exception ex)
            {
                if (RestoreRunFlags(changed) is { } stuck) MarkUncertain($"{stuck} Nothing was run.");
                throw ToolErrors.Wrap("", ex, " No analysis was run.");
            }
        }
        // An opened native model already has a path. CSI may save in place as part of this run.
        // An unconditional File.Save here would also write models that need no pre-analysis save.
        string log = Path.ChangeExtension(ModelPath, ".LOG");
        LogStamp? before = null;
        bool baselineKnown = false;
        try { before = AnalysisLog.Stamp(log); baselineKnown = true; } catch (IOException) { } catch (UnauthorizedAccessException) { }
        string[]? requested = chosen;
        if (requested == null)
        {
            try
            {
                var (names, flags) = ReadRunFlags();
                requested = names.Where((_, i) => flags[i]).ToArray();
            }
            catch (Exception) { /* Return diagnostics even if CSI does not expose flags. */ }
        }
        int? code = null;
        string? error = null;
        AnalysisMessage[]? beforeMessages = null;
        try { beforeMessages = ReadAnalysisMessages(); } catch (Exception) { /* optional source */ }
        try { code = SapModel.Analyze.RunAnalysis(); }
        catch (Exception ex) { error = ex.Message; }
        // ETABS 23 and SAP2000 27 accept run flag changes on the locked model and keep its results.
        string? unrestored = RestoreRunFlags(changed);
        _lastAnalysis = new(log, before, baselineKnown, code, requested, error, beforeMessages);
        var result = RefreshAnalysis();
        if (unrestored == null) return result;
        MarkUncertain(unrestored);
        return result with { Detail = result.Detail == null ? unrestored : $"{result.Detail}; {unrestored}" };
    }

    public AnalysisRunResult RefreshAnalysis()
    {
        var attempt = _lastAnalysis ?? throw new McpException("no_results: No analysis has been run in this session.");
        var messages = new List<string>();
        if (attempt.Error != null) messages.Add(attempt.Error);
        AnalysisCaseStatus[] cases = [];
        bool statusKnown = false, fresh = false, complete = false;
        SolverDiagnostic[] diagnostics = [];
        AnalysisMessage[] analysisMessages = [];
        try { CheckModelPath(allowEtabsTextBackup: true); cases = ReadCaseStatus(); statusKnown = true; }
        catch (Exception ex) { messages.Add($"Case status unavailable: {ToolErrors.Text(ex)}"); }
        try
        {
            var after = AnalysisLog.Stamp(attempt.Path);
            fresh = attempt.BaselineKnown && after != null && (attempt.Before == null || after.Hash != attempt.Before.Hash);
            if (fresh)
            {
                var parsed = AnalysisLog.ReadFresh(attempt.Path, attempt.Before);
                complete = parsed.Complete;
                diagnostics = parsed.Diagnostics;
            }
            else messages.Add("No fresh solver log detected; previous logs are not used as evidence.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { messages.Add($"Solver log unavailable: {ToolErrors.Text(ex)}"); }
        if (attempt.BeforeMessages != null && statusKnown)
        {
            try { analysisMessages = ReadAnalysisMessages().Except(attempt.BeforeMessages).ToArray(); }
            catch (Exception ex) { messages.Add($"Analysis Messages table unavailable: {ToolErrors.Text(ex)}"); }
        }
        bool allFinished = statusKnown && attempt.Requested != null && attempt.Requested.All(name =>
            cases.Any(c => c.CaseName == name && c.Status == "Finished"));
        bool hasErrors = diagnostics.Any(d => d.Severity == "Error") || analysisMessages.Any(m =>
            m.Type.Contains("error", StringComparison.OrdinalIgnoreCase) || m.Type.Contains("fatal", StringComparison.OrdinalIgnoreCase));
        bool verified = statusKnown && (allFinished || (attempt.Code == 0 && attempt.Requested == null)) &&
            (attempt.Code == 0 || (complete && attempt.Requested is { Length: > 0 })) && !hasErrors;
        // A run that left cases unfinished is a known state, not an unknown one: this run's solver
        // log exists and CSI reports a status for every requested case. The model is as it was, so
        // the session stays usable. Solver errors are expected here and stay diagnostics.
        string[] unfinished = statusKnown && attempt.Requested != null
            ? attempt.Requested.Where(name => !cases.Any(c => c.CaseName == name && c.Status == "Finished")).ToArray() : [];
        bool incomplete = !verified && statusKnown && fresh && attempt.Error == null && unfinished.Length > 0 &&
            attempt.Requested!.All(name => cases.Any(c => c.CaseName == name));
        if (verified || incomplete)
        {
            if (Integrity == ModelIntegrity.Uncertain && IntegrityDetail?.StartsWith("Analysis outcome", StringComparison.Ordinal) == true)
            { Integrity = ModelIntegrity.Modified; IntegrityDetail = null; }
            else MarkModified(preserveAnalysis: true);
        }
        else MarkUncertain("Analysis outcome could not be verified. Inspect diagnostics and refresh_analysis before making further changes.");
        if (incomplete)
            messages.Add("Not finished: " + string.Join(", ", unfinished.Select(name => $"{name} ({cases.First(c => c.CaseName == name).Status})")) +
                ". Results exist for finished cases and for the steps an unfinished case completed.");
        string outcome = incomplete ? "Incomplete" : !verified ? "Unverified" : attempt.Code != 0 ? "CompletedWithApiError" :
            diagnostics.Length > 0 || analysisMessages.Length > 0 ? "CompletedWithDiagnostics" : "Completed";
        return new(attempt.Code, outcome, complete, fresh, attempt.Path, cases, diagnostics, messages.Count == 0 ? null : string.Join("; ", messages),
            analysisMessages, attempt.Requested, incomplete ? unfinished : null);
    }

    private AnalysisMessage[] ReadAnalysisMessages()
    {
        int version = 0, count = 0;
        string[] requested = [""], fields = [], values = [];
        Check(SapModel.DatabaseTables.GetTableForDisplayArray("Analysis Messages", ref requested, "", ref version, ref fields, ref count, ref values),
            "Read Analysis Messages table");
        if (count == 0) return [];
        int type = Array.IndexOf(fields, "Type"), message = Array.IndexOf(fields, "Message");
        if (type < 0 || message < 0 || values.Length != count * fields.Length) throw new McpException("csi_error: Unexpected Analysis Messages schema.");
        string? Value(int row, string name)
        {
            int col = Array.IndexOf(fields, name);
            return col < 0 ? null : values[row * fields.Length + col];
        }
        return Enumerable.Range(0, count).Select(row => new AnalysisMessage(Value(row, "Type") ?? "", Value(row, "Message") ?? "",
            Value(row, "LoadCase"), Value(row, "Operation"), Value(row, "ElmType"), Value(row, "ElmName"), Value(row, "SerialRun"),
            Value(row, "TagRun"), Value(row, "DateTime"))).ToArray();
    }

    internal AnalysisCaseStatus[] ReadCaseStatus()
    {
        int count = 0;
        string[] names = [];
        int[] statuses = [];
        Check(SapModel.Analyze.GetCaseStatus(ref count, ref names, ref statuses), "Read analysis status");
        var run = new Dictionary<string, bool>(StringComparer.Ordinal);
        try
        {
            var (flagged, flags) = ReadRunFlags();
            for (int i = 0; i < flagged.Length; i++) run[flagged[i]] = flags[i];
        }
        catch (Exception) { /* The status is still useful without run flags. */ }
        return Enumerable.Range(0, count).Select(i => new AnalysisCaseStatus(names[i], statuses[i] switch
        {
            1 => "Not run", 2 => "Could not start", 3 => "Not finished", 4 => "Finished", _ => $"Unknown ({statuses[i]})"
        }, run.TryGetValue(names[i], out bool flag) ? flag : null)).ToArray();
    }

    public ModelUnits GetPresentUnits() => ReadPresentUnits(SapModel, "Read present units");

    /// <summary>
    /// Reads force, length and temperature units. SAP2000 27 returns -100 from GetPresentUnits_2,
    /// so fall back to the combined unit system and translate its names to the separate enums'.
    /// </summary>
    internal static ModelUnits ReadPresentUnits(cSapModel model, string operation)
    {
        eForce force = default;
        eLength length = default;
        eTemperature temperature = default;
        int code = model.GetPresentUnits_2(ref force, ref length, ref temperature);
        if (code == 0) return new(force.ToString(), length.ToString(), temperature.ToString());
        if (SplitUnits(model.GetPresentUnits()) is { } units) return units;
        Check(code, operation);
        throw new McpException($"csi_error: {operation} failed.");
    }

    internal static ModelUnits? SplitUnits(eUnits units)
    {
        if (!Enum.IsDefined(units) || units.ToString().Split('_') is not [var force, var length, var temperature]) return null;
        // eUnits abbreviates differently from eForce ("tonf") and eLength ("inch").
        return new(force == "Ton" ? nameof(eForce.tonf) : force, length == "in" ? nameof(eLength.inch) : length, temperature);
    }

    public string[] GetStoryNames()
    {
        // GetStories includes the base level, which ETABS omits from Story.GetNameList.
        int count = 0;
        string[] names = [], similar = [];
        double[] elevations = [], heights = [], spliceHeights = [];
        bool[] masters = [], spliceAbove = [];
        Check(SapModel.Story.GetStories(ref count, ref names, ref elevations, ref heights, ref masters,
            ref similar, ref spliceAbove, ref spliceHeights), "Read ETABS story names");
        return names ?? [];
    }

    public ModelInfo GetInfo()
    {
        string version = "";
        double number = 0;
        Check(SapModel.GetVersion(ref version, ref number), "Read CSI product version");
        return new(Id, ModelPath, InstallationId, Product, version, Mode, GetPresentUnits(), SapModel.GetModelIsLocked(),
            ReadCaseStatus(), InstallationId.StartsWith("etabs-", StringComparison.Ordinal) ? GetStoryNames() : null,
            Integrity, IntegrityDetail);
    }

    public UnlockResult Unlock()
    {
        RequireEditAccess();
        if (!SapModel.GetModelIsLocked()) return new(false, false);
        bool locked;
        try
        {
            Check(SapModel.SetModelIsLocked(false), "Unlock model");
            locked = SapModel.GetModelIsLocked();
        }
        catch (Exception ex)
        {
            MarkUncertain($"Unlock outcome could not be verified: {ToolErrors.Text(ex)}");
            throw;
        }
        if (locked) throw new McpException("model_locked: CSI still reports a locked model after unlocking.");
        MarkModified();
        return new(true, false);
    }

    public string TakeScreenshot(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ProcessId == 0) throw new McpException("window_unavailable: CSI window ownership was ambiguous at launch. Reopen the session while no other instance is starting.");
        bool hidden = !_application.Visible();
        return Cleanup.After(() =>
            {
                if (hidden) Check(_application.Unhide(), "Show CSI window");
                return WindowCapture.SavePng(ProcessId, path, cancellationToken);
            },
            () => { if (hidden) Check(_application.Hide(), "Restore hidden CSI window"); }, "Could not restore CSI window visibility");
    }

    /// <summary>False when CSI does not say.</summary>
    internal bool IsHidden
    {
        get
        {
            try { return !_application.Visible(); }
            catch (Exception) { return false; }
        }
    }

    /// <param name="closedByUser">The user chose to close the model without saving when asked to approve.</param>
    public void Close(bool? saveChanges = null, bool closedByUser = false)
    {
        if (saveChanges == true && Mode != OpenMode.ReadWrite)
            throw new McpException("read_only_session: Explicit save requires a ReadWrite session.");
        // Closing without saving would drop what the user is asked about, so only they can do it.
        if (Integrity == ModelIntegrity.NeedsApproval && !closedByUser)
            throw new McpException($"approval_required: Not closed. {IntegrityDetail} Only the user can close this model: call approve_changes, which also offers them to close it without saving.");
        if (Integrity == ModelIntegrity.Uncertain && saveChanges is null && Mode == OpenMode.ReadWrite)
            throw new McpException($"needs_recovery: Automatic save blocked: {IntegrityDetail} Inspect the model and let the user decide between approve_changes with saveChanges true, and saveChanges false.");
        bool save = saveChanges ?? Mode == OpenMode.ReadWrite;
        if (save) RequireSavable();
        CheckModelPath();
        if (save)
        {
            Check(SapModel.File.Save(ModelPath), $"Save {ModelPath}", "save_failed");
        }
        Check(_application.ApplicationExit(false), "Close CSI");
    }
    public void ShowForRecovery() => Check(_application.Unhide(), "Show CSI for recovery");
}
