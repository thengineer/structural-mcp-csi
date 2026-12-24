using System.Diagnostics;
using ModelContextProtocol;

namespace CsiMcp;

internal static class InstanceLimit
{
    internal const int DefaultMaximum = 3;
    private static readonly string[] Products = ["ETABS", "SAP2000", "SAFE", "CSiBridge"];

    internal static int Maximum(string? setting) => string.IsNullOrWhiteSpace(setting) ? DefaultMaximum :
        int.TryParse(setting, out int value) && value > 0 ? value :
        throw new McpException("invalid_input: STRUCTURAL_MCP_CSI_MAX_INSTANCES must be a positive integer (default 3).");

    // Serialize the capacity check and launch across stdio servers on this desktop.
    // Count all actual CSI application processes, including manually opened or orphaned
    // ones: they may still consume licenses. Never terminate an unidentified process.
    internal static T Launch<T>(Func<T> launch)
    {
        using var mutex = new Mutex(false, @"Local\structural-mcp-csi-instance-launch");
        bool held = false;
        try
        {
            try { held = mutex.WaitOne(TimeSpan.FromSeconds(30)); }
            catch (AbandonedMutexException) { held = true; }
            if (!held) throw new McpException("instance_starting: Another CSI instance is starting. Retry when it finishes.");
            int max = Maximum(Environment.GetEnvironmentVariable("STRUCTURAL_MCP_CSI_MAX_INSTANCES"));
            int count = 0;
            foreach (string product in Products)
                foreach (var process in Process.GetProcessesByName(product))
                    using (process) { if (!process.HasExited) count++; }
            if (count >= max) throw new McpException($"instance_limit: CSI instance limit reached ({count}/{max}). Close an instance or reuse an existing session. Configure STRUCTURAL_MCP_CSI_MAX_INSTANCES to change the limit.");
            return launch();
        }
        finally { if (held) mutex.ReleaseMutex(); }
    }

    /// <summary>The CSI programs running now, for the local log.</summary>
    internal static string Running()
    {
        var found = new List<string>();
        foreach (string product in Products)
            foreach (var process in Process.GetProcessesByName(product))
                using (process) found.Add($"{product} {process.Id}");
        return found.Count == 0 ? "none" : string.Join(", ", found);
    }

    internal static DateTime? ProcessStartTime(int pid)
    {
        if (pid == 0) return null;
        try { using var process = Process.GetProcessById(pid); return process.StartTime; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
    }

    internal static bool HasExited(int pid, DateTime? started)
    {
        try { using var process = Process.GetProcessById(pid); return process.HasExited || (started.HasValue && process.StartTime != started); }
        catch (ArgumentException) { return true; }
        catch (InvalidOperationException) { return true; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }
}
