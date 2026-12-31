---
name: etabs-sap2000
description: Use for any task involving CSI ETABS or SAP2000 models (.edb, .sdb, .$et, .$2k files), structural analysis or design in ETABS/SAP2000, or the CSI API (CSiAPIv1, ETABSv1, SapModel), such as creating or editing a model, reading or changing database tables, adding geometry, running analysis or design, or extracting results. Prefer the structural-mcp-csi tools over writing COM/API scripts.
---

# Working with ETABS and SAP2000 through structural-mcp-csi

The `structural-mcp-csi` MCP server drives the user's own licensed ETABS or SAP2000 through CSI's official API. Use its tools instead of writing Python/C#/VBA scripts against the CSI API: they verify each change, protect unsaved work, and keep CSI instances from leaking.

If its tools are not available, tell the user that this plugin's MCP server is not running. It needs 64-bit Windows and an ETABS or SAP2000 installation. Suggest `/mcp` to check its status. Do not fall back to editing model files directly.

## Workflow

1. **Find the product.** `list_installations` shows installed products and their IDs (for example `etabs-23`). `get_model_version` reads which release saved a model file without opening it.
2. **Open or create a model.** Use `open_model` with the least access that does the job: `ReadOnly` to inspect, `ReadOnlyWithAnalysis` to run analysis without editing, `ReadWrite` to change it. Use `new_blank_model` or `new_model_from_template` for new models. Never open a model the user has open in their own CSI window. Opening a model saved by an older release upgrades it; that needs the user's explicit confirmation.
3. **Inspect before changing.** Run `model_info` for units, lock state, analysis status and (ETABS) story names. Use `search_table_names` and `get_table_fields` to find the right database table, then `read_database`.
4. **Change the model.**
   - New points, frames and areas: `add_geometry` with a TSV file. Read the `csi://geometry/schema` resource first. It saves the model immediately.
   - Other data: `read_database` with `mode: ForEditing`, edit the CSV, then `apply_database` with the same directory and table keys. Check `errors` and `warnings` before treating the change as done. The server compares every value after the import, also those you did not edit. `knownChanges` and `tablesWithDifferences` are minor changes ETABS or SAP2000 made on its own, such as a recalculated unit mass or a filled-in default: tell the user, with the values, and judge whether they matter for the task; you can continue. `mismatches` are major, such as a changed stiffness, an ignored edit or a possible unit error: the user has to approve them. Where possible the server asks them in a form, which can take minutes; if `approval.status` is `open` or `declined`, follow `approval.message`. If the value is wrong, correct the same table: that needs no approval. Do not simply retry, and do not submit the stored value again. Never answer for the user. Until they decide, other edits, analysis, design and saving are refused; do not close and reopen the model to get around that. Leave `GUID` empty for new rows. The CSV replaces the whole table, so keep the exported rows; a CSV that leaves existing rows out is refused unless you pass `deleteMissingRows: true`, which deletes them. CSI keeps rows that are still in use and may add default rows of its own: these are listed in `tablesWithDifferences` (`rowsKeptByCsi`, `rowsAddedByCsi`) with the reason in `csiWarnings`, and the session stays usable. To delete a kept row, first remove what uses it.
   - Use `set_present_units` before exporting if the units matter for precision. Changing units invalidates earlier ForEditing exports.
   - ETABS stories: `set_story_definitions`, before adding geometry.
5. **Analyse and design.** `run_analysis` returns case statuses, run flags and solver diagnostics; read the diagnostics even when it succeeds. Pass `cases` (names or `*` wildcards, e.g. `["Dead", "EQ*"]`) to run only those and skip slow ones; the model's own run flags are put back afterwards. Outcome `Incomplete` means the cases in `unfinishedCases` did not finish (for example a pushover that stopped converging): tell the user, and carry on with the finished cases. `run_design` runs the configured design procedures. Analysis locks the model; `unlock_model` discards results.
6. **Read results.** `list_result_selections` gives valid case, combination and group names; then `read_database` with `cases`, `combos` or `groups` (for example the "Joint Reactions" table). `cases` and `combos` take names or `*` wildcards; `envelope` reduces the rows to min/max with the governing case.
7. **Close.** `close_model` every session you opened. ReadWrite sessions save on close by default; pass `saveChanges: false` to discard unsaved changes. `list_sessions` shows what is still open.

## Safety

- Work on a copy when the user hasn't said the original may be changed.
- Report what you changed, with table names and object names, so the user can check it in CSI.
- If a session's integrity is `Uncertain`, stop and read `csi://knowledge/session-recovery`. Let the user choose between saving (`approve_changes`, then `close_model`) and discarding.
- On `instance_limit`, close a session you no longer need or reuse one with `switch_model`. The limit protects the user's license seats: raise it only when the user agrees (the error gives the command; details in `csi://knowledge/session-recovery`).
- **When you are stuck, you must file `report_problem`.** Stuck means: the same step failed twice, you need a workaround, a capability is missing, or you are about to give up. Don't end the task or switch approach without it. Be brief: pick the category, add only the specifics, and quote only the first error and the log lines that explain it (the error names the log file). Replace paths and all personal, company, project and model names with placeholders. Call it with `userApproved: false`. Some clients then ask the user in a form, and the result says what they decided. Otherwise you get a question: show it word for word and end your turn. Send only once they agree; if they decline, don't ask again about that problem. This works with telemetry off too.
