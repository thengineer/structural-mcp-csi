using System.Reflection;

namespace CsiMcp;

internal static class ServerVersion
{
    // AssemblyVersion is numeric and drops prerelease labels such as "-dev.1".
    internal static string Current { get; } = typeof(ServerVersion).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
}
