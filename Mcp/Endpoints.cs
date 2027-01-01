using System.ComponentModel;
using System.Text.Json;
using CSiAPIv1;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace CsiMcp;

[McpServerToolType]
public sealed class NewModelTools(CsiSessions sessions)
{
    [McpServerTool(Name = "new_blank_model", ReadOnly = false, Destructive = false),
     Description("Blank model at new absolute path -> ReadWrite sessionId. Saved immediately.")]
    public Task<Guid> NewBlankModelAsync(string installationId, string modelPath, Units units = Units.kip_in_F,
        bool visible = false, CancellationToken cancellationToken = default) => sessions.CreateAsync(installationId, modelPath, new BlankTemplate(), units.ToCsi(), visible, cancellationToken);

    [McpServerTool(Name = "new_model_from_template", ReadOnly = false, Destructive = false),
     Description("New model at new absolute path -> ReadWrite sessionId. SAP2000: beam, frame2D, frame3D, wall, solidBlock. ETABS: gridOnly, steelDeck. Both: blank. Lengths in units.")]
    public Task<Guid> NewModelFromTemplateAsync(string installationId, string modelPath,
        [Description("type + fields. beam: spans, spanLength; opt beam. frame2D: frameType PortalFrame|ConcentricBraced|EccentricBraced, stories, storyHeight, bays, bayWidth; opt beam, column, brace. frame3D: frameType OpenFrame|PerimeterFrame|BeamSlab|FlatPlate, stories, storyHeight, baysX, bayWidthX, baysY, bayWidthY; opt beam, column, area, divisionsX/Y=4 (BeamSlab/FlatPlate only). wall: divisionsX, divisionWidthX, divisionsZ, divisionWidthZ; opt area. solidBlock: widthX, widthY, height; opt solid, divisionsX/Y/Z=5/8/10. gridOnly|steelDeck: stories, typicalStoryHeight, bottomStoryHeight, gridLinesX/Y (incl. end lines), spacingX/Y. SAP2000 opt: restraint=true, sections=Default.")]
        TemplateArguments template, Units units = Units.kip_in_F, bool visible = false, CancellationToken cancellationToken = default) =>
        sessions.CreateAsync(installationId, modelPath, ModelTemplate.From(template), units.ToCsi(), visible, cancellationToken);
}

[McpServerToolType]
public sealed class ModelTools(CsiSessions sessions)
{
    [McpServerTool(Name = "list_sessions", ReadOnly = true, Destructive = false), Description("Owned sessions: IDs, paths, product, mode, integrity. Uncertain state -> csi://knowledge/session-recovery.")]
    public Task<SessionInfo[]> ListSessionsAsync(CancellationToken cancellationToken = default) => sessions.ListAsync(cancellationToken);

    [McpServerTool(Name = "model_info", ReadOnly = true, Destructive = false), Description("Active model: product version, mode, integrity, present units, lock, case statuses; ETABS story names.")]
    public Task<ModelInfo> ModelInfoAsync(Guid sessionId, CancellationToken cancellationToken = default) => sessions.InvokeAsync(sessionId, session => session.GetInfo(), cancellationToken);

    [McpServerTool(Name = "unlock_model", ReadOnly = false, Destructive = true), Description("Unlock ReadWrite model for editing; discards analysis results. Returns whether lock changed.")]
    public Task<UnlockResult> UnlockModelAsync(Guid sessionId, CancellationToken cancellationToken = default) => sessions.InvokeAsync(sessionId, session => session.Unlock(), cancellationToken);

    [McpServerTool(Name = "get_model_version", ReadOnly = true, Destructive = false),
     Description("Product + exact saved-with release from native model file header. No installation/session needed. Layouts: csi://knowledge/model-versions.")]
    public static ModelFileVersion GetModelVersion(string modelPath) => ModelFileVersion.Read(modelPath);

