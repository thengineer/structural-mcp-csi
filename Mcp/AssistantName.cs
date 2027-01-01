namespace CsiMcp;

/// <summary>
/// What a text for the user calls the AI that works on the model. The server knows the client program, not the
/// model behind it, so a client it does not know is "the AI assistant".
/// </summary>
/// <param name="Name">Inside a sentence.</param>
/// <param name="Short">In a legend.</param>
/// <param name="Start">At the start of a sentence.</param>
internal sealed record AssistantName(string Name, string Short, string Start)
{
    internal static readonly AssistantName Unknown = new("the AI assistant", "AI assistant", "The AI assistant");

    // By the start of the name a client announces: Claude Code says "claude-code", Codex "codex-mcp-client".
    private static readonly (string Prefix, string Name)[] Known = [("claude", "Claude"), ("codex", "Codex"), ("gemini", "Gemini"), ("cursor", "Cursor")];

    internal static AssistantName Of(string? clientName)
    {
        foreach (var (prefix, name) in Known)
            if (clientName?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true) return new(name, name, name);
        return Unknown;
    }
}
