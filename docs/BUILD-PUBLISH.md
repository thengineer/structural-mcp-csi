# Build and publish locally

## Prerequisites

- 64-bit Windows, with the .NET 8 Windows Desktop Runtime.
- The .NET SDK specified in `global.json` (servicing patches in the same feature band are accepted).
- A `CSiAPIv1.dll` to compile against. The default is the SAP2000 27 installation. Pass `-p:CsiApiPath="C:\path\to\CSiAPIv1.dll"` to use another one. The code must compile against API 2.12, the version CI uses.

CSI's DLL is a compile-time reference only and is never copied to the output. At runtime the server loads `CSiAPIv1.dll` from the CSI installation with the newest API. Set `STRUCTURAL_MCP_CSI_API_PATH` to the full path of a specific DLL to override that choice. Without any CSI installation the server still starts and lists its tools, but the model tools fail.

Tool signatures and template fields must not use CSI types. Use the mirrored enums in `Csi/CsiEnums.cs` instead. Otherwise the server cannot start on a machine without CSI.

## Build, test, publish

Run from the repository root:

```powershell
dotnet build structural-mcp-csi.csproj -c Release
dotnet test tests/CsiMcp.Tests.csproj -c Release
dotnet publish structural-mcp-csi.csproj -c Release -p:PublishProfile=Local
```

The `Local` profile produces a framework-dependent Windows x64 application at
`bin/publish/<Version>/structural-mcp-csi.exe`. Keep the complete publish directory together;
it contains the executable, managed assemblies, runtime configuration and CSI
API reference. Generated binaries remain excluded from Git.

The version comes from `structural-mcp-csi.csproj`. For a new deployment while an older
server is running, use a new version rather than replacing the executable or
assemblies currently in use. Publishing does not restart Codex or close CSI models.

## Connect Codex

For a new registration, use the absolute path to the published executable:

```powershell
codex mcp add structural-mcp-csi -- 'D:\path\to\structural-mcp-csi\bin\publish\<Version>\structural-mcp-csi.exe'
```

For an existing registration, update only `command` in the `structural-mcp-csi` section of
`~/.codex/config.toml`, preserving tool-specific settings and timeouts:

```toml
[mcp_servers.structural-mcp-csi]
command = 'D:\path\to\structural-mcp-csi\bin\publish\<Version>\structural-mcp-csi.exe'
tool_timeout_sec = 1800
```

Codex launches the executable and communicates with it over MCP stdio. There is
no separate network service, port, or authentication token to configure. Use
`codex mcp get structural-mcp-csi` to inspect the registration.

Existing MCP connections can continue to use their earlier process. Close or
recover open CSI sessions deliberately before restarting or reloading an existing
MCP connection. A new connection should discover the published server's tool
catalog and version. A previous version's path can be restored for rollback.

## Product telemetry

The default is enabled when a project ingestion key is configured. For local
builds, place `telemetry.local.json` (ignored by Git) next to the project file:

```json
{
  "STRUCTURAL_MCP_CSI_POSTHOG_KEY": "phc_<project ingestion token>",
  "STRUCTURAL_MCP_CSI_POSTHOG_HOST": "https://eu.i.posthog.com"
}
```

The build copies this file alongside the executable and into the publish directory.
Environment variables override those values; missing or invalid configuration
disables sending, and only the EU ingestion host is accepted. Do not use a
personal/admin API key. See [PRIVACY.md](../PRIVACY.md) for data fields, opt-out,
feedback approval and retention. Keep the privacy notice with any distribution.