    [McpServerTool(Name = "open_model", ReadOnly = false, Destructive = true),
     Description("Open .sdb/.edb/.fdb -> sessionId. Auto-picks saved-with release. Newer release needed = upgrade: ask user, then set upgrade. ReadWrite saves on close. ReadOnlyWithAnalysis: solver may save. Rules: csi://knowledge/model-versions.")]
    public Task<Guid> OpenModelAsync(string modelPath, McpServer server, string? installationId = null,
        OpenMode mode = OpenMode.ReadOnly, bool visible = false,
        [Description("Only if user agreed. copy: save upgrade to new file. inPlace: overwrite original (ReadWrite).")] UpgradeChoice upgrade = UpgradeChoice.None,
        [Description("Absolute new path for upgrade=copy. Default: <name>-<product>-<release> beside original.")] string? upgradeCopyPath = null,
        CancellationToken cancellationToken = default) =>
        sessions.OpenAsync(installationId, modelPath, mode, visible,
            (plan, token) => UpgradeConfirmation.RequestAsync(server, plan, upgrade, upgradeCopyPath, token), cancellationToken);

    [McpServerTool(Name = "run_analysis", ReadOnly = false, Destructive = true), Description("Run analysis -> return code, case statuses + run flags, solver log completion + warnings/errors (check even on success). Outcome Incomplete = unfinishedCases did not finish, session stays usable. cases: run only these (names or * wildcard; model's run flags restored after); omitted or [] = cases flagged in model, flags untouched. Needs ReadOnlyWithAnalysis or ReadWrite.")]
    public Task<AnalysisRunResult> RunAnalysisAsync(Guid sessionId, string[]? cases = null, CancellationToken cancellationToken = default) =>
        sessions.InvokeAsync(sessionId, session => session.RunAnalysis(cases), cancellationToken);

    [McpServerTool(Name = "refresh_analysis", ReadOnly = true, Destructive = false), Description("Recheck case statuses + solver log of session's last run, no rerun. Clears analysis-only Uncertain state if completion verified.")]
    public Task<AnalysisRunResult> RefreshAnalysisAsync(Guid sessionId, CancellationToken cancellationToken = default) =>
        sessions.RefreshAnalysisAsync(sessionId, cancellationToken);

    [McpServerTool(Name = "switch_model", ReadOnly = false, Destructive = true), Description("Open same-version native model in owned CSI instance, same sessionId. saveChanges explicit: true = save old ReadWrite model, false = discard unsaved changes (prior saves stay). Upgrades -> open_model. Resets exports + analysis state.")]
    public Task<Guid> SwitchModelAsync(Guid sessionId, string modelPath, OpenMode mode, bool saveChanges, CancellationToken cancellationToken = default) =>
        sessions.SwitchAsync(sessionId, modelPath, mode, saveChanges, cancellationToken);

    [McpServerTool(Name = "set_present_units", ReadOnly = false, Destructive = false), Description("Set API present units (not GUI display); pick for precision before table export/edit. Invalidates ForEditing exports -> re-export before apply.")]
    public Task<ModelUnits> SetPresentUnitsAsync(Guid sessionId, Units units, CancellationToken cancellationToken = default) =>
        sessions.InvokeAsync(sessionId, session => session.SetPresentUnits(units.ToCsi()), cancellationToken);

    [McpServerTool(Name = "set_story_definitions", ReadOnly = false, Destructive = true), Description("ETABS: replace stories before adding geometry. Needs ReadWrite, unlocked. Stories bottom->top, distinct names, height > 0 in present units; master, no splices. Returns verified elevations.")]
    public Task<StoryLayout> SetStoryDefinitionsAsync(Guid sessionId, double baseElevation, StoryDefinition[] stories, CancellationToken cancellationToken = default) =>
        sessions.InvokeAsync(sessionId, session => ModelAssignments.SetStories(session, baseElevation, stories), cancellationToken);

    [McpServerTool(Name = "set_frame_design_procedure", ReadOnly = false, Destructive = false), Description("ETABS: set design procedure (e.g. SteelFrame vs CompositeBeam) on frames by unique name, verified. Needs ReadWrite.")]
    public Task<FrameProcedureAssignment[]> SetFrameDesignProcedureAsync(Guid sessionId, string[] frames, FrameDesignProcedure procedure, CancellationToken cancellationToken = default) =>
        sessions.InvokeAsync(sessionId, session => ModelAssignments.SetDesignProcedure(session, frames, procedure), cancellationToken);

