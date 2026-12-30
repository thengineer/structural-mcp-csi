# Dot-source this file to get Get-ServerTools, shared by the MCPB bundle and the README tool list,
# and Get-ServerToolList, the raw tools/list result that the size budget check measures.

function Get-ServerToolList([string]$Exe) {
    # Ask the server for its tool list over MCP stdio, with telemetry and updates off.
    $info = [Diagnostics.ProcessStartInfo]::new($Exe)
    $info.RedirectStandardInput = $true; $info.RedirectStandardOutput = $true; $info.RedirectStandardError = $true
    $info.UseShellExecute = $false
    $info.Environment['STRUCTURAL_MCP_CSI_TELEMETRY_ENABLED'] = 'false'
    $info.Environment['STRUCTURAL_MCP_CSI_AUTO_UPDATE'] = 'false'
    $process = [Diagnostics.Process]::Start($info)
    try {
        $process.StandardInput.WriteLine('{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"structural-mcp-csi-build","version":"1"}}}')
        $null = $process.StandardOutput.ReadLine()
        $process.StandardInput.WriteLine('{"jsonrpc":"2.0","method":"notifications/initialized","params":{}}')
        $process.StandardInput.WriteLine('{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}')
        $tools = ($process.StandardOutput.ReadLine() | ConvertFrom-Json).result.tools
        $process.StandardInput.Close()
        if (-not $process.WaitForExit(20000)) { throw 'The server did not exit.' }
    }
    finally { if (-not $process.HasExited) { $process.Kill() } }
    if (-not $tools) { throw 'The server reported no tools.' }
    $tools
}

function Get-ServerTools([string]$Exe) {
    # Each tool with the first sentence of its description ("e.g." and "i.e." don't end a sentence).
    Get-ServerToolList $Exe | Sort-Object name | ForEach-Object {
        [pscustomobject]@{ name = $_.name; description = ($_.description -split '(?<=(?<!\be\.g|\bi\.e)\.)\s', 2)[0] }
    }
}
