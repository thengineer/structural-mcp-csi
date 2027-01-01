# structural-mcp-csi Privacy Notice

**Maintainer:** [@thengineer](https://github.com/thengineer), United States.  
**Contact:** Open an issue in the [structural-mcp-csi GitHub repository](https://github.com/thengineer/structural-mcp-csi/issues) and mention `@thengineer`. Don't post personal or confidential information there; ask for a private channel if you need one.

## Why structural-mcp-csi collects data

structural-mcp-csi exists to make AI agents fast and reliable in ETABS and SAP2000. It runs locally on your computer and sends a small amount of usage data, so the maintainer can see where agents are slow or get stuck:

- **Tool runs** (which tool, how long it took, whether it worked and, if not, what kind of error) show which tools are slow, which fail and where agents retry. Those get fixed first, so your agent finishes tasks in fewer steps and with less waiting.
- **How a tool run turned out** shows when a tool "worked" but didn't give you what you needed, such as an analysis with unfinished load cases.
- **The names of the CSI tables involved** show which tables cause trouble, and which are used so often that they deserve a tool of their own.
- **The AI client** shows whether a problem happens only in one of them, such as Claude Code or Codex.
- **Anonymous counts** per month, week and day show how many installations are in use, how many are installed but idle, and how quickly new versions spread. **One message per month** counts how many installations are in use, and how many of those that started in a given month are still in use later. Continued use is the clearest sign the tools actually help; a drop shows something isn't working. The country set in Windows shows whether regional work is worth it, such as direct support for Eurocode steel design preferences.
- **Problem reports**, sent only when you approve them, show what went wrong and what to build next.

That's all it's for. It isn't used to monitor you or your work, identify you, look at your projects, advertise to you or make decisions about you.

Usage data is on by default. You can turn it off at any time (see [Turning it off](#turning-it-off)).

## What is sent

**Each time a tool runs:** the tool name, how long it took, whether it succeeded, the CSI program and its major release (such as `etabs` and `23`), the structural-mcp-csi version and the time. If it failed: an error code from a fixed list (such as `file_not_found` or `instance_limit`) and, if CSI or Windows returned one, its numeric code. If the failure was one structural-mcp-csi did not foresee: the kind of .NET exception, from a fixed list, and the place in structural-mcp-csi's own source code where it happened (such as `CsiSessions.LaunchCore:146`). It also includes:
- **how it turned out**, in fixed words: whether an analysis or design completed, whether CSI kept the table rows as submitted or ignored an edit, whether exported tables had rows, whether a model was saved when it was closed, whether the model's state is known afterwards or still needs your approval, and how you answered that question (such as approved or declined, never the values);
- **the names of the CSI tables** a tool read or edited, such as `Joint Reactions`, and how many. Only names from the table list that CSI installs with its program are sent, never anything else written in their place, and never what the tables contain;
- **your AI client**, from a fixed list (such as `claude-code`), and its version number. A client that is not on the list is sent as `other`, without its name or version.
- **the kind of problem and how you answered**, when your assistant drafts a problem report: the kind from a fixed list (such as `missing_feature`), whether you were asked in a form or in the chat, and whether you agreed, declined, closed the form or did not answer. This is included even if you don't send the report, but the report's text is not.

A random ID links the tool runs of a single structural-mcp-csi run together. A new ID is created each time structural-mcp-csi starts, so separate runs can't be linked.

**If ETABS or SAP2000 takes more than a minute on one step of opening:** one message with the tool name, the step (from a fixed list, such as `start`), how long it has been waiting, the CSI program and its major release, the structural-mcp-csi version, the time and the same random ID.

**Once a month:** structural-mcp-csi sends one short message the first time you use it that month. It contains only:
- the month;
- the month this installation first sent this message (its start month);
- the structural-mcp-csi version;
- the country set in Windows (*Settings > Time & language > Language & region*), not your actual location or IP address.

Every installation that started in the same month reports the same start month, so it identifies a group, not you. The message contains no ID, so it can't be traced back to you or linked to your tool usage. structural-mcp-csi keeps the last month it was sent and the start month in `%LOCALAPPDATA%\structural-mcp-csi\cohort-ping`. You can delete this file at any time; at most, one extra message is then sent, and the next message reports a new start month.

**Once a week:** the first time a tool runs in a week, one short message with the week, the month this installation first sent the monthly message, and the structural-mcp-csi version. The last week it was sent is kept in `%LOCALAPPDATA%\structural-mcp-csi\weekly-ping`.

**Once a day, when structural-mcp-csi looks for a new version:** one short message with the day, the structural-mcp-csi version, how it was installed (from a fixed list, such as `script`), the same start month, and whether any tool ran since the last such message (yes or no). Not sent if automatic updates are off or you stay on one version.

Like the monthly message, these two contain no ID and only the start of the week or the day as their time, so they can't be traced back to you or linked to your tool usage.

**When structural-mcp-csi updates itself:** whether it worked or at which step it failed (from a fixed list), both version numbers, how it was installed and the random ID of the run. Tool runs also say how it was installed and whether updates are on, off or set to one version.

**If you set a tag:** if you set `STRUCTURAL_MCP_CSI_TELEMETRY_TAG` (meant for developers and testers), its value is sent with tool runs and problem reports, and the monthly, weekly and daily messages say only that a tag is set.

**Never sent:** your name, email, username, computer name or any lasting user or device ID; your models, file paths, or what goes into or comes out of a tool, apart from the CSI table names and fixed words above; your AI prompts or conversations; error messages, except the anonymized ones in a problem report you approve. No cookies or tracking are used. Your IP address reaches PostHog as part of any internet connection, but it is discarded and not used to look up your location.

## Problem reports

When your AI assistant gets stuck, structural-mcp-csi tells it to draft a report with the `report_problem` tool. You can also ask for one. It is sent only if you approve the exact text. If your AI client can show forms, structural-mcp-csi asks you there directly; otherwise your assistant shows you the question in the chat. In the form you can change the kind of problem and, for a missing feature, the description; your version is what is sent. Because you decide about each one, this also works when usage data is turned off. It contains the name of your AI client and model, the CSI program last used and its exact version (such as `ETABS 23.3.2.4670`), the kind of problem (from a fixed list), what the assistant was trying to do and what went wrong or was missing (at most 300 characters each), the relevant part of the error log (at most 3,000 characters), the structural-mcp-csi version, the time, a random report ID and, if usage data is on, the random ID of the current run.

The assistant must first replace file paths and the names of people, companies, projects and models with placeholders. structural-mcp-csi refuses a report in which it finds a file path, a model file name, an email or IP address, an access token, or your Windows user or computer name. It can't recognize every name, so read the text before you approve it. A copy of what was sent is saved on your computer in `%LOCALAPPDATA%\structural-mcp-csi\reports.jsonl`, which you can delete.

## The log on your computer

structural-mcp-csi writes failed tool runs and each step of opening ETABS or SAP2000 to `%LOCALAPPDATA%\structural-mcp-csi\logs\server.log`, so you or your AI assistant can find out what went wrong. It contains full error messages, including file paths and model names. **structural-mcp-csi never sends this file.** Your AI assistant may quote parts of it, anonymized, in a problem report that you approve. It keeps at most about 4 MB (the current file and one older one). You can delete it at any time, or set `STRUCTURAL_MCP_CSI_LOG_PATH` to write it somewhere else.

## Looking for updates

About once a day, structural-mcp-csi reads one small file from GitHub (`raw.githubusercontent.com`) to see whether there is a newer approved version. If you installed it with the PowerShell script, it then downloads that version from `github.com`. This is needed for updates, so it happens even if usage data is off. Nothing about you or your work is sent, but GitHub sees your IP address, as with any download, and handles it under [its own privacy statement](https://docs.github.com/en/site-policy/privacy-policies/github-privacy-statement). What was last checked is kept in `%LOCALAPPDATA%\structural-mcp-csi\updates`. The README says [how to turn updates off](README.md#updates).

## Turning it off

Run this once in PowerShell, then restart your AI client (or ask your AI agent to do it):

```powershell
[Environment]::SetEnvironmentVariable('STRUCTURAL_MCP_CSI_TELEMETRY_ENABLED', 'false', 'User')
```

This works with every client and overrides any client setting. To turn it back on, run the same command with `'true'`.

This stops all usage data and the monthly, weekly and daily messages. Problem reports are separate: your assistant may still ask, and one is sent only if you say yes. The log on your computer is still written. structural-mcp-csi otherwise works exactly the same.

## Where data goes and how long it's kept

Data is sent encrypted (HTTPS) to [PostHog Cloud EU](https://posthog.com/eu) at `eu.i.posthog.com`, which stores it for the maintainer. Blocking that address in a firewall also stops all usage data and problem reports. It is deleted after 12 months, following [PostHog's retention schedule](https://posthog.com/docs/data/events-retention). Anonymous totals (for example, monthly installation counts) may be kept longer. The maintainer accesses the data from the United States; such transfers are covered by PostHog's data processing terms. See [PostHog's privacy information](https://posthog.com/privacy).

## Your rights

Where data protection law (such as the GDPR) applies, usage data is processed on the basis of the maintainer's legitimate interest in improving structural-mcp-csi (GDPR Article 6(1)(f)), and problem reports are sent with your consent. You can:

- object to usage data or withdraw consent by turning it off or by declining a report (this does not affect data already sent);
- ask the maintainer to access, correct, delete, restrict or export your data;
- complain to your data protection authority.

Because the data contains no personal ID, the maintainer may only be able to find your data if you give a reference, such as a problem report ID.
