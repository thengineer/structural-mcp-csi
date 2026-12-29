# structural-mcp-csi product backlog

Keep each item's ID when its priority changes. Feedback numbers refer to the original triage list. The UUIDs below identify the corresponding records in the local feedback log.

## Now

### CSI-001 · Verify database access after adding geometry

An ETABS user had to save and reopen a model before `read_database` could see a newly added beam. The save after `add_geometry` is implemented. Live verification is pending.

**Acceptance check.** In a disposable ETABS model, add a beam with `add_geometry`, immediately export the frame connectivity table with `read_database` in the same session, and find the beam by its returned name and endpoints. Record the ETABS build and whether the export succeeded on the first attempt.

**Feedback #13** · `93b9914e-da60-4425-a8ff-1a376115b8ad`

### CSI-002 · Verify the latest API changes in live CSI products

Engineers need to know which product builds have exercised model switching, story definitions, design assignments, and analysis diagnostics. These features have automated tests. Live verification is pending.

**Acceptance check.** Record the product, build, expected result, and observed pass/fail for each applicable operation on disposable models. Verify that switching retains the application process, ETABS reads back the requested story heights and frame design settings, and analysis diagnostics agree with the current solver log and case statuses. Link each failure to steps that reproduce it.

| Feedback | Local request UUID |
| --- | --- |
| #6 · ETABS stories | `f05a51bc-442f-4ac5-ac59-4708c1dc0131` |
| #10 · Steel design overwrites | `88281657-155c-480e-a9f2-1ba308be2d6e` |
| #11 · Frame design procedure | `c7712934-e478-4729-bdc3-5f0aeddb742e` |
| #12 · Model switching | `abf78ac4-08ed-4adf-8d42-eddeba076ce1` |
| #14 · Analysis diagnostics | `7c615e8e-44e3-4ad7-b397-493f6e03d7aa` |

### CSI-013 · Work around SAP2000 27.1.0 object creation results

SAP2000 27.1.0 creates objects but reports failure. Probed directly on 2026-12-01 with SAP2000's own API 2.15:
- `PointObj.AddCartesian` creates the point at the requested coordinates, ignores `UserName`, returns no name, and returns 1.
- `FrameObj.AddByPoint` also returns 1 with no name. That probe used section "Default", which may not exist, so retest it with a real section.

So `add_geometry` fails on SAP2000 27 with "Add point 1 failed (CSI return code 1)" and marks the session uncertain, although the points exist. The same release returns -100 from `GetPresentUnits_2` and `GetDatabaseUnits_2`; reads of present units now fall back to `GetPresentUnits`. ETABS 23.3.2 is not affected. A later SAP2000 27 patch may fix this; check before building a workaround.

Narrowed down on 2026-12-23 (27.1.0): it happens in models from 2D templates (`frame2D`, `beam`) whose window has never been shown, also after saving and reopening hidden. It does not happen in `frame3D` models, or when the 2D model is created or opened with `visible: true`. `add_geometry` now says so in its error; it does not work around it.

**Acceptance check.** Either a SAP2000 27 update fixes it, or `add_geometry` identifies each created object by comparing name lists before and after the call, verifies its coordinates or connectivity, and applies the requested name with `ChangeName`. Then the integration test's geometry-tables scenario passes on SAP2000 27.

### CSI-010 · Suppress the dialog shown by ETABS template creation

On 2026-12-01, during an integration test run on ETABS 23.3.2, `new_model_from_template` showed a dialog. The call waited until the user clicked through it by hand, and later calls in the run then failed: a start failure (-1), an open failure (1), and an ETABS process left running. An agent's call would hang the same way. The dialog's title, text and frequency were not recorded.

**Acceptance check.** Record the dialog's title and text. Then the integration test's geometry-tables and analysis scenarios on ETABS (both use the `steelDeck` template) complete with nobody at the keyboard, and no ETABS process remains afterwards.

### CSI-011 · Investigate NullReferenceException in CSI's NewBlank

On the first ETABS 23 launch of an integration test run, `new_blank_model` failed with a NullReferenceException thrown inside CSI's `cFile.NewBlank()`. A later `new_blank_model` in the same run passed. It may be a side effect of CSI-010 or of starting ETABS shortly after closing another instance.

**Acceptance check.** After CSI-010 is fixed, run the full ETABS integration suite three times in a row. Either the failure no longer occurs, or it is reproduced and handled with a retry or a clear error.

## Next

### CSI-007 · Enhanced telemetry

Tool runs now also say how they turned out (`result`, `design_results`, `csi_warnings`, `model_state`), which CSI tables were involved and which AI client made them. Still open:

- **Size of the job**, in ranges such as 1–10 or 11–100 rows or objects. It separates slow tools from large models and shows where size causes failures.
- **Server start, and which built-in guides were read.** It shows installations that never lead to a tool run, and whether agents read a guide before a call fails.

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

### CSI-003 · Search and read installed product and API help

An agent needs to answer modeling and API questions using documentation for the selected CSI release.

**Acceptance check.** With no model open, use `search_documentation` to find ETABS product help for assigning a beam design procedure and the API topic for `SetDesignProcedure`. Use `read_documentation` to retrieve the parameter table with its numbered values intact. Both results identify the installed release and source topic.

### CSI-004 · Search PDF design manuals by code and page

An engineer needs to trace a code-specific design answer to the manual page that explains it.

**Acceptance check.** Search for an AISC 360-22 steel design topic, retrieve the relevant passage, and open the cited page in the original PDF. The result identifies the manual, design code, and page.

## Deferred

### CSI-005 · Expose accepted values for database fields

An import can reject an otherwise plausible value such as `Frame` in ETABS Group Assignments.

**Revisit when** another import is blocked by an unknown field value. **Acceptance check.** For that table and product release, show the accepted tokens and identify the first invalid field and value before submitting the rows to CSI.

**Feedback #4** · `84892287-373e-422b-8e9b-7aa9472396b3`

### CSI-006 · Verify imports when CSI normalizes values

A successful import can leave the session marked uncertain when CSI generates a GUID, fills a default, or rounds a displayed number.

**Revisit when** a reproducible table export and read-back demonstrate a false mismatch. **Acceptance check.** The example verifies after the expected normalization, and a deliberately changed engineering value in the same fixture still reports a mismatch.

**Feedback #5** · `e46cd522-0d54-4aae-b380-b187f85aeb36`
