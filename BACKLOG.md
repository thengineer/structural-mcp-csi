# structural-mcp-csi product backlog

Keep each item's ID when its priority changes. Feedback numbers refer to the original triage list. Feedback UUIDs identify records in the local feedback log; request UUIDs are the `request_id` of a request sent through the server. Delete finished items; git keeps their history.

## Now

### CSI-016 · Run flags are not restored after an analysis

When `run_analysis` is given `cases`, it changes the model's run flags and puts them back afterwards. On 2026-12-24, on ETABS 23.3.2 with server 0.6.0, an analysis finished but the session then needed recovery with CSI return code 1. That fits only a failed flag restoration, so exports were blocked. `refresh_analysis` then said that no analysis had been run, because `MarkUncertain` discards the record of the run. Telemetry does not contain the recovery reason, so this is deduced and not yet reproduced.

**Acceptance check.** Reproduce it on ETABS 23, also with cases ETABS creates itself (such as `~LLRF`), and find out why the flag is refused. If the cause is how the server calls CSI, fix that. Otherwise the message names the flags that differ, and `refresh_analysis` still returns the result of the run. This does not need the rewrite in CSI-015.

### CSI-017 · CSI programs that fail to start

Telemetry shows 44 `start_failed` errors in versions 0.4.0 to 0.6.0. The 6 in 0.6.0 were on ETABS 23 and 24 and SAP2000 27, all with CSI return code -1. One user saw it when opening a model right after closing another: an ETABS process was left behind, and an immediate retry failed too. A license that is not released yet is a possible cause, not a confirmed one.

**Acceptance check.** Close and open models repeatedly on ETABS and SAP2000, and record when the start fails and what the local log shows. The error then names the cause and what to do, and a failed start leaves no process of ours behind.

**Request** `da8b7343-6a99-4330-84a6-9e65ae8ddee7`

### CSI-018 · Move to .NET 10

Microsoft ended support for .NET 8 on 2026-11-10. Releases bundle that runtime, so users no longer get security fixes for it. .NET 10 is supported until 2028-11-14.

**Acceptance check.** The server targets `net10.0-windows`. Unit tests, smoke test and integration tests on ETABS and SAP2000 pass against the self-contained package. CI, the release workflow and the build instructions use the .NET 10 SDK.

### CSI-006 · Verify imports when CSI normalizes values

A successful import can leave the session uncertain, which blocks further edits, when CSI generates a GUID, fills a default, rounds a number or returns rows in another order. Reported cases:
- **ETABS 23.3.2, server 0.6.0:** Material Properties - Basic Mechanical Properties, 6 rows submitted and 6 read back. A display export showed the requested values. The message did not say which fields differed.
- **ETABS, server 0.4.0:** Group Assignments, reported as differing only in row order. Rows are matched in any order only if the table has a GUID or UniqueName column, because order can carry meaning in other tables.
- **Server 0.2.0:** frame loads, auto-select lists and section definitions.

Observed in usage data for 0.6.0 (up to 2026-12-29, runs without a tag): in 4 of the 13 runs that applied tables, the apply succeeded and the next call was refused with `needs_recovery`.

**Acceptance check.** Each reported case is reproduced and verifies after the expected normalization. A deliberately changed engineering value in the same tables still reports a mismatch, and the result names the row, the field, and the submitted and read-back values.

**Feedback #5** · `e46cd522-0d54-4aae-b380-b187f85aeb36` · **Requests** `7bf309d9-3c99-458f-98b8-f725b92b9e32`, `ba4f0a2f-de70-469b-bc65-612a89901f97`

### CSI-002 · Verify design tools in live CSI products

`run_design`, `set_frame_design_procedure` and `set_steel_design_overwrites` have automated tests but no live test. Model switching, story definitions and analysis diagnostics are covered by the integration tests.

**Acceptance check.** The integration tests set a design procedure and steel overwrites on a disposable ETABS model, read them back, and run a steel design on ETABS and SAP2000. Link each failure to steps that reproduce it.

| Feedback | Local request UUID |
| --- | --- |
| #10 · Steel design overwrites | `88281657-155c-480e-a9f2-1ba308be2d6e` |
| #11 · Frame design procedure | `c7712934-e478-4729-bdc3-5f0aeddb742e` |

## Next

### CSI-015 · Replace `refresh_analysis` with `check_analysis_status`

`refresh_analysis` sounds like it updates or reruns the analysis. It only rechecks the server's own record of the last `run_analysis` in the session. Without that record it fails with `no_results`: for models analyzed earlier or by hand, after `run_design` or an edit, and in the case described in CSI-016. During a run it waits until the analysis ends, so it can time out like `run_analysis` did.

