using System.Text.Json;
using ModelContextProtocol;
using Xunit;

namespace CsiMcp.Tests;

public class FeedbackTests
{
    [Fact]
    public async Task AppendingPreservesAnExistingRecordWithoutATrailingNewline()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "{\"old\":true}");
            var receipt = await FeedbackTool.AppendAsync(path, "goal", "gap", "outcome", null, null, default);
            string[] lines = File.ReadAllLines(path);
            Assert.Equal(2, lines.Length);
            Assert.Equal("{\"old\":true}", lines[0]);
            using var entry = JsonDocument.Parse(lines[1]);
            Assert.Equal(receipt.RequestId, entry.RootElement.GetProperty("requestId").GetGuid());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task ConcurrentRequestsProduceOneCompleteJsonLinePerReceipt()
    {
        var folder = Directory.CreateTempSubdirectory();
        string path = Path.Combine(folder.FullName, "feedback.jsonl");
        var sessionId = Guid.NewGuid();
        try
        {
            await Assert.ThrowsAsync<McpException>(() => FeedbackTool.AppendAsync(path, " ", "gap", "outcome", null, null, default));
            Assert.False(File.Exists(path));
            var calls = Enumerable.Range(0, 12).Select(i => Task.Run(() =>
                FeedbackTool.AppendAsync(path, $"goal {i}", "line one\nline two", "outcome", "∆", sessionId, default)));
            var receipts = await Task.WhenAll(calls);
            var saved = new HashSet<Guid>();
            foreach (string line in File.ReadAllLines(path))
            {
                using var doc = JsonDocument.Parse(line);
                var record = doc.RootElement;
                Assert.True(saved.Add(record.GetProperty("requestId").GetGuid()));
                Assert.Equal("line one\nline two", record.GetProperty("gap").GetString());
                Assert.Equal("∆", record.GetProperty("example").GetString());
                Assert.Equal(sessionId, record.GetProperty("sessionId").GetGuid());
                Assert.Equal(TimeSpan.Zero, record.GetProperty("timestampUtc").GetDateTimeOffset().Offset);
                Assert.Equal(ServerVersion.Current, record.GetProperty("serverVersion").GetString());
            }
            Assert.Equal(receipts.Length, saved.Count);
            Assert.True(saved.SetEquals(receipts.Select(r => r.RequestId)));
        }
        finally { File.Delete(path); folder.Delete(); }
    }
}
