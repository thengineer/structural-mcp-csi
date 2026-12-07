using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Xunit;

namespace CsiMcp.Tests;

public class UpgradeConfirmationTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory();
    private readonly string _source;

    public UpgradeConfirmationTests()
    {
        _source = Path.Combine(_folder.FullName, "model.sdb");
        File.WriteAllBytes(_source, Encoding.ASCII.GetBytes($"{"SAP2000",-16}{"22.0.0",-16}{"22.00",-16}"));
    }

    public void Dispose() => _folder.Delete(true);

    private ModelOpenPlan Plan(OpenMode mode) => ModelOpenPlan.Prepare(_source, ModelFileVersion.Read(_source), null, mode,
        [new("sap2000-27", "", "SAP2000", ".sdb", Version.Parse("27.1.0"))]);

    private static Task<string> Resolve(ModelOpenPlan plan, UpgradeChoice upgrade, string? copyPath = null,
        Func<ElicitRequestParams, CancellationToken, ValueTask<ElicitResult>>? elicit = null, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        UpgradeConfirmation.ResolveAsync(plan, upgrade, copyPath, elicit, timeout ?? TimeSpan.FromSeconds(30), cancellationToken);

    private static Func<ElicitRequestParams, CancellationToken, ValueTask<ElicitResult>> Answer(ElicitResult result) =>
        (_, _) => ValueTask.FromResult(result);

    [Fact]
    public async Task NoneWithoutFormsExplainsHowToRetry()
    {
        var plan = Plan(OpenMode.ReadOnly);
        var error = await Assert.ThrowsAsync<McpException>(() => Resolve(plan, UpgradeChoice.None));
        Assert.StartsWith("upgrade_required: ", error.Message);
        Assert.Contains("SAP2000 22.0.0", error.Message);
        Assert.Contains("27.1.0 (sap2000-27)", error.Message);
        Assert.Contains(plan.SuggestedCopy, error.Message);
        Assert.Contains("Ask the user, then retry with upgrade=copy (keeps the original) or upgrade=inPlace (overwrites; ReadWrite only).", error.Message);
    }

    [Theory]
    [InlineData(OpenMode.ReadOnly)]
    [InlineData(OpenMode.ReadOnlyWithAnalysis)]
    [InlineData(OpenMode.ReadWrite)]
    public async Task CopyIsAuthorizedWithoutFormsInEveryMode(OpenMode mode)
    {
        var plan = Plan(mode);
        bool asked = false;
        Func<ElicitRequestParams, CancellationToken, ValueTask<ElicitResult>> elicit = (_, _) => { asked = true; return default; };
        Assert.Equal(plan.SuggestedCopy, await Resolve(plan, UpgradeChoice.Copy, elicit: elicit));
        string custom = Path.Combine(_folder.FullName, "custom.sdb");
        Assert.Equal(custom, await Resolve(plan, UpgradeChoice.Copy, custom));
        Assert.False(asked);
        // The same copy rules as the form: absolute, new, native extension, never the source.
        await Assert.ThrowsAsync<McpException>(() => Resolve(plan, UpgradeChoice.Copy, "custom.sdb"));
        await Assert.ThrowsAsync<McpException>(() => Resolve(plan, UpgradeChoice.Copy, _source));
        await Assert.ThrowsAsync<McpException>(() => Resolve(plan, UpgradeChoice.Copy, Path.Combine(_folder.FullName, "custom.edb")));
    }

    [Fact]
    public async Task InPlaceRequiresReadWrite()
    {
        Assert.Equal(_source, await Resolve(Plan(OpenMode.ReadWrite), UpgradeChoice.InPlace));
        foreach (var mode in new[] { OpenMode.ReadOnly, OpenMode.ReadOnlyWithAnalysis })
        {
            var error = await Assert.ThrowsAsync<McpException>(() => Resolve(Plan(mode), UpgradeChoice.InPlace));
            Assert.Contains("requires mode=ReadWrite", error.Message);
        }
        await Assert.ThrowsAsync<McpException>(() =>
            Resolve(Plan(OpenMode.ReadWrite), UpgradeChoice.InPlace, Path.Combine(_folder.FullName, "custom.sdb")));
        await Assert.ThrowsAsync<McpException>(() =>
            Resolve(Plan(OpenMode.ReadWrite), UpgradeChoice.None, Path.Combine(_folder.FullName, "custom.sdb"), Answer(new())));
    }

    [Fact]
    public async Task UnansweredFormTimesOut()
    {
        var plan = Plan(OpenMode.ReadWrite);
        // A client that never answers and ignores cancellation must not hang the call.
        var never = new TaskCompletionSource<ElicitResult>();
        var error = await Assert.ThrowsAsync<McpException>(() =>
            Resolve(plan, UpgradeChoice.None, elicit: (_, _) => new(never.Task), timeout: TimeSpan.FromMilliseconds(50)));
        Assert.StartsWith("upgrade_timeout: ", error.Message);
        Assert.Contains("upgrade=copy", error.Message);
        Assert.Contains(plan.SuggestedCopy, error.Message);
    }

    [Fact]
    public async Task CancellingTheCallIsNotATimeout()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        var never = new TaskCompletionSource<ElicitResult>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Resolve(Plan(OpenMode.ReadWrite), UpgradeChoice.None,
            elicit: (_, _) => new(never.Task), timeout: TimeSpan.FromMinutes(5), cancellationToken: cancel.Token));
    }

    [Theory]
    [InlineData("decline")]
    [InlineData("cancel")]
    public async Task DeclinedFormStopsTheOpen(string action)
    {
        var error = await Assert.ThrowsAsync<McpException>(() =>
            Resolve(Plan(OpenMode.ReadWrite), UpgradeChoice.None, elicit: Answer(new() { Action = action })));
        Assert.StartsWith("upgrade_declined: ", error.Message);
    }

    [Fact]
    public async Task AcceptedFormChoosesTheDestination()
    {
        var plan = Plan(OpenMode.ReadWrite);
        ElicitResult Accept(string destination) => new()
        {
            Action = "accept",
            Content = new Dictionary<string, JsonElement> { ["destination"] = JsonSerializer.SerializeToElement(destination) }
        };
        ElicitRequestParams? asked = null;
        Assert.Equal(_source, await Resolve(plan, UpgradeChoice.None,
            elicit: (request, _) => { asked = request; return ValueTask.FromResult(Accept("inPlace")); }));
        Assert.Contains(plan.SuggestedCopy, asked!.Message);
        Assert.Equal(plan.SuggestedCopy, await Resolve(plan, UpgradeChoice.None, elicit: Answer(Accept("copy"))));
    }
}
