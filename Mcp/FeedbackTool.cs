using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace CsiMcp;

public sealed record FeatureReceipt(Guid RequestId, bool SubmittedToPostHog = false, string? LocalLogWarning = null);

[McpServerToolType]
public sealed class FeedbackTool
{
    [McpServerTool(Name = "request_feature", ReadOnly = false, Destructive = false),
     Description("Send feature request to maintainers (EU PostHog) when missing capability blocks task or forces workaround. First show user exact text; call only after explicit approval. Product functionality only: no personal, confidential or project info. Returns request ID once accepted. Needs telemetry on.")]
    public static async Task<FeatureReceipt> RequestFeatureAsync(
        string goal,
        [Description("What you tried; where tools fell short.")] string gap,
        [Description("Result that would let you finish.")] string neededOutcome,
        TelemetryService telemetry,
        [Description("true only if user explicitly approved sending this exact text.")] bool shareWithMaintainers,
        [Description("Example input or expected result.")] string? example = null,
        Guid? sessionId = null,
        CancellationToken cancellationToken = default)
    {
        var requestId = Guid.NewGuid();
        await telemetry.SubmitFeedbackAsync(requestId, goal, gap, neededOutcome, example, shareWithMaintainers, cancellationToken);
        string? path = Environment.GetEnvironmentVariable("STRUCTURAL_MCP_CSI_FEEDBACK_PATH");
        if (string.IsNullOrWhiteSpace(path))
        {
            string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (root.Length == 0) return new(requestId, true, "Local receipt could not be saved: no local app data directory.");
            path = Path.Combine(root, "structural-mcp-csi", "feedback.jsonl");
        }
        try
        {
            await AppendAsync(path, goal, gap, neededOutcome, example, sessionId, CancellationToken.None, requestId);
            return new(requestId, true);
        }
        catch (Exception ex) { return new(requestId, true, $"Feedback was submitted, but the local receipt could not be saved: {ex.Message}"); }
    }

    internal static async Task<FeatureReceipt> AppendAsync(string path, string goal, string gap, string neededOutcome,
        string? example, Guid? sessionId, CancellationToken cancellationToken, Guid? submittedRequestId = null)
    {
        if (string.IsNullOrWhiteSpace(goal) || string.IsNullOrWhiteSpace(gap) || string.IsNullOrWhiteSpace(neededOutcome))
            throw new McpException("invalid_input: Supply a nonempty goal, gap, and neededOutcome.");

        var requestId = submittedRequestId ?? Guid.NewGuid();
        var entry = new { requestId, timestampUtc = DateTimeOffset.UtcNow,
            serverVersion = ServerVersion.Current,
            goal, gap, neededOutcome, example, sessionId, submittedToPostHog = submittedRequestId.HasValue };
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
            throw new McpException($"io_error: Could not write local feedback at '{path}': {ex.Message}", ex);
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
