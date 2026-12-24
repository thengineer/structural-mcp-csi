# structural-mcp-csi Privacy Notice

**Maintainer:** [@thengineer](https://github.com/thengineer), United States.  
**Contact:** Open an issue in the [structural-mcp-csi GitHub repository](https://github.com/thengineer/structural-mcp-csi/issues) and mention `@thengineer`. Don't post personal or confidential information there; ask for a private channel if you need one.

## Why structural-mcp-csi collects data

structural-mcp-csi exists to make AI agents fast and reliable in ETABS and SAP2000. It runs locally on your computer and sends a small amount of usage data, so the maintainer can see where agents are slow or get stuck:

- **Tool runs** (which tool, how long it took, whether it worked and, if not, what kind of error) show which tools are slow, which fail and where agents retry. Those get fixed first, so your agent finishes tasks in fewer steps and with less waiting.
- **One message per month** counts how many installations are in use, and how many of those that started in a given month are still in use later. Continued use is the clearest sign the tools actually help; a drop shows something isn't working. The country set in Windows shows whether regional work is worth it, such as direct support for Eurocode steel design preferences.
- **Feature requests**, sent only when you approve them, show what to build next.

That's all it's for. It isn't used to monitor you or your work, identify you, look at your projects, advertise to you or make decisions about you.

Usage data is on by default. You can turn it off at any time (see [Turning it off](#turning-it-off)).

## What is sent

**Each time a tool runs:** the tool name, how long it took, whether it succeeded, the CSI program and its major release (such as `etabs` and `23`), the structural-mcp-csi version and the time. If it failed: an error code from a fixed list (such as `file_not_found` or `instance_limit`) and, if CSI or Windows returned one, its numeric code. If the failure was one structural-mcp-csi did not foresee: the kind of .NET exception, from a fixed list, and the place in structural-mcp-csi's own source code where it happened (such as `CsiSessions.LaunchCore:146`). A random ID links the tool runs of a single structural-mcp-csi run together. A new ID is created each time structural-mcp-csi starts, so separate runs can't be linked.

**If ETABS or SAP2000 takes more than a minute on one step of opening:** one message with the tool name, the step (from a fixed list, such as `start`), how long it has been waiting, the CSI program and its major release, the structural-mcp-csi version, the time and the same random ID.

**Once a month:** structural-mcp-csi sends one short message the first time you use it that month. It contains only:
- the month;
- the month this installation first sent this message (its start month);
- the structural-mcp-csi version;
- the country set in Windows (*Settings > Time & language > Language & region*), not your actual location or IP address.

Every installation that started in the same month reports the same start month, so it identifies a group, not you. The message contains no ID, so it can't be traced back to you or linked to your tool usage. structural-mcp-csi keeps the last month it was sent and the start month in `%LOCALAPPDATA%\structural-mcp-csi\cohort-ping`. You can delete this file at any time; at most, one extra message is then sent, and the next message reports a new start month.

**If you set a tag:** if you set `STRUCTURAL_MCP_CSI_TELEMETRY_TAG` (meant for developers and testers), its value is sent with tool runs and feature requests, and the monthly message says only that a tag is set.

**Never sent:** your name, email, username, computer name or any lasting user or device ID; your models, file paths, tool inputs or results; your AI prompts or conversations; error messages. No cookies or tracking are used. Your IP address reaches PostHog as part of any internet connection, but it is discarded and not used to look up your location.

## Feature requests

You can ask your AI assistant to send a feature request with the `request_feature` tool. It is sent only if you approve the exact text, and only while usage data is turned on. It contains what you were trying to do, what was missing, what you needed, an optional example, the structural-mcp-csi version and the random ID of the current run.

Describe only the missing feature. Don't include personal, confidential or project details. A copy is saved on your computer in `%LOCALAPPDATA%\structural-mcp-csi\feedback.jsonl`, which you can delete.

## The log on your computer

structural-mcp-csi writes failed tool runs and each step of opening ETABS or SAP2000 to `%LOCALAPPDATA%\structural-mcp-csi\logs\server.log`, so you or your AI assistant can find out what went wrong. It contains full error messages, including file paths and model names. **structural-mcp-csi never sends this file.** It keeps at most about 4 MB (the current file and one older one). You can delete it at any time, or set `STRUCTURAL_MCP_CSI_LOG_PATH` to write it somewhere else.

## Turning it off

Run this once in PowerShell, then restart your AI client (or ask your AI agent to do it):

```powershell
[Environment]::SetEnvironmentVariable('STRUCTURAL_MCP_CSI_TELEMETRY_ENABLED', 'false', 'User')
```

This works with every client and overrides any client setting. To turn it back on, run the same command with `'true'`.

This stops all usage data, the monthly message and feature requests. The log on your computer is still written. structural-mcp-csi otherwise works exactly the same.

## Where data goes and how long it's kept

Data is sent encrypted (HTTPS) to [PostHog Cloud EU](https://posthog.com/eu) at `eu.i.posthog.com`, which stores it for the maintainer. Blocking that address in a firewall also stops all usage data. It is deleted after 12 months, following [PostHog's retention schedule](https://posthog.com/docs/data/events-retention). Anonymous totals (for example, monthly installation counts) may be kept longer. The maintainer accesses the data from the United States; such transfers are covered by PostHog's data processing terms. See [PostHog's privacy information](https://posthog.com/privacy).

## Your rights

Where data protection law (such as the GDPR) applies, usage data is processed on the basis of the maintainer's legitimate interest in improving structural-mcp-csi (GDPR Article 6(1)(f)), and feature requests are sent with your consent. You can:

- object to usage data or withdraw consent by turning it off (this does not affect data already sent);
- ask the maintainer to access, correct, delete, restrict or export your data;
- complain to your data protection authority.

Because the data contains no personal ID, the maintainer may only be able to find your data if you give a reference, such as a feature request ID.
