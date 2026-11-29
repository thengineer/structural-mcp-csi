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
     Description("Create a blank native model in a new ReadWrite session. Supply an absolute unused modelPath in an existing directory. Saves immediately and returns the session ID.")]
    public Task<Guid> NewBlankModelAsync(string installationId, string modelPath, eUnits units = eUnits.kip_in_F,
        bool visible = false, CancellationToken cancellationToken = default) => sessions.CreateAsync(installationId, modelPath, new BlankTemplate(), units, visible, cancellationToken);

    [McpServerTool(Name = "new_model_from_template", ReadOnly = false, Destructive = false),
     Description("Create and save a native model at a new absolute modelPath in an existing directory. Returns a ReadWrite session ID. SAP2000 supports beam, frame2D, frame3D, wall and solidBlock. ETABS supports gridOnly and steelDeck. Both support blank. Use the selected unit system for lengths.")]
    public Task<Guid> NewModelFromTemplateAsync(string installationId, string modelPath,
        [Description("Set type and the inputs for that template. SAP2000 section names default to Default and restraint defaults to true. Frame3D floor divisions apply to BeamSlab and FlatPlate. Wall widths are per division. ETABS grid counts include both end lines.")]
        ModelTemplate template, eUnits units = eUnits.kip_in_F, bool visible = false, CancellationToken cancellationToken = default) =>
        sessions.CreateAsync(installationId, modelPath, template, units, visible, cancellationToken);
}

[McpServerToolType]
public sealed class ModelTools(CsiSessions sessions)
{
    [McpServerTool(Name = "list_sessions", ReadOnly = true, Destructive = false), Description("List owned model sessions with IDs, paths, products, open modes, and integrity status. See csi://knowledge/session-recovery for uncertain states.")]
    public Task<SessionInfo[]> ListSessionsAsync(CancellationToken cancellationToken = default) => sessions.ListAsync(cancellationToken);

    [McpServerTool(Name = "model_info", ReadOnly = true, Destructive = false), Description("Inspect the active model, CSI product version, session mode, integrity, present units, lock and analysis case statuses. ETABS includes the exact model story names.")]
    public Task<ModelInfo> ModelInfoAsync(Guid sessionId, CancellationToken cancellationToken = default) => sessions.InvokeAsync(sessionId, session => session.GetInfo(), cancellationToken);

    [McpServerTool(Name = "unlock_model", ReadOnly = false, Destructive = true), Description("Unlock a ReadWrite model for editing. CSI discards analysis results when a locked model is unlocked. Returns whether the lock changed. An already unlocked model succeeds.")]
    public Task<UnlockResult> UnlockModelAsync(Guid sessionId, CancellationToken cancellationToken = default) => sessions.InvokeAsync(sessionId, session => session.Unlock(), cancellationToken);

    [McpServerTool(Name = "get_model_version", ReadOnly = true, Destructive = false),
     Description("Read the CSI product and exact saved-with release directly from a native model header. No installation or open session is needed. See csi://knowledge/model-versions for supported layouts.")]
    public static ModelFileVersion GetModelVersion(string modelPath) => ModelFileVersion.Read(modelPath);

    [McpServerTool(Name = "open_model", ReadOnly = false, Destructive = true),
     Description("Open a SAP2000 .sdb, ETABS .edb or SAFE .fdb model. Automatically selects the exact saved-with release when installed. An optional installationId selects a program explicitly. Every upgrade requires interactive confirmation. ReadOnlyWithAnalysis permits solver saves. ReadWrite saves on close. Returns the session ID. See csi://knowledge/model-versions for CSiBridge .bdb status and upgrade rules.")]
    public Task<Guid> OpenModelAsync(string modelPath, McpServer server, string? installationId = null,
        OpenMode mode = OpenMode.ReadOnly, bool visible = false, CancellationToken cancellationToken = default) =>
        sessions.OpenAsync(installationId, modelPath, mode, visible,
            (plan, token) => UpgradeConfirmation.RequestAsync(server, plan, token), cancellationToken);

    [McpServerTool(Name = "run_analysis", ReadOnly = false, Destructive = true), Description("Run the model's configured analysis cases and return their CSI statuses. Requires ReadOnlyWithAnalysis or ReadWrite.")]
    public Task<AnalysisCaseStatus[]> RunAnalysisAsync(Guid sessionId, CancellationToken cancellationToken = default) =>
        sessions.InvokeAsync(sessionId, session => session.RunAnalysis(), cancellationToken);

    [McpServerTool(Name = "run_design", ReadOnly = false, Destructive = true), Description("Run configured CSI designs in ReadWrite and return each procedure's status. Supply all, one family, or an array of steel, concrete, composite-beam, composite-column, concrete-shell, concrete-slab, aluminum, cold-formed. For ETABS concrete-slab, stories optionally lists exact story names and defaults to all eligible stories. Other design families keep their model-wide scope.")]
    public Task<DesignOutcome[]> RunDesignAsync(Guid sessionId, JsonElement types, string[]? stories = null, CancellationToken cancellationToken = default)
    {
        string[] requested = types.ValueKind switch
        {
            JsonValueKind.String => [types.GetString()!],
            JsonValueKind.Array when types.EnumerateArray().All(t => t.ValueKind == JsonValueKind.String) =>
                types.EnumerateArray().Select(t => t.GetString()!).ToArray(),
            _ => throw new McpException("Supply a design name, an array of names, or all.")
        };
        return sessions.InvokeAsync(sessionId, session => DesignRunner.Run(session, requested, stories, cancellationToken), cancellationToken);
    }