    [McpServerTool(Name = "set_steel_design_overwrites", ReadOnly = false, Destructive = false), Description("AISC 360-22 steel overwrites on frames, verified. Needs ReadWrite. Unbraced lengths = ratios; abs. deflection + camber in present units. ConsiderDeflection 0 default/1 no/2 yes. DeflectionCheckType 0 default/1 ratio/2 abs/3 both. 0 = program default, except deflection limits (0 disables check).")]
    public Task<SteelOverwriteResult[]> SetSteelDesignOverwritesAsync(Guid sessionId, string[] frames, SteelOverwrite[] overwrites, CancellationToken cancellationToken = default) =>
        sessions.InvokeAsync(sessionId, session => ModelAssignments.SetSteelOverwrites(session, frames, overwrites), cancellationToken);

    [McpServerTool(Name = "run_design", ReadOnly = false, Destructive = true), Description("Run design in ReadWrite -> status per procedure. types: all, one name or array of steel, concrete, composite-beam, composite-column, concrete-shell, concrete-slab, aluminum, cold-formed. stories: ETABS concrete-slab only, exact names, default all eligible.")]
    public Task<DesignOutcome[]> RunDesignAsync(Guid sessionId, JsonElement types, string[]? stories = null, CancellationToken cancellationToken = default)
    {
        string[] requested = types.ValueKind switch
        {
            JsonValueKind.String => [types.GetString()!],
            JsonValueKind.Array when types.EnumerateArray().All(t => t.ValueKind == JsonValueKind.String) =>
                types.EnumerateArray().Select(t => t.GetString()!).ToArray(),
            _ => throw new McpException("invalid_input: Supply a design name, an array of names, or all.")
        };
        return sessions.InvokeAsync(sessionId, session => DesignRunner.Run(session, requested, stories, cancellationToken), cancellationToken);
    }

    [McpServerTool(Name = "add_geometry", ReadOnly = false, Destructive = true), Description("Add shared points/frames/areas from TSV (preferred over connectivity tables). Needs unlocked ReadWrite; verifies, saves model, returns resolved TSV path, then any notes on separate lines. Adds all rows or none. Syntax: resource csi://geometry/schema. Example (literal tabs/newlines): [units]\\nft\\n[nodes]\\n0\\t0\\t0\\t_\\t_\\n10\\t0\\t0\\t_\\t_\\n[frames]\\n1\\t2\\t_\\tDefault (section must exist).")]
    public Task<string> AddGeometryAsync(Guid sessionId, string path, CancellationToken cancellationToken = default) =>
        sessions.InvokeAsync(sessionId, session => GeometryImport.Add(session, path, cancellationToken), cancellationToken);

    [McpServerTool(Name = "take_screenshot", ReadOnly = false, Destructive = true), Description("Capture session's CSI window to PNG path.")]
    public Task<string> TakeScreenshotAsync(Guid sessionId, string pngPath, CancellationToken cancellationToken = default) =>
        sessions.InvokeAsync(sessionId, session => session.TakeScreenshot(pngPath, cancellationToken), cancellationToken);

    [McpServerTool(Name = "close_model", ReadOnly = false, Destructive = true), Description("Close owned session. Default: ReadWrite saves, read-only modes don't. Integrity NeedsApproval/Uncertain: saving needs approve_changes first; false discards all unsaved (prior solver saves stay), ask user first. Waits up to 15 s for the program to end; programExited false + warning = process still running: tell user, do not end it.")]
    public Task<CloseResult> CloseModelAsync(Guid sessionId, bool? saveChanges = null, CancellationToken cancellationToken = default) => sessions.CloseAsync(sessionId, saveChanges, cancellationToken);

    [McpServerTool(Name = "show_model_for_recovery", ReadOnly = false, Destructive = false), Description("Show owned CSI window for manual inspection/recovery. No save; integrity unchanged.")]
    public Task ShowModelForRecoveryAsync(Guid sessionId, CancellationToken cancellationToken = default) => sessions.ShowForRecoveryAsync(sessionId, cancellationToken);
}

[McpServerToolType]
public sealed class DatabaseTools(CsiSessions sessions, ChangeApproval approval)
{
    [McpServerTool(Name = "list_result_selections", ReadOnly = true, Destructive = false), Description("Case, combo and group names for read_database.")]
    public Task<ResultSelections> ListResultSelectionsAsync(Guid sessionId, CancellationToken cancellationToken = default) =>
        sessions.InvokeAsync(sessionId, session => ResultDisplay.ListSelections(session.SapModel), cancellationToken);

