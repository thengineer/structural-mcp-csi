<#
.SYNOPSIS
Installs or updates structural-mcp-csi for the current user. No administrator rights needed.

.DESCRIPTION
Downloads the newest release from GitHub, checks it against the release's SHA-256 file and that it
starts, and installs it to <Root>\versions\<version>. The junction <Root>\current points to the
installed version and is added to the user's PATH, so the command is always "structural-mcp-csi".

The installed server then updates itself. To stay on one version, for example during a project, install it
with -Version; running the script without -Version returns to the newest one and to automatic updates.

Run it again to update by hand. A running server can't be overwritten, but the junction can be switched:
restart the AI client afterwards. The version before the new one is kept, older ones are deleted.

Works in Windows PowerShell 5.1 and PowerShell 7.

.EXAMPLE
irm https://raw.githubusercontent.com/thengineer/structural-mcp-csi/main/scripts/install.ps1 | iex

.EXAMPLE
# Install this version and stay on it
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/thengineer/structural-mcp-csi/main/scripts/install.ps1))) -Version 0.7.0
#>
param(
    [string]$Version,
    [string]$Root = (Join-Path $env:LOCALAPPDATA 'Programs\structural-mcp-csi'),
    [switch]$NoPath
)

# In its own scope: run through iex, settings and variables would otherwise stay in the user's session.
& {
    param($Version, $Root, $NoPath)
    $ErrorActionPreference = 'Stop'
    $ProgressPreference = 'SilentlyContinue' # the progress bar makes downloads very slow in 5.1
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    $releases = 'https://github.com/thengineer/structural-mcp-csi/releases'
    $name = 'structural-mcp-csi'

    $stay = [bool]$Version
    if (-not $Version) {
        # The redirect names the newest stable release. Unlike the API, it has no hourly limit per
        # address, which a company network would share.
        $request = [Net.WebRequest]::Create("$releases/latest")
        $request.AllowAutoRedirect = $false
        $response = $request.GetResponse()
        $target = $response.Headers['Location']
        $response.Close()
        if ($target -notmatch '/tag/v(\d+\.\d+\.\d+)$') { throw "Could not find the newest release at $releases." }
        $Version = $Matches[1]
    }
    $Version = $Version -replace '^v'
    if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') { throw "'$Version' is not a version such as 0.5.0." }

    $versions = Join-Path $Root 'versions'
    $folder = Join-Path $versions $Version
    $current = Join-Path $Root 'current'

    if (-not (Test-Path (Join-Path $folder "$name.exe"))) {
        $work = Join-Path $versions ".new-$([Guid]::NewGuid().ToString('N'))"
        New-Item -ItemType Directory -Force $work | Out-Null
        try {
            $file = "$name-$Version-win-x64.zip"
            $zip = Join-Path $work $file
            Write-Host "Downloading $name $Version ..."
            Invoke-WebRequest "$releases/download/v$Version/$file" -OutFile $zip -UseBasicParsing
            Invoke-WebRequest "$releases/download/v$Version/$file.sha256" -OutFile "$zip.sha256" -UseBasicParsing
            $expected = ((Get-Content "$zip.sha256" -Raw).Trim() -split '\s+')[0]
            # .NET instead of Get-FileHash and Expand-Archive: Windows PowerShell can't find those when it
            # was started from PowerShell 7, as AI agents often do.
            $sha = [Security.Cryptography.SHA256]::Create()
            $stream = [IO.File]::OpenRead($zip)
            try { $actual = [BitConverter]::ToString($sha.ComputeHash($stream)) -replace '-' } finally { $stream.Dispose(); $sha.Dispose() }
            if ($expected -notmatch '^[0-9a-fA-F]{64}$' -or $actual -ne $expected) {
                throw "The download does not match the release's checksum. Nothing was installed."
            }
            $app = Join-Path $work 'app'
            Add-Type -AssemblyName System.IO.Compression.FileSystem
            [IO.Compression.ZipFile]::ExtractToDirectory($zip, $app)

            # Security software or company policy can block a program that isn't code-signed. Find out now.
            $start = New-Object Diagnostics.ProcessStartInfo (Join-Path $app "$name.exe")
            $start.UseShellExecute = $false
            $start.CreateNoWindow = $true
            $start.RedirectStandardInput = $true
            $start.RedirectStandardError = $true # its log
            try { $process = [Diagnostics.Process]::Start($start) }
            catch { throw "Windows did not let $name start: $($_.Exception.InnerException.Message) Nothing was installed. Security software or company policy may block it; ask your IT department." }
            $log = $process.StandardError.ReadToEndAsync()
            $process.StandardInput.Close() # the server ends when its input closes
            if (-not $process.WaitForExit(60000)) { $process.Kill(); $process.WaitForExit(); throw "$name did not respond. Nothing was installed." }
            if ($process.ExitCode -ne 0) { throw "$name did not start correctly (exit code $($process.ExitCode)). Nothing was installed. $($log.Result)" }

            # A folder without the program can only be left over from a failed deletion.
            if (Test-Path $folder) { Remove-Item $folder -Recurse -Force }
            Move-Item $app $folder
        }
        finally { Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue }
    }

    $link = Get-Item $current -Force -ErrorAction SilentlyContinue
    $previous = $null
    if ($link) {
        if (-not ($link.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "$current is a normal folder. Move it away, then run this again." }
        $previous = Split-Path @($link.Target)[0] -Leaf
    }
    if ($previous -ne $Version) {
        if ($link) { [IO.Directory]::Delete($current) } # removes only the link, never the version it points to
        New-Item -ItemType Junction -Path $current -Target $folder | Out-Null
        # Renaming fails as a whole while a server uses the folder, so a version is deleted completely or not at all.
        Get-ChildItem $versions -Directory | Where-Object { $_.Name -notin $Version, $previous -and $_.Name -notlike '.new-*' } | ForEach-Object {
            try { if ($_.Name -notlike '*.deleting') { Rename-Item $_.FullName "$($_.Name).deleting" } } catch { return }
            Remove-Item (Join-Path $versions "$($_.Name -replace '\.deleting$').deleting") -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    # The server looks for this file before it updates itself.
    $pinned = Join-Path $Root 'pinned'
    if ($stay) { [IO.File]::WriteAllText($pinned, 'Installed with -Version: no automatic updates.') }
    elseif (Test-Path $pinned) { Remove-Item $pinned -Force }

    if (-not $NoPath) {
        # Through the registry, because [Environment] would replace variables such as %USERPROFILE% in PATH.
        $key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Environment', $true)
        try {
            $path = [string]$key.GetValue('Path', '', 'DoNotExpandEnvironmentNames')
            $entries = @($path -split ';' | Where-Object { $_ })
            if ($current -notin $entries) {
                $kind = if ($key.GetValueNames() -contains 'Path') { $key.GetValueKind('Path') } else { 'ExpandString' }
                $key.SetValue('Path', (($entries + $current) -join ';'), $kind)
                # Tells running programs that the environment changed; the variable itself is not kept.
                [Environment]::SetEnvironmentVariable('STRUCTURAL_MCP_CSI_PATH_CHANGED', '1', 'User')
                [Environment]::SetEnvironmentVariable('STRUCTURAL_MCP_CSI_PATH_CHANGED', $null, 'User')
            }
        }
        finally { $key.Dispose() }
        if ($current -notin ($env:Path -split ';')) { $env:Path = "$env:Path;$current" }
        $other = $entries | ForEach-Object { [Environment]::ExpandEnvironmentVariables($_) } |
            Where-Object { $_ -ne $current -and (Test-Path (Join-Path $_ "$name.exe") -ErrorAction SilentlyContinue) } | Select-Object -First 1
        if ($other) { Write-Warning "Another copy of $name in '$other' comes first in your PATH and may be used instead. Remove it." }
    }

    if (-not $previous) { Write-Host "Installed $name $Version." }
    elseif ($previous -eq $Version) { Write-Host "$name $Version is already installed." }
    else { Write-Host "Changed $name from $previous to $Version." }
    Write-Host "Program: $(Join-Path $current "$name.exe")"
    if ($stay) { Write-Host 'It stays on this version. Run the script without -Version to get automatic updates again.' }
    elseif ([version]($Version -replace '-.*') -gt [version]'0.6.0') { Write-Host 'It updates itself from now on (turn off: https://github.com/thengineer/structural-mcp-csi#updates).' }
    Write-Host 'Restart your AI client completely so that it uses this version.'
} $Version $Root $NoPath
