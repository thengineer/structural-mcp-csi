# Build and publish locally

## Prerequisites

- 64-bit Windows, with the .NET 8 Windows Desktop Runtime.
- The .NET SDK specified in `global.json` (servicing patches in the same feature band are accepted).
- A local CSI installation providing `CSiAPIv1.dll`. The default build reference is the SAP2000 27 installation. Pass `-p:CsiApiPath="C:\path\to\CSiAPIv1.dll"` to use another compatible local reference.

## Build, test, publish

Run from the repository root:

```powershell
dotnet build csi-mcp.csproj -c Release
dotnet test tests/CsiMcp.Tests.csproj -c Release
dotnet publish csi-mcp.csproj -c Release -p:PublishProfile=Local
```

The `Local` profile produces a framework-dependent Windows x64 application at
`bin/publish/<Version>/csi-mcp.exe`. Keep the complete publish directory together;
it contains the executable, managed assemblies, runtime configuration and CSI
API reference. Generated binaries remain excluded from Git.

The version comes from `csi-mcp.csproj`. For a new deployment while an older
server is running, use a new version rather than replacing the executable or
assemblies currently in use. Publishing does not restart Codex or close CSI models.

## Connect Codex

For a new registration, use the absolute path to the published executable:

```powershell
codex mcp add csi-mcp -- 'D:\path\to\csi-mcp\bin\publish\<Version>\csi-mcp.exe'
```

For an existing registration, update only `command` in the `csi-mcp` section of
`~/.codex/config.toml`, preserving tool-specific settings and timeouts:

```toml
[mcp_servers.csi-mcp]
command = 'D:\path\to\csi-mcp\bin\publish\<Version>\csi-mcp.exe'
tool_timeout_sec = 1800
```

Codex launches the executable and communicates with it over MCP stdio. There is
no separate network service, port, or authentication token to configure. Use
`codex mcp get csi-mcp` to inspect the registration.

Existing MCP connections can continue to use their earlier process. Close or
recover open CSI sessions deliberately before restarting or reloading an existing
MCP connection. A new connection should discover the published server's tool
catalog and version. A previous version's path can be restored for rollback.
