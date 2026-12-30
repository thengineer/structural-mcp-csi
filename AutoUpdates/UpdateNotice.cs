namespace CsiMcp;

/// <summary>
/// One sentence for the user, added to the first successful tool result: an update that was installed, or one
/// they have to install themselves. Said once per version, by whichever server runs a tool first.
/// </summary>
internal sealed class UpdateNotice(UpdateState state, Install install, string current)
{
    private const string Repository = "https://github.com/thengineer/structural-mcp-csi";
    private volatile bool _pending;

    /// <summary>Looks whether there is something to say, at startup and after each check.</summary>
    internal void Refresh() => _pending = state.Read() is { } data && Text(data) is not null;

    internal string? Take()
    {
        if (!_pending) return null;
        _pending = false;
        string? text = null;
        bool claimed = state.Change(data =>
        {
            text = Text(data);
            return text is null ? null
                : data.UpdatedTo == current ? data with { UpdatedFrom = null, UpdatedTo = null, Told = current }
                : data with { Told = data.Available };
        });
        return claimed ? text : null;
    }

    private string? Text(UpdateState.Data data)
    {
        if (data.UpdatedTo == current && data.UpdatedFrom is { } from)
            return $"Tell the user once, briefly: structural-mcp-csi updated itself from {from} to {current}. What changed: {Repository}/releases/tag/v{current}. "
                + $"They can stay on one version during a project: {Repository}#updates";
        if (data.Available is not { } available || data.Told == available || !Versions.IsNewer(available, current)) return null;
        string how = install.Kind switch
        {
            InstallKind.ClaudeDesktop => $"To update, download structural-mcp-csi.mcpb from {Repository}/releases/tag/v{available} and open it.",
            InstallKind.ClaudePlugin => "To get updates automatically, type /plugin, open Marketplaces, select structural-mcp-csi and choose Enable auto-update.",
            _ => $"How to update: {Repository}#updates"
        };
        return $"Tell the user once, briefly: structural-mcp-csi {available} is available; this is {current}. {how}";
    }
}
