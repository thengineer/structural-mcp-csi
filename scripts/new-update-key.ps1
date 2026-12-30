#Requires -Version 7
<#
.SYNOPSIS
Creates the two keys that approve updates. Run once, yourself: nobody else should see the passwords.

.DESCRIPTION
Installed servers update themselves only to a version signed with one of these keys (scripts/approve-update.ps1).
Creates a main key and a spare one, each as a password-protected file in -Folder, outside the repository, and
writes their public halves to AutoUpdates/public-keys.pem, which is built into the server.

Then:
  1. Move the spare key to a place that is not on this computer, and keep its password there too.
  2. Commit AutoUpdates/public-keys.pem.

If both keys are lost, installed servers can never be updated again. If the main key is stolen, approve a
version that contains new keys, signed with the spare.

.EXAMPLE
./scripts/new-update-key.ps1
#>
param([string]$Folder = (Join-Path $env:USERPROFILE '.structural-mcp-csi-keys'))
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$publicFile = Join-Path $root 'AutoUpdates/public-keys.pem'

if ((Get-Content $publicFile -Raw) -match 'BEGIN PUBLIC KEY') { throw "$publicFile already holds keys. Servers that know only those could not be updated with new ones." }
$full = [IO.Path]::GetFullPath($Folder, $PWD.Path)
if ("$full\".StartsWith("$root\", [StringComparison]::OrdinalIgnoreCase)) { throw 'Choose a folder outside the repository, so a key is never committed.' }
$files = @{ main = Join-Path $full 'main.pem'; spare = Join-Path $full 'spare.pem' }
foreach ($file in $files.Values) { if (Test-Path $file) { throw "$file already exists." } }

function Read-NewPassword([string]$Name) {
    while ($true) {
        $first = Read-Host "Password for the $Name key (at least 12 characters)" -AsSecureString | ConvertFrom-SecureString -AsPlainText
        if ($first.Length -lt 12) { Write-Host 'Too short.'; continue }
        if ($first -ceq (Read-Host 'Repeat it' -AsSecureString | ConvertFrom-SecureString -AsPlainText)) { return $first }
        Write-Host 'The two were different.'
    }
}

$public = [ordered]@{}
$private = @{}
foreach ($name in 'main', 'spare') {
    $password = Read-NewPassword $name
    $key = [Security.Cryptography.ECDsa]::Create([Security.Cryptography.ECCurve+NamedCurves]::nistP256)
    try {
        $protection = [Security.Cryptography.PbeParameters]::new('Aes256Cbc', 'SHA256', 600000)
        $private[$name] = $key.ExportEncryptedPkcs8PrivateKeyPem($password, $protection)
        $public[$name] = $key.ExportSubjectPublicKeyInfoPem()
    }
    finally { $key.Dispose() }
}

New-Item -ItemType Directory -Force $full | Out-Null
foreach ($name in 'main', 'spare') { Set-Content $files[$name] $private[$name] -Encoding ascii }
$text = (Get-Content $publicFile -Raw).TrimEnd()
foreach ($name in 'main', 'spare') { $text += "`n`nThe $name key:`n$($public[$name])" }
Set-Content $publicFile $text -Encoding ascii

Write-Host ''
Write-Host "Created $($files.main) and $($files.spare)."
Write-Host 'Now move spare.pem off this computer, for example to a USB drive in a safe place, and commit AutoUpdates/public-keys.pem.'
