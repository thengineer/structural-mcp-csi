# How to read the usage data

For whoever analyzes the usage data or changes what is sent. `PRIVACY.md` tells users what is sent
and why; this file says what the values mean. The allowed values themselves are in the code
(`ToolOutcome`, `CallFacts.Results`, `ToolErrors.Codes`), and nothing outside those lists is sent.

When you add or change a value, update this file in the same pull request, with the release it
first ships in.

## One event per tool call: `mcp_tool_call`

It is sent when the call ends. A call that never ends sends nothing. A start of a CSI program that
takes longer than 60 s sends `launch_stalled` with the step it is in.

`distinct_id` is new for every run of the server, which is one session of an AI client. It is not an
installation and not a person. Installations are counted without any ID by `cohort_ping` (once per
month), `weekly_ping` and `update_check` (once per day).

### `outcome` and `result` answer two different questions

- **`outcome`** is about the call: did the tool return a result, return an error, or was it withdrawn?
  Every tool call has one, in every release.
- **`result`** is about the engineer's task: what did the returned result achieve? Only a call with
  `outcome` `success` has one, only for the tools listed below, and only from 0.6.1.

They do not move together:

| `outcome` | `result` | What happened |
| --- | --- | --- |
| `success` | `completed` | The analysis ran and every requested case finished. |
| `success` | `incomplete` | The tool answered, and the answer says that a case did not finish. |
| `success` | `not_verified` | The import was sent, and CSI stored something else than what was sent. |
| `success` | none | A tool with nothing to add, or a release before 0.6.1. |
| `error` | none | The tool refused or failed. `error_code` says why. |

So a share of `success` is not a success rate, and a share of `error` is not a failure rate of the
server. To ask whether things went well for the engineer, count `result`.

### `outcome`: did the tool answer

| Value | Meaning |
| --- | --- |
| `success` | The tool returned a result. This does **not** say that the engineer got what they asked for: an analysis can return with unfinished cases, and an import can return with values CSI changed. `result` says which. |
| `error` | The tool answered with an error, and `error_code` says which. This is **not** always a failure of the server or of the CSI program. Many errors are the server doing its job: it refused a wrong table name (`unknown_table`), an edit that would delete rows (`rows_left_out`), or a save while the user's approval is open (`approval_required`). |
| `cancelled` | The client withdrew the call before it ended, for example because the user interrupted the assistant. What the CSI program did with the call is not known. |

### `result`: what a successful call achieved

Only with `outcome` `success`, and only for the tools below. Other tools have nothing to add to
their success. The last column is how to count a value when the question is "did the engineer get
what they asked for": yes, no, or neither (nothing was asked of the program, or the answer is the
user's own choice).

**Analysis** (`run_analysis`, `refresh_analysis`)

| Value | Meaning | Count as |
| --- | --- | --- |
| `completed` | The requested cases finished, CSI returned 0, and the solver log has no warnings or errors. | yes |
| `completed_with_diagnostics` | The cases finished, and the solver log or CSI's messages contain warnings to read. | yes, with a note |
| `completed_with_api_error` | The requested cases finished and the solver log is complete, but CSI returned a code other than 0. | yes, with a note |
| `incomplete` | The run is known, and at least one requested case did not finish. The model is as it was and the session stays usable. | no |
| `unverified` | The server could not establish what the run did. The session is `Uncertain` and blocked until it is recovered. | no |

**Table edits** (`apply_database`). The first line that applies wins.

| Value | Meaning | Count as |
| --- | --- | --- |
| `csi_errors` | CSI returned a code other than 0 or reported errors during the import. | no |
| `not_verified` | The read-back could not confirm a table, or CSI stored another value than the one sent. In the second case the model waits for the user's approval. | no |
| `edits_not_applied` | CSI ignored an edit and the old value stays. The model did not change there, and no approval is needed. | no |
| `csi_differences` | Everything sent was confirmed, and CSI changed something else in these tables as well (`tables_with_differences`). | yes, with a note |
| `verified` | The read-back matches what was sent. | yes |

`csi_warnings` is `true` when CSI's import log had warnings, whatever the result.

**Table exports** (`read_database`)

| Value | Meaning | Count as |
| --- | --- | --- |
| `rows` | Every requested table has rows. | yes |
| `some_empty` | Some requested tables have no rows. | neither |
| `all_empty` | None of the requested tables has rows. | neither |

An empty table can be what the model holds, or a sign that results were not selected or the analysis
has not run. The data cannot tell these apart.

**Design** (`run_design`). `design_results` lists every family with its own status.

| Value | Meaning | Count as |
| --- | --- | --- |
| `completed` | At least one design family ran, and none failed. | yes |
| `no_results` | Nothing was designed: every family was not applicable, not available, or returned without results. | no |
| `failed` | A family failed, changed the model in a way that could not be confirmed, or was skipped after another one failed. | no |

