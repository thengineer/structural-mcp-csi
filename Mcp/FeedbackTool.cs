using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace CsiMcp;

public sealed record FeatureReceipt(Guid RequestId, bool QueuedForPostHog = false);

[McpServerToolType]
public sealed class FeedbackTool
{
    [McpServerTool(Name = "request_feature", ReadOnly = false, Destructive = false),
     Description("Record a local feature request when a missing capability blocks a task or forces a workaround. Returns a request ID. Ask the user for explicit approval of the exact feedback text before sharing it with the maintainers via EU PostHog. Describe only product functionality; do not include personal, confidential, or project-specific information. An open model is optional.")]
    public static async Task<FeatureReceipt> RequestFeatureAsync(
        [Description("What were you trying to accomplish?")] string goal,
        [Description("What did you try, and where did the available tools fall short?")] string gap,
        [Description("What result would have let you finish?")] string neededOutcome,
        TelemetryService telemetry,
        [Description("Optional example of the input or expected result.")] string? example = null,
        Guid? sessionId = null,
        [Description("True only if the user explicitly approved transmitting this exact feedback text to the maintainers via PostHog; otherwise it stays local. Cloud submission requires telemetry enabled and at most 4000 characters per field; detected IP addresses stay local.")]
        bool shareWithMaintainers = false, CancellationToken cancellationToken = default)
    {
        string? path = Environment.GetEnvironmentVariable("CSI_MCP_FEEDBACK_PATH");
        if (string.IsNullOrWhiteSpace(path))
        {
            string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (root.Length == 0) throw new McpException("Set CSI_MCP_FEEDBACK_PATH to a writable local file. Windows did not supply a local app data directory.");
            path = Path.Combine(root, "csi-mcp", "feedback.jsonl");
        }
        var receipt = await AppendAsync(path, goal, gap, neededOutcome, example, sessionId, cancellationToken);
        return receipt with { QueuedForPostHog = telemetry.RecordFeedback(receipt.RequestId, goal, gap, neededOutcome, example, shareWithMaintainers) };
    }

    internal static async Task<FeatureReceipt> AppendAsync(string path, string goal, string gap, string neededOutcome,
        string? example, Guid? sessionId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(goal) || string.IsNullOrWhiteSpace(gap) || string.IsNullOrWhiteSpace(neededOutcome))
            throw new McpException("Supply a nonempty goal, gap, and neededOutcome.");

        var requestId = Guid.NewGuid();
        var entry = new { requestId, timestampUtc = DateTimeOffset.UtcNow,
            serverVersion = ServerVersion.Current,
            goal, gap, neededOutcome, example, sessionId };
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(entry);
        path = Path.GetFullPath(path);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // Clients can launch several stdio servers. Hold the OS write lock for the entire record.
            using var stream = await OpenWriterAsync(path, cancellationToken);
            long start = stream.Length;
            try
            {
                if (start > 0)
                {
                    // A valid pre-existing JSONL file may omit its final newline.
                    stream.Position = start - 1;
                    if (stream.ReadByte() != '\n') stream.WriteByte((byte)'\n');
                }
                await stream.WriteAsync(data, cancellationToken);
                stream.WriteByte((byte)'\n');
                stream.Flush(flushToDisk: true);
            }
            catch
            {
                stream.SetLength(start);
                throw;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new McpException($"Could not write local feedback at '{path}': {ex.Message}", ex);
        }
        return new(requestId);
    }

    private static async Task<FileStream> OpenWriterAsync(string path, CancellationToken cancellationToken)
    {
        for (int retry = 0; ; retry++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read); }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33 && retry < 60)
            {
                // Retry Windows sharing violations. Disk-full and access errors need a real error response.
                await Task.Delay(50, cancellationToken);
            }
        }
    }
}