    [McpServerTool(Name = "read_database", ReadOnly = false, Destructive = true), Description("Export tables to CSVs in directory. ForEditing needs ReadWrite; new points/frames/areas -> add_geometry, not connectivity tables. Display filters: cases/combos names or * wildcard (giving one excludes the other; omitted or [] = model's selection), groups = union, envelope None = each step, ByCase/AcrossCases = component min/max + governing case/step, omitted = CSI display options. Other result schemas: set valueFields + locationFields ([] = global).")]
    public Task<TableExport[]> ReadDatabaseAsync(Guid sessionId, string directory, string[] tableKeys,
        TableReadMode mode = TableReadMode.Display, string[]? cases = null, string[]? combos = null, string[]? groups = null,
        ResultEnvelope? envelope = null, string[]? valueFields = null, string[]? locationFields = null, CancellationToken cancellationToken = default)
    {
        Requests(tableKeys);
        return sessions.InvokeAsync(sessionId, session => CsiTableExchange.ReadDatabase(session, directory, tableKeys, mode,
            new(cases, combos, groups, envelope, valueFields, locationFields), cancellationToken), cancellationToken);
    }

    [McpServerTool(Name = "apply_database", ReadOnly = false, Destructive = true), Description("Apply edited CSVs from this session's ForEditing export (same directory + tableKeys). Each CSV replaces its whole table: keep the exported rows and add or edit. Leaving existing rows out is refused unless deleteMissingRows=true (deletes them). Check errors + warnings. Server compares every value after import, also unedited ones. mismatches = major: model on hold, follow approval.message. editsNotApplied = CSI kept the old value: tell the user. knownChanges, tablesWithDifferences (rows CSI kept/added, see csiWarnings) = minor: tell the user with both values, judge if they matter; session stays usable. unverifiedTableKeys without mismatches/editsNotApplied = unknown state. ETABS user-coefficient seismic: define patterns first, IsAuto=No (Yes may silently skip rows); csi://knowledge/table-import-notes.")]
    public Task<TableApplyResult> ApplyDatabaseAsync(Guid sessionId, string directory, string[] tableKeys, bool deleteMissingRows = false, CancellationToken cancellationToken = default)
    {
        Requests(tableKeys);
        return sessions.InvokeAsync(sessionId, session => CsiTableExchange.ApplyDatabase(session, directory, tableKeys, cancellationToken, deleteMissingRows), cancellationToken);
    }

    [McpServerTool(Name = "approve_changes", ReadOnly = false, Destructive = true), Description("Ask the user to keep open differences after apply_database, or to save a model in unknown state (then close_model saveChanges=true). Server shows a form if client can. userApproved: true only after user agreed in chat to the question this server returned.")]
    public async Task<ApprovalResult> ApproveChangesAsync(Guid sessionId, McpServer server, bool userApproved = false, CancellationToken cancellationToken = default)
    {
        if (await sessions.ToApproveAsync(sessionId, cancellationToken) is not { } open) return new("nothing_open", "Nothing is waiting for approval in this session.");
        var (outcome, result) = await approval.AskAsync(server, sessions, sessionId, open, userApproved, cancellationToken);
        if (ToolCall.Current is { } call) call.Facts = new(outcome);
        return result;
    }

    // For telemetry, which sends only names it finds in CSI's own catalog.
    internal static void Requests(params string[] tableKeys)
    {
        if (ToolCall.Current is { } call) call.Tables = tableKeys;
    }
}

