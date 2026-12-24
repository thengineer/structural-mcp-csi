using System.Runtime.CompilerServices;

namespace CsiMcp.Tests;

internal static class TestLog
{
    // Tests make tools fail on purpose. Keep that out of the developer's own server log.
    [ModuleInitializer]
    internal static void Redirect() => Environment.SetEnvironmentVariable(LocalLog.PathVariable,
        Path.Combine(Path.GetTempPath(), "structural-mcp-csi-tests", $"server-{Environment.ProcessId}.log"));
}
