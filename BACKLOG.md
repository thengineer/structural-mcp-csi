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

### CSI-008 · Fix unit reads on SAP2000 27

SAP2000 27.1.0 returns -100 from the unit calls, so every tool that reads units fails:
- `model_info`: "Read present units failed (CSI return code -100)"
- `read_database` with `mode: ForEditing`: same error
- `add_geometry`: "Read model units failed (CSI return code -100)"

Analysis, `list_result_selections` and Display exports work. The failure occurs with SAP2000's own API 2.15, with ETABS 23's API 2.16, and in the published 0.2.0-dev.6 build. ETABS 23.3.2 is not affected. A likely fix is to fall back to `GetPresentUnits` (and its database-units counterpart) and derive force, length and temperature from the `eUnits` name.

**Acceptance check.** The integration tests (`tests/integration/live_test.py --only sap2000-27`) pass the lifecycle, geometry-tables and table-edit scenarios. Repeat with SAP2000 22 to establish whether older releases are affected.

### CSI-009 · Verify imports that add new table rows

`apply_database` reports a table as unverified, and marks the session uncertain, whenever an edit adds a row. New rows have an empty `GUID` because CSI assigns one on import. The read-back check matches rows by `GUID`, so the new row never matches, even though the import succeeded. Found on ETABS 23.3.2 by adding a load pattern: CSI's import log reads "3 of 3 records successfully read". Agents routinely add rows (load patterns, combinations, materials), so this affects normal use.

**Acceptance check.** Rows with an empty `GUID` or `UniqueName` are matched to otherwise unmatched read-back rows on their remaining fields. A unit test covers an added row. The integration test's table-edit scenario passes on ETABS and SAP2000.

### CSI-010 · Suppress the dialog shown by ETABS template creation

On 2026-12-01, during an integration test run on ETABS 23.3.2, `new_model_from_template` showed a dialog. The call waited until the user clicked through it by hand, and later calls in the run then failed: a start failure (-1), an open failure (1), and an ETABS process left running. An agent's call would hang the same way. The dialog's title, text and frequency were not recorded.

**Acceptance check.** Record the dialog's title and text. Then the integration test's geometry-tables and analysis scenarios on ETABS (both use the `steelDeck` template) complete with nobody at the keyboard, and no ETABS process remains afterwards.

### CSI-011 · Investigate NullReferenceException in CSI's NewBlank

On the first ETABS 23 launch of an integration test run, `new_blank_model` failed with a NullReferenceException thrown inside CSI's `cFile.NewBlank()`. A later `new_blank_model` in the same run passed. It may be a side effect of CSI-010 or of starting ETABS shortly after closing another instance.

**Acceptance check.** After CSI-010 is fixed, run the full ETABS integration suite three times in a row. Either the failure no longer occurs, or it is reproduced and handled with a retry or a clear error.

### CSI-012 · Merge the CsvHelper 34 update after a live test

Dependabot proposes updating CsvHelper from 33.1.0 to 34.1.0, a major version. CsvHelper reads and writes every table export and import, which the unit tests cover only with fixed files.

**Acceptance check.** On the Dependabot branch, the unit tests pass and the integration test's table-edit and geometry-tables scenarios pass on ETABS and SAP2000. Then merge the PR.

## Next

### CSI-007 · Enhanced telemetry

**Scope to define.** Identify the questions current telemetry should help answer, then specify the events, fields, and acceptance checks.

## Later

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
