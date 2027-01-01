using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using CSiAPIv1;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using Moq;
using Xunit;

namespace CsiMcp.Tests;

public sealed class LaunchTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("structural-mcp-csi-launch-");
    private string LogPath => Path.Combine(_folder.FullName, "server.log");

    public void Dispose() => _folder.Delete(true);

    private Installation Installed(string product = "NoSuchCsiProgram", bool executable = true)
    {
        var installation = new Installation("sap2000-27", _folder.FullName, product, ".sdb", new Version(27, 1, 0));
        if (executable && !File.Exists(installation.Executable)) File.WriteAllText(installation.Executable, "");
        return installation;
    }

    private McpException Fail(Installation installation, Action<cOAPI, LaunchTrace> load, Func<string, cOAPI?> create)
    {
        using var sessions = new CsiSessions();
        using var launch = new LaunchTrace("test", new LocalLog(LogPath));
        return Assert.Throws<McpException>(() => sessions.LaunchCore(installation, Path.Combine(_folder.FullName, "a.sdb"),
            OpenMode.ReadWrite, load, false, launch, create));
    }

    private static Mock<cOAPI> Application(int start = 0)
    {
        var app = new Mock<cOAPI>();
        app.Setup(a => a.ApplicationStart(It.IsAny<eUnits>(), It.IsAny<bool>(), It.IsAny<string>())).Returns(start);
        return app;
    }

    private delegate int ReadUnits(ref eForce force, ref eLength length, ref eTemperature temperature);

    [Fact]
    public void ALaunchReturnsTheSessionAndTheUnitsItsValuesAreIn()
    {
        string path = Path.Combine(_folder.FullName, "a.sdb");
        var model = new Mock<cSapModel>();
        model.Setup(m => m.GetModelFilename(true)).Returns(path);
        model.Setup(m => m.GetPresentUnits_2(ref It.Ref<eForce>.IsAny, ref It.Ref<eLength>.IsAny, ref It.Ref<eTemperature>.IsAny))
            .Returns((ReadUnits)((ref eForce f, ref eLength l, ref eTemperature t) =>
            {
                (f, l, t) = (eForce.kN, eLength.m, eTemperature.C);
                return 0;
            }));
        var app = Application();
        app.SetupGet(a => a.SapModel).Returns(model.Object);
        using var sessions = new CsiSessions();
        using var launch = new LaunchTrace("test", new LocalLog(LogPath));

        var opened = sessions.LaunchCore(Installed(), path, OpenMode.ReadOnly, (_, _) => { }, false, launch, _ => app.Object);

        Assert.Equal(new ModelUnits("kN", "m", "C"), opened.Units);
        Assert.NotEqual(Guid.Empty, opened.SessionId);
        Assert.Contains("kN m C", File.ReadAllText(LogPath));
    }

    [Fact]
    public void MissingExecutableNamesThePathAndStartsNothing()
    {
        var installation = Installed(executable: false);
        var error = Fail(installation, (_, _) => { }, _ => throw new UnreachableException());
        Assert.Equal("executable_missing", ToolErrors.Code(error));
        Assert.Contains(installation.Executable, error.Message);
    }

    [Fact]
    public void ComFailureWhileLaunchingKeepsItsNumberAndIsLogged()
    {
        var error = Fail(Installed(), (_, _) => { }, _ => throw new COMException("Class not registered", unchecked((int)0x80040154)));
        Assert.Equal("launch_failed", ToolErrors.Code(error));
        Assert.Contains("0x80040154", error.Message);
        Assert.Contains("license message", error.Message);
        var detail = ErrorDetail.Of(error)!;
        Assert.Equal("COMException", detail.Type);
        Assert.Equal(unchecked((int)0x80040154), detail.HResult);
        Assert.Equal("launch_failed", ToolErrors.Code(Fail(Installed(), (_, _) => { }, _ => null)));
        string log = File.ReadAllText(LogPath);
        Assert.Contains("create_application: FAILED", log);
        Assert.Contains("Class not registered", log);
    }

    [Fact]
    public void RefusedStartKeepsTheReturnCodeAndClosesTheProgram()
    {
        var app = Application(start: 3);
        var installation = Installed();
        var error = Fail(installation, (a, launch) => CsiSessions.Start(a, launch, installation, eUnits.kN_m_C, false), _ => app.Object);
        Assert.Equal("start_failed", ToolErrors.Code(error));
        Assert.Equal(3, ToolErrors.CsiReturnCode(error));
        app.Verify(a => a.ApplicationExit(false), Times.Once);
    }

    [Theory]
    [InlineData("check_version", "version_check_failed")]
    [InlineData("open_file", "open_failed")]
    [InlineData("upgrade_save", "upgrade_save_failed")]
    [InlineData("initialize", "initialize_failed")]
    [InlineData("template", "template_failed")]
    [InlineData("save", "save_failed")]
    public void AnUnforeseenExceptionInAStepGetsTheStepsCode(string step, string code)
    {
        var error = Fail(Installed(), (_, launch) => launch.Step(step, code, "Do it", () => throw new InvalidCastException("odd")), _ => Application().Object);
        Assert.Equal(code, ToolErrors.Code(error));
        Assert.Contains("odd", error.Message);
        Assert.Equal("InvalidCastException", ErrorDetail.Of(error)!.Type);
        Assert.Contains(step, LaunchTrace.StepNames);
        Assert.Contains(code, LaunchTrace.StepCodes);
        Assert.Contains(code, (IReadOnlySet<string>)ToolErrors.Codes);
    }

    [Fact]
    public void AStepKeepsAMoreSpecificCode()
    {
        var error = Fail(Installed(), (_, launch) => launch.Step("open_file", "open_failed", "Open", () =>
            throw new McpException("version_mismatch: Wrong release.")), _ => Application().Object);
        Assert.Equal("version_mismatch", ToolErrors.Code(error));
    }

    [Fact]
    public void AProgramThatEndsByItselfIsReportedWithItsExitCode()
    {
        // A copy under its own name stands in for the CSI program; it ends when its input closes.
        string product = "csitest" + Guid.NewGuid().ToString("N")[..8];
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), Path.Combine(_folder.FullName, product + ".exe"));
        Process? program = null;
        try
        {
            var error = Fail(Installed(product), (_, launch) => launch.Step("start", "start_failed", "Start", () =>
            {
                program!.StandardInput.WriteLine("exit 5");
                Assert.True(program.WaitForExit(10_000));
                throw new COMException("The RPC server is unavailable.");
            }), executable =>
            {
                program = Process.Start(new ProcessStartInfo(executable) { RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true });
                return Application().Object;
            });
            Assert.Equal("process_exited", ToolErrors.Code(error));
            Assert.Contains("during step 'start' (exit code 5)", error.Message);
        }
        finally
        {
            if (program is { HasExited: false }) program.Kill();
            program?.Dispose();
        }
    }

    [Fact]
    public void AnUnwritableLogNeverFailsTheLaunch()
    {
        Directory.CreateDirectory(LogPath); // a folder where the file should be
        using var blocked = new LaunchTrace("test", new LocalLog(LogPath));
        Assert.Equal(1, blocked.Step("start", "start_failed", "Start", () => 1));
        using var none = new LaunchTrace("test", new LocalLog(null));
        Assert.Equal(2, none.Step("start", "start_failed", "Start", () => 2));
        string locked = Path.Combine(_folder.FullName, "locked.log");
        using var holder = new FileStream(locked, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        new LocalLog(locked).Write("ignored");
    }

    [Fact]
    public void TheLogKeepsOneOlderFileWithinItsLimit()
    {
        var log = new LocalLog(LogPath, maximumBytes: 2000);
        for (int i = 0; i < 100; i++) log.Write($"entry {i} {new string('x', 100)}");
        Assert.Equal(2, Directory.GetFiles(_folder.FullName).Length);
        Assert.All(Directory.GetFiles(_folder.FullName), f => Assert.InRange(new FileInfo(f).Length, 1, 2000));
        Assert.Contains("entry 99 ", File.ReadAllText(LogPath));
    }

    [Fact]
    public async Task ConcurrentWritersKeepEntriesWhole()
    {
        await Task.WhenAll(Enumerable.Range(0, 8).Select(w => Task.Run(() =>
        {
            var log = new LocalLog(LogPath); // like separate servers
            for (int i = 0; i < 50; i++) log.Write($"<{w}:{i}>");
        })));
        string[] lines = File.ReadAllLines(LogPath);
        Assert.Equal(400, lines.Length);
        Assert.All(lines, line => Assert.Matches(@"\] <\d:\d+>$", line));
    }

    private sealed class Capture : HttpMessageHandler
    {
        internal List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string body = await request.Content!.ReadAsStringAsync(token);
            lock (Bodies) Bodies.Add(body);
            return new(HttpStatusCode.OK);
        }
    }

    private async Task<JsonElement[]> Stalls(bool enabled, int slowSteps)
    {
        using var handler = new Capture();
        using var client = new HttpClient(handler);
        var options = new TelemetryOptions(enabled ? null : "false", "phc_test", null);
        using var telemetry = new TelemetryService(options, new PostHogClient(client, options), NullLogger<TelemetryService>.Instance);
        await telemetry.StartAsync(default);
        await Task.Run(() =>
        {
            ToolCall.Current = new ToolCall("open_model", telemetry.RecordStall);
            ToolCall.Uses(Installed("SAP2000"));
            using var launch = new LaunchTrace(@"C:\Secret\tower.sdb", new LocalLog(LogPath), TimeSpan.FromMilliseconds(200));
            launch.Step("create_application", "launch_failed", "Launch", () => { });
            for (int i = 0; i < slowSteps; i++) launch.Step("start", "start_failed", "Start", () => Thread.Sleep(600));
        });
        await telemetry.StopAsync(default);
        return handler.Bodies.SelectMany(body => JsonDocument.Parse(body).RootElement.GetProperty("batch").EnumerateArray()).ToArray();
    }

    [Fact]
    public async Task ASlowLaunchSendsOneStallEventWithFixedFieldsOnly()
    {
        var stall = Assert.Single(await Stalls(true, slowSteps: 2));
        Assert.Equal("launch_stalled", stall.GetProperty("event").GetString());
        var props = stall.GetProperty("properties");
        Assert.Equal("start", props.GetProperty("step").GetString());
        Assert.Equal("open_model", props.GetProperty("tool_name").GetString());
        Assert.Equal("sap2000", props.GetProperty("product").GetString());
        Assert.Equal(27, props.GetProperty("product_release").GetInt32());
        Assert.DoesNotContain("Secret", stall.GetRawText());
        Assert.Contains("still waiting", File.ReadAllText(LogPath));
    }

    [Fact]
    public async Task FastLaunchesAndOptedOutServersSendNoStallEvent()
    {
        Assert.Empty(await Stalls(true, slowSteps: 0));
        Assert.Empty(await Stalls(false, slowSteps: 1));
    }

    [Fact]
    public async Task ParallelCallsKeepTheirOwnProgramOnTheCsiThread()
    {
        using var sta = new StaDispatcher();
        var found = await Task.WhenAll(Enumerable.Range(20, 12).Select(release => Task.Run(async () =>
        {
            var call = ToolCall.Current = new ToolCall("open_model");
            await sta.InvokeAsync(() => ToolCall.Uses(new Installation($"etabs-{release}", "", "ETABS", ".edb")), default);
            return (release, call.Program);
        })));
        Assert.All(found, f => Assert.Equal(("etabs", (int?)f.release), f.Program));
        Assert.Null(ToolCall.Current);
    }

    [Fact]
    public void AnUnknownProductIsNeverSent()
    {
        var call = ToolCall.Current = new ToolCall("open_model");
        ToolCall.Uses(new Installation("jane-27", "", "JanesTower", ".edb"));
        ToolCall.Current = null;
        Assert.Null(call.Program);
    }

    private sealed class JaneDoeException() : Exception("jane");

    [Fact]
    public void ExceptionDetailNamesOnlyListedTypesAndOurOwnCode()
    {
        // The exception starts in .NET; the location is the server's own method that called it.
        var error = Assert.ThrowsAny<Exception>(() => ModelFileVersion.Read(@"C:\Secret Tower\missing.edb"));
        var detail = ErrorDetail.Of(error);
        if (detail is not null) Assert.Matches(@"^ModelFileVersion\.\w+:\d+$", detail.Location);
        using var launch = new LaunchTrace("test", new LocalLog(null));
        var custom = Assert.Throws<McpException>(() => launch.Step("start", "start_failed", "Start", () => throw new JaneDoeException()));
        Assert.Equal("unlisted", ErrorDetail.Of(custom)!.Type);
        Assert.StartsWith("LaunchTrace.Step", ErrorDetail.Of(custom)!.Location);
        Assert.Null(ErrorDetail.Of(new McpException("start_failed: known")));
    }
}
