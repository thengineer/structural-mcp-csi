<#
.SYNOPSIS
Packs a published build into an MCPB bundle (one-click install in Claude Desktop and other MCPB clients).

.DESCRIPTION
Copies the self-contained build into server/, fills packaging/mcpb/manifest.json with the
version and the tool list the server itself reports, then validates and packs it with the
official MCPB CLI. Requires Node.js (npx). Writes the bundle path to stdout and, on GitHub
Actions, to the step outputs "path" and "sha256".
#>
param(
    [Parameter(Mandatory)][string]$App,
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][string]$Output
)
$ErrorActionPreference = 'Stop'
$mcpbCli = '@anthropic-ai/mcpb@2.1.2'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$exe = Join-Path $App 'structural-mcp-csi.exe'

. (Join-Path $PSScriptRoot 'ServerTools.ps1')

$stage = Join-Path ([IO.Path]::GetTempPath()) "mcpb-$([Guid]::NewGuid().ToString('N'))"
try {
    New-Item -ItemType Directory -Force (Join-Path $stage 'server') | Out-Null
    Copy-Item (Join-Path $App '*') (Join-Path $stage 'server') -Recurse
    Copy-Item (Join-Path $root 'LICENSE'), (Join-Path $root 'PRIVACY.md'), (Join-Path $root 'assets/icon.png') $stage

    $manifest = Get-Content (Join-Path $root 'packaging/mcpb/manifest.json') -Raw | ConvertFrom-Json -AsHashtable
    $manifest.version = $Version
    # The manifest lists each tool with its first sentence; clients read the full schema at runtime.
    $manifest.tools = @(Get-ServerTools $exe | ForEach-Object { [ordered]@{ name = $_.name; description = $_.description } })
    $manifest | ConvertTo-Json -Depth 10 | Set-Content (Join-Path $stage 'manifest.json') -Encoding utf8NoBOM

    npx --yes $mcpbCli validate (Join-Path $stage 'manifest.json')
    if ($LASTEXITCODE -ne 0) { throw 'MCPB manifest validation failed.' }
    $bundle = [IO.Path]::GetFullPath($Output)
    npx --yes $mcpbCli pack $stage $bundle
    if ($LASTEXITCODE -ne 0) { throw 'MCPB pack failed.' }
}
finally { Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue }

$sha256 = (Get-FileHash $bundle -Algorithm SHA256).Hash.ToLowerInvariant()
if ($env:GITHUB_OUTPUT) { "path=$bundle", "sha256=$sha256" | Out-File $env:GITHUB_OUTPUT -Append -Encoding utf8 }
$bundle
