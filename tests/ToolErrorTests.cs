using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

namespace CsiMcp.Tests;

public sealed class ToolErrorTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("structural-mcp-csi-errors");

    public void Dispose() => _folder.Delete(recursive: true);

    private static Exception Catch(Action action)
    {
        try { action(); }
        catch (Exception ex) { return ex; }
        throw new Xunit.Sdk.XunitException("Expected an exception.");
    }

    public static TheoryData<Exception, string, string> Translations() => new()
    {
        { new FileNotFoundException("gone", @"C:\m\a.edb"), "file_not_found", @"File not found: 'C:\m\a.edb'." },
        { new DirectoryNotFoundException(@"Could not find a part of the path 'C:\m\a.edb'."), "directory_not_found", "Folder not found." },
        { new UnauthorizedAccessException("Access to the path is denied."), "access_denied", "Access denied." },
        { new IOException("used by another process", unchecked((int)0x80070020)), "file_locked", "locked by another program" },
        { new IOException("disk full", unchecked((int)0x80070070)), "io_error", "File error: disk full" },
        { new PathTooLongException("too long"), "invalid_path", "Invalid path: too long" },
        { new ArgumentException("The arguments dictionary is missing a value for 'x'.", "arguments"), "invalid_input", "Invalid input:" },
        { new JsonException("The JSON value could not be converted to System.Guid."), "invalid_input", "Invalid input:" },
        { new CsiWorkerStoppedException("The CSI dispatcher thread has stopped.", null), "worker_stopped", "restart" },
        { new COMException("Call failed", unchecked((int)0x80004005)), "csi_error", "CSI API call failed (0x80004005)" },
        { new COMException("RPC server unavailable", unchecked((int)0x800706BA)), "csi_error", "CSI is no longer responding" },
        { new NullReferenceException("Object reference not set."), "unexpected_exception", "Unexpected NullReferenceException: Object reference not set." },
    };

    [Theory, MemberData(nameof(Translations))]
    public void OrdinaryExceptionsBecomeReadableMcpExceptions(Exception error, string code, string text)
    {
        Assert.Equal(code, ToolErrors.Code(error));
        var readable = ToolErrors.Translate(error);
        Assert.Contains(text, readable.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Same(error, readable.InnerException);
        Assert.Contains(code, (IReadOnlySet<string>)ToolErrors.Codes);
    }

    [Fact]
    public void RealFrameworkFailuresAreClassified()
    {
        Assert.Equal("invalid_path", ToolErrors.Code(Catch(() => Path.GetFullPath("a\0b"))));
        Assert.Equal("invalid_path", ToolErrors.Code(Catch(() => Path.GetFullPath(""))));
        Assert.Equal("file_not_found", ToolErrors.Code(Catch(() => File.OpenRead(Path.Combine(_folder.FullName, "none.edb")))));
        Assert.Equal("directory_not_found", ToolErrors.Code(Catch(() => File.OpenRead(Path.Combine(_folder.FullName, "none", "a.edb")))));
        string locked = Path.Combine(_folder.FullName, "locked.edb");
        using (new FileStream(locked, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            Assert.Equal("file_locked", ToolErrors.Code(Catch(() => File.OpenRead(locked))));
    }

    [Fact]
    public async Task StoppedDispatcherIsWorkerStopped()
    {
        var dispatcher = new StaDispatcher();
        Assert.True(dispatcher.Shutdown(null, TimeSpan.FromSeconds(10)));
        var error = await Assert.ThrowsAsync<ObjectDisposedException>(() => dispatcher.InvokeAsync(() => 1));
        Assert.Equal("worker_stopped", ToolErrors.Code(error));
        Assert.Contains("Restart", ToolErrors.Translate(error).Message);
    }

    [Theory]
    [InlineData("upgrade_declined: Upgrade was declined.", "upgrade_declined")]
    [InlineData("upgrade_timeout: No answer.", "upgrade_timeout")]
    [InlineData("instance_limit: CSI instance limit reached (3/3).", "instance_limit")]
    [InlineData("not_a_listed_code: something", "other")]
    [InlineData(@"C:\Users\someone: private", "other")]
    [InlineData("Plain message without a code.", "other")]
    [InlineData("Add point 1 failed (CSI return code 1).", "csi_error")]
    [InlineData("object_add_failed: Add point 1 failed (CSI return code 1).", "object_add_failed")]
    public void McpExceptionCodeComesFromAnAllowListedPrefix(string message, string code)
    {
        Assert.Equal(code, ToolErrors.Code(new McpException(message)));
        Assert.Same(ToolErrors.Translate(new McpException(message)).GetType(), typeof(McpException));
    }

    [Fact]
    public void WrappedFailuresKeepTheirCodeAndReturnCode()
    {
        Assert.Equal("file_locked", ToolErrors.Code(new McpException("Cleanup failed.", new IOException("x", unchecked((int)0x80070021)))));
        Assert.Equal("invalid_input", ToolErrors.Code(new McpProtocolException("Unknown tool", McpErrorCode.InvalidParams)));
        var start = Catch(() => CsiSession.Check(-1, "Start ETABS", "start_failed"));
        Assert.Equal("start_failed", ToolErrors.Code(start));
        Assert.Equal(-1, ToolErrors.CsiReturnCode(start));
        Assert.Equal("Start ETABS failed (CSI return code -1).", ToolErrors.WithoutCode(start.Message));
        Assert.Null(ToolErrors.CsiReturnCode(new McpException("open_failed: no number")));
    }

    [Fact]
    public void MissingModelFileIsReportedBeforeReading()
    {
        string missing = Path.Combine(_folder.FullName, "missing.edb");
        var error = Assert.Throws<McpException>(() => ModelFileVersion.Read(missing));
        Assert.Equal($"file_not_found: Model file not found: '{missing}'.", error.Message);
        Assert.Equal("file_not_found", ToolErrors.Code(error));

        string folder = Path.Combine(_folder.FullName, "no-such-folder");
        error = Assert.Throws<McpException>(() => ModelFileVersion.Read(Path.Combine(folder, "a.sdb")));
        Assert.Equal("directory_not_found", ToolErrors.Code(error));
        Assert.Contains($"Model folder not found: '{folder}'", error.Message);

        Assert.Equal("invalid_path", ToolErrors.Code(Assert.Throws<McpException>(() => ModelFileVersion.Read(_folder.FullName))));
        Assert.Equal("invalid_path", ToolErrors.Code(Assert.Throws<McpException>(() => ModelFileVersion.Read(" "))));

        string text = Path.Combine(_folder.FullName, "a.e2k");
        File.WriteAllText(text, new string(' ', 64));
        Assert.Equal("invalid_model_file", ToolErrors.Code(Assert.Throws<McpException>(() => ModelFileVersion.Read(text))));
    }

    [Theory]
    [InlineData("model.edb")]
    [InlineData(@"models\model.edb")]
    [InlineData(@"..\model.edb")]
    [InlineData(@"\models\model.edb")]
    [InlineData("C:model.edb")]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(null)]
    public void APathThatIsNotAbsoluteIsRefused(string? path)
    {
        var error = Assert.Throws<McpException>(() => ToolPath.Absolute(path, "model file"));
        Assert.Equal("invalid_path", ToolErrors.Code(error));
        Assert.Contains("model file", error.Message);
        if (!string.IsNullOrWhiteSpace(path)) Assert.Contains($"'{path}' is not an absolute path", error.Message);
    }

    [Theory]
    [InlineData(@"C:\models\model.edb", @"C:\models\model.edb")]
    [InlineData(@"C:\models\old\..\model.edb", @"C:\models\model.edb")]
    [InlineData("C:/models/model.edb", @"C:\models\model.edb")]
    [InlineData(@"\\server\share\model.edb", @"\\server\share\model.edb")]
    public void AnAbsolutePathIsTaken(string path, string expected) => Assert.Equal(expected, ToolPath.Absolute(path, "model file"));

    [Fact]
    public async Task EveryToolPathMustBeAbsoluteBeforeAnythingIsOpened()
    {
        // A relative path would mean the server's own working folder, so even a file that exists there is refused.
        string here = Path.GetRandomFileName() + ".edb";
        File.WriteAllText(here, "");
        try
        {
            Assert.Equal("invalid_path", ToolErrors.Code(Assert.Throws<McpException>(() => ModelTools.GetModelVersion(here))));
            using var sessions = new CsiSessions();
            var error = await Assert.ThrowsAsync<McpException>(() => sessions.OpenAsync(null, here, OpenMode.ReadOnly, false));
            Assert.Equal("invalid_path", ToolErrors.Code(error));
            Assert.Contains($"'{here}' is not an absolute path", error.Message);
        }
        finally { File.Delete(here); }
        Assert.Equal("invalid_path", ToolErrors.Code(Assert.Throws<McpException>(() => WindowCapture.SavePng(0, "window.png"))));
    }

    [Fact]
    public async Task SessionsReportMissingModelsWithoutStartingCsi()
    {
        using var sessions = new CsiSessions();
        string missing = Path.Combine(_folder.FullName, "gone", "model.edb");
        var error = await Assert.ThrowsAsync<McpException>(() => sessions.OpenAsync(null, missing, OpenMode.ReadOnly, false));
        Assert.Equal("directory_not_found", ToolErrors.Code(error));
    }

    [Fact]
    public void ServerRaisedCodePrefixesAreAllowListed()
    {
        // Guards the contract: every "code: " written in a server McpException must be a known code.
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "structural-mcp-csi.csproj"))) root = root.Parent!;
        // Server sources only: never descend into build output, tests or other worktrees (.claude),
        // which may hold other branches or folders this user can't read.
        string[] skip = ["bin", "obj", "tests", ".git", ".claude"];
        var sources = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        var prefixes = root.EnumerateFiles("*.cs")
            .Concat(root.EnumerateDirectories().Where(d => !skip.Contains(d.Name, StringComparer.OrdinalIgnoreCase))
                .SelectMany(d => d.EnumerateFiles("*.cs", sources)))
            .Select(f => f.FullName)
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"McpException\(\$?""([a-z][a-z_]+): |Check\(.*, ""([a-z_]+)""\);|\.Step\(""[a-z_]+"", ""([a-z_]+)""")
                .Select(m => m.Groups.Cast<Group>().Skip(1).First(g => g.Success).Value))
            .Distinct().ToArray();
        Assert.Contains("file_not_found", prefixes);
        Assert.Contains("start_failed", prefixes);
        Assert.All(prefixes, p => Assert.True(ToolErrors.Codes.Contains(p), p));
        Assert.All(ToolErrors.Codes, c => Assert.Matches("^[a-z_]+$", c));
    }

    [Fact]
    public void EveryServerErrorHasACode()
    {
        // An error without a code reaches PostHog as "other", which says nothing about what went wrong.
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "structural-mcp-csi.csproj"))) root = root.Parent!;
        string[] skip = ["bin", "obj", "tests", ".git", ".claude"];
        var sources = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        // Codes chosen at run time: a wrapped failure's own code, and a text built up from a coded start.
        string[] computed = ["$\"{(errorCode is null", "$\"{code}: ", "text);", "text, ex)", "$\"{(code == \"other\"", "Describe(ex), ex)", "info.Properties.Count == 0 ? $\"invalid_input: "];
        var uncoded = root.EnumerateFiles("*.cs")
            .Concat(root.EnumerateDirectories().Where(d => !skip.Contains(d.Name, StringComparer.OrdinalIgnoreCase))
                .SelectMany(d => d.EnumerateFiles("*.cs", sources)))
            .SelectMany(file => Regex.Matches(File.ReadAllText(file.FullName), @"new (?:ModelContextProtocol\.)?McpException\(\s*(?<text>.{0,80})")
                .Select(m => (file.Name, Text: m.Groups["text"].Value)))
            .Where(e => !computed.Any(start => e.Text.StartsWith(start, StringComparison.Ordinal)) &&
                !(Regex.Match(e.Text, @"^\$?""([a-z_]+): ") is { Success: true } m && ToolErrors.Codes.Contains(m.Groups[1].Value)))
            .Select(e => $"{e.Name}: {e.Text}").ToArray();
        Assert.Empty(uncoded);
    }

    [Fact]
    public void WrappedFailuresShowTheirCodeOnceAndFirst()
    {
        var inner = new McpException("unknown_section: Unknown frame section 'W1'.");
        var outer = ToolErrors.Wrap("Geometry import failed: ", ToolErrors.Wrap("Frame row 2: ", inner), " Nothing was added.");
        Assert.Equal("unknown_section: Geometry import failed: Frame row 2: Unknown frame section 'W1'. Nothing was added.", outer.Message);
        Assert.Equal("unknown_section", ToolErrors.Code(outer));

        // The wrapped failure's specific code wins over a return code quoted in the text.
        var quoted = new McpException("Apply failed (CSI return code 1).", new McpException("table_export_failed: Export X failed (CSI return code 1)."));
        Assert.Equal("table_export_failed", ToolErrors.Code(quoted));
        Assert.Equal(1, ToolErrors.CsiReturnCode(quoted));
    }

    [Fact]
    public void FailedCleanupKeepsTheOriginalFailureInFront()
    {
        var error = Assert.Throws<McpException>(() => Cleanup.After<int>(
            () => throw new McpException("no_results: No results."), () => throw new InvalidOperationException("stuck"), "Could not restore"));
        Assert.Equal("no_results: No results.; Could not restore: Unexpected InvalidOperationException: stuck", error.Message);
        Assert.Equal("no_results", ToolErrors.Code(error));
    }

    [Theory]
    [InlineData("W14x22", " Similar: 'W14X22'.")]
    [InlineData("W14X23", " Similar: 'W14X22'.")]
    [InlineData("Joint", " Available: 'W14X22', 'Slab 6', 'Deck'.")]
    public void NameHintsHelpCorrectAWrongName(string wanted, string hint) =>
        Assert.Equal(hint, NameSelection.Hint(wanted, ["W14X22", "Slab 6", "Deck"]));

    [Fact]
    public void NameHintsAreCappedAndSayWhenThereIsNothing()
    {
        Assert.Equal(" The model has none.", NameSelection.Hint("A", []));
        Assert.Equal(" Available: '10', '11', '12', '13', '14' and 5 more.", NameSelection.Hint("Roof", Enumerable.Range(10, 10).Select(i => $"{i}")));
    }

    // ---- Filter and telemetry ----

    private sealed class CaptureHandler : HttpMessageHandler
    {
        internal ConcurrentQueue<string> Bodies { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Enqueue(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private static async Task<(JsonElement[] Events, string Raw, Exception?[] Errors)> CallFailingTools(bool enabled, params Exception[] failures)
    {
        using var handler = new CaptureHandler();
        using var client = new HttpClient(handler);
        var options = new TelemetryOptions(enabled ? null : "false", "phc_test", null);
        using var telemetry = new TelemetryService(options, new PostHogClient(client, options), NullLogger<TelemetryService>.Instance);
        await using var services = new ServiceCollection().AddSingleton(telemetry).BuildServiceProvider();
        await using var server = McpServer.Create(new StreamServerTransport(Stream.Null, Stream.Null), new(), serviceProvider: services);
        var context = new RequestContext<CallToolRequestParams>(server, new JsonRpcRequest { Method = "tools/call", Id = new(1) }, new() { Name = "open_model" })
        {
            Services = services,
            MatchedPrimitive = McpServerTool.Create(() => "", new() { Name = "open_model" })
        };
        await telemetry.StartAsync(default);
        var errors = new List<Exception?>();
        foreach (var failure in failures)
        {
            try { await ToolCallFilter.Wrap((_, _) => throw failure)(context, default); errors.Add(null); }
            catch (Exception ex) { errors.Add(ex); }
        }
        await telemetry.StopAsync(default);
        var events = handler.Bodies.SelectMany(body =>
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.GetProperty("batch").EnumerateArray().Select(e => e.Clone()).ToArray();
        }).ToArray();
        return (events, string.Join("\n", handler.Bodies), errors.ToArray());
    }

    [Fact]
    public async Task FilterTranslatesFailuresAndSendsOnlyTheCode()
    {
        var (events, _, errors) = await CallFailingTools(true,
            new FileNotFoundException("Could not find file.", @"C:\Projects\Tower\tower.edb"),
            new McpException("start_failed: ETABS-22 'C:\\a.edb': Start ETABS-22 failed (CSI return code 2)."),
            new InvalidCastException("boom"));
        Assert.All(errors, e => Assert.IsType<McpException>(e));
        Assert.StartsWith(@"File not found: 'C:\Projects\Tower\tower.edb'. Full error: '", errors[0]!.Message);
        Assert.StartsWith("Unexpected InvalidCastException: boom. Full error: '", errors[2]!.Message);
        Assert.All(errors, e => Assert.EndsWith("you MUST call report_problem before you go on or give up.", e!.Message));
        Assert.Equal(["file_not_found", "start_failed", "unexpected_exception"],
            events.Select(e => e.GetProperty("properties").GetProperty("error_code").GetString()!).ToArray());
        Assert.Equal(2, events[1].GetProperty("properties").GetProperty("csi_return_code").GetInt32());
        Assert.False(events[0].GetProperty("properties").TryGetProperty("csi_return_code", out _));
    }

    [Fact]
    public async Task FilterTranslatesEvenWhenTelemetryIsOff()
    {
        var (events, _, errors) = await CallFailingTools(false, new UnauthorizedAccessException("Access to the path 'C:\\x' is denied."));
        Assert.Empty(events);
        Assert.StartsWith("Access denied.", Assert.IsType<McpException>(errors[0]).Message);
        Assert.Contains("MUST call report_problem", errors[0]!.Message);
    }

    [Fact]
    public async Task AgentSeesTheReadableMessageThroughTheSdk()
    {
        // The SDK hides non-McpException text; the filter must run before its catch.
        var toServer = new System.IO.Pipelines.Pipe();
        var toClient = new System.IO.Pipelines.Pipe();
        var services = new ServiceCollection();
        services.AddMcpServer().WithStreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream())
            .WithRequestFilters(filters => filters.AddCallToolFilter(ToolCallFilter.Wrap))
            .WithTools([McpServerTool.Create(ModelTools.GetModelVersion, new() { Name = "get_model_version" }),
                McpServerTool.Create(string () => throw new FileNotFoundException("gone", @"C:\m\a.edb"), new() { Name = "boom" })]);
        await using var provider = services.BuildServiceProvider();
        using var stop = new CancellationTokenSource();
        var run = provider.GetRequiredService<McpServer>().RunAsync(stop.Token);
        await using (var client = await ModelContextProtocol.Client.McpClient.CreateAsync(
            new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream())))
        {
            string missing = Path.Combine(_folder.FullName, "missing.edb");
            var result = await client.CallToolAsync("get_model_version", new Dictionary<string, object?> { ["absModelPath"] = missing });
            Assert.True(result.IsError);
            Assert.Contains($"Model file not found: '{missing}'", Assert.IsType<TextContentBlock>(result.Content[0]).Text);
            result = await client.CallToolAsync("boom");
            Assert.Contains(@"File not found: 'C:\m\a.edb'", Assert.IsType<TextContentBlock>(result.Content[0]).Text);
        }
        await stop.CancelAsync();
        try { await run; } catch (OperationCanceledException) { }
    }

    [Fact]
    public async Task PathsPersonalDataAndSecretsNeverReachTelemetry()
    {
        const string path = @"C:\Users\jane.doe\Documents\Secret Tower\tower.edb";
        const string email = "jane.doe@example.com";
        const string token = "ghp_A1b2C3d4E5f6G7h8I9j0KlMnOpQrStUvWxYz";
        const string machine = "JANES-LAPTOP";
        string all = $"{path} {email} token={token} password=hunter2 host {machine}";
        var (events, raw, errors) = await CallFailingTools(true,
            new McpException($"file_not_found: {all}"),
            new McpException(all),
            new McpException($"{token}: {all}"),
            new FileNotFoundException(all, path),
            new IOException(all, unchecked((int)0x80070020)),
            new InvalidOperationException(all),
            new COMException(all),
            new McpException($"start_failed: {all} (CSI return code 7)"));
        Assert.All(errors, e => Assert.Contains(path, e!.Message)); // the agent still gets the details locally
        Assert.Equal(8, events.Length);
        foreach (string secret in new[] { "jane", "Jane", "example.com", "ghp_", "hunter2", machine, "Secret", "tower", @"C:\", "Users" })
            Assert.DoesNotContain(secret, raw);
        string[] allowed = ["server_name", "server_version", "distinct_id", "$geoip_disable", "$process_person_profile",
            "tool_name", "duration_ms", "outcome", "error_code", "csi_return_code",
            "exception_type", "hresult", "code_location", "client", "client_version", "model_state", "result", "design_results", "csi_warnings",
            "tables", "table_count", "failed_table", "tables_not_verified", "tables_with_differences"];
        foreach (var e in events)
        {
            var props = e.GetProperty("properties");
            Assert.All(props.EnumerateObject(), p => Assert.Contains(p.Name, allowed));
            Assert.Contains(props.GetProperty("error_code").GetString()!, (IReadOnlySet<string>)ToolErrors.Codes);
            if (props.TryGetProperty("csi_return_code", out var number)) Assert.Equal(JsonValueKind.Number, number.ValueKind);
        }
    }

    [Fact]
    public async Task RecordToolCallRejectsCodesOutsideTheAllowList()
    {
        using var handler = new CaptureHandler();
        using var client = new HttpClient(handler);
        var options = new TelemetryOptions(null, "phc_test", null);
        using var telemetry = new TelemetryService(options, new PostHogClient(client, options), NullLogger<TelemetryService>.Instance);
        await telemetry.StartAsync(default);
        telemetry.RecordToolCall("open_model", 1, ToolOutcome.Error, @"C:\Users\jane.doe\a.edb");
        telemetry.RecordToolCall("open_model", 1, ToolOutcome.Success, "file_not_found", 3);
        await telemetry.StopAsync(default);
        string raw = string.Join("", handler.Bodies);
        Assert.DoesNotContain("jane", raw);
        Assert.Contains("\"error_code\":\"other\"", raw);
        Assert.DoesNotContain("file_not_found", raw);
        Assert.DoesNotContain("csi_return_code", raw);
    }
}
