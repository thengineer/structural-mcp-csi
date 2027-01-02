# Build and publish locally

## Prerequisites

- 64-bit Windows, with the .NET 10 Windows Desktop Runtime.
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

## Install the checkout for daily use

`scripts/install-local.ps1` publishes whatever is checked out to a new folder under
`%LOCALAPPDATA%\structural-mcp-csi-dev\builds`, smoke-tests it, and points the junction
`%LOCALAPPDATA%\structural-mcp-csi-dev\current` at it. Register the stable path once:

```powershell
./scripts/install-local.ps1
claude mcp add structural-mcp-csi -s user -- "$env:LOCALAPPDATA\structural-mcp-csi-dev\current\structural-mcp-csi.exe"
```

After each later install, restart the server in your clients (Claude Code: `/mcp`, reconnect).
Running servers keep working: they load all their files at startup, so the switch does not affect them.
The version is the latest release tag plus `-local.<time>.g<commit>` (`.dirty` for uncommitted
changes), so these runs are easy to tell apart in usage data. The five newest builds are kept.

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
problem-report approval and retention. Keep the privacy notice with any distribution.

## Release

Releases are built by GitHub Actions (`.github/workflows/release.yml`), not locally. CI (`ci.yml`) runs the same build, tests and offline smoke test on every push and pull request.

One-time setup on GitHub:

- Add the repository secret `POSTHOG_PROJECT_KEY` with the `phc_` project ingestion key. The workflow writes it to `telemetry.local.json` in the package, and the release fails without it. `download-stats.yml` also uses it to send GitHub's download, star and fork counts to PostHog every hour and its traffic data once a day, so it must be a repository secret, not only a `release` environment secret.
- Add the repository secret `TRAFFIC_TOKEN`: a fine-grained personal access token for this repository only, with the repository permission Administration: Read-only. `download-stats.yml` needs it to read traffic (visitors, clones, referring sites, popular pages), which GitHub deletes after 14 days. Renew it before it expires; until then the daily run fails, but download counts are still sent.
- The workflow runs in the `release` environment, which GitHub creates on the first run. To approve each release by hand, add yourself as a required reviewer under Settings > Environments > release.

Publish a version with `scripts/release.ps1` on a machine with ETABS and SAP2000 installed. GitHub's runners have no CSI licence, so the integration tests can only run locally. Close your own CSI windows first, then:

```powershell
./scripts/release.ps1 -Version 0.3.0          # 0.3.0-beta.1 publishes a prerelease
```

The script stops unless `main` is checked out, clean, identical to `origin/main`, and the tag is new. It runs the unit tests, publishes a self-contained package exactly as the release workflow does, and runs the integration tests against it. Only after you confirm does it create and push the tag `v0.3.0`, which starts the release workflow.

Skip scenarios only for known, logged issues, and name them as `installation:scenario`, for example `-Skip 'sap2000-27:geometry-tables'`. Skipped scenarios are printed as SKIP. Use `-Only etabs-23,sap2000-27` to choose installations.

The integration tests (`tests/integration/live_test.py`) can also run on their own against any build:

```powershell
dotnet build structural-mcp-csi.csproj -c Release
python tests/integration/live_test.py bin/Release/net10.0-windows/structural-mcp-csi.exe
```

They drive the real server over MCP and build disposable models from scratch in a temporary folder. By default they run on the newest ETABS and SAP2000; `--only`, `--scenario` and `--skip` narrow the run. If anything fails, the models, the server log and `report.json` are kept for inspection.

The tag sets the version and overrides `<Version>` in the project file. The workflow builds a self-contained win-x64 package, checks that it contains no `CSiAPIv1.dll`, and runs the smoke test. It then attaches these to a new GitHub release, with a build provenance attestation:
- the zip and its `.sha256` file
- an MCPB bundle (`.mcpb`, for one-click install in Claude Desktop) and its `.sha256` file

The bundle's manifest is `packaging/mcpb/manifest.json`. `scripts/ci/New-McpbBundle.ps1` fills in the version and the tool list the server reports; CI builds the bundle on every push to check the manifest.

For stable versions (no `-` suffix), a second job publishes `packaging/server.json` to the [official MCP Registry](https://registry.modelcontextprotocol.io) as `io.github.thengineer/structural-mcp-csi`, pointing at the release's `.mcpb`. It signs in with the workflow's GitHub OIDC token, so it needs no secret. GitHub's MCP registry and other directories pick up servers from there.

### Approve a release for existing installations

A release reaches only new installations and people who update by hand. Wait some days, look at its tool runs, failures and problem reports in PostHog, then run:

```powershell
./scripts/approve-update.ps1 -Version 0.7.0            # add -WhatIf to check everything without approving
```

It checks that this repository's release workflow built the files, starts the program, and asks for your confirmation and the key's password. Then it commits two files to `main`: `updates/approved.json`, which installed servers read about once a day (`AutoUpdates/`), and the version and download URL in the Claude Code plugin's `plugin.json`. Claude Code needs both: it offers an update only when the version changes, and downloads the server again only when the URL changes. Do not edit either file by hand.

An approval can't be taken back, because servers never go to an older version. If an approved version turns out bad, release a fixed one and approve it, at once if needed. Until then, users can go back with `install.ps1 -Version`.

**Keys.** `scripts/new-update-key.ps1` creates the main key and a spare one. Run it once, before the first release with automatic updates; `release.ps1` and the release workflow refuse to continue without the public keys. Move the spare key and its password off the computer. Whoever has a key and its password can update every installation, and if both keys are lost, no installation can be updated anymore. Neither key protects `install.ps1` or the Claude Code plugin, which come straight from this repository.

`update_check`, `server_update` and `weekly_ping` in PostHog show how many installations are in use and how updates go. `update_check` has no ID and counts installations, not people.

CI has no CSI installation. It compiles against API 2.12 from the third-party NuGet package `CSIAPIv1-All`, pinned by SHA-256 in `scripts/ci/Get-CsiApiReference.ps1`. That DLL is never shipped.
