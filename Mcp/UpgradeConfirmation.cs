using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace CsiMcp;

[JsonConverter(typeof(JsonStringEnumConverter<UpgradeChoice>))]
public enum UpgradeChoice
{
    [JsonStringEnumMemberName("none")] None,
    [JsonStringEnumMemberName("copy")] Copy,
    [JsonStringEnumMemberName("inPlace")] InPlace
}

internal static class UpgradeConfirmation
{
    internal const string TimeoutVariable = "STRUCTURAL_MCP_CSI_UPGRADE_TIMEOUT_SECONDS";

    internal static TimeSpan Timeout =>
        int.TryParse(Environment.GetEnvironmentVariable(TimeoutVariable), out int seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds) : TimeSpan.FromMinutes(2);

    internal static Task<string> RequestAsync(McpServer server, ModelOpenPlan plan, UpgradeChoice upgrade, string? copyPath,
        CancellationToken cancellationToken) =>
        ResolveAsync(plan, upgrade, copyPath, server.ClientCapabilities?.Elicitation?.Form is null ? null
            : (request, token) => server.ElicitAsync(request, token), Timeout, cancellationToken);

    /// <summary>Returns the authorized upgrade destination: the source for inPlace, otherwise a new copy path.</summary>
    internal static async Task<string> ResolveAsync(ModelOpenPlan plan, UpgradeChoice upgrade, string? copyPath,
        Func<ElicitRequestParams, CancellationToken, ValueTask<ElicitResult>>? elicit, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        string change = $"{plan.Source} was saved with {plan.Header.Product} {plan.Header.SavedWithVersion}. " +
            $"Opening needs an upgrade to {plan.Installation.Product} {plan.Target} ({plan.Installation.Id}).";
        string retry = $"Suggested copy: {plan.SuggestedCopy}. Ask the user, then retry with upgrade=copy (keeps the original) " +
            "or upgrade=inPlace (overwrites; ReadWrite only).";
        if (copyPath is not null && upgrade != UpgradeChoice.Copy)
            throw new McpException("invalid_input: upgradeCopyPath requires upgrade=copy.");
        switch (upgrade)
        {
            case UpgradeChoice.Copy: return plan.UpgradeDestination("copy", copyPath);
            case UpgradeChoice.InPlace when plan.Mode != OpenMode.ReadWrite:
                throw new McpException($"invalid_input: upgrade=inPlace requires mode=ReadWrite; mode is {plan.Mode}. " +
                    "Use upgrade=copy, or mode=ReadWrite after the user agrees to overwrite the original.");
            case UpgradeChoice.InPlace: return plan.UpgradeDestination("inPlace", null);
            case UpgradeChoice.None: break;
            default: throw new McpException("invalid_input: Unknown upgrade choice.");
        }
        if (elicit is null)
            throw new McpException($"upgrade_required: {change} This client cannot show confirmation forms. {retry}");

        bool writable = plan.Mode == OpenMode.ReadWrite;
        var request = new ElicitRequestParams
        {
            Message = $"{change}\nCSI will save the upgraded file immediately. The older release may no longer open it. " +
                $"Choose copy to preserve the original. Suggested copy: {plan.SuggestedCopy}." +
                (writable ? " Choose inPlace to overwrite the original." : ""),
            RequestedSchema = new()
            {
                Required = ["destination"],
                Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>
                {
                    ["destination"] = new ElicitRequestParams.UntitledSingleSelectEnumSchema
                    {
                        Title = "Where should CSI save the upgrade?", Enum = writable ? ["copy", "inPlace"] : ["copy"]
                    },
                    ["copyPath"] = new ElicitRequestParams.StringSchema
                    {
                        Title = "File path for copy", Description = "Leave empty to use the suggested path.", Default = plan.SuggestedCopy
                    }
                }
            }
        };
        ElicitResult result;
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            limit.CancelAfter(timeout);
            // WaitAsync also ends the wait if the client never answers and ignores cancellation.
            try { result = await elicit(request, limit.Token).AsTask().WaitAsync(limit.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new McpException($"upgrade_timeout: No answer to the upgrade confirmation form within {timeout.TotalSeconds:0} s. " +
                    $"The client may not show confirmation forms. {change} {retry}");
            }
        }
        if (!result.IsAccepted)
            throw new McpException($"upgrade_declined: The user did not confirm the upgrade ({result.Action}). Open cancelled. " +
                "Do not retry with upgrade=copy or inPlace unless the user asks.");
        if (result.Content is null || !result.Content.TryGetValue("destination", out var choice) || choice.ValueKind != JsonValueKind.String)
            throw new McpException("upgrade_declined: The confirmation form returned no destination. Open cancelled.");
        string? formPath = null;
        if (result.Content.TryGetValue("copyPath", out var path))
        {
            if (path.ValueKind != JsonValueKind.String) throw new McpException("invalid_path: Invalid upgrade copy path.");
            formPath = path.GetString();
        }
        return plan.UpgradeDestination(choice.GetString()!, formPath);
    }
}
