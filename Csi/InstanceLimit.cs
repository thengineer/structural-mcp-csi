using System.Diagnostics;
using ModelContextProtocol;

namespace CsiMcp;

internal static class InstanceLimit
{
    internal const int DefaultMaximum = 3;
    internal const string MaximumVariable = "STRUCTURAL_MCP_CSI_MAX_INSTANCES";
    private static readonly string[] Products = ["ETABS", "SAP2000", "SAFE", "CSiBridge"];

    private static string HowToChange(int value) =>
        $"[Environment]::SetEnvironmentVariable('{MaximumVariable}', '{value}', 'User')";

    internal static int Maximum(string? setting) => string.IsNullOrWhiteSpace(setting) ? DefaultMaximum :
        int.TryParse(setting, out int value) && value > 0 ? value :
        throw new McpException($"invalid_input: {MaximumVariable} must be a positive integer (default {DefaultMaximum}), but is '{setting}'. " +
            $"To correct it, run in PowerShell: {HowToChange(DefaultMaximum)}. It applies to the next model opened, without a restart.");

    // The Windows user setting wins: it is read fresh at every launch, while the value this process
    // inherited from the client is a copy made when the client started.
    internal static int Maximum(string? process, string? user) => Maximum(string.IsNullOrWhiteSpace(user) ? process : user);

    private static int Maximum()
    {
        string? user = null;
        try { user = Environment.GetEnvironmentVariable(MaximumVariable, EnvironmentVariableTarget.User); }
        catch (System.Security.SecurityException) { }
        return Maximum(Environment.GetEnvironmentVariable(MaximumVariable), user);
    }

    internal readonly record struct RunningProgram(string Product, int? Major, int Pid);

    /// <summary>The running programs that share a license seat with a new one: same product and major
    /// version. A program whose version cannot be read counts for its product.</summary>
    internal static RunningProgram[] Counted(IEnumerable<RunningProgram> running, string product, int? major) =>
        running.Where(p => StringComparer.OrdinalIgnoreCase.Equals(p.Product, product) &&
            (p.Major is null || major is null || p.Major == major)).ToArray();

    internal static string LimitReached(RunningProgram[] counted, string product, int? major, int max)
    {
        string name = major is { } m ? $"{product} {m}" : product;
        string pids = string.Join(", ", counted.Select(p => p.Major is null ? $"{p.Pid} (version unknown)" : p.Pid.ToString()));
        return $"{counted.Length} {name} program(s) are already running (process IDs {pids}); the limit is {max} per product version. " +
            "Programs the user opened by hand count too. One license seat covers 3 running programs of one product version; a further one takes another seat. " +
            "Close one, or reuse an existing session. To raise the limit, ask the user, then run in PowerShell: " +
            $"{HowToChange(Math.Max(max, counted.Length) + 1)}. It is permanent and applies to the next model opened, without a restart.";
    }

    private static List<RunningProgram> RunningPrograms()
    {
        var found = new List<RunningProgram>();
        foreach (string product in Products)
            foreach (var process in Process.GetProcessesByName(product))
                using (process)
                {
                    try
                    {
                        if (process.HasExited) continue;
                        int? major = process.MainModule?.FileVersionInfo.FileMajorPart;
                        found.Add(new(product, major > 0 ? major : null, process.Id));
                    }
                    // The process ended meanwhile, or Windows does not let us read it (for example it runs elevated).
                    catch (InvalidOperationException) { }
                    catch (System.ComponentModel.Win32Exception) { found.Add(new(product, null, process.Id)); }
                }
        return found;
    }

    // Serialize the capacity check and launch across stdio servers on this desktop.
    // Count the running programs of the same product and major version, including manually
    // opened or orphaned ones: they occupy the same license seat. Never terminate an unidentified process.
    internal static T Launch<T>(Installation installation, Func<T> launch)
    {
        using var mutex = new Mutex(false, @"Local\structural-mcp-csi-instance-launch");
        bool held = false;
        try
        {
            try { held = mutex.WaitOne(TimeSpan.FromSeconds(30)); }
            catch (AbandonedMutexException) { held = true; }
            if (!held) throw new McpException("instance_starting: Another CSI instance is starting. Retry when it finishes.");
            int max = Maximum();
            int? major = installation.ExecutableVersion?.Major;
            var counted = Counted(RunningPrograms(), installation.Product, major);
            if (counted.Length >= max) throw new McpException($"instance_limit: {LimitReached(counted, installation.Product, major, max)}");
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
