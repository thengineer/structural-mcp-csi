<#
.SYNOPSIS
Installs the checked-out code as the local development server, behind a stable path.

.DESCRIPTION
Publishes this checkout (framework-dependent, win-x64) to a new folder under
<Root>\builds\<version>, checks that it starts and reports that version, then points the
junction <Root>\current at it. Register <Root>\current\structural-mcp-csi.exe in your MCP
clients once; later installs only switch the junction.

The executable can't be overwritten while a client runs it, but the junction can always be
switched: running servers keep their build until the client restarts them. Older builds beyond
-Keep are deleted unless a server still uses them.

The version is the latest release tag plus a local suffix, e.g. 0.3.0-local.20261207T031500.ga1b2c3d,
with ".dirty" when the checkout has uncommitted changes. A telemetry.local.json next to the
project file is included, as in any local build.

.EXAMPLE
./scripts/install-local.ps1
#>
param(
    [string]$Root = (Join-Path $env:LOCALAPPDATA 'structural-mcp-csi-dev'),
    [int]$Keep = 5
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent

function Invoke-Git { $out = & git -C $repo @args; if ($LASTEXITCODE -ne 0) { throw "git $args failed." }; $out }

$tag = & git -C $repo describe --tags --abbrev=0 2>$null
$base = if ($tag -match '^v?(\d+\.\d+\.\d+)') { $Matches[1] } else { '0.0.0' }
$sha = Invoke-Git rev-parse --short HEAD
$dirty = if (Invoke-Git status --porcelain) { '.dirty' } else { '' }
$version = "$base-local.$(Get-Date -Format 'yyyyMMddTHHmmss').g$sha$dirty"

$builds = Join-Path $Root 'builds'
$build = Join-Path $builds $version
$current = Join-Path $Root 'current'

Write-Host "== Publishing $version"
& dotnet publish (Join-Path $repo 'structural-mcp-csi.csproj') -c Release -p:PublishProfile=Local "-p:Version=$version" -o $build --nologo -v quiet -clp:ErrorsOnly
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }

Write-Host '== Checking the new build (smoke test, telemetry off)'
$exe = Join-Path $build 'structural-mcp-csi.exe'
$output = & python -I (Join-Path $PSScriptRoot 'smoke-telemetry.py') $exe
if ($LASTEXITCODE -ne 0) { $output; throw 'Smoke test failed; current was not switched.' }
if (-not ($output -ceq "Version: $version")) { $output; throw "The new build does not report version $version." }

Write-Host "== Switching $current"
if (Test-Path $current) {
    if (-not ((Get-Item $current -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "$current exists and is not a junction. Move it away first."
    }
    # Removes only the link, never the build it points to.
    [IO.Directory]::Delete($current)
}
New-Item -ItemType Junction -Path $current -Target $build | Out-Null

# Keep the newest builds. Renaming fails as a whole while a server still uses a build, so a
# build is either deleted completely or left intact.
foreach ($old in Get-ChildItem $builds -Directory | Where-Object Name -notlike '*.deleting' |
    Sort-Object CreationTime -Descending | Select-Object -Skip $Keep) {
    try { Rename-Item $old.FullName "$($old.Name).deleting" } catch { Write-Host "Kept $($old.Name): still in use."; continue }
    Remove-Item "$($old.FullName).deleting" -Recurse -Force
}

$running = @(Get-Process structural-mcp-csi -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$Root*" })
Write-Host ''
Write-Host "Installed $version"
Write-Host "Stable path: $(Join-Path $current 'structural-mcp-csi.exe')"
# .NET loads the app's assemblies through the junction, so restart running servers promptly.
if ($running) { Write-Host "$($running.Count) running server(s): restart them to use this build (Claude Code: /mcp, reconnect)." }
