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

    // Each value is replaced as a whole: after a cancellation the CSI thread can still be working on this call.
    internal CallFacts? Facts { get; set; }
    /// <summary>State of the model after the call, also when it failed. Null when no session was involved.</summary>
    internal ModelIntegrity? ModelState { get; set; }
    /// <summary>Table keys as the client wrote them. Never send these; look them up in CSI's catalog first.</summary>
    internal string[]? Tables { get; set; }
    /// <summary>The table being worked on, so a failure can name it. As the client wrote it.</summary>
    internal string? Table { get; private set; }

    /// <summary>The kind of problem, whether or not the report was sent. Never the report's text.</summary>
    internal ProblemCategory? ReportCategory { get; set; }

    /// <summary>Marks the table the next steps are about, or null once they concern all of them.</summary>
    internal static void WorksOn(string? table)
    {
        if (Current is { } call) call.Table = table;
    }

    /// <summary>Remembers the CSI program a call works with. Pass a resolved installation, never client text.</summary>
    internal static Installation Uses(Installation installation)
    {
        if (Current is { } call) call.Installation = installation;
        if (ProgramName(installation) is { } name) _lastProgram = name;
        return installation;
    }

    private static volatile string _lastProgram = "none";
    /// <summary>The CSI program this server last worked with and its exact version, for a problem report.</summary>
    internal static string LastProgram => _lastProgram;

    /// <summary>Such as "ETABS 23.3.2.4670", or null for a product that is not on the fixed list.</summary>
    internal static string? ProgramName(Installation installation) =>
        !Products.Contains(installation.Product, StringComparer.OrdinalIgnoreCase) ? null
            : $"{installation.Product} {installation.ExecutableVersion?.ToString() ?? "(version unknown)"}";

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
