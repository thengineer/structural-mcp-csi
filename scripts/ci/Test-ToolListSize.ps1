<#
.SYNOPSIS
Fails if the server's tools/list grows past its budget.

.DESCRIPTION
Clients load every tool's name, description and schema into the model's context in each
conversation, so the tool list is kept terse. This measures the compact JSON of the tools the
server reports. Raise the budget deliberately, after trimming what you can.

.EXAMPLE
./scripts/ci/Test-ToolListSize.ps1 -App bin/Release/net10.0-windows
#>
param(
    [Parameter(Mandatory)][string]$App,
    [int]$Budget = 17700
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ServerTools.ps1')

# Resolve here: .NET resolves a relative path against the process directory, not PowerShell's location.
$tools = @(Get-ServerToolList (Join-Path (Resolve-Path $App).Path 'structural-mcp-csi.exe'))
$size = (ConvertTo-Json -InputObject $tools -Depth 50 -Compress).Length
$largest = $tools | Sort-Object { (ConvertTo-Json -InputObject $_ -Depth 50 -Compress).Length } -Descending | Select-Object -First 3
Write-Host "tools/list: $size of $Budget characters for $($tools.Count) tools. Largest: $($largest.name -join ', ')."
if ($size -gt $Budget) { throw "tools/list is $size characters, over the $Budget budget. Shorten tool and parameter descriptions." }
