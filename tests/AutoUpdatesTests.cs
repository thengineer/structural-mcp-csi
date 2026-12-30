using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace CsiMcp.Tests;

public sealed class AutoUpdatesTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "structural-mcp-csi-tests", Guid.NewGuid().ToString("N"));
    private readonly ECDsa _main = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly ECDsa _spare = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private DateTimeOffset _now = new(2027, 1, 20, 9, 30, 0, TimeSpan.Zero);

    private string Root => Path.Combine(_folder, "app");
    private UpdateState State => new(Path.Combine(_folder, "state"));
    private string MonthlyMarker => Path.Combine(_folder, "cohort-ping");
    private string[] Keys => [_main.ExportSubjectPublicKeyInfoPem(), _spare.ExportSubjectPublicKeyInfoPem()];

    public void Dispose()
    {
        _main.Dispose();
        _spare.Dispose();
        if (Directory.Exists(Path.Combine(Root, "current"))) Directory.Delete(Path.Combine(Root, "current"));
        if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
    }

    /// <summary>GitHub and PostHog in one, so a test sees every request a server would make.</summary>
    private sealed class Internet : HttpMessageHandler
    {
        internal ConcurrentDictionary<string, byte[]> Files { get; } = new();
        internal ConcurrentQueue<string> Requests { get; } = new();
        internal ConcurrentQueue<JsonElement> Events { get; } = new();
        internal ConcurrentQueue<string> Bodies { get; } = new();
        internal Func<Task>? BeforeAnswer { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string address = request.RequestUri!.AbsoluteUri;
            if (address == "https://eu.i.posthog.com/batch/")
            {
                string body = await request.Content!.ReadAsStringAsync(cancellationToken);
                Bodies.Enqueue(body);
                using var doc = JsonDocument.Parse(body);
                foreach (var e in doc.RootElement.GetProperty("batch").EnumerateArray()) Events.Enqueue(e.Clone());
                return new(HttpStatusCode.OK);
            }
            Requests.Enqueue(address);
            if (BeforeAnswer is not null) await BeforeAnswer().WaitAsync(cancellationToken);
            return Files.TryGetValue(address, out var file) ? new(HttpStatusCode.OK) { Content = new ByteArrayContent(file) } : new(HttpStatusCode.NotFound);
        }

        internal JsonElement[] Named(string name) => [.. Events.Where(e => e.GetProperty("event").GetString() == name).Select(e => e.GetProperty("properties"))];
    }

    private static byte[] Approval(ECDsa key, string version, string hash, DateTimeOffset approvedAt, string product = "structural-mcp-csi", Func<byte[], byte[]>? alter = null)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new { product, version, zipSha256 = hash, approvedAt });
        byte[] signature = key.SignData(payload, HashAlgorithmName.SHA256);
        return JsonSerializer.SerializeToUtf8Bytes(new { payload = Convert.ToBase64String(alter?.Invoke(payload) ?? payload), signature = Convert.ToBase64String(signature) });
    }

    private static byte[] Zip(string content = "new")
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
        using (var writer = new StreamWriter(zip.CreateEntry("structural-mcp-csi.exe").Open())) writer.Write(content);
        return stream.ToArray();
    }

    private static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private void Publish(Internet internet, string version, byte[]? zip = null, string? hash = null, ECDsa? key = null)
    {
        zip ??= Zip();
        internet.Files[UpdateService.ApprovalAddress.AbsoluteUri] = Approval(key ?? _main, version, hash ?? Hash(zip), _now.AddHours(-1));
        internet.Files[UpdateService.ZipAddress(version).AbsoluteUri] = zip;
    }

    private Install ScriptInstall(params string[] versions)
    {
        foreach (string version in versions)
        {
            string folder = Path.Combine(Root, "versions", version);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "structural-mcp-csi.exe"), version);
        }
        string current = Path.Combine(Root, "current");
        if (!Directory.Exists(current))
        {
            using var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{current}\" \"{Path.Combine(Root, "versions", versions[^1])}\"")
                { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
            mklink.WaitForExit();
        }
        return Install.Detect(current + @"\");
    }

    private async Task<Internet> Check(Install install, string current, Internet internet, bool starts = true, string? telemetry = null, int toolRuns = 0,
        bool updates = true, CancellationToken cancellationToken = default)
    {
        using var client = new HttpClient(internet, disposeHandler: false);
        var options = new TelemetryOptions(telemetry, "phc_test", null);
        using var service = new TelemetryService(options, new PostHogClient(client, options), NullLogger<TelemetryService>.Instance,
            new CohortPing(MonthlyMarker, () => _now, () => "US"), CohortPing.Weekly(MonthlyMarker, () => _now), new UpdateFacts(install, updates, State, MonthlyMarker));
        await service.StartAsync(default);
        for (int i = 0; i < toolRuns; i++) service.RecordToolCall("list_sessions", 1, ToolOutcome.Success);
        using var updater = new UpdateService(install, new(true, current), State, new UpdateNotice(State, install, current), service, client, Keys)
        {
            Clock = () => _now, Starts = (_, _, _) => Task.FromResult(starts)
        };
        try { if (updates) await updater.CheckAsync(cancellationToken); }
        finally { await service.StopAsync(default); }
        return internet;
    }

    [Theory]
    [InlineData("0.7.0", "0.6.0", true)]
    [InlineData("0.10.0", "0.9.9", true)]
    [InlineData("0.7.0", "0.7.0-beta.1", true)]
    [InlineData("0.7.0", "0.7.0", false)]
    [InlineData("0.6.0", "0.7.0", false)]
    [InlineData("0.6.0", "0.7.0-beta.1", false)]
    [InlineData("0.7.0", "garbage", false)]
    [InlineData("0.7.0-beta.1", "0.6.0", false)] // only stable versions are approved
    public void OnlyNewerStableVersionsCount(string approved, string installed, bool expected) => Assert.Equal(expected, Versions.IsNewer(approved, installed));

    [Theory]
    [InlineData(null, "0.7.0", true)]
    [InlineData("true", "0.7.0", true)]
    [InlineData("false", "0.7.0", false)]
    [InlineData("garbage", "0.7.0", false)]
    [InlineData(null, "0.7.0-beta.1", true)]
    [InlineData(null, "0.2.0-dev.5", false)]
    [InlineData(null, "0.6.0-local.20261207T031500.ga1b2c3d", false)]
    public void UpdatesAreOnForReleasesUnlessTurnedOff(string? setting, string version, bool expected) =>
        Assert.Equal(expected, UpdateSettings.Create(setting, version).Enabled);

    [Fact]
    public void OnlyTheMaintainersKeysApprove()
    {
        using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string hash = new('a', 64);
        Assert.Equal("0.7.0", ApprovedVersion.Read(Approval(_main, "0.7.0", hash, _now), Keys)?.Version);
        Assert.Equal(_now, ApprovedVersion.Read(Approval(_spare, "0.7.0", hash, _now), Keys)?.ApprovedAt);
        Assert.Null(ApprovedVersion.Read(Approval(stranger, "0.7.0", hash, _now), Keys));
        Assert.Null(ApprovedVersion.Read(Approval(_main, "0.7.0", hash, _now), []));
        Assert.Null(ApprovedVersion.Read(Approval(_main, "0.7.0", hash, _now, alter: p => Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(p).Replace("0.7.0", "0.8.0"))), Keys));
        Assert.Null(ApprovedVersion.Read(Approval(_main, "0.7.0", hash, _now, product: "another-program"), Keys));
        Assert.Null(ApprovedVersion.Read(Approval(_main, "0.7.0-beta.1", hash, _now), Keys));
        Assert.Null(ApprovedVersion.Read(Approval(_main, "0.7.0", @"..\x", _now), Keys));
        foreach (string text in new[] { "", "{}", "[]", "null", "404: Not Found", """{"payload":"!","signature":1}""" })
            Assert.Null(ApprovedVersion.Read(Encoding.UTF8.GetBytes(text), Keys));
    }

    [Fact]
    public void KeysAreReadFromThePemFile() =>
        Assert.Equal(Keys, ApprovedVersion.SplitKeys("Main key\n" + Keys[0] + "\nSpare key\n" + Keys[1] + "\n"));

    [Fact]
    public void KnowsHowItWasInstalled()
    {
        Assert.Equal(InstallKind.Script, ScriptInstall("0.6.0").Kind);
        Assert.Equal(InstallKind.Other, Install.Detect(Path.Combine(Root, "versions", "0.6.0")).Kind); // a client registered with this folder never sees "current"
        Assert.Equal(InstallKind.ClaudeDesktop, Install.Detect(@"C:\x\Claude\Claude Extensions\local.structural-mcp-csi\server\").Kind);
        Assert.Equal(InstallKind.ClaudePlugin, Install.Detect(@"C:\x\.claude\plugins\mcpb\ea42ec63\server\").Kind);
        Assert.Equal(InstallKind.Other, Install.Detect(@"C:\tools\current\").Kind);
    }

    [Fact]
    public async Task ScriptInstallUsesTheApprovedVersionFromTheNextStart()
    {
        var install = ScriptInstall("0.4.0", "0.5.0", "0.6.0");
        using var internet = new Internet();
        Publish(internet, "0.7.0");
        await Check(install, "0.6.0", internet);

        Assert.Equal("0.7.0", install.InstalledVersion);
        Assert.Equal("new", File.ReadAllText(Path.Combine(Root, "current", "structural-mcp-csi.exe")));
        Assert.Equal(["0.6.0", "0.7.0"], Directory.GetDirectories(install.Versions).Select(Path.GetFileName).Order());
        var update = Assert.Single(internet.Named("server_update"));
        Assert.Equal(("updated", "0.6.0", "0.7.0", "script"), (update.GetProperty("result").GetString(), update.GetProperty("from_version").GetString(),
            update.GetProperty("to_version").GetString(), update.GetProperty("install_kind").GetString()));
        // The old server says nothing; the new one says it once.
        Assert.Null(Notice(install, "0.6.0").Take());
        Assert.Contains("updated itself from 0.6.0 to 0.7.0", Notice(install, "0.7.0").Take());
        Assert.Null(Notice(install, "0.7.0").Take());
    }

    private UpdateNotice Notice(Install install, string current)
    {
        var notice = new UpdateNotice(State, install, current);
        notice.Refresh();
        return notice;
    }

    [Fact]
    public async Task AnOldServerThatStillRunsDoesNotTakeANewerInstallationBack()
    {
        var install = ScriptInstall("0.6.0", "0.8.0");
        using var internet = new Internet();
        Publish(internet, "0.7.0");
        await Check(install, "0.6.0", internet); // started before the user installed 0.8.0
        Assert.Equal("0.8.0", install.InstalledVersion);
        Assert.Single(internet.Requests);
        Assert.Empty(internet.Named("server_update"));
    }

    [Theory]
    [InlineData("checksum")]
    [InlineData("start")]
    [InlineData("download")]
    [InlineData("check")]
    [InlineData("stranger")]
    public async Task AFailureKeepsTheInstalledVersionAndNamesOnlyTheStep(string failure)
    {
        var install = ScriptInstall("0.6.0");
        using var internet = new Internet();
        using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Publish(internet, "0.7.0", hash: failure == "checksum" ? new('0', 64) : null, key: failure == "stranger" ? stranger : null);
        if (failure == "download") internet.Files.TryRemove(UpdateService.ZipAddress("0.7.0").AbsoluteUri, out _);
        if (failure == "check") internet.Files[UpdateService.ApprovalAddress.AbsoluteUri] = "<html>Sign in to the company network</html>"u8.ToArray();
        await Check(install, "0.6.0", internet, starts: failure != "start");

        Assert.Equal("0.6.0", install.InstalledVersion);
        Assert.Equal(["0.6.0"], Directory.GetDirectories(install.Versions).Select(Path.GetFileName));
        var update = Assert.Single(internet.Named("server_update"));
        Assert.Equal(("failed", failure == "stranger" ? "check" : failure), (update.GetProperty("result").GetString(), update.GetProperty("step").GetString()));
        Assert.All(internet.Bodies, body => Assert.DoesNotContain("\\", body)); // no path, not even part of one
        // Not again today, but tomorrow.
        int requests = internet.Requests.Count;
        await Check(install, "0.6.0", internet);
        Assert.Equal(requests, internet.Requests.Count);
        _now = _now.AddDays(1);
        Publish(internet, "0.7.0");
        await Check(install, "0.6.0", internet);
        Assert.Equal("0.7.0", install.InstalledVersion);
    }

    [Fact]
    public async Task NothingApprovedYetIsNotAFailure()
    {
        var install = ScriptInstall("0.6.0");
        using var internet = new Internet();
        await Check(install, "0.6.0", internet);
        Assert.Equal("0.6.0", install.InstalledVersion);
        Assert.Empty(internet.Named("server_update"));
        Assert.Single(internet.Named("update_check"));
    }

    [Fact]
    public async Task PinnedInstallationsAreLeftAlone()
    {
        var install = ScriptInstall("0.6.0");
        File.WriteAllText(Path.Combine(Root, "pinned"), "");
        using var internet = new Internet();
        Publish(internet, "0.7.0");
        await Check(install, "0.6.0", internet, toolRuns: 1);
        Assert.Empty(internet.Requests);
        Assert.Equal("0.6.0", install.InstalledVersion);
        Assert.Equal("pinned", Assert.Single(internet.Named("mcp_tool_call")).GetProperty("updates").GetString());
        Assert.Single(internet.Named("weekly_ping"));
    }

    [Fact]
    public async Task TwoServersDoTheWorkOnce()
    {
        var install = ScriptInstall("0.6.0");
        using var internet = new Internet();
        Publish(internet, "0.7.0");
        var hold = new TaskCompletionSource();
        internet.BeforeAnswer = () => hold.Task;
        var first = Check(install, "0.6.0", internet);
        while (internet.Requests.IsEmpty) await Task.Delay(10);
        await Check(install, "0.6.0", internet);
        hold.SetResult();
        await first;
        Assert.Equal(2, internet.Requests.Count); // approval and zip
        Assert.Single(internet.Named("update_check"));
        Assert.Equal("0.7.0", install.InstalledVersion);
    }

    [Fact]
    public async Task AServerClosedDuringTheDownloadLeavesTheCheckToTheNextOne()
    {
        var install = ScriptInstall("0.6.0");
        using var internet = new Internet();
        Publish(internet, "0.7.0");
        using var stop = new CancellationTokenSource();
        internet.BeforeAnswer = () => internet.Requests.Count == 2 ? Task.Delay(Timeout.Infinite) : Task.CompletedTask;
        var check = Check(install, "0.6.0", internet, cancellationToken: stop.Token);
        while (internet.Requests.Count < 2) await Task.Delay(10);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check);
        Assert.Equal("0.6.0", install.InstalledVersion);
        Assert.Equal(["0.6.0"], Directory.GetDirectories(install.Versions).Select(Path.GetFileName));
        Assert.Empty(internet.Named("server_update"));
        internet.BeforeAnswer = null;
        await Check(install, "0.6.0", internet);
        Assert.Equal("0.7.0", install.InstalledVersion);
    }

    [Fact]
    public async Task OtherInstallationsOnlyTellTheUserOnce()
    {
        var desktop = new Install(InstallKind.ClaudeDesktop);
        using var internet = new Internet();
        Publish(internet, "0.7.0");
        await Check(desktop, "0.6.0", internet);
        Assert.Equal(UpdateService.ApprovalAddress.AbsoluteUri, Assert.Single(internet.Requests));
        Assert.Contains("0.7.0 is available", Notice(desktop, "0.6.0").Take());
        Assert.Null(Notice(desktop, "0.6.0").Take());
        _now = _now.AddDays(1);
        Publish(internet, "0.7.0");
        await Check(desktop, "0.6.0", internet);
        Assert.Null(Notice(desktop, "0.6.0").Take());
        _now = _now.AddDays(1);
        Publish(internet, "0.8.0");
        await Check(desktop, "0.6.0", internet);
        Assert.Null(Notice(desktop, "0.8.0").Take()); // already has it
        Assert.Contains("0.8.0 is available", Notice(desktop, "0.6.0").Take());
    }

    [Fact]
    public async Task ClaudeCodeGetsThreeDaysToUpdateThePluginItself()
    {
        var plugin = new Install(InstallKind.ClaudePlugin);
        using var internet = new Internet();
        Publish(internet, "0.7.0"); // approved an hour ago
        await Check(plugin, "0.6.0", internet);
        Assert.Null(Notice(plugin, "0.6.0").Take());
        _now = _now.AddDays(3);
        await Check(plugin, "0.6.0", internet);
        Assert.Contains("Enable auto-update", Notice(plugin, "0.6.0").Take());
    }

    [Fact]
    public async Task DailyCountSaysWhetherToolsWereUsedAndCarriesNoIdentifier()
    {
        var install = new Install(InstallKind.Other);
        using var internet = new Internet();
        Publish(internet, "0.6.0");
        await Check(install, "0.6.0", internet);               // never used
        _now = _now.AddDays(1);
        await Check(install, "0.6.0", internet, toolRuns: 1);  // used before the check
        _now = _now.AddDays(1);
        await Check(install, "0.6.0", internet);               // idle since
        await Check(install, "0.6.0", internet, toolRuns: 1);  // later that day: no second count
        _now = _now.AddDays(1);
        await Check(install, "0.6.0", internet);               // used since the last check

        var counts = internet.Named("update_check");
        Assert.Equal([false, true, false, true], counts.Select(c => c.GetProperty("used").GetBoolean()));
        Assert.Equal("none", counts[0].GetProperty("cohort").GetString());
        Assert.Equal("2027-01", counts[2].GetProperty("cohort").GetString());
        Assert.All(counts, c => Assert.Equal(["$geoip_disable", "$process_person_profile", "cohort", "distinct_id", "install_kind", "server_name", "server_version", "used"],
            c.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)));
        Assert.All(internet.Events.Where(e => e.GetProperty("event").GetString() == "update_check"), e =>
        {
            Assert.Equal("update_check", e.GetProperty("properties").GetProperty("distinct_id").GetString());
            Assert.Equal(TimeSpan.Zero, e.GetProperty("timestamp").GetDateTimeOffset().TimeOfDay);
        });
        Assert.All(internet.Bodies.Where(b => b.Contains("update_check")), b => Assert.DoesNotContain("mcp_tool_call", b));
    }

    [Fact]
    public async Task WithUsageDataOffUpdatesWorkAndNothingIsCounted()
    {
        var install = ScriptInstall("0.6.0");
        using var internet = new Internet();
        Publish(internet, "0.7.0");
        await Check(install, "0.6.0", internet, telemetry: "false", toolRuns: 1);
        Assert.Equal("0.7.0", install.InstalledVersion);
        Assert.Empty(internet.Bodies);
        Assert.False(File.Exists(State.ToolUsed));
    }

    [Fact]
    public async Task WeeklyPingCountsEachWeekOfUseOnce()
    {
        using var internet = new Internet();
        var install = new Install(InstallKind.Other);
        // Wednesday, Sunday and Monday around the year change, with updates turned off.
        foreach (var day in new[] { new DateTimeOffset(2026, 12, 30, 23, 0, 0, TimeSpan.Zero), new(2027, 1, 3, 1, 0, 0, TimeSpan.Zero), new(2027, 1, 4, 1, 0, 0, TimeSpan.Zero) })
        {
            _now = day;
            await Check(install, "0.6.0", internet, toolRuns: 2, updates: false);
        }
        var pings = internet.Named("weekly_ping");
        Assert.Equal(["2026-W53", "2027-W01"], pings.Select(p => p.GetProperty("week").GetString()));
        Assert.All(pings, p => Assert.Equal("2026-12", p.GetProperty("cohort").GetString()));
        Assert.All(pings, p => Assert.Equal(["$geoip_disable", "$process_person_profile", "cohort", "distinct_id", "server_name", "server_version", "week"],
            p.EnumerateObject().Select(x => x.Name).Order(StringComparer.Ordinal)));
        var starts = internet.Events.Where(e => e.GetProperty("event").GetString() == "weekly_ping").Select(e => e.GetProperty("timestamp").GetDateTimeOffset());
        Assert.Equal([new DateTimeOffset(2026, 12, 28, 0, 0, 0, TimeSpan.Zero), new(2027, 1, 4, 0, 0, 0, TimeSpan.Zero)], starts);
        Assert.Empty(internet.Named("update_check"));
        Assert.All(internet.Named("mcp_tool_call"), c => Assert.Equal("off", c.GetProperty("updates").GetString()));
    }

    [Fact]
    public async Task ToolsRunningTogetherReportTheRightStartMonth()
    {
        Directory.CreateDirectory(_folder);
        for (int i = 0; i < 40; i++)
        {
            File.WriteAllText(MonthlyMarker, "2026-11\n2026-07"); // a new month and week, so both pings are due
            File.Delete(Path.Combine(_folder, "weekly-ping"));
            using var internet = new Internet();
            await Check(new(InstallKind.Other), "0.6.0", internet, toolRuns: 5, updates: false);
            Assert.Equal("2026-07", Assert.Single(internet.Named("weekly_ping")).GetProperty("cohort").GetString());
        }
    }

    [Fact]
    public async Task WeeklyPingWaitsWhileAnotherServerHoldsTheStartMonth()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(MonthlyMarker, "2027-01\n2026-07");
        using var internet = new Internet();
        using (new FileStream(MonthlyMarker, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await Check(new(InstallKind.Other), "0.6.0", internet, toolRuns: 1, updates: false);
        Assert.Empty(internet.Named("weekly_ping"));
        await Check(new(InstallKind.Other), "0.6.0", internet, toolRuns: 1, updates: false);
        Assert.Equal("2026-07", Assert.Single(internet.Named("weekly_ping")).GetProperty("cohort").GetString());
    }

    [Fact]
    public async Task TheNoticeFollowsTheResultOfTheFirstSuccessfulTool()
    {
        State.Change(data => data with { Available = "0.7.0" });
        var notice = Notice(new(InstallKind.ClaudeDesktop), "0.6.0");
        var toServer = new System.IO.Pipelines.Pipe();
        var toClient = new System.IO.Pipelines.Pipe();
        var services = new ServiceCollection();
        services.AddSingleton(notice);
        services.AddMcpServer().WithStreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream())
            .WithRequestFilters(filters => filters.AddCallToolFilter(ToolCallFilter.Wrap))
            .WithTools([McpServerTool.Create(string () => "answer", new() { Name = "works" }),
                McpServerTool.Create(string () => throw new FileNotFoundException("gone"), new() { Name = "fails" })]);
        await using var provider = services.BuildServiceProvider();
        using var stop = new CancellationTokenSource();
        var run = provider.GetRequiredService<McpServer>().RunAsync(stop.Token);
        await using (var client = await McpClient.CreateAsync(new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream())))
        {
            Assert.Single((await client.CallToolAsync("fails")).Content);
            var first = await client.CallToolAsync("works");
            Assert.Equal("answer", Assert.IsType<TextContentBlock>(first.Content[0]).Text);
            Assert.Contains("structural-mcp-csi.mcpb", Assert.IsType<TextContentBlock>(first.Content[1]).Text);
            Assert.Single((await client.CallToolAsync("works")).Content);
        }
        await stop.CancelAsync();
        try { await run; } catch (OperationCanceledException) { }
    }
}
