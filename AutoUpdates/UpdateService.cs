using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Hosting;

namespace CsiMcp;

/// <summary>Whether this server looks for updates, and which version it is.</summary>
internal sealed record UpdateSettings(bool Enabled, string Current)
{
    internal const string EnabledVariable = "STRUCTURAL_MCP_CSI_AUTO_UPDATE";

    internal static UpdateSettings FromEnvironment() => Create(
        TelemetryOptions.OptOutWins(Environment.GetEnvironmentVariable(EnabledVariable),
            Environment.GetEnvironmentVariable(EnabledVariable, EnvironmentVariableTarget.User)), ServerVersion.Current);

    // On unless turned off; an unrecognized value counts as off. A build from a checkout never updates.
    internal static UpdateSettings Create(string? enabled, string current) =>
        new((string.IsNullOrWhiteSpace(enabled) || bool.TryParse(enabled, out bool on) && on) && !Versions.IsDevelopment(current), current);
}

/// <summary>
/// Once a day, looks for a newer approved version. An installation from install.ps1 downloads it and uses it from
/// the next start; for others the user is told. Any failure leaves the installed version as it is.
/// </summary>
internal sealed class UpdateService(Install install, UpdateSettings settings, UpdateState state, UpdateNotice notice, TelemetryService telemetry,
    HttpClient http, IReadOnlyList<string> publicKeys) : BackgroundService
{
    internal static readonly Uri ApprovalAddress = new("https://raw.githubusercontent.com/thengineer/structural-mcp-csi/main/updates/approved.json");
    private const long LargestDownload = 300L * 1024 * 1024;
    private const int LargestApproval = 64 * 1024;
    // Claude Code updates plugins itself if the user turned that on. Give it time before saying anything.
    private static readonly TimeSpan PluginGrace = TimeSpan.FromDays(3);

    internal static Uri ZipAddress(string version) =>
        new($"https://github.com/thengineer/structural-mcp-csi/releases/download/v{version}/structural-mcp-csi-{version}-win-x64.zip");

    internal Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.UtcNow;
    internal Func<string, string, CancellationToken, Task<bool>> Starts { get; init; } = StartsAsync;
    /// <summary>Clients start servers only to look at them, too. Those should not download anything.</summary>
    internal TimeSpan FirstDelay { get; init; } = TimeSpan.FromSeconds(60);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        if (!settings.Enabled || publicKeys.Count == 0) return;
        try
        {
            notice.Refresh();
            await Task.Delay(FirstDelay, stoppingToken);
            while (true)
            {
                await CheckAsync(stoppingToken);
                await Task.Delay(TimeSpan.FromHours(1), stoppingToken); // some clients keep a server for days
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception ex) { LocalLog.Default.Write($"Updates stopped: {ex}"); } // must never end the server
    }

    /// <summary>Does nothing if a check was already made today, or another server is making it.</summary>
    internal async Task CheckAsync(CancellationToken cancellationToken)
    {
        if (install.Pinned) return;
        using var working = state.TryLock();
        if (working is null) return;
        var now = Clock();
        string today = now.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        // Noted before the attempt: a download that security software blocks should not be repeated at every start.
        if (!state.Change(data => data.LastCheck == today ? null : data with { LastCheck = today })) return;

        string installed = install.Kind == InstallKind.Script ? install.InstalledVersion ?? settings.Current : settings.Current;
        string step = "check";
        ApprovedVersion? approved = null;
        try
        {
            if (await DownloadApprovalAsync(cancellationToken) is { } file)
                approved = ApprovedVersion.Read(file, publicKeys) ?? throw new InvalidDataException("The approval file is not valid or not signed by the maintainer.");
            if (approved is not null && Versions.IsNewer(approved.Version, installed))
            {
                if (install.Kind == InstallKind.Script)
                {
                    await InstallAsync(approved, installed, value => step = value, cancellationToken);
                    telemetry.RecordUpdate(installed, approved.Version, null);
                    LocalLog.Default.Write($"Updated from {installed} to {approved.Version}; used from the next start.");
                }
                else if (install.Kind != InstallKind.ClaudePlugin || now - approved.ApprovedAt >= PluginGrace)
                {
                    state.Change(data => data with { Available = approved.Version });
                    notice.Refresh();
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The server was closed in the middle. The next one may try again today.
            state.Change(data => data with { LastCheck = null });
            throw;
        }
        catch (Exception ex)
        {
            LocalLog.Default.Write($"Update failed at step '{step}', {installed} stays installed: {ex}");
            telemetry.RecordUpdate(installed, approved?.Version, step);
        }
        await telemetry.ReportCheckAsync(install, state, now);
    }

    /// <summary>Null while no version has been approved yet.</summary>
    private async Task<byte[]?> DownloadApprovalAsync(CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        using var content = new MemoryStream();
        try { await CopyAsync(ApprovalAddress, content, LargestApproval, limit.Token); }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound) { return null; }
        return content.ToArray();
    }

    private async Task CopyAsync(Uri address, Stream destination, long largest, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
        byte[] buffer = new byte[128 * 1024];
        long total = 0;
        for (int read; (read = await source.ReadAsync(buffer, cancellationToken)) > 0;)
        {
            if ((total += read) > largest) throw new InvalidDataException("The download is larger than expected.");
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }
    }

    private async Task InstallAsync(ApprovedVersion approved, string installed, Action<string> step, CancellationToken cancellationToken)
    {
        string folder = Path.Combine(install.Versions, approved.Version);
        const string program = "structural-mcp-csi.exe";
        RemoveLeftovers();
        if (!File.Exists(Path.Combine(folder, program)))
        {
            string work = Path.Combine(install.Versions, $".new-{Guid.NewGuid():N}");
            try
            {
                step("download");
                Directory.CreateDirectory(work);
                string zip = Path.Combine(work, "download.zip"), app = Path.Combine(work, "app");
                await using (var file = new FileStream(zip, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                {
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    limit.CancelAfter(TimeSpan.FromMinutes(30));
                    await CopyAsync(ZipAddress(approved.Version), file, LargestDownload, limit.Token);
                    step("checksum");
                    file.Position = 0;
                    // The signed value, not the .sha256 file that sits next to the download.
                    if (!approved.ZipSha256.Equals(Convert.ToHexString(await SHA256.HashDataAsync(file, cancellationToken)), StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("The download does not match the approved checksum.");
                }
                step("start");
                ZipFile.ExtractToDirectory(zip, app);
                if (!await Starts(Path.Combine(app, program), approved.Version, cancellationToken))
                    throw new InvalidOperationException("The new version did not start correctly.");
                if (Directory.Exists(folder)) Directory.Delete(folder, true); // without the program, only a failed deletion can leave it
                await MoveAsync(app, folder, cancellationToken);
            }
            finally { TryDelete(work); }
        }
        step("switch");
        // The user can have run install.ps1 in the meantime.
        if (install.Pinned || install.InstalledVersion != installed) throw new InvalidOperationException("The installation was changed by something else.");
        Junction.Retarget(install.Current, folder);
        state.Change(data => data with { UpdatedFrom = installed, UpdatedTo = approved.Version });
        RemoveOldVersions(approved.Version, installed);
    }

    // Security software can still be reading files of a program that has just run.
    private static async Task MoveAsync(string from, string to, CancellationToken cancellationToken)
    {
        for (int retry = 0; ; retry++)
        {
            try { Directory.Move(from, to); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && retry < 10) { await Task.Delay(500, cancellationToken); }
        }
    }

    /// <summary>Starts the new version the way a client does and checks its answer. It opens no CSI program.</summary>
    private static async Task<bool> StartsAsync(string program, string version, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(program)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment[UpdateSettings.EnabledVariable] = "false";
        start.Environment[TelemetryOptions.EnabledVariable] = "false";
        using var process = Process.Start(start);
        if (process is null) return false;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            var log = process.StandardError.ReadToEndAsync(limit.Token);
            await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"structural-mcp-csi-update","version":"1"}}}""".AsMemory(), limit.Token);
            await process.StandardInput.FlushAsync(limit.Token);
            string? answer = await process.StandardOutput.ReadLineAsync(limit.Token);
            process.StandardInput.Close(); // the server ends when its input closes
            await process.StandardOutput.ReadToEndAsync(limit.Token);
            await process.WaitForExitAsync(limit.Token);
            await log;
            if (answer is null || process.ExitCode != 0) return false;
            using var parsed = JsonDocument.Parse(answer);
            return parsed.RootElement.GetProperty("result").GetProperty("serverInfo").GetProperty("version").GetString() == version;
        }
        catch (Exception ex) when (ex is IOException or JsonException or KeyNotFoundException or InvalidOperationException
            || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested) { return false; }
        finally
        {
            try { if (!process.HasExited) process.Kill(true); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
        }
    }

    private void RemoveLeftovers()
    {
        foreach (string folder in Directory.GetDirectories(install.Versions, ".new-*"))
            if (Directory.GetCreationTimeUtc(folder) < DateTime.UtcNow.AddDays(-1)) TryDelete(folder);
    }

    // The same steps as in install.ps1: renaming fails as a whole while a server uses the folder, so a version is
    // deleted completely or not at all.
    private void RemoveOldVersions(string current, string previous)
    {
        foreach (string folder in Directory.GetDirectories(install.Versions))
        {
            string name = Path.GetFileName(folder);
            if (name == current || name == previous || name.StartsWith(".new-", StringComparison.Ordinal)) continue;
            string deleting = folder;
            if (!name.EndsWith(".deleting", StringComparison.Ordinal))
            {
                deleting += ".deleting";
                try { Directory.Move(folder, deleting); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            }
            TryDelete(deleting);
        }
    }

    private static void TryDelete(string folder)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