    [McpServerTool(Name = "add_geometry", ReadOnly = false, Destructive = false), Description("Add points, frames, and areas from a tab-separated geometry file to an unlocked ReadWrite model. Returns the resolved file path. See csi://geometry/schema.")]
    public Task<string> AddGeometryAsync(Guid sessionId, string path, CancellationToken cancellationToken = default) =>
        sessions.InvokeAsync(sessionId, session => GeometryImport.Add(session, path, cancellationToken), cancellationToken);

    [McpServerTool(Name = "take_screenshot", ReadOnly = false, Destructive = true), Description("Capture this session's CSI window to the given PNG path.")]
    public Task<string> TakeScreenshotAsync(Guid sessionId, string pngPath, CancellationToken cancellationToken = default) =>
        sessions.InvokeAsync(sessionId, session => session.TakeScreenshot(pngPath, cancellationToken), cancellationToken);

    [McpServerTool(Name = "close_model", ReadOnly = false, Destructive = true), Description("Close an owned session. By default ReadWrite saves first and read-only modes exit without another save. If integrity is Uncertain, inspect the model and explicitly choose saveChanges true (accept current state, ReadWrite only) or false (discard unsaved changes). Discard does not undo prior solver saves.")]
    public Task CloseModelAsync(Guid sessionId, bool? saveChanges = null, CancellationToken cancellationToken = default) => sessions.CloseAsync(sessionId, saveChanges, cancellationToken);

    [McpServerTool(Name = "show_model_for_recovery", ReadOnly = false, Destructive = false), Description("Show the owned CSI application for manual inspection and recovery. Does not save or change model integrity status.")]
    public Task ShowModelForRecoveryAsync(Guid sessionId, CancellationToken cancellationToken = default) => sessions.ShowForRecoveryAsync(sessionId, cancellationToken);
}

[McpServerToolType]
public sealed class DatabaseTools(CsiSessions sessions)
{
    [McpServerTool(Name = "list_result_selections", ReadOnly = true, Destructive = false), Description("List the available case, combination, and group names accepted by read_database for this model.")]
    public Task<ResultSelections> ListResultSelectionsAsync(Guid sessionId, CancellationToken cancellationToken = default) =>
        sessions.InvokeAsync(sessionId, session => ResultDisplay.ListSelections(session.SapModel), cancellationToken);

    [McpServerTool(Name = "read_database", ReadOnly = false, Destructive = true), Description("Export table keys as CSVs. ForEditing requires ReadWrite. Display supports cases and combos (exact names; specifying either excludes the omitted category), groups (union), and envelope: None for individual steps, ByCase or AcrossCases for component min/max with governing case and step. Omitting envelope keeps CSI's display options. For other response schemas specify valueFields and locationFields; [] denotes a global location.")]
    public Task<TableExport[]> ReadDatabaseAsync(Guid sessionId, string directory, string[] tableKeys,
        TableReadMode mode = TableReadMode.Display, string[]? cases = null, string[]? combos = null, string[]? groups = null,
        ResultEnvelope? envelope = null, string[]? valueFields = null, string[]? locationFields = null, CancellationToken cancellationToken = default) =>
        sessions.InvokeAsync(sessionId, session => CsiTableExchange.ReadDatabase(session, directory, tableKeys, mode,
            new(cases, combos, groups, envelope, valueFields, locationFields), cancellationToken), cancellationToken);

    [McpServerTool(Name = "apply_database", ReadOnly = false, Destructive = true), Description("Apply edited CSVs from a ForEditing export in this session. Use the original directory and table keys. Inspect CSI errors, warnings, and unverifiedTableKeys before accepting changes.")]
    public Task<TableApplyResult> ApplyDatabaseAsync(Guid sessionId, string directory, string[] tableKeys, CancellationToken cancellationToken = default) =>
        sessions.InvokeAsync(sessionId, session => CsiTableExchange.ApplyDatabase(session, directory, tableKeys, cancellationToken), cancellationToken);
}

[McpServerToolType, McpServerResourceType]
public sealed class CatalogEndpoints(TableCatalog catalog, CsiSessions sessions)
{
    [McpServerTool(Name = "list_installations", ReadOnly = true, Destructive = false), Description("List installed CSI products, installation IDs, product releases and executable versions for opening or creating models.")]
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

    [McpServerTool(Name = "search_table_names", ReadOnly = true, Destructive = false), Description("Find matching table keys and display names in the installed product catalog. Search is case-insensitive and literal unless regex is true.")]
    public TableInfo[] SearchTableNames(string installationId, string query, bool regex = false) =>
        catalog.SearchTableNames(installationId, query, regex);

    [McpServerTool(Name = "get_table_fields", ReadOnly = true, Destructive = false), Description("Get the fields for one exact table key. Supply a session to include live units and importability.")]
    public Task<TableField[]> GetTableFieldsAsync(string installationId, string tableKey, Guid? sessionId = null, CancellationToken cancellationToken = default) =>
        sessionId.HasValue ? sessions.InvokeAsync(sessionId.Value, s =>
        {
            if (!StringComparer.OrdinalIgnoreCase.Equals(installationId, s.InstallationId) &&
                !StringComparer.OrdinalIgnoreCase.Equals(Installation.Resolve(installationId).Id, s.InstallationId))
                throw new McpException($"Session belongs to {s.InstallationId}.");
            return TableCatalog.GetLiveFields(s, tableKey);
        }, cancellationToken) : Task.FromResult(catalog.GetFields(installationId, tableKey));

    [McpServerResource(Name = "all_tables", UriTemplate = "csi://installations/{installationId}/tables", MimeType = "application/json"),
     Description("All table keys and display names in the specified installation's catalog.")]
    public string ListTables(string installationId) =>
        JsonSerializer.Serialize(catalog.ListTables(installationId), JsonOptions);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
}
