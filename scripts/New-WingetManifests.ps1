<#
.SYNOPSIS
Writes and validates winget manifests for a published GitHub release.

.DESCRIPTION
Downloads the release zip to compute its SHA-256, then writes the three manifest files
winget-pkgs expects under manifests/t/thengineer/structural-mcp-csi/<version>/ in -Output.
Submit that folder as a pull request to https://github.com/microsoft/winget-pkgs, for
example with `wingetcreate submit <folder>`.

The zip holds a multi-file portable app (the exe plus .NET and its DLLs), so winget
extracts it and adds the install folder to PATH (ArchiveBinariesDependOnPath) instead
of creating a symlink to the exe.

.EXAMPLE
./scripts/New-WingetManifests.ps1 -Version 0.3.0
#>
param(
    [Parameter(Mandatory)][string]$Version,
    [string]$Output = (Join-Path ([IO.Path]::GetTempPath()) 'structural-mcp-csi-winget')
)
$ErrorActionPreference = 'Stop'
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw 'winget gets stable versions only, such as 0.3.0.' }

$id = 'thengineer.structural-mcp-csi'
$repo = 'https://github.com/thengineer/structural-mcp-csi'
$url = "$repo/releases/download/v$Version/structural-mcp-csi-$Version-win-x64.zip"
$schema = '1.28.0'

$zip = Join-Path ([IO.Path]::GetTempPath()) "structural-mcp-csi-$Version-win-x64.zip"
Invoke-WebRequest $url -OutFile $zip -UseBasicParsing
$sha256 = (Get-FileHash $zip -Algorithm SHA256).Hash
Remove-Item $zip

$folder = Join-Path $Output "manifests/t/thengineer/structural-mcp-csi/$Version"
New-Item -ItemType Directory -Force $folder | Out-Null
$header = "# Created with scripts/New-WingetManifests.ps1 from $repo"

@"
$header
# yaml-language-server: `$schema=https://aka.ms/winget-manifest.version.$schema.schema.json

PackageIdentifier: $id
PackageVersion: $Version
DefaultLocale: en-US
ManifestType: version
ManifestVersion: $schema
"@ | Set-Content (Join-Path $folder "$id.yaml") -Encoding utf8NoBOM

@"
$header
# yaml-language-server: `$schema=https://aka.ms/winget-manifest.installer.$schema.schema.json

PackageIdentifier: $id
PackageVersion: $Version
InstallerType: zip
NestedInstallerType: portable
NestedInstallerFiles:
- RelativeFilePath: structural-mcp-csi.exe
  PortableCommandAlias: structural-mcp-csi
ArchiveBinariesDependOnPath: true
ReleaseDate: $(Get-Date -Format 'yyyy-MM-dd')
Installers:
- Architecture: x64
  InstallerUrl: $url
  InstallerSha256: $sha256
ManifestType: installer
ManifestVersion: $schema
"@ | Set-Content (Join-Path $folder "$id.installer.yaml") -Encoding utf8NoBOM

@"
$header
# yaml-language-server: `$schema=https://aka.ms/winget-manifest.defaultLocale.$schema.schema.json

PackageIdentifier: $id
PackageVersion: $Version
PackageLocale: en-US
Publisher: thengineer
PublisherUrl: https://github.com/thengineer
PublisherSupportUrl: $repo/issues
PrivacyUrl: $repo/blob/main/PRIVACY.md
PackageName: Structural MCP for CSI ETABS & SAP2000
PackageUrl: $repo
License: GPL-3.0-only
LicenseUrl: $repo/blob/main/LICENSE
ShortDescription: Unofficial MCP server that lets AI safely build, edit, analyse and design ETABS and SAP2000 models
Description: |-
  Turn Claude, Codex, Copilot or any other MCP client into a hands-on ETABS and SAP2000 operator. It builds
  and edits models, reaches every database table (loads, assignments, design preferences, results), runs
  analysis and design, and hands you the numbers, all through CSI's official API on your own computer.
  Safe by default: read-only modes, no accidental version upgrades, and every edit is read back and verified.
  Requires a licensed ETABS or SAP2000. Not affiliated with, endorsed by or supported by Computers and
  Structures, Inc.
Moniker: structural-mcp-csi
Tags:
- ai
- etabs
- mcp
- mcp-server
- sap2000
- structural-engineering
ReleaseNotesUrl: $repo/releases/tag/v$Version
ManifestType: defaultLocale
ManifestVersion: $schema
"@ | Set-Content (Join-Path $folder "$id.locale.en-US.yaml") -Encoding utf8NoBOM

winget validate --manifest $folder
if ($LASTEXITCODE -ne 0) { throw 'winget validate failed.' }
Write-Host "Manifests ready in $folder"
