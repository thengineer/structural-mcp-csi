# Build and publish structural-mcp-csi to bin/publish/<Version>/ using the Local profile.
$ErrorActionPreference = 'Stop'

Push-Location -LiteralPath $PSScriptRoot
try {
    dotnet build structural-mcp-csi.csproj -c Release
    if ($LASTEXITCODE -ne 0) {
        throw "Build failed (exit code $LASTEXITCODE)."
    }

    dotnet publish structural-mcp-csi.csproj -c Release -p:PublishProfile=Local
    if ($LASTEXITCODE -ne 0) {
        throw "Publish failed (exit code $LASTEXITCODE)."
    }
}
finally {
    Pop-Location
}
