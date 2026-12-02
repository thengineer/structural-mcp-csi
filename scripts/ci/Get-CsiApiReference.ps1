<#
.SYNOPSIS
Downloads a CSiAPIv1.dll to compile against on machines without CSI (CI).

.DESCRIPTION
CSI does not publish its API on NuGet. This uses the third-party package
CSIAPIv1-All (API 2.12), pinned by SHA-256. The DLL is a compile-time
reference only: it is never copied into build output or releases. At runtime
the server loads CSiAPIv1.dll from the user's own CSI installation.

Writes the DLL's full path to stdout and, on GitHub Actions, to the step output "path".
#>
param(
    [string]$Destination = (Join-Path ([IO.Path]::GetTempPath()) 'csi-api-reference')
)
$ErrorActionPreference = 'Stop'

$package = 'csiapiv1-all'
$version = '2.12.0'
$packageSha256 = '327e699c22e4a07678e5f6f1ac0e734f0c3dec37ac0ef3c66a66375c917e0ba6'
$dllSha256 = '7bb91b031c701343377da13bc303b717f2294ba16cdb7923b0df4fbb7e18b0d5'

New-Item -ItemType Directory -Force $Destination | Out-Null
$archive = Join-Path $Destination "$package.$version.nupkg.zip"
Invoke-WebRequest "https://api.nuget.org/v3-flatcontainer/$package/$version/$package.$version.nupkg" -OutFile $archive -UseBasicParsing

$actual = (Get-FileHash $archive -Algorithm SHA256).Hash.ToLowerInvariant()
if ($actual -ne $packageSha256) { throw "$package $version hash mismatch: expected $packageSha256, got $actual." }

# Extract only the one file needed; nothing from the package is executed.
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [IO.Compression.ZipFile]::OpenRead($archive)
try {
    $entry = $zip.GetEntry('lib/net8.0/CSiAPIv1.dll') ?? $(throw 'lib/net8.0/CSiAPIv1.dll not found in package.')
    $dll = Join-Path $Destination 'CSiAPIv1.dll'
    [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $dll, $true)
}
finally { $zip.Dispose() }

$actual = (Get-FileHash $dll -Algorithm SHA256).Hash.ToLowerInvariant()
if ($actual -ne $dllSha256) { throw "CSiAPIv1.dll hash mismatch: expected $dllSha256, got $actual." }

if ($env:GITHUB_OUTPUT) { "path=$dll" | Out-File $env:GITHUB_OUTPUT -Append -Encoding utf8 }
$dll