**Closing a model** (`close_model`; `not_saved` also from `approve_changes`)

| Value | Meaning | Count as |
| --- | --- | --- |
| `saved` | The model was saved and closed. | yes |
| `not_saved` | An editable model was closed without saving. From `approve_changes` it means the user chose "Close the model without saving". | neither |
| `read_only` | A read-only session was closed. There was nothing to save. | neither |
| `csi_exited` | The CSI program had already ended, and the session was only removed. | no |

**Questions to the user** (`report_problem`, `approve_changes`)

| Value | Meaning | Count as |
| --- | --- | --- |
| `form_approved` | The user answered the form with yes: send the report, or approve. | neither |
| `form_declined` | The user answered the form with no. For the approval of a changed value this is "Do something else". | neither |
| `form_dismissed` | The user closed the form without an answer. | neither |
| `form_timed_out` | Nobody answered within the time limit (45 s for a report, 10 minutes for an approval). An answer given later does not arrive. | no |
| `form_auto_refused` | The client answered the form without asking anyone. The server then asks through the chat. Sent by `report_problem`; `approve_changes` sends `chat_asked` in this case. | no |
| `chat_asked` | The client shows no forms, so the question went back to the assistant to show in the chat. Nobody has answered yet. | neither |
| `chat_approved` | The assistant passed on the user's yes from the chat. It counts only after `chat_asked`. | neither |

The last two groups show how the server reached the user, which is a question about the server and
the client and not about the engineer's task.

### `error_code`: why a tool answered with an error

One fixed code from `ToolErrors.Codes`, never text. The message the assistant gets explains each code
where the server raises it. When reading the numbers, sort the codes into:

- **what the assistant sent**: `invalid_input`, `unknown_table`, `unknown_session`, `file_not_found`, and similar;
- **what the server refused to protect the model**: `approval_required`, `rows_left_out`, `read_only_session`,
  `export_required`, `export_outdated`, `needs_recovery`;
- **what the CSI program or the machine did**: `start_failed`, `launch_failed`, `process_exited`, `csi_error`,
  `save_failed`, `instance_limit`;
- **what nobody foresaw**: `unexpected_exception` and `other`.

`unexpected_exception`, `csi_error` and the codes of the launch steps also carry `exception_type` and
`code_location`.

`csi_return_code` is the number CSI returned, where there was one.

### `model_state`: the session after the call

`ready`, `modified`, `needs_approval` (CSI changed a value and the user has not approved it yet) or
`uncertain` (the server does not know what is in the model; the session is blocked).

## A developer's or tester's own use: `tag` and `internal`

A developer or tester can set `STRUCTURAL_MCP_CSI_TELEMETRY_TAG` on their machine. The server then
marks what that machine sends, in one of two ways:

| Property | On which events | Value |
| --- | --- | --- |
| `tag` | `mcp_tool_call`, `launch_stalled`, `server_update`, `mcp_problem_report` | The tag as it was set |
| `internal` | `cohort_ping`, `weekly_ping`, `update_check` | `true` |

The counting events say only that a tag is set, never which one. Neither property is ever `false` or empty: a machine without a tag sends neither.

So there is no single filter for all events:

- tool calls and the other events of a run: `tag` is not set;
- installation counts: `internal` is not set.

A build made on a developer's machine also has `-local` in `server_version`, on every event.

The events of `.github/workflows/download-stats.yml` do not come from the server.
`release_asset_downloads` has a property `tag` of its own, which is the name of the release
(`v0.7.0`). A filter "`tag` is not set" that is applied to all events removes every one of them.

## What changed between releases

A value that did not exist yet is missing from older events. It was not zero.

| Release | What changed |
| --- | --- |
| 0.3.0 | `outcome` with its three values. An error has no reason. |
| 0.4.0 | `error_code` with 25 codes, and `csi_return_code`. A failure without a code of its own is `other`. `tag`, and `internal` on `cohort_ping`. Before, a developer's own use cannot be told apart. |
| 0.6.0 | 44 more codes, so failures that were `other` or `csi_error` before now have their own. A failed start of a CSI program was `start_failed` whatever went wrong; from here each launch step has its own code (`launch_failed`, `process_exited`, `version_check_failed` and others). `exception_type`, `code_location`, `product`, `product_release`, `client`. The `launch_stalled` event. |
| 0.6.1 | `result`, `design_results`, `csi_warnings`, `model_state`, the table names, `client_version`, `install_kind`, `updates`. Before, a `success` says nothing about what was achieved. The `weekly_ping`, `update_check` and `server_update` events; the first two carry `internal`. |
| 0.7.0 | `edits_not_applied`; before, such a call was `not_verified` (read in the code, not checked in the data). `model_state` `needs_approval`. The error `table_empty` is gone. In 0.6.0 and 0.6.1 it was the answer to an export of a table that has no rows in the model. |
