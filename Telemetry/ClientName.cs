using System.Collections.Frozen;
using System.Text.RegularExpressions;

namespace CsiMcp;

/// <summary>
/// The AI client, as it introduced itself when it connected. That name is free text, so only names on
/// this list are sent, and "other" stands for the rest.
/// Names as recorded in https://github.com/apify/mcp-client-capabilities.
/// </summary>
internal static class ClientName
{
    internal const string Other = "other";

    private static readonly FrozenDictionary<string, string> Known = new Dictionary<string, string>
    {
        ["claude-code"] = "claude-code",
        ["claude-ai"] = "claude-desktop", // claude.ai cannot start a local server, the desktop app can
        ["codex"] = "codex", ["codex-mcp-client"] = "codex",
        ["cursor"] = "cursor", ["cursor-vscode"] = "cursor",
        ["Visual Studio Code"] = "vscode", ["Visual-Studio-Code"] = "vscode",
        ["windsurf"] = "windsurf", ["windsurf-client"] = "windsurf",
        ["gemini-cli-mcp-client"] = "gemini-cli",
        ["antigravity-client"] = "antigravity",
        ["github-copilot-developer"] = "github-copilot-cli",
        ["JetBrains-IU-copilot-intellij"] = "jetbrains", ["JetBrains-JBC-copilot-intellij"] = "jetbrains",
        ["Cline"] = "cline", ["Roo-Code"] = "roo-code", ["Kilo-Code"] = "kilo-code",
        ["continue-cli-client"] = "continue", ["Zed"] = "zed", ["goose"] = "goose", ["opencode"] = "opencode",
        ["amp-mcp-client"] = "amp", ["crush"] = "crush", ["factory-cli"] = "factory", ["Q-DEV-CLI"] = "amazon-q",
        ["@librechat/api-client"] = "librechat", ["Cherry Studio"] = "cherry-studio", ["lobehub-mcp-client"] = "lobehub"
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>The version is only the leading number, and only for a listed client.</summary>
    internal static (string Name, string? Version)? Of(string? name, string? version)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        if (!Known.TryGetValue(name.Trim(), out var known)) return (Other, null);
        var number = Regex.Match(version ?? "", @"\Av?([0-9]{1,5}(?:\.[0-9]{1,5}){1,3})(?![0-9.])", RegexOptions.CultureInvariant);
        return (known, number.Success ? number.Groups[1].Value : null);
    }
}
