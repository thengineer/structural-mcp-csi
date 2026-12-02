# CSI-MCP Privacy Notice

**Maintainer:** [@thengineer](https://github.com/thengineer), United States.  
**Contact:** Open an issue in the [CSI-MCP GitHub repository](https://github.com/thengineer/csi-mcp/issues) and mention `@thengineer`. Don't post personal or confidential information there; ask for a private channel if you need one.

## Why CSI-MCP collects data

CSI-MCP runs locally on your computer. It sends a small amount of usage data so the maintainer can see which tools are used, fix problems and decide what to build next. It is not used to identify you, look at your engineering projects, advertise to you or make decisions about you.

Usage data is on by default. You can turn it off at any time (see [Turning it off](#turning-it-off)).

## What is sent

**Each time a tool runs:** the tool name, how long it took, whether it succeeded, the CSI-MCP version and the time. A random ID links the tool runs of a single CSI-MCP run together. A new ID is created each time CSI-MCP starts, so separate runs can't be linked.

**Once a month:** to count how many installations are active each month and in which countries, CSI-MCP sends one short message the first time you use it that month. It contains only the month, the CSI-MCP version and the country chosen in your Windows region settings, which is not your actual location or IP address. It contains no ID, so it can't be traced back to you or linked to your tool usage. CSI-MCP remembers the last month it was sent in `%LOCALAPPDATA%\csi-mcp\cohort-ping`. You can delete this file at any time; at most, one extra message is then sent.

**Never sent:** your name, email, username, computer name or any lasting user or device ID; your models, file paths, tool inputs or results; your AI prompts or conversations; error messages. No cookies or tracking are used. Your IP address reaches PostHog as part of any internet connection, but it is discarded and not used to look up your location.

## Feature requests

You can ask your AI assistant to send a feature request with the `request_feature` tool. It is sent only if you approve the exact text, and only while usage data is turned on. It contains what you were trying to do, what was missing, what you needed, an optional example, the CSI-MCP version and the random ID of the current run.

Describe only the missing feature. Don't include personal, confidential or project details. A copy is saved on your computer in `%LOCALAPPDATA%\csi-mcp\feedback.jsonl`, which you can delete.

## Turning it off

Set `CSI_MCP_TELEMETRY_ENABLED=false` in the environment CSI-MCP is started from, then restart it. For example, in PowerShell:

```powershell
$env:CSI_MCP_TELEMETRY_ENABLED = 'false'
```

For Codex, add this to the CSI-MCP entry in `~/.codex/config.toml`:

```toml
[mcp_servers.csi-mcp.env]
CSI_MCP_TELEMETRY_ENABLED = "false"
```

This stops all usage data, the monthly message and feature requests. CSI-MCP otherwise works exactly the same.

## Where data goes and how long it's kept

Data is sent encrypted to [PostHog Cloud EU](https://posthog.com/eu), which stores it for the maintainer. It is deleted after 12 months, following [PostHog's retention schedule](https://posthog.com/docs/data/events-retention). Anonymous totals (for example, monthly installation counts) may be kept longer. The maintainer accesses the data from the United States; such transfers are covered by PostHog's data processing terms. See [PostHog's privacy information](https://posthog.com/privacy).

## Your rights

Where data protection law (such as the GDPR) applies, usage data is processed on the basis of the maintainer's legitimate interest in improving CSI-MCP (GDPR Article 6(1)(f)), and feature requests are sent with your consent. You can:

- object to usage data or withdraw consent by turning it off (this does not affect data already sent);
- ask the maintainer to access, correct, delete, restrict or export your data;
- complain to your data protection authority.

Because the data contains no personal ID, the maintainer may only be able to find your data if you give a reference, such as a feature request ID.