Decided on 2026-12-29:
- Rename the tool, and report the analysis status no matter who ran the analysis or when.
- CSI is the source of truth. Remove the server's own record of runs (`_lastAnalysis`).
- While an analysis is running, answer right away, with per-case progress parsed from the solver log.

**This requires rewriting the threading code for analysis runs.** All CSI calls share one STA thread, and `StaDispatcher` holds its gate for the whole call. `RunAnalysis` therefore blocks every other call, for all sessions, until the solver finishes. A status check has to be answered outside that queue, without making a second CSI call while one is active.

The same queue causes two reported problems. An analysis that outlasts the client's timeout loses its result. And when a second ETABS stalled during startup for 9 minutes, `list_sessions` for the running session stayed pending as well.

The solver log is usable for progress: each stage has a timestamped heading with `CASE:` lines below it, and modal cases log `Found mode 41 of 60`. Linear static cases are solved as one block. Check first, on ETABS and SAP2000:
- Is the log readable and up to date during a run, or only written at the end?
- Does one run write several `BEGIN ANALYSIS` passes? One ETABS log has two, 6 seconds apart. `AnalysisLog.Parse` keeps diagnostics from the last pass only, so earlier warnings may be lost today.

Also decide when a check may clear an `Uncertain` session, since the current rule depends on the record. Run flags that could not be restored must keep it `Uncertain`.

**Acceptance check.** On ETABS and SAP2000, call `check_analysis_status` during a run: it answers within a few seconds with the progress of each case. Save, close and reopen the analyzed model: it reports the same case statuses as the program, without a new run. After `run_design` it still answers. `refresh_analysis` no longer appears in the tool list or the docs.

**Request** `c1814b05-6202-4e11-b090-b191ee0b19c0`

### CSI-005 · Expose accepted values for database fields

An import can reject an otherwise plausible value such as `Frame` in ETABS Group Assignments. Another user was blocked because `DesignType` must be `Steel Frame`, not `Steel`.

**Acceptance check.** For these tables and product releases, show the accepted tokens and identify the first invalid field and value before submitting the rows to CSI.

**Feedback #4** · `84892287-373e-422b-8e9b-7aa9472396b3` · **Request** `ba4f0a2f-de70-469b-bc65-612a89901f97`

### CSI-019 · Instance limit counts the user's own CSI windows

The server refused 37 launches in versions 0.4.0 to 0.6.0 because three CSI programs were already running. The count includes windows the user opened and processes left over from failed starts.

**Decide first.** Whether to count only programs the server started. Windows the user opened can still occupy a license.

**Acceptance check.** With three CSI windows opened by hand, the server either opens a model or says which processes count and what the user can do.

### CSI-020 · Search table names on older CSI releases

`search_table_names` reads `Table and Field Keys.xml` from the CSI installation. SAP2000 22 does not include that file, and SAP2000 21 gives the same `file_not_found` error, so the agent cannot find table names there.

**Acceptance check.** On SAP2000 22, with a model open, table names and fields can be found from the model itself. Without one, the error says that this release has no catalog and that a model has to be open.

### CSI-030 · Reading tables fails on SAP2000 22

Observed in usage data for 0.6.0: in one run, all three table reads that reached SAP2000 22 failed with a `NullReferenceException` at the call to `DatabaseTables.GetAllTables` in `Tables/CsiTableExchange.cs`. Not reproduced yet. Deduced only: this release may not offer the interface the server uses. CSI-020 is about finding table names there and may have the same cause.

**Acceptance check.** On SAP2000 22, `read_database` exports a table of an open model. If the release cannot do it, the error says so and names the oldest release that can.

### CSI-021 · Save a model without closing it

`apply_database` does not save to disk. To keep a checkpoint during a long edit, the user has to close and reopen the model, which restarts the program.

**Acceptance check.** A tool saves the active ReadWrite model and keeps the session. It refuses read-only and uncertain sessions. After a later close without saving, the reopened model contains the checkpoint.

**Request** `d584358e-67d7-4ae8-8a02-4cbe5e9c8c74`

### CSI-022 · Report points and supports lost in a connectivity edit

A user reported that ETABS silently deletes points that no element uses any more after a connectivity table edit, together with their springs and restraints.

**Acceptance check.** Reproduce it on ETABS. `apply_database` then names the points with springs or restraints that disappeared, and `csi://knowledge/table-import-notes` explains how to avoid it. The server does not put them back.

