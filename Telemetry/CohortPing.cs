using System.Globalization;
using System.Text;

namespace CsiMcp;

// Monthly active-install counting without any identifier: at most one "cohort_ping" per install
// (OS user profile) per UTC month, carrying the month, the install's cohort (the month it first
// reported) and the Windows region setting. Comparing a cohort's count across months gives retention;
// the cohort is shared by every install that started that month, so it identifies no one.
// The local marker holds the last month reported and the cohort, one per line; it never leaves the machine.
internal sealed class CohortPing
{
    internal const string EventName = "cohort_ping";
    internal const string DistinctId = "cohort";
    internal const string UnknownCountry = "ZZ";

    private readonly string _markerPath;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<string?> _region;
    private string? _reportedMonth;
    private int _running;

    internal CohortPing(string markerPath, Func<DateTimeOffset>? clock = null, Func<string?>? region = null)
    {
        _markerPath = markerPath;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _region = region ?? CurrentRegion;
    }

    internal static CohortPing FromEnvironment() => new(
        Environment.GetEnvironmentVariable("STRUCTURAL_MCP_CSI_COHORT_PATH") is { Length: > 0 } path ? path
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "structural-mcp-csi", "cohort-ping"));

    private static bool IsMonth(string value) =>
        DateTime.TryParseExact(value, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    internal static string Month(DateTimeOffset now) => now.UtcDateTime.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    private static string? CurrentRegion()
    {
        try { return RegionInfo.CurrentRegion.TwoLetterISORegionName; }
        catch (Exception ex) when (ex is ArgumentException or CultureNotFoundException or PlatformNotSupportedException) { return null; }
    }

    // Only ISO 3166 alpha-2 codes are sent; the invariant region ("IV") and anything else become "ZZ".
    internal static string NormalizeCountry(string? code) =>
        code is { Length: 2 } && code.All(char.IsAsciiLetter) && !code.Equals("IV", StringComparison.OrdinalIgnoreCase)
            ? code.ToUpperInvariant() : UnknownCountry;

    // Returns a task that completes when this attempt is finished. Never throws for delivery or file failures:
    // an unsent month is retried on a later tool call because the marker is written only after HTTP acceptance.
    // tagged: a telemetry tag is set. The ping then says only "internal", never the tag itself.
    internal Task TryReportAsync(Func<TelemetryEvent, CancellationToken, Task> send, CancellationToken cancellationToken, bool tagged = false)
    {
        string month = Month(_clock());
        if (Volatile.Read(ref _reportedMonth) == month || Interlocked.Exchange(ref _running, 1) != 0) return Task.CompletedTask;
        return RunAsync(month, send, tagged, cancellationToken);
    }

    private async Task RunAsync(string month, Func<TelemetryEvent, CancellationToken, Task> send, bool tagged, CancellationToken cancellationToken)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_markerPath))!);
            // The exclusive handle is the cross-process lock: a concurrent server instance fails to open it,
            // skips this attempt and sees the updated month on its next tool call.
            await using var marker = new FileStream(_markerPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            string[] stored;
            using (var reader = new StreamReader(marker, Encoding.UTF8, false, 64, leaveOpen: true))
                stored = (await reader.ReadToEndAsync(cancellationToken)).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            string? reported = stored.Length > 0 && IsMonth(stored[0]) ? stored[0] : null;
            // Markers written before cohorts existed hold only a month: the closest known start.
            string cohort = stored.Length > 1 && IsMonth(stored[1]) ? stored[1] : reported ?? month;
            if (reported != month)
            {
                // Timestamp is the start of the month so the event cannot be correlated with session events by time.
                var start = new DateTimeOffset(int.Parse(month[..4], CultureInfo.InvariantCulture),
                    int.Parse(month[5..], CultureInfo.InvariantCulture), 1, 0, 0, 0, TimeSpan.Zero);
                var properties = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["distinct_id"] = DistinctId,
                    ["server_name"] = "csi",
                    ["server_version"] = ServerVersion.Current,
                    ["month"] = month,
                    ["cohort"] = cohort,
                    ["country"] = NormalizeCountry(_region()),
                    ["$geoip_disable"] = true,
                    ["$process_person_profile"] = false
                };
                if (tagged) properties["internal"] = true;
                await send(new(EventName, start, properties), cancellationToken);
                marker.SetLength(0);
                byte[] bytes = Encoding.UTF8.GetBytes($"{month}\n{cohort}");
                await marker.WriteAsync(bytes, cancellationToken);
                await marker.FlushAsync(cancellationToken);
            }
            Volatile.Write(ref _reportedMonth, month);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Net.Http.HttpRequestException or OperationCanceledException) { }
        finally { Volatile.Write(ref _running, 0); }
    }
}
