using System.Diagnostics;
using System.Globalization;
using CSiAPIv1;
using ModelContextProtocol;

namespace CsiMcp;

public sealed class CsiSessions : IDisposable
{
    private readonly StaDispatcher _sta = new();
    private readonly Dictionary<Guid, CsiSession> _sessions = [];

    public Task<OpenedModel> OpenAsync(string? installationId, string modelPath, OpenMode mode, bool visible, eUnits units = eUnits.N_m_C) =>
        OpenAsync(installationId, modelPath, mode, visible, units, null, default);

    internal async Task<OpenedModel> OpenAsync(string? installationId, string modelPath, OpenMode mode, bool visible, eUnits units,
        Func<ModelOpenPlan, CancellationToken, Task<string>>? confirmUpgrade, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string source = ToolPath.Absolute(modelPath, "model file");
        var header = ModelFileVersion.Read(source);
        var installed = Installation.Discover().Where(i => File.Exists(i.Executable)).ToArray();
        var plan = ModelOpenPlan.Prepare(source, header, installationId, mode, installed);
        ToolCall.Uses(plan.Installation);
        // Wait for the human outside the STA so other sessions can still do work.
        string path = source;
        if (plan.IsUpgrade)
            path = confirmUpgrade is null ? throw new McpException($"upgrade_required: {source} ({header.SavedWithVersion} to {plan.Target}).")
                : await confirmUpgrade(plan, cancellationToken).ConfigureAwait(false);
        return await _sta.InvokeAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            plan.CheckHeader(ModelFileVersion.Read(source));
            var installation = Installation.Resolve(plan.Installation.Id);
            if (installation != plan.Installation)
                throw new McpException("version_mismatch: The selected CSI installation changed since inspection. Retry open_model.");
            bool copy = !StringComparer.OrdinalIgnoreCase.Equals(source, path);
            if (plan.IsUpgrade && !copy && mode != OpenMode.ReadWrite)
                throw new McpException("read_only_session: Only ReadWrite can upgrade the source model.");
            var writer = _sessions.Values.FirstOrDefault(s => !s.IsStale && s.Mode != OpenMode.ReadOnly &&
                StringComparer.OrdinalIgnoreCase.Equals(path, s.ModelPath));
            if (mode != OpenMode.ReadOnly && writer != null)
                throw new McpException($"model_in_use: '{path}' already has a save-capable session ({writer.Id}).");

            return Launch(installation, path, mode, visible, (application, launch) =>
            {
                // Check the running API before it sees the file. A launcher that
                // actually starts a different release must never convert the model.
                Start(application, launch, installation, units, visible);
                var model = launch.Step("check_version", "version_check_failed", "Read running CSI version", () =>
                {
                    var running = application.SapModel;
                    string versionText = "";
                    double versionNumber = 0;
                    CsiSession.Check(running.GetVersion(ref versionText, ref versionNumber), "Read running CSI version");
                    if (!Version.TryParse(versionText, out var version) || version.Build < 0 ||
                        version.ToString(3) != plan.Target.ToString(3) ||
                        (version.Revision >= 0 && installation.ExecutableVersion!.Revision >= 0 && version != installation.ExecutableVersion))
                        throw new McpException($"version_mismatch: Running CSI reports '{versionText}', expected {installation.ExecutableVersion}. Open cancelled.");
                    return running;
                });
                cancellationToken.ThrowIfCancellationRequested();
                if (copy) launch.Step("copy", "copy_failed", $"Copy the model to '{path}' for the upgrade", () => plan.CopyForUpgrade(path));
                // Keep the verified file stable until CSI has read it. Release this
                // handle before any authorized save so CSI can replace the native file.
                launch.Step("open_file", "open_failed", $"Open '{path}'", () =>
                {
                    using var input = File.OpenRead(path);
                    plan.CheckHeader(ModelFileVersion.Read(input, path));
                    CsiSession.Check(model.File.OpenFile(path), $"Open '{path}'");
                });
                if (plan.IsUpgrade) launch.Step("upgrade_save", "upgrade_save_failed", $"Save upgraded model '{path}'", () =>
                {
                    // Consent authorizes this first save on the chosen path, even for a read-only copy.
                    string active = model.GetModelFilename(true);
                    if (!Path.IsPathFullyQualified(active) || !StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(active), path))
                        throw new McpException($"model_path_mismatch: Expected '{path}' before upgrading, but CSI reports '{active}'.");
                    CsiSession.Check(model.File.Save(path), $"Save upgraded model '{path}'");
                    var saved = ModelFileVersion.Read(path);
                    var expected = installation.ExecutableVersion!;
                    if (saved.Product != header.Product || saved.SavedWithVersion.ToString(3) != expected.ToString(3) ||
                        (saved.SavedWithVersion.Revision >= 0 && saved.SavedWithVersion != expected))
                        throw new McpException($"upgrade_save_failed: CSI saved '{path}' with {saved.SavedWithVersion}; expected {expected}.");
                });
                // SAP2000 opens a model in the units it was saved with, whatever the program was started with; ETABS keeps the start units.
                CsiSession.SetUnits(model, units);
            }, justSaved: plan.IsUpgrade);
        }, cancellationToken);
    }

    public Task<OpenedModel> CreateAsync(string installationId, string modelPath, ModelTemplate template, eUnits units, bool visible,
        CancellationToken cancellationToken = default) =>
        _sta.InvokeAsync(() =>
        {
            var installation = Installation.Resolve(installationId);
            if (!Enum.IsDefined(units)) throw new McpException("invalid_input: Unknown CSI unit system.");
            if (template is null) throw new McpException("invalid_input: Supply a template with a type.");
            template.CheckProduct(installation.Product);
            string path = ToolPath.Absolute(modelPath, "new model file");
            if (!Path.GetExtension(path).Equals(installation.Extension, StringComparison.OrdinalIgnoreCase))
                throw new McpException($"invalid_path: Expected a {installation.Extension} model path for {installation.Id}.");
            if (Path.Exists(path) || _sessions.Values.Any(s => !s.IsStale && StringComparer.OrdinalIgnoreCase.Equals(s.ModelPath, path)))
                throw new McpException($"destination_unavailable: The destination already exists or is open: '{path}'.");
            if (!Directory.Exists(Path.GetDirectoryName(path))) throw new McpException($"directory_not_found: The destination directory must exist: '{path}'.");

            return Launch(installation, path, OpenMode.ReadWrite, visible, (application, launch) =>
            {
                Start(application, launch, installation, units, visible);
                cancellationToken.ThrowIfCancellationRequested();
                // InitializeNewModel clears the current model. Always use the handle from our new launch.
                var model = launch.Step("initialize", "initialize_failed", "Initialize model", () =>
                {
                    var created = application.SapModel;
                    CsiSession.Check(created.InitializeNewModel(units), "Initialize model");
                    return created;
                });
                string kind = $"Create {template.GetType().Name}";
                launch.Step("template", "template_failed", kind, () => CsiSession.Check(template.Create(model.File), kind));
                cancellationToken.ThrowIfCancellationRequested();
                launch.Step("save", "save_failed", $"Save new model to '{path}'", () => SaveNew(model.File, path));
            }, justSaved: true);
        }, cancellationToken);

    internal static void SaveNew(cFile file, string path)
    {
        // CSI Save has no exclusive-create option. Claim the final filename atomically before
        // handing it to CSI so two MCP processes cannot overwrite each other's first save.
        using (new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        var output = new FileInfo(path);
        try
        {
            CsiSession.Check(file.Save(path), $"Save new model to '{path}'", "save_failed");
            if (output.Length == 0) throw new McpException($"save_failed: CSI left the new model empty: '{path}'.");
        }
        catch
        {
            // Remove our empty reservation. Keep any nonempty CSI output available for recovery.
            Cleanup.TryReport(() =>
            {
                output.Refresh();
                if (output.Exists && output.Length == 0) output.Delete();
            }, $"Could not clean up failed model save '{path}'");
            throw;
        }
    }

    internal static void Start(cOAPI application, LaunchTrace launch, Installation installation, eUnits units, bool visible) =>
        launch.Step("start", "start_failed", $"Start {installation.Id}", () =>
            CsiSession.Check(application.ApplicationStart(units, visible, ""), $"Start {installation.Id}"));

    private OpenedModel Launch(Installation installation, string path, OpenMode mode, bool visible, Action<cOAPI, LaunchTrace> loadModel, bool justSaved = false) =>
        InstanceLimit.Launch(installation, () =>
        {
            using var launch = new LaunchTrace($"{ToolCall.Current?.Tool} {installation.Id} {installation.ExecutableVersion} '{path}' " +
                $"{mode}, {(visible ? "visible" : "hidden")}, running CSI programs: {InstanceLimit.Running()}");
            return LaunchCore(installation, path, mode, loadModel, justSaved, launch, static executable =>
            {
                cHelper helper = new Helper();
                return helper.CreateObject(executable);
            });
        });

    internal OpenedModel LaunchCore(Installation installation, string path, OpenMode mode, Action<cOAPI, LaunchTrace> loadModel, bool justSaved,
        LaunchTrace launch, Func<string, cOAPI?> create)
    {
        // Use our own API handle. The globally active object can belong to another engineer.
        var priorPids = ProductPids(installation.Product);
        cOAPI? application = null;
        Process? process = null;
        try
        {
            if (!File.Exists(installation.Executable))
                throw new McpException($"executable_missing: {installation.Product} was not found at '{installation.Executable}'. Repair the installation, or use list_installations to choose another.");
            application = launch.Step("create_application", "launch_failed", $"Launch {installation.Executable}", () => create(installation.Executable)
                ?? throw new McpException($"launch_failed: CSI could not launch {installation.Executable}."));
            // Snapshot before loading. Ambiguous PIDs disable screenshots and dialog automation.
            var launched = ProductPids(installation.Product).Except(priorPids).ToArray();
            if (launched.Length == 1) process = Track(launched[0]);
            launch.Note($"process {(launched.Length == 1 ? launched[0].ToString(CultureInfo.InvariantCulture) : "not identified")}");
            loadModel(application, launch);
            if (launched.Length == 0) launched = ProductPids(installation.Product).Except(priorPids).ToArray();
            var session = new CsiSession(application, installation, path, mode, launched.Length == 1 ? launched[0] : 0);
            launch.Step("check_path", "model_path_mismatch", "Check the open model's path", () => session.CheckModelPath(allowEtabsTextBackup: justSaved));
            // Read before the session is handed out: a model whose units cannot be read is of no use to a client.
            var units = session.GetPresentUnits();
            launch.Note($"ready, session {session.Id}, {units.Force} {units.Length} {units.Temperature}");
            _sessions.Add(session.Id, session);
            return new(session.Id, units);
        }
        catch (Exception failure)
        {
            int? exitCode = null;
            bool exited = process is not null && HasExited(process, out exitCode);
            Cleanup.TryReport(() =>
            {
                if (application != null) CsiSession.Check(application.ApplicationExit(false), "Close failed session");
            }, "Could not close failed session");
            if (failure is OperationCanceledException) throw;
            var remaining = ProductPids(installation.Product).Except(priorPids).ToArray();
            string recovery = remaining.Length == 0 ? "" : $" Possible residual {installation.Product} processes: {string.Join(", ", remaining)}. Inspect and close only the failed instance; running processes still count toward the limit of programs per product version.";
            string code = ToolErrors.Code(failure), reason = ToolErrors.Text(failure);
            if (exited)
            {
                code = "process_exited";
                reason += $" The {installation.Product} process ended by itself during step '{launch.LastStep}'{(exitCode is { } value ? $" (exit code {value})" : "")}.";
            }
            if (code is "launch_failed" or "start_failed" or "process_exited")
                reason += $" Start {installation.Product} by hand to see whether it shows a license message or another dialog.";
            launch.Note($"gave up: {code}{(exited ? $", exit code {exitCode}" : "")}, residual processes: {(remaining.Length == 0 ? "none" : string.Join(", ", remaining))}");
            throw new McpException($"{code}: {installation.Id} '{path}': {reason}{recovery}", failure);
        }
        finally { process?.Dispose(); }
    }

    private static Process? Track(int pid)
    {
        Process? process = null;
        try
        {
            process = Process.GetProcessById(pid);
            // Windows gives the exit code only to a handle opened while the process runs.
            _ = process.SafeHandle;
            return process;
        }
        catch (System.ComponentModel.Win32Exception) { return process; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { process?.Dispose(); return null; }
    }

    private static bool HasExited(Process process, out int? exitCode)
    {
        exitCode = null;
        try
        {
            if (!process.HasExited) return false;
            try { exitCode = process.ExitCode; } catch (InvalidOperationException) { /* Windows did not keep it. */ }
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return false; }
    }

    private static HashSet<int> ProductPids(string name)
    {
        var pids = new HashSet<int>();
        foreach (var process in Process.GetProcessesByName(name))
        {
            using (process) pids.Add(process.Id);
        }
        return pids;
    }

    private CsiSession Get(Guid id) => _sessions.TryGetValue(id, out var session)
        ? Used(session) : throw new McpException($"unknown_session: Unknown or closed session {id}. Use list_sessions.");

    private static CsiSession Used(CsiSession session)
    {
        ToolCall.Uses(session.Installation);
        return session;
    }

    private CsiSession GetLive(Guid id)
    {
        var session = Get(id);
        if (session.IsStale) throw new McpException($"session_exited: CSI process for session {id} has exited. Close the stale session and reopen the model; unsaved edits may be lost.");
        return session;
    }

    internal Task<OpenedModel> SwitchAsync(Guid sessionId, string modelPath, OpenMode mode, bool saveChanges, eUnits units, CancellationToken cancellationToken) =>
        _sta.InvokeAsync(() =>
        {
            var session = GetLive(sessionId);
            string path = ToolPath.Absolute(modelPath, "model file");
            var plan = ModelOpenPlan.Prepare(path, ModelFileVersion.Read(path), session.InstallationId, mode, [session.Installation]);
            if (plan.IsUpgrade) throw new McpException("version_mismatch: Switching requires a matching model version. Use open_model for an authorized upgrade.");
            if (_sessions.Values.Any(s => s.Id != sessionId && !s.IsStale && mode != OpenMode.ReadOnly &&
                s.Mode != OpenMode.ReadOnly && StringComparer.OrdinalIgnoreCase.Equals(s.ModelPath, path)))
                throw new McpException("model_in_use: The destination already has a save-capable session.");
            var before = session.Mode;
            try { session.SwitchModel(path, mode, saveChanges, plan, units); }
            finally { RecordState(session); }
            RecordClosed(before, saveChanges);
            return new OpenedModel(sessionId, session.GetPresentUnits());
        }, cancellationToken);

    // The registry identifies the model this server opened without attaching to an active desktop window.
    public Task<SessionInfo[]> ListAsync(CancellationToken cancellationToken = default) => _sta.InvokeAsync(() =>
        _sessions.Values.Select(s =>
        {
            bool stale = s.IsStale;
            return new SessionInfo(s.Id, s.ModelPath, s.InstallationId, s.Product, s.Mode,
                s.ProcessId == 0 ? null : s.ProcessId, stale ? ModelIntegrity.Uncertain : s.Integrity,
                stale ? "CSI process exited; close stale session and reopen the model." : s.IntegrityDetail, stale);
        }).ToArray(), cancellationToken);

    internal Task<T> InvokeAsync<T>(Guid sessionId, Func<CsiSession, T> action, CancellationToken cancellationToken = default) => _sta.InvokeAsync(() =>
    {
        var session = GetLive(sessionId);
        session.CheckModelPath();
        cancellationToken.ThrowIfCancellationRequested();
        return Recorded(session, action);
    }, cancellationToken);

    /// <summary>What the user can approve in this session, or null.</summary>
    internal Task<OpenDifferences?> ToApproveAsync(Guid sessionId, CancellationToken cancellationToken) => _sta.InvokeAsync(() =>
    {
        var session = GetLive(sessionId);
        RecordState(session);
        return session.ToApprove();
    }, cancellationToken);

    internal Task<bool> ApproveAsync(Guid sessionId, OpenDifferences approved, string how) => _sta.InvokeAsync(() =>
    {
        var session = GetLive(sessionId);
        session.CheckModelPath();
        try { return session.Approve(approved, how); }
        finally { RecordState(session); }
    }, CancellationToken.None);

    internal Task<AnalysisRunResult> RefreshAnalysisAsync(Guid sessionId, CancellationToken cancellationToken) =>
        _sta.InvokeAsync(() => Recorded(GetLive(sessionId), session => session.RefreshAnalysis()), cancellationToken);

    /// <summary>Notes for telemetry what the action achieved and the state it left the model in.</summary>
    internal static T Recorded<T>(CsiSession session, Func<CsiSession, T> action)
    {
        try
        {
            T result = action(session);
            if (ToolCall.Current is { } call) call.Facts = CallFacts.Of(result);
            return result;
        }
        finally { RecordState(session); }
    }

    private static void RecordState(CsiSession session)
    {
        if (ToolCall.Current is { } call) call.ModelState = session.IsStale ? ModelIntegrity.Uncertain : session.Integrity;
    }

    private static void RecordClosed(OpenMode mode, bool saved)
    {
        if (ToolCall.Current is { } call) call.Facts = new(saved ? "saved" : mode == OpenMode.ReadWrite ? "not_saved" : "read_only");
    }

    /// <summary>How long close_model waits for the program to end. A normal exit takes 1 to 2 seconds.</summary>
    internal static readonly TimeSpan ExitWait = TimeSpan.FromSeconds(15);

    public Task<CloseResult> CloseAsync(Guid sessionId, bool? saveChanges = null, CancellationToken cancellationToken = default) =>
        CloseAsync(sessionId, saveChanges, null, cancellationToken);

    /// <param name="askedAbout">What the user was asked to approve when they chose to close the model without saving.</param>
    internal async Task<CloseResult> CloseAsync(Guid sessionId, bool? saveChanges, OpenDifferences? askedAbout, CancellationToken cancellationToken)
    {
        var (session, saved, alreadyExited) = await _sta.InvokeAsync(() =>
        {
            var session = Get(sessionId);
            bool stale = session.IsStale, saved = false;
            if (!stale)
            {
                saved = saveChanges ?? session.Mode == OpenMode.ReadWrite;
                try { session.Close(saveChanges, closedByUser: askedAbout is not null && ReferenceEquals(askedAbout, session.ToApprove())); }
                catch { RecordState(session); throw; }
                RecordClosed(session.Mode, saved);
            }
            else if (saveChanges == true) throw new McpException("session_exited: Cannot save an exited CSI process. Close with saveChanges false to remove the stale session.");
            else if (ToolCall.Current is { } call) call.Facts = new("csi_exited");
            _sessions.Remove(sessionId);
            return (session, saved, stale);
        }, cancellationToken).ConfigureAwait(false);
        if (alreadyExited) return new(false, session.ProcessId, true);
        // A success code from CSI does not prove that the program ended. Wait off the CSI thread, so other sessions stay usable.
        if (session.ProcessId == 0)
            return new(saved, null, null, $"The session is closed, but the server could not tell which {session.Product} process belonged to it, so it did not check that the program ended.");
        var watch = Stopwatch.StartNew();
        bool exited = await Exited(() => session.IsStale, ExitWait, TimeSpan.FromMilliseconds(200), cancellationToken).ConfigureAwait(false);
        if (exited)
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(5))
                LocalLog.Default.Write($"CLOSE {session.InstallationId} process {session.ProcessId} ended {watch.Elapsed.TotalSeconds:F0} s after CSI confirmed the close");
            return new(saved, session.ProcessId, true);
        }
        LocalLog.Default.Write($"CLOSE {session.InstallationId} process {session.ProcessId} still running {ExitWait.TotalSeconds:F0} s after CSI confirmed the close, running CSI programs: {InstanceLimit.Running()}");
        return new(saved, session.ProcessId, false, StillRunning(session.Product, session.ProcessId, saved));
    }

    internal static string StillRunning(string product, int processId, bool saved) =>
        $"{product} confirmed the close, but its process {processId} was still running {ExitWait.TotalSeconds:F0} s later. " +
        $"The session is closed and the model was {(saved ? "saved" : "not saved")}. While the process runs it counts toward the limit of running programs " +
        "and may keep the model file locked. The server does not end it: tell the user, who can check it in Task Manager.";

    internal static async Task<bool> Exited(Func<bool> hasExited, TimeSpan timeout, TimeSpan interval, CancellationToken cancellationToken = default)
    {
        var watch = Stopwatch.StartNew();
        while (!hasExited())
        {
            if (watch.Elapsed >= timeout) return false;
            await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
        }
        return true;
    }

    public Task ShowForRecoveryAsync(Guid sessionId, CancellationToken cancellationToken = default) => _sta.InvokeAsync(() =>
    {
        GetLive(sessionId).ShowForRecovery();
        return true;
    }, cancellationToken);

    public void Dispose()
    {
        try
        {
            bool stopped = _sta.Shutdown(() =>
            {
                foreach (var session in _sessions.Values)
                {
                    if (session.IsStale) continue;
                    try { session.Close(); }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"Could not close {session.ModelPath}: {ex.Message}");
                        Cleanup.TryReport(session.ShowForRecovery, "Could not show CSI for recovery");
                    }
                }
                _sessions.Clear();
            }, TimeSpan.FromSeconds(10));
            if (!stopped)
                Console.Error.WriteLine("CSI shutdown timed out; an active operation or model close may still be running. CSI processes were not forcibly terminated.");
        }
        catch (Exception ex) { Console.Error.WriteLine($"CSI shutdown failed: {ex}"); }
    }
}
