<#
.SYNOPSIS
Tests the current main branch against real CSI products, then tags and pushes a release.

.DESCRIPTION
GitHub Actions builds and publishes the release when the tag arrives, but its runners
have no CSI licence. This script runs the checks that need ETABS and SAP2000 first:

  1. main is checked out, clean and identical to origin/main, and the tag is new.
  2. Unit tests pass.
  3. A self-contained package is published locally, exactly as the release workflow does.
  4. The integration tests (tests/integration/live_test.py) pass against that package.
  5. After you confirm, the tag is created and pushed. That starts the release workflow.

Close your own ETABS and SAP2000 windows before running it.

.EXAMPLE
./scripts/release.ps1 -Version 0.3.0

.EXAMPLE
# Skip scenarios that fail because of known, logged issues. They are printed as SKIP.
./scripts/release.ps1 -Version 0.3.0 -Skip 'sap2000-27:geometry-tables'
#>
param(
    [Parameter(Mandatory)][string]$Version,
    [string[]]$Skip = @(),
    [string[]]$Only = @()
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Push-Location $root
function Invoke-Checked([string]$what, [scriptblock]$command) {
    & $command
    if ($LASTEXITCODE -ne 0) { throw "$what failed (exit code $LASTEXITCODE)." }
}
try {
    if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.]+)?$') { throw "Version '$Version' is not <major>.<minor>.<patch>[-prerelease]." }
    $tag = "v$Version"

    Write-Host "== Checking the repository"
    Invoke-Checked 'git fetch' { git fetch --quiet origin --tags }
    if ((git branch --show-current) -ne 'main') { throw 'Check out main first.' }
    if (git status --porcelain) { throw 'The working tree has uncommitted changes. Commit or stash them first.' }
    if ((git rev-parse HEAD) -ne (git rev-parse origin/main)) { throw 'main differs from origin/main. Pull or push first.' }
    if (git tag --list $tag) { throw "Tag $tag already exists." }

    # Without them, nobody who installs this version could ever be updated automatically.
    if ([regex]::Matches((Get-Content AutoUpdates/public-keys.pem -Raw), 'BEGIN PUBLIC KEY').Count -lt 2) { throw 'AutoUpdates/public-keys.pem holds no keys. Run scripts/new-update-key.ps1 once and commit the file.' }

    Write-Host "== Unit tests"
    Invoke-Checked 'Unit tests' { dotnet test tests -c Release --nologo -v q }

    Write-Host "== Publishing $Version locally"
    $package = Join-Path ([IO.Path]::GetTempPath()) "structural-mcp-csi-release-$Version"
    if (Test-Path $package) { Remove-Item $package -Recurse -Force }
    Invoke-Checked 'Publish' { dotnet publish structural-mcp-csi.csproj -c Release -r win-x64 --self-contained -o $package "-p:Version=$Version" --nologo -v q }
    $exe = Join-Path $package 'structural-mcp-csi.exe'
    if (Get-ChildItem $package -Recurse -Filter CSiAPIv1.dll) { throw 'CSiAPIv1.dll must not be shipped.' }

    Write-Host "== Integration tests (real CSI products)"
    $arguments = @('tests/integration/live_test.py', $exe)
    if ($Only) { $arguments += @('--only', ($Only -join ',')) }
    if ($Skip) { $arguments += @('--skip', ($Skip -join ',')) }
    Invoke-Checked 'Integration tests' { python @arguments }

    Write-Host ""
    $answer = Read-Host "All checks passed for $(git rev-parse --short HEAD). Tag and push $tag to start the release? [y/N]"
    if ($answer -notmatch '^(y|yes)$') { Write-Host 'Not tagged.'; return }
    Invoke-Checked 'git tag' { git tag -a $tag -m "Release $tag" }
    Invoke-Checked 'git push' { git push origin $tag }
    Write-Host "Existing installations get it once you run ./scripts/approve-update.ps1 -Version $Version, some days from now."
    Write-Host "Pushed $tag. Follow the release at https://github.com/thengineer/structural-mcp-csi/actions"
    Remove-Item $package -Recurse -Force -ErrorAction SilentlyContinue
}
finally {
    Pop-Location
}
