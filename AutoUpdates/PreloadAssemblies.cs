using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

namespace CsiMcp;

/// <summary>
/// .NET loads an assembly when it is first needed, by its path. Started through the "current" junction,
/// a server that keeps running while an update switches the junction would load the rest of its files
/// from the new version. So load all of them at startup: about 0.1 s and 9 MB, in the background.
/// </summary>
internal static class PreloadAssemblies
{
    internal static Task? StartIfBehindJunction(string folder)
    {
        try { return IsJunction(folder) ? Task.Run(() => Load(folder)) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static bool IsJunction(string folder) =>
        new DirectoryInfo(Path.TrimEndingDirectorySeparator(folder)) is { Exists: true } info && info.Attributes.HasFlag(FileAttributes.ReparsePoint);

    private static void Load(string folder)
    {
        var managed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? "").Split(Path.PathSeparator))
        {
            if (!path.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) continue;
            managed.Add(path);
            Try(() => AssemblyLoadContext.Default.LoadFromAssemblyPath(path)); // fails for the core library, which is loaded already
        }
        // Translated messages of .NET, in the language Windows is set to.
        for (var culture = CultureInfo.CurrentUICulture; culture.Name.Length > 0; culture = culture.Parent)
        {
            string translations = Path.Combine(folder, culture.Name);
            if (!Directory.Exists(translations)) continue;
            foreach (string path in Directory.GetFiles(translations, "*.resources.dll"))
                Try(() => AssemblyLoadContext.Default.LoadFromAssemblyPath(path));
        }
        foreach (string path in Directory.GetFiles(folder, "*.dll"))
            if (!managed.Contains(path)) NativeLibrary.TryLoad(path, out _);
    }

    private static void Try(Action load)
    {
        try { load(); }
        catch (Exception ex) when (ex is IOException or BadImageFormatException) { }
    }
}