[McpServerToolType, McpServerResourceType]
public sealed class CatalogEndpoints(TableCatalog catalog, CsiSessions sessions)
{
    [McpServerResource(Name = "table_import_notes", UriTemplate = "csi://knowledge/table-import-notes", MimeType = "text/markdown"), Description("Known CSI table import pitfalls and examples.")]
    public static string TableImportNotes() => """
        # ETABS table import notes

        For user-coefficient seismic patterns, first define the named Seismic load pattern with IsAuto=No, then export and edit `Load Pattern Definitions - Auto Seismic - User Coefficient` with IsAuto=No. This is an observed ETABS 23 workflow, not a general meaning of IsAuto. The Yes variant may silently skip rows. Start from the actual ForEditing CSV header; match its exact columns. An illustrative X-only row for an existing EQX pattern and Roof/Base story names:

        ```csv
        Name,IsAuto,XDir,XDirPlusE,XDirMinusE,YDir,YDirPlusE,YDirMinusE,EccRatio,TopStory,BotStory,OverStory,OverDiaph,OverEcc,C,K
        EQX,No,Yes,No,No,No,No,No,0,Roof,Base,,,,0.1,1
        ```

        Adapt the direction flags, eccentricity, story names and coefficients to the model; the numbers are illustrative, not an engineering recommendation. The full example has not been live-verified. Verify imports by reading them back; missing pattern names are reported in skippedRows.

        ETABS `Group Assignments` uses ObjectType=Line for frame objects, not Frame or Beam.

        ## GUID columns

        A GUID is the program's internal ID of a row, in ETABS and in SAP2000. It says nothing about the model. Leave the column as exported, leave it empty in new rows, and never write or change one: the program fills it in and may replace it. The server uses GUIDs to match rows and does not report differences in them; the import log lists them.
        """;
    [McpServerTool(Name = "list_installations", ReadOnly = true, Destructive = false), Description("Installed CSI products: installation IDs, releases, executable versions.")]
    public static InstallationInfo[] ListInstallations() => Installation.List();

    [McpServerResource(Name = "model_versions", UriTemplate = "csi://knowledge/model-versions", MimeType = "text/markdown"),
     Description("CSI saved-with versions, header layouts, exact matching, human confirmation and upgrade copies.")]
    public static string ModelVersions()
    {
        using var reader = new StreamReader(typeof(CatalogEndpoints).Assembly.GetManifestResourceStream("CsiMcp.ModelVersions")!);
        return reader.ReadToEnd();
    }

    [McpServerResource(Name = "geometry_schema", UriTemplate = "csi://geometry/schema", MimeType = "text/markdown"),
     Description("Geometry import syntax, units, point references, releases, and resolved-file conventions.")]
    public static string GeometrySchema()
    {
        using var reader = new StreamReader(typeof(CatalogEndpoints).Assembly.GetManifestResourceStream("CsiMcp.GeometrySchema")!);
        return reader.ReadToEnd();
    }

    [McpServerResource(Name = "session_recovery", UriTemplate = "csi://knowledge/session-recovery", MimeType = "text/markdown"),
     Description("Session integrity states, cancellation boundaries, and recovery of uncertain model changes.")]
    public static string SessionRecovery()
    {
        using var reader = new StreamReader(typeof(CatalogEndpoints).Assembly.GetManifestResourceStream("CsiMcp.SessionRecovery")!);
        return reader.ReadToEnd();
    }

    [McpServerTool(Name = "search_table_names", ReadOnly = true, Destructive = false), Description("Find table keys + display names in installation's catalog. Case-insensitive; literal unless regex=true.")]
    public TableInfo[] SearchTableNames(string installationId, string query, bool regex = false) =>
        catalog.SearchTableNames(installationId, query, regex);

    [McpServerTool(Name = "get_table_fields", ReadOnly = true, Destructive = false), Description("Fields of one exact table key. With sessionId: live units + importability.")]
    public Task<TableField[]> GetTableFieldsAsync(string installationId, string tableKey, Guid? sessionId = null, CancellationToken cancellationToken = default)
    {
        DatabaseTools.Requests(tableKey);
        return sessionId.HasValue ? sessions.InvokeAsync(sessionId.Value, s =>
        {
            if (!StringComparer.OrdinalIgnoreCase.Equals(installationId, s.InstallationId) &&
                !StringComparer.OrdinalIgnoreCase.Equals(Installation.Resolve(installationId).Id, s.InstallationId))
                throw new McpException($"wrong_product: Session belongs to {s.InstallationId}.");
            return TableCatalog.GetLiveFields(s, tableKey);
        }, cancellationToken) : Task.FromResult(catalog.GetFields(installationId, tableKey));
    }

    [McpServerResource(Name = "all_tables", UriTemplate = "csi://installations/{installationId}/tables", MimeType = "application/json"),
     Description("All table keys and display names in the specified installation's catalog.")]
    public string ListTables(string installationId) =>
        JsonSerializer.Serialize(catalog.ListTables(installationId), JsonOptions);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
}
