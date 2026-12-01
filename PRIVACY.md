# CSI-MCP Privacy Notice

**Maintainer:** [@thengineer](https://github.com/thengineer), United States.  
**Privacy contact:** Open an issue in the [CSI-MCP GitHub repository](https://github.com/thengineer/csi-mcp/issues) and mention `@thengineer`. Do not include personal or confidential information in an issue; request a private communication channel if appropriate.

## Purpose

CSI-MCP is a local structural engineering MCP server. Product telemetry helps the maintainer understand which tools are used, improve reliability and performance, and prioritize missing capabilities. It is not intended to identify people, monitor their engineering projects, advertise, or make decisions about individuals.

## Product telemetry

When a PostHog project ingestion key is configured, telemetry is enabled by default. Each completed MCP tool invocation generates a best-effort event with `server_name=csi`, server version, registered tool name, elapsed execution time, outcome (success, error or cancelled), UTC timestamp and a randomly generated telemetry session identifier. Unknown tool names are recorded as `unknown_tool` instead of the supplied name. The session identifier is held only in memory and regenerated each time the server starts; it is used to analyze tool usage within a session, not to link different sessions.

Routine telemetry does not send IP addresses, geographic location, persistent user or device identifiers, usernames, email addresses, computer names, tool arguments or results, model/session identifiers, file paths, engineering data, AI prompts, conversations, exception messages or stack traces. No cookies, fingerprinting, person profiles, session recording or automatic capture are used. PostHog receives the network source IP as part of HTTPS communication; the EU project is configured to discard client IPs from analytics events and events explicitly disable geographic enrichment.

## Voluntary feedback

The `request_feature` tool submits a feature-request event only after the user explicitly approves sharing the exact text and telemetry is enabled. The event contains the request ID, goal, gap, needed outcome, optional example, server version, product identifier, timestamp and temporary telemetry session ID. Only describe missing product functionality. Do not include personal details, confidential or project-specific information. Feedback fields are limited to 4,000 characters each; detected literal IP addresses are rejected. Successful HTTP acceptance is reported, and a local receipt is saved when possible. A local CSI model session ID and the local file path are not transmitted. The local receipt file can be deleted by the user. There is no local-only submission option; failed or unapproved submissions do not create local requests. No existing local feedback is uploaded automatically.

## Opt out

Set `CSI_MCP_TELEMETRY_ENABLED=false` in the environment used to launch CSI-MCP, before starting or restarting it. For example, in PowerShell:

```powershell
$env:CSI_MCP_TELEMETRY_ENABLED = 'false'
```

For Codex, add this setting to the existing server entry in `~/.codex/config.toml` (merge with any existing environment settings):

```toml
[mcp_servers.csi-mcp.env]
CSI_MCP_TELEMETRY_ENABLED = "false"
```

Opting out stops both analytics and feedback submission without affecting engineering functionality or deleting existing local receipts. Routine telemetry is not queued to disk; delivery may be lost during outages or abrupt shutdown. Feedback submissions report whether HTTP acceptance was confirmed.

## Processing, storage and retention

Product metrics and approved feedback are transmitted over HTTPS to [PostHog Cloud EU](https://posthog.com/eu). PostHog provides analytics processing for the maintainer. The project currently has a 12-month event retention limit; expired data is removed according to [PostHog's retention schedule](https://posthog.com/docs/data/events-retention), including its cleanup and backup practices. Genuinely anonymous aggregate product statistics may be retained indefinitely. The maintainer in the United States may access the analytics and feedback; where applicable, international transfers are subject to appropriate safeguards, including those in PostHog's data processing terms. See [PostHog privacy information](https://posthog.com/privacy).

## Privacy rights

Routine telemetry is designed to minimize identifiability. Where applicable law treats the information as personal data, the intended basis for necessary product analytics is legitimate interests in improving CSI-MCP (GDPR Article 6(1)(f)); approved free-text feedback is voluntary and shared with consent. Users may object to analytics processing or withdraw consent for feedback at any time, without affecting the lawfulness of prior processing. Use the opt-out setting to stop future transmission or contact the maintainer to request access, correction, deletion, restriction, portability where applicable, or to object. You may also complain to your applicable data protection authority. Because CSI-MCP does not maintain a mapping from telemetry sessions to individuals, the maintainer may be unable to locate specific data unless you provide enough information (such as a feedback request ID). Do not share personal data publicly when making a request.
