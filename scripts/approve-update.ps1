#Requires -Version 7
<#
.SYNOPSIS
Approves a published release for everyone who already has structural-mcp-csi installed.

.DESCRIPTION
A release is available at once to anyone who installs or updates by hand. Existing installations move to it only
after this script: run it some days later, once usage data and problem reports show that the version is good.

  1. main is checked out, clean and identical to origin/main, and the version is a stable release newer than the
     approved one.
  2. The release's files were built by this repository's release workflow (GitHub attestation).
  3. The program starts and reports that version.
  4. After you confirm and enter the key's password, updates/approved.json is signed and the Claude Code plugin is
     set to the version. Both are committed to main and pushed.

An approval can't be taken back: servers never go to an older version. Approve a fixed, newer one instead.
With -WhatIf, everything is checked and signed, but nothing is written, committed or pushed.

.EXAMPLE
./scripts/approve-update.ps1 -Version 0.7.0

.EXAMPLE
# With the spare key
./scripts/approve-update.ps1 -Version 0.7.0 -Key E:\spare.pem
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)][string]$Version,
    [string]$Key = (Join-Path $env:USERPROFILE '.structural-mcp-csi-keys\main.pem')
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$repository = 'thengineer/structural-mcp-csi'
$name = 'structural-mcp-csi'
$approvalFile = 'updates/approved.json'
$pluginFile = 'plugins/structural-mcp-csi/.claude-plugin/plugin.json'
$keyFile = [IO.Path]::GetFullPath($Key, $PWD.Path)
Push-Location $root
function Invoke-Checked([string]$What, [scriptblock]$Command) {
    & $Command
    if ($LASTEXITCODE -ne 0) { throw "$What failed (exit code $LASTEXITCODE)." }
}
$work = Join-Path ([IO.Path]::GetTempPath()) "$name-approve-$([Guid]::NewGuid().ToString('N'))"
try {
    $Version = $Version -replace '^v'
    if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "'$Version' is not a stable version such as 0.7.0." }
    if (-not (Test-Path $keyFile)) { throw "The key $keyFile does not exist. Create it once with scripts/new-update-key.ps1." }
    $publicKeys = [regex]::Matches((Get-Content 'AutoUpdates/public-keys.pem' -Raw), '(?s)-----BEGIN PUBLIC KEY-----.+?-----END PUBLIC KEY-----').Value
    if (-not $publicKeys) { throw 'AutoUpdates/public-keys.pem holds no keys, so no installed server would accept an approval.' }

    Write-Host '== Checking the repository'
    Invoke-Checked 'git fetch' { git fetch --quiet origin }
    if ((git branch --show-current) -ne 'main') { throw 'Check out main first.' }
    if (git status --porcelain) { throw 'The working tree has uncommitted changes. Commit or stash them first.' }
    if ((git rev-parse HEAD) -ne (git rev-parse origin/main)) { throw 'main differs from origin/main. Pull or push first.' }
    if (Test-Path $approvalFile) {
        $payload = [Convert]::FromBase64String((Get-Content $approvalFile -Raw | ConvertFrom-Json).payload)
        $approved = ([Text.Encoding]::UTF8.GetString($payload) | ConvertFrom-Json).version
        if ([version]$Version -le [version]$approved) { throw "$approved is already approved. Servers never go to an older version." }
    }

    Write-Host "== Checking the release v$Version"
    $release = gh release view "v$Version" --repo $repository --json isDraft,isPrerelease,publishedAt,assets | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0) { throw "There is no release v$Version." }
    if ($release.isDraft -or $release.isPrerelease) { throw "v$Version is a draft or a prerelease." }
    New-Item -ItemType Directory $work -WhatIf:$false | Out-Null
    $zip = Join-Path $work "$name-$Version-win-x64.zip"
    $mcpb = Join-Path $work "$name-$Version.mcpb"
    Invoke-Checked 'Download' { gh release download "v$Version" --repo $repository --dir $work --pattern (Split-Path $zip -Leaf) --pattern (Split-Path $mcpb -Leaf) }
    foreach ($file in $zip, $mcpb) {
        Invoke-Checked "Checking who built $(Split-Path $file -Leaf)" { gh attestation verify $file --repo $repository --signer-workflow "$repository/.github/workflows/release.yml" --source-ref "refs/tags/v$Version" | Out-Null }
    }

    Write-Host '== Starting the program (usage data and updates off)'
    $app = Join-Path $work 'app'
    [IO.Compression.ZipFile]::ExtractToDirectory($zip, $app)
    $output = python -I scripts/smoke-telemetry.py (Join-Path $app "$name.exe")
    if ($LASTEXITCODE -ne 0) { $output; throw 'The program did not pass the smoke test.' }
    if ($output -cnotcontains "Version: $Version") { throw "The program does not report version $Version." }

    $days = [Math]::Floor(((Get-Date).ToUniversalTime() - ([datetime]$release.publishedAt).ToUniversalTime()).TotalDays)
    Write-Host ''
    Write-Host "v$Version was published $days day(s) ago. Downloads so far:"
    $release.assets | Where-Object name -match '\.(zip|mcpb)$' | ForEach-Object { Write-Host "  $($_.downloadCount)  $($_.name)" }
    Write-Host 'Look at its tool runs, failures and problem reports in PostHog before you go on.'
    if ($days -lt 3) { Write-Warning 'That is less than 3 days. Go on only for an urgent fix.' }
    if (-not $WhatIfPreference -and (Read-Host "Update everyone to ${Version}? [y/N]") -notmatch '^(y|yes)$') { Write-Host 'Not approved.'; return }

    $signer = [Security.Cryptography.ECDsa]::Create()
    try {
        $password = Read-Host "Password for $keyFile" -AsSecureString | ConvertFrom-SecureString -AsPlainText
        try { $signer.ImportFromEncryptedPem((Get-Content $keyFile -Raw), $password) }
        catch { throw 'The password is wrong, or the file is not a key. Nothing was approved.' }
        finally { $password = $null }
        $content = [ordered]@{
            product = $name; version = $Version
            zipSha256 = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
            approvedAt = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
        } | ConvertTo-Json -Compress
        $bytes = [Text.Encoding]::UTF8.GetBytes($content)
        $signature = $signer.SignData($bytes, [Security.Cryptography.HashAlgorithmName]::SHA256)
    }
    finally { $signer.Dispose() }
    # With the keys the servers know, not with the one that has just signed.
    $accepted = $publicKeys | Where-Object {
        $public = [Security.Cryptography.ECDsa]::Create()
        try { $public.ImportFromPem($_); $public.VerifyData($bytes, $signature, [Security.Cryptography.HashAlgorithmName]::SHA256) } finally { $public.Dispose() }
    }
    if (-not $accepted) { throw 'This key is not one of those in AutoUpdates/public-keys.pem. Nothing was approved.' }

    $url = "https://github.com/$repository/releases/download/v$Version/$name-$Version.mcpb"
    $plugin = (Get-Content $pluginFile -Raw) -replace '("version":\s*")[^"]*"', "`${1}$Version`"" -replace '("mcpServers":\s*")[^"]*"', "`${1}$url`""
    $parsed = $plugin | ConvertFrom-Json
    if ($parsed.version -ne $Version -or $parsed.mcpServers -ne $url) { throw "Could not set the version in $pluginFile." }

    Write-Host "Signed: $content"
    if (-not $PSCmdlet.ShouldProcess("origin/main", "Approve $Version for all installations")) { return }
    New-Item -ItemType Directory -Force (Split-Path $approvalFile) | Out-Null
    [ordered]@{ payload = [Convert]::ToBase64String($bytes); signature = [Convert]::ToBase64String($signature) } | ConvertTo-Json | Set-Content $approvalFile -Encoding utf8NoBOM
    Set-Content $pluginFile $plugin -Encoding utf8NoBOM -NoNewline
    Invoke-Checked 'git add' { git add -- $approvalFile $pluginFile }
    Invoke-Checked 'git commit' { git commit --quiet -m "Approve $Version for existing installations" -- $approvalFile $pluginFile }
    Invoke-Checked 'git push' { git push --quiet origin HEAD:main }
    Write-Host "Approved $Version. Installed servers find it within a day and use it from their next start."
}
finally {
    Pop-Location
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue -WhatIf:$false
}
