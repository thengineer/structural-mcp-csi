using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace CsiMcp;

internal static class UpgradeConfirmation
{
    internal static async Task<string> RequestAsync(McpServer server, ModelOpenPlan plan, CancellationToken cancellationToken)
    {
        string change = $"{plan.Source}\nSaved with {plan.Header.Product} {plan.Header.SavedWithVersion}. " +
            $"Upgrade to {plan.Installation.Product} {plan.Target} using {plan.Installation.Id}.";
        if (server.ClientCapabilities?.Elicitation?.Form is null)
            throw new McpException($"upgrade_required: {change} This client cannot request interactive confirmation. " +
                "Use the exact release or a client with MCP form elicitation.");
        bool writable = plan.Mode == OpenMode.ReadWrite;
        var result = await server.ElicitAsync(new ElicitRequestParams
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
        }, cancellationToken);
        if (!result.IsAccepted || result.Content is null ||
            !result.Content.TryGetValue("destination", out var choice) || choice.ValueKind != JsonValueKind.String)
            throw new McpException("Upgrade was not confirmed. Open cancelled.");
        string? copyPath = null;
        if (result.Content.TryGetValue("copyPath", out var path))
        {
            if (path.ValueKind != JsonValueKind.String) throw new McpException("Invalid upgrade copy path.");
            copyPath = path.GetString();
        }
        return plan.UpgradeDestination(choice.GetString()!, copyPath);
    }
}
