namespace CsiMcp;

/// <summary>
/// What the server learned about the tool call in progress. The filter creates one per call and
/// the call's own async flow carries it, so parallel calls never see each other's.
/// </summary>
internal sealed class ToolCall(string tool, Action<ToolCall, string, TimeSpan>? stalled = null)
{
    private static readonly AsyncLocal<ToolCall?> Flowing = new();
    private static readonly string[] Products = ["etabs", "sap2000", "safe", "csibridge"];

    internal static ToolCall? Current { get => Flowing.Value; set => Flowing.Value = value; }

    internal string Tool => tool;
    internal Installation? Installation { get; private set; }

    /// <summary>Remembers the CSI program a call works with. Pass a resolved installation, never client text.</summary>
    internal static Installation Uses(Installation installation)
    {
        if (Current is { } call) call.Installation = installation;
        return installation;
    }

    /// <summary>Product from a fixed list and major release, or null when unknown.</summary>
    internal (string Product, int? Release)? Program
    {
        get
        {
            if (Installation is not { } used) return null;
            int index = Array.FindIndex(Products, name => name.Equals(used.Product, StringComparison.OrdinalIgnoreCase));
            if (index < 0) return null;
            int? release = used.ExecutableVersion?.Major;
            if (release is null && int.TryParse(used.Id.Split('-')[^1].Split('.')[0], out int major)) release = major;
            return (Products[index], release);
        }
    }

    internal void Stalled(string step, TimeSpan elapsed) => stalled?.Invoke(this, step, elapsed);
}
