using System.Globalization;
using System.Text;

namespace CsiMcp;

// Monthly and weekly active-install counting without any identifier. Monthly: at most one "cohort_ping" per
// install (OS user profile) per UTC month, carrying the month, the install's cohort (the month it first
// reported) and the Windows region setting. Comparing a cohort's count across months gives retention;
// the cohort is shared by every install that started that month, so it identifies no one.
// Weekly: the same with one "weekly_ping" per ISO week, without the country.
// The local marker holds the last month or week reported and the cohort, one per line; it never leaves the machine.
internal sealed class CohortPing
{
    internal const string EventName = "cohort_ping";
    internal const string WeeklyEventName = "weekly_ping";
    internal const string DistinctId = "cohort";
    internal const string UnknownCountry = "ZZ";

    private readonly string _markerPath;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<string?> _region;
    private readonly string? _monthlyMarker; // only for the weekly ping
    private string? _reported;
    private int _running;

    internal CohortPing(string markerPath, Func<DateTimeOffset>? clock = null, Func<string?>? region = null, string? monthlyMarker = null)
    {
        _monthlyMarker = monthlyMarker;
        _markerPath = markerPath;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _region = region ?? CurrentRegion;
    }

    internal static string DefaultMarker() =>
        Environment.GetEnvironmentVariable("STRUCTURAL_MCP_CSI_COHORT_PATH") is { Length: > 0 } path ? path
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "structural-mcp-csi", "cohort-ping");

    internal static CohortPing FromEnvironment() => new(DefaultMarker());

    /// <summary>Counts the weeks in which a tool was used. Its marker is next to the monthly one, whose start month it reports.</summary>
    internal static CohortPing Weekly(string monthlyMarker, Func<DateTimeOffset>? clock = null) =>
        new(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(monthlyMarker))!, "weekly-ping"), clock, null, monthlyMarker);

    /// <summary>The month this installation first used a tool, "none" if it never did, or "unknown" if that can't be read now.</summary>
    internal static string CohortOf(string monthlyMarker)
    {
        try
        {
            string[] lines = File.ReadAllText(monthlyMarker).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            return lines.LastOrDefault(IsMonth) ?? "none";
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return "none"; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "unknown"; }
    }

    internal static string Week(DateTimeOffset now) => string.Create(CultureInfo.InvariantCulture,
        $"{ISOWeek.GetYear(now.UtcDateTime)}-W{ISOWeek.GetWeekOfYear(now.UtcDateTime):00}");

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
        var now = _clock();
        string period = _monthlyMarker is null ? Month(now) : Week(now);
        if (Volatile.Read(ref _reported) == period || Interlocked.Exchange(ref _running, 1) != 0) return Task.CompletedTask;
        return RunAsync(now, period, send, tagged, cancellationToken);
    }

    private async Task RunAsync(DateTimeOffset now, string period, Func<TelemetryEvent, CancellationToken, Task> send, bool tagged, CancellationToken cancellationToken)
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
            bool weekly = _monthlyMarker is not null;
            string month = Month(now);
            string known = weekly ? CohortOf(_monthlyMarker!) : "none";
            if (known == "unknown") return; // another server is writing it; the next tool run tries again
            string? reported = stored.Length > 0 && (weekly || IsMonth(stored[0])) ? stored[0] : null;
            // Markers written before cohorts existed hold only a month: the closest known start.
            string cohort = weekly ? IsMonth(known) ? known : month
                : stored.Length > 1 && IsMonth(stored[1]) ? stored[1] : reported ?? month;
            if (reported != period)
            {
                // Timestamp is the start of the month or week so the event cannot be correlated with session events by time.
                var day = now.UtcDateTime.Date;
                var start = new DateTimeOffset(weekly ? day.AddDays(-(((int)day.DayOfWeek + 6) % 7)) : new DateTime(day.Year, day.Month, 1), TimeSpan.Zero);
                var properties = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["distinct_id"] = DistinctId,
                    ["server_name"] = "csi",
                    ["server_version"] = ServerVersion.Current,
                    [weekly ? "week" : "month"] = period,
                    ["cohort"] = cohort,
                    ["$geoip_disable"] = true,
                    ["$process_person_profile"] = false
                };
                if (!weekly) properties["country"] = NormalizeCountry(_region());
                if (tagged) properties["internal"] = true;
                await send(new(weekly ? WeeklyEventName : EventName, start, properties), cancellationToken);
                marker.SetLength(0);
                byte[] bytes = Encoding.UTF8.GetBytes($"{period}\n{cohort}");
                await marker.WriteAsync(bytes, cancellationToken);
                await marker.FlushAsync(cancellationToken);
            }
            Volatile.Write(ref _reported, period);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Net.Http.HttpRequestException or OperationCanceledException) { }
        finally { Volatile.Write(ref _running, 0); }
    }
}
