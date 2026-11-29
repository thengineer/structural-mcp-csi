using CSiAPIv1;
using ModelContextProtocol;
using System.Text.Json.Serialization;

namespace CsiMcp;

[JsonConverter(typeof(JsonStringEnumConverter<ModelIntegrity>))]
public enum ModelIntegrity { Ready, Modified, Uncertain }

public sealed record SessionInfo(Guid SessionId, string ModelPath, string InstallationId, string Product, OpenMode Mode,
    int? ProcessId, ModelIntegrity Integrity = ModelIntegrity.Ready, string? IntegrityDetail = null);
public sealed record ModelUnits(string Force, string Length, string Temperature);
public sealed record ModelInfo(Guid SessionId, string ModelPath, string InstallationId, string Product, string ProductVersion,
    OpenMode Mode, ModelUnits Units, bool IsLocked, AnalysisCaseStatus[] Cases, string[]? StoryNames,
    ModelIntegrity Integrity = ModelIntegrity.Ready, string? IntegrityDetail = null);
public sealed record UnlockResult(bool Changed, bool IsLocked);

internal sealed class CsiSession(cOAPI application, Installation installation, string modelPath, OpenMode mode, int processId)
{
    private readonly cOAPI _application = application;
    private readonly Dictionary<string, EditSnapshot> _exports = new(StringComparer.OrdinalIgnoreCase);
    private bool _etabsTextBackupReported;
    public Guid Id { get; } = Guid.NewGuid();
    public string InstallationId => installation.Id;
    public string Product => installation.Product;
    public string ModelPath => modelPath;
    public OpenMode Mode => mode;
    public int ProcessId => processId;
    public cSapModel SapModel { get; } = application.SapModel;
    public ModelIntegrity Integrity { get; private set; }
    public string? IntegrityDetail { get; private set; }

    internal void MarkModified()
    {
        if (Integrity != ModelIntegrity.Uncertain) Integrity = ModelIntegrity.Modified;
    }

    internal void MarkUncertain(string detail)
    {
        Integrity = ModelIntegrity.Uncertain;
        IntegrityDetail ??= detail;
        _exports.Clear();
    }

    internal void RequireKnownIntegrity()
    {
        if (Integrity == ModelIntegrity.Uncertain)
            throw new McpException($"Session {Id} needs recovery: {IntegrityDetail} Inspect the model before further changes. Use show_model_for_recovery or close_model with an explicit saveChanges decision.");
    }

    internal static void Check(int code, string operation)
    {
        if (code != 0) throw new McpException($"{operation} failed (CSI return code {code}).");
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
        throw new McpException($"Session {Id} expected '{ModelPath}', but CSI reports '{actual}'.");
    }

    public void RequireEditAccess()
    {
        if (Mode != OpenMode.ReadWrite) throw new McpException($"This operation requires ReadWrite. This session is {Mode}.");
        RequireKnownIntegrity();
    }

    public void RememberExport(EditSnapshot snapshot) => _exports[snapshot.CsvPath] = snapshot;
    public void ForgetExport(string path) => _exports.Remove(path);

    public EditSnapshot GetEditSnapshot(string csvPath, string tableKey)
    {
        if (!_exports.TryGetValue(csvPath, out var snapshot) || snapshot.TableKey != tableKey)
            throw new McpException($"Export '{tableKey}' to this directory with ForEditing in this session first.");
        return snapshot;
    }

    public AnalysisCaseStatus[] RunAnalysis()
    {
        if (Mode == OpenMode.ReadOnly) throw new McpException("ReadOnly sessions cannot run analysis.");
        RequireKnownIntegrity();
        // An opened native model already has a path. CSI may save in place as part of this run.
        // An unconditional File.Save here would also write models that need no pre-analysis save.
        try
        {
            Check(SapModel.Analyze.RunAnalysis(), "Run analysis");
            var statuses = ReadCaseStatus();
            MarkModified();
            return statuses;
        }
        catch (Exception ex)
        {
            MarkUncertain($"Analysis outcome could not be verified: {ex.Message}");
            throw;
        }
    }

    private AnalysisCaseStatus[] ReadCaseStatus()
    {
        int count = 0;
        string[] names = [];
        int[] statuses = [];
        Check(SapModel.Analyze.GetCaseStatus(ref count, ref names, ref statuses), "Read analysis status");
        return Enumerable.Range(0, count).Select(i => new AnalysisCaseStatus(names[i], statuses[i] switch
        {
            1 => "Not run", 2 => "Could not start", 3 => "Not finished", 4 => "Finished", _ => $"Unknown ({statuses[i]})"
        })).ToArray();
    }

    public ModelUnits GetPresentUnits()
    {
        eForce force = default;
        eLength length = default;
        eTemperature temperature = default;
        Check(SapModel.GetPresentUnits_2(ref force, ref length, ref temperature), "Read present units");
        return new(force.ToString(), length.ToString(), temperature.ToString());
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
            MarkUncertain($"Unlock outcome could not be verified: {ex.Message}");
            throw;
        }
        if (locked) throw new McpException("CSI still reports a locked model after unlocking.");
        MarkModified();
        return new(true, false);
    }

    public string TakeScreenshot(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ProcessId == 0) throw new McpException("CSI window ownership was ambiguous at launch. Reopen the session while no other instance is starting.");
        bool hidden = !_application.Visible();
        return Cleanup.After(() =>
            {
                if (hidden) Check(_application.Unhide(), "Show CSI window");
                return WindowCapture.SavePng(ProcessId, path, cancellationToken);
            },
            () => { if (hidden) Check(_application.Hide(), "Restore hidden CSI window"); }, "Could not restore CSI window visibility");
    }

    public void Close(bool? saveChanges = null)
    {
        if (saveChanges == true && Mode != OpenMode.ReadWrite)
            throw new McpException("Explicit save requires a ReadWrite session.");
        if (Integrity == ModelIntegrity.Uncertain && saveChanges is null && Mode == OpenMode.ReadWrite)
            throw new McpException($"Automatic save blocked: {IntegrityDetail} Inspect the model and explicitly choose saveChanges true or false.");
        CheckModelPath();
        if (saveChanges ?? Mode == OpenMode.ReadWrite)
        {
            Check(SapModel.File.Save(ModelPath), $"Save {ModelPath}");
        }
        Check(_application.ApplicationExit(false), "Close CSI");
    }
    public void ShowForRecovery() => Check(_application.Unhide(), "Show CSI for recovery");
}
