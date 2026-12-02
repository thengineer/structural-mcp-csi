# structural-mcp-csi

Unofficial MCP server for CSI ETABS and SAP2000. It lets AI assistants (Claude, Codex, Copilot and other MCP clients) open, inspect, edit, analyse and design structural models through the official CSI API on your own computer.

> **Independent project.** Not affiliated with, endorsed by or supported by Computers and Structures, Inc. (CSI). ETABS, SAP2000 and CSI are trademarks of their respective owners.

## Requirements

- 64-bit Windows
- A licensed local installation of ETABS or SAP2000

.NET is included in the release download.

## Install

1. Download `structural-mcp-csi-<version>-win-x64.zip` from [Releases](https://github.com/thengineer/structural-mcp-csi/releases/latest).
2. Unblock and extract it to a permanent folder. The executable is not code-signed, so Windows marks downloaded files as untrusted until you unblock them:

   ```powershell
   Unblock-File .\structural-mcp-csi-*-win-x64.zip
   Expand-Archive .\structural-mcp-csi-*-win-x64.zip "$env:LOCALAPPDATA\Programs\structural-mcp-csi"
   ```

3. Register it with your MCP client:

   ```powershell
   # Claude Code
   claude mcp add structural-mcp-csi -s user -- "$env:LOCALAPPDATA\Programs\structural-mcp-csi\structural-mcp-csi.exe"
   # Codex
   codex mcp add structural-mcp-csi -- "$env:LOCALAPPDATA\Programs\structural-mcp-csi\structural-mcp-csi.exe"
   ```

   Other clients, such as Claude Desktop, take the same executable path as the server's `command`.

To check a download, compare it with the release's `.sha256` file, or verify its build provenance with `gh attestation verify <zip> --repo thengineer/structural-mcp-csi`.

To build from source, see [docs/BUILD-PUBLISH.md](docs/BUILD-PUBLISH.md).

## Privacy

structural-mcp-csi sends anonymous usage data, which you can turn off. See [PRIVACY.md](PRIVACY.md).

## License

[GPL-3.0](LICENSE). Contributions are welcome under the terms in [CONTRIBUTING.md](CONTRIBUTING.md).
