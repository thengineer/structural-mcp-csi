using System.Text.Json;

namespace CsiMcp;

/// <summary>What has to survive a restart. Shared by all servers of this Windows user, so every change is a locked read and write.</summary>
internal sealed class UpdateState(string folder)
{
    internal const string PathVariable = "STRUCTURAL_MCP_CSI_UPDATES_PATH";

    /// <param name="LastCheck">Day (UTC) of the last check, such as 2027-01-31.</param>
    /// <param name="Available">An approved version the user has to install by hand.</param>
    /// <param name="Told">The last version the user was told about.</param>
    /// <param name="UpdatedFrom">Set by a self-update until the user was told.</param>
    internal sealed record Data(string? LastCheck = null, string? Available = null, string? Told = null, string? UpdatedFrom = null, string? UpdatedTo = null);

    internal static UpdateState FromEnvironment() => new(
        Environment.GetEnvironmentVariable(PathVariable) is { Length: > 0 } path ? path
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "structural-mcp-csi", "updates"));

    internal string ToolUsed => Path.Combine(folder, "tool-used");

    /// <summary>Held during a check and update, so parallel servers don't do the same work. Null when another one has it.</summary>
    internal FileStream? TryLock()
    {
        try
        {
            Directory.CreateDirectory(folder);
            return new FileStream(Path.Combine(folder, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal Data? Read()
    {
        Data? read = null;
        Change(data => { read = data; return null; });
        return read;
    }

    /// <summary>Returns false when nothing was changed: the change returned null, or the file could not be used.</summary>
    internal bool Change(Func<Data, Data?> change)
    {
        for (int retry = 0; ; retry++)
        {
            try
            {
                Directory.CreateDirectory(folder);
                using var file = new FileStream(Path.Combine(folder, "state.json"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                Data data;
                try { data = file.Length == 0 ? new() : JsonSerializer.Deserialize<Data>(file) ?? new(); }
                catch (JsonException) { data = new(); }
                if (change(data) is not { } changed) return false;
                file.SetLength(0);
                JsonSerializer.Serialize(file, changed);
                return true;
            }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33 && retry < 20) { Thread.Sleep(10); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    /// <summary>Notes that a tool ran since the last check. Says only that, not which or when.</summary>
    internal void MarkUsed()
    {
        try
        {
            if (File.Exists(ToolUsed)) return;
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(ToolUsed, []);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
