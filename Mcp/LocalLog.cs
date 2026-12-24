using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace CsiMcp;

/// <summary>
/// Full error messages, stack traces and launch steps, kept only on this computer. Contains paths and
/// model names, so nothing here is ever sent. Writing must never make a tool call fail.
/// </summary>
internal sealed class LocalLog(string? path, long maximumBytes = 2 * 1024 * 1024)
{
    internal const string PathVariable = "STRUCTURAL_MCP_CSI_LOG_PATH";
    private readonly object _writing = new();

    internal static LocalLog Default { get; } = new(DefaultPath());

    internal string? Path => path;

    private static string? DefaultPath()
    {
        try
        {
            string? chosen = Environment.GetEnvironmentVariable(PathVariable);
            if (!string.IsNullOrWhiteSpace(chosen)) return System.IO.Path.GetFullPath(chosen);
            string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return root.Length == 0 ? null : System.IO.Path.Combine(root, "structural-mcp-csi", "logs", "server.log");
        }
        catch (Exception) { return null; }
    }

    internal void Write(string text)
    {
        if (path is null) return;
        try
        {
            byte[] entry = Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture,
                $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [{Environment.ProcessId}] {text}{Environment.NewLine}"));
            lock (_writing)
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                // One older file is kept, so the log never takes more than about twice the limit.
                if (new FileInfo(path) is { Exists: true } current && current.Length + entry.Length > maximumBytes)
                {
                    try { File.Move(path, path + ".old", overwrite: true); }
                    catch (IOException) { /* Another server is writing; it or the next entry rotates. */ }
                }
                using var file = OpenWriter();
                file.Write(entry);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            Debug.WriteLine(ex);
        }
    }

    // Several servers can share the file. One writer at a time keeps every entry: .NET appends at the
    // position it saw when opening, so two open writers would overwrite each other.
    private FileStream OpenWriter()
    {
        for (int retry = 0; ; retry++)
        {
            try { return new FileStream(path!, FileMode.Append, FileAccess.Write, FileShare.Read | FileShare.Delete); }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33 && retry < 50) { Thread.Sleep(10); }
        }
    }

    internal void Error(ToolCall call, string code, double milliseconds, Exception error) => Write(string.Create(CultureInfo.InvariantCulture,
        $"ERROR {call.Tool} {code} after {milliseconds:0} ms, server {ServerVersion.Current}, {call.Installation?.Id ?? "no CSI program"} {call.Installation?.ExecutableVersion}{Environment.NewLine}{error}"));
}