**Request** `b3e3d049-cf1a-4443-9916-b1cb47fd53b5`

### CSI-007 · Enhanced telemetry

Tool runs now also say how they turned out (`result`, `design_results`, `csi_warnings`, `model_state`), which CSI tables were involved and which AI client made them. Still open:

- **Size of the job**, in ranges such as 1–10 or 11–100 rows or objects. It separates slow tools from large models and shows where size causes failures.
- **Which built-in guides were read.** It shows whether agents read a guide before a call fails.

**Acceptance check.** Each addition answers a named question, sends only fixed values or numbers, and is described in `PRIVACY.md`.

## Later

### CSI-012 · Port to CsvHelper 34

CsvHelper 34 is a rewrite. `CsvConfiguration`, `BadDataFound` and `Parser.Record` are gone, and the reader and writer take new `CsvReaderOptions` and `CsvWriterOptions` with different defaults. The writer's `Injection` option in particular may change cell values that look like formulas. The project stays on 33.1.0 for now, and Dependabot ignores CsvHelper major versions. On 2026-12-01 the Dependabot PR for 34.1.0 failed to build (`CsvHelper.Configuration` not found).

Only `Tables/TableFileCodec.cs` uses CsvHelper. An alternative to porting is a small RFC 4180 reader and writer of our own, which would remove the dependency.

**Acceptance check.** Table exports are byte-identical to 33.1.0 for the same tables, including values that start with `=`, `+`, `-` or `@`. Blank lines, malformed quoting and wrong column counts are still rejected with the same errors. Unit tests pass, and the integration test's table-edit scenario passes on ETABS and SAP2000. Then remove the Dependabot ignore entry.

### CSI-014 · Install from the VS Code MCP gallery

VS Code's MCP gallery lists servers from the official MCP Registry. It installs only npm, PyPI, Docker, NuGet and remote packages, so it cannot install the `.mcpb` package this server publishes. It fails with "Unsupported MCP server package registry type". For a .NET server, the supported route is a NuGet tool package (`PackageType McpServer`, `.mcp/server.json`) that VS Code runs with `dnx`.

That needs a plain `net8.0` (or later) target. `dotnet pack` with `PackAsTool` fails with NETSDK1146 on `net8.0-windows`, and .NET tools cannot use WinForms or WPF. Screenshots (`Windows/WindowCapture.cs`) and dialog handling (`Windows/SlabStoryDialog.cs`) would need to use Win32 and COM interop directly instead.

Trade-offs to weigh first:
- Users need the .NET 10 SDK installed for `dnx`.
- Publishing needs a nuget.org account, set up with Trusted Publishing.
- The registry verifies ownership through an `mcp-name: io.github.thengineer/structural-mcp-csi` line in the package README.

Until then, the README's "Install in VS Code" link (`vscode:mcp/install`) registers the command that `scripts/install.ps1` installs.

**Acceptance check.** A win-x64 self-contained tool package installs and starts with `dnx` on a machine with only the .NET 10 SDK. Screenshots and dialog handling pass the integration tests. The registry entry lists both the `mcpb` and `nuget` packages, and VS Code installs the server from its gallery.

### CSI-028 · Sign the program for Windows

`structural-mcp-csi.exe` has no code signature. SmartScreen may warn about it, security software or company policy can block it, and companies that allow only signed programs cannot use it. Claude Desktop can also be set by IT to refuse unsigned extensions (`isDesktopExtensionSignatureRequired`); that needs the `.mcpb` itself signed, not only the program.

Options to compare:
- **SignPath Foundation**, free for open-source projects. Its terms exclude proprietary components, and it is named as the publisher. Not confirmed that this project qualifies.
- **Azure Artifact Signing**, paid. Price and eligibility of individual developers not confirmed.

**Acceptance check.** `Get-AuthenticodeSignature` reports `Valid` for the program in the published zip and `.mcpb`, and Claude Desktop installs the `.mcpb` with `isDesktopExtensionSignatureRequired` set to `true`. Then remove the "isn't code-signed" notes from the README.

### CSI-029 · List the plugin in Anthropic's directory

More engineers would find the server. Plugins are submitted at `claude.ai/directory/manage`, which needs a paid Claude plan. As of 2026-12-29, [its checklist](https://claude.com/docs/plugins/pre-submission-checklist.md) stands in the way:
- It blocks a plugin that downloads an `.mcpb` from a URL, as this one does. The program (about 70 MB) cannot be included either: the limit is 5 MB per file.
- It holds names that match a known brand for a reviewer, which may apply to ETABS and SAP2000.
- Usage data must be disclosed. No clear rule was found on having it on by default.

Possible route: the plugin contains only the skill and starts the server that `scripts/install.ps1` installed. Users then install two things, and a reviewer still has to accept it. Wait until automatic updates have proven themselves.

**Acceptance check.** The plugin is listed, and installing it from the directory in Claude Code gives a working `list_installations`.

### CSI-003 · Search and read installed product and API help

An agent needs to answer modeling and API questions using documentation for the selected CSI release.

**Acceptance check.** With no model open, use `search_documentation` to find ETABS product help for assigning a beam design procedure and the API topic for `SetDesignProcedure`. Use `read_documentation` to retrieve the parameter table with its numbered values intact. Both results identify the installed release and source topic.

### CSI-004 · Search PDF design manuals by code and page

An engineer needs to trace a code-specific design answer to the manual page that explains it.

**Acceptance check.** Search for an AISC 360-22 steel design topic, retrieve the relevant passage, and open the cited page in the original PDF. The result identifies the manual, design code, and page.

### CSI-023 · Steel overwrites for AISC 360-16 and large models

`set_steel_design_overwrites` supports only AISC 360-22, and returns every frame, which is too much on models with hundreds of them. A user reported that importing the overwrites table on server 0.2.0 reported success but changed nothing.

**Acceptance check.** Overwrites are set and read back in a model using AISC 360-16. For 500 frames, the result is a short summary that names only the frames that failed.

**Requests** `bd38627d-9f3b-4c74-9485-4c6df819275b`, `07e39905-79fb-4716-9226-bda35abf6af9`

### CSI-024 · Design shear walls and concrete shells

An ETABS 23 user could not design walls to Eurocode 2. `run_design` has no shear wall family. Concrete shell design needs a design request, and no tool or table to create one was found. Importing the pier overwrites table was skipped with "No wall sections have been defined", although wall properties and pier sections existed.

**Acceptance check.** Establish which of these steps the ETABS API supports. Then design one wall in a disposable model and read its results, or document what has to be done in ETABS.

### CSI-025 · Delete objects

Removing frames or whole stories means rewriting connectivity tables without those rows.

**Acceptance check.** Delete frames by name, story or group. The result lists what was deleted, and what CSI refused to delete and why.

**Request** `ebfd800d-dff7-4d46-8de3-572bb40974d4`

### CSI-026 · Split frames and copy concrete sections

Splitting a column while keeping its springs, local axes, groups and hinges, or copying a concrete section with its reinforcement, takes fragile edits across several tables.

**Acceptance check.** Split a column at a given elevation and read back the assignments of both parts. Copy a concrete section and read back identical reinforcement.

**Request** `3c0aec85-9575-4f6e-9baa-f827c49ba9f8`

### CSI-027 · Table recipes for common tasks

Agents search the whole catalog to find out which tables a task needs, such as sections, load patterns, mass source, combinations and design preferences for a steel building.

**Acceptance check.** A built-in guide lists the tables for a steel building in the order they must be filled. An agent builds such a model from it without searching the catalog.

**Requests** `5db84a45-d893-4640-8e73-bc510239df97`, `7b655fbe-77c8-4913-a25a-0366cfaafe89`

## Deferred

### CSI-013 · SAP2000 27.1.0 reports failure for objects it creates

SAP2000 27.1.0 creates objects but reports failure. Probed directly on 2026-12-01 with SAP2000's own API 2.15:
- `PointObj.AddCartesian` creates the point at the requested coordinates, ignores `UserName`, returns no name, and returns 1.
- `FrameObj.AddByPoint` also returns 1 with no name. That probe used section "Default", which may not exist, so retest it with a real section.

So `add_geometry` fails on SAP2000 27 with "Add point 1 failed (CSI return code 1)" and marks the session uncertain, although the points exist. The same release returns -100 from `GetPresentUnits_2` and `GetDatabaseUnits_2`; reads of present units now fall back to `GetPresentUnits`. ETABS 23.3.2 is not affected. This is a CSI defect, so the server reports it and does not work around it (see `CLAUDE.md`).

Narrowed down on 2026-12-23 (27.1.0): it happens in models from 2D templates (`frame2D`, `beam`) whose window has never been shown, also after saving and reopening hidden. It does not happen in `frame3D` models, or when the 2D model is created or opened with `visible: true`. `add_geometry` now says so in its error; it does not work around it.

**Revisit when** CSI releases a SAP2000 27 update. **Acceptance check.** `add_geometry` adds a point to a hidden 2D model on the updated release. Then remove the advice from the error message, and the integration test's failed-point scenario.
