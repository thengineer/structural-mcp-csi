# Session integrity, cancellation, and recovery

CSI API calls run on one dedicated STA thread. They are serialized, including during
modal dialogs. Cancelling a request that is waiting for the thread prevents it from
starting. Cancellation does not forcibly terminate a CSI call that has begun.

Multi-step operations check cancellation at safe boundaries. Geometry import rolls
back added objects on cancellation; table imports clear staged edits before commit.
Once table apply begins, the server finishes read-back even if the client cancels.
Design runs can stop between design families; completed families remain completed.
Cancelled table exports can leave already completed CSVs in their destination folder.

`list_sessions` and `model_info` report `integrity` and `integrityDetail`:

| Integrity | Meaning |
| --- | --- |
| `Ready` | No modification has been recorded since opening or creating the model. |
| `Modified` | A session operation applied changes without detecting an integrity issue. This is not a disk-dirty flag: CSI analysis can save automatically. |
| `NeedsApproval` | CSI made a major change that a table import did not ask for. It is neither corrected nor approved by the user yet. See below. |
| `Uncertain` | A mutation, read-back, rollback, or settings restoration failed and the resulting state could not be established. |

`isStale` on `list_sessions` identifies an exited owned process. Close a stale
session without saving to remove it from the registry, then reopen the model.
Unsaved changes may be lost. The server does not forcibly terminate CSI processes.

These are server-observed operation states, not independent structural validation.
Manual changes in a CSI window are not tracked by this mechanism.

When integrity is uncertain, further modifications and automatic ReadWrite saves
are blocked. Existing editing exports are invalidated. Read-only inspection remains
available, except operations that need to change settings or stage table edits.

## Approving what CSI did differently

After a table import, the server reads every imported table back and compares all of its
values with what was submitted, including those nobody edited. Each difference has one of
these levels:

| Level | Differences | What happens |
| --- | --- | --- |
| Numerics | The same number written differently (`1.20` and `1.2`), numbers that agree to six digits, other capitalization (`snow` and `Snow`), a list in another order, internal IDs (`GUID`) | Accepted. All but the first are written to the import log |
| Minor | Shear modulus and unit mass that agree with the other values in the row, new colors, filled-in empty cells, a value submitted on every row of a record that CSI shows on its first row only, such as the damping of a spectrum (`knownChanges`); rows CSI kept because they are in use, or added on its own (`tablesWithDifferences`) | Flagged with the values. Tell the user and judge whether it matters. The session stays usable |
| Not applied | An edit CSI ignored: the cell still holds the value from before the import (`editsNotApplied`) | Reported with both values. The model did not change there, so nothing needs approval and the session stays usable. The table counts as not verified. Tell the user the edit is not in the model |
| Major | Any other changed value, a possible unit error, an edit CSI replaced with a value of its own, missing rows, another order of stories or of the rows within one record, such as the points of a curve or the layers of a wall (`mismatches`) | The model waits for the user's approval until this is corrected or the user approves |

A new row that CSI reports in its import log and does not add is no difference in the model: it
is as before for that row. Such rows are listed in `rowsNotAdded`, with CSI's message in
`csiErrors` and its description of the field in `fieldDescriptions`. Correct the value and import
again. A row that existed before and is gone is a major difference.

After a major difference the session is `NeedsApproval`: the model waits for the user's
approval. Reading works and every table can still be edited, so that a solution can be
finished before the user is asked. Saving, analysis, design, closing the model and edits
other than table edits are refused. `approval.message` in the result lists the differences.
Nobody is asked yet, because most of them are the agent's own slips, such as a word CSI does
not know. It ends in one of these ways:

- **Fixed:** enter a value CSI can store in the same table, with `read_database`
  (`ForEditing`) and `apply_database`. Once no changed cell holds CSI's value, the approval
  ends by itself. The result is compared with the first import, so a value that is still
  there stays open, also when it is submitted again as CSI stored it or when CSI ignores the
  correction. Tell the user every value that was changed to get the import accepted.
- **Kept or worked around:** if CSI's value stays, or the row was removed or replaced by
  something else, call `approve_changes` with `note`, one sentence on what was done. The user
  decides, not the agent.

`approve_changes` asks the user. The text names each value as it was set, as the program
stored it and as it is now, then the note, then the tables that were edited since, with the
number of rows that changed. The user has three options:

- **Approve:** the approval ends and work continues.
- **Do something else:** what the user typed is returned to the agent. The model is unchanged
  and keeps waiting; the agent works on and calls `approve_changes` again.
- **Close the model without saving:** the server closes the model at once. This is the only
  way to close a model that waits for approval, and it discards everything since the last
  save.

Where the client can show forms, the server asks directly and waits up to 10 minutes. A form
that is declined or closed is no answer. A form that runs out counts as not approved, and an
answer given after that does not arrive: the result says so, and the agent tells the user.
Otherwise, or when the client ends the call before the user answered, `approve_changes`
returns the text: show it word for word with its three options, and after the user answered
call `approve_changes` with `userAnswer: Approve` or `userAnswer: Close`. Any other answer is
an instruction to the agent and needs no call. The server cannot check that an agent really
asked. An approval is written to the import log and covers only the differences in that text.

A value nobody edited, or a factor such as 1000, points to a problem in the CSI program:
check it there before approving.

## Recovery from an uncertain state

1. Check `list_sessions` or `model_info` for the recorded reason. For a failed table
   apply, inspect the import log and verified/unverified table keys.
2. Use `show_model_for_recovery` with the session ID to reveal the owned CSI
   application. Inspect its current state and any partial changes.
3. Let the user decide. To save the current state of a ReadWrite model, call
   `approve_changes`, which asks the user, then `close_model` with `saveChanges: true`.
   Or call `close_model` with `saveChanges: false` to close without an
   additional save. The latter discards unsaved changes; it cannot undo earlier
   solver saves, `add_geometry` saves, or other already-persisted writes. Reopen the model for further work.

`run_analysis` runs the cases flagged in the model, or only the `cases` it is given;
for a chosen subset it changes the model's run flags and puts them back after the run
(a flag it cannot put back makes the session uncertain). It returns CSI return code, all case statuses and run flags, configured cases,
fresh `.LOG` completion and diagnostics, and newly observed Analysis Messages
when available. A run in which some requested cases did not finish has outcome
`Incomplete` and lists them in `unfinishedCases`. That is a known state, not an
uncertain one, provided this run wrote a solver log and CSI reports a status for
every requested case: the session stays usable, finished cases can be exported,
and an unfinished case keeps the results of the steps it completed. `refresh_analysis` rechecks those sources without rerunning the
solver; verified completion can clear an analysis-only uncertain state. A solver
completion marker does not guarantee engineering validity. Review warnings and errors.

`switch_model` reuses an owned instance for a matching native model version.
Explicitly specify `saveChanges` for the current model and the new open mode.
Old editing exports and analysis diagnostics are invalidated. Upgrades still
require the existing `open_model` confirmation workflow.

## Limit of running CSI programs

The server starts a CSI program only while fewer than 3 programs of the same product and
major version (for example ETABS 23, or SAP2000 27) are running. Otherwise `open_model` and
the `new_*` tools fail with `instance_limit` and list the process IDs that count.

Why 3: a license seat belongs to one major product version and covers 3 running programs
of it. A further one takes another seat, which may leave a colleague without one.

What counts:

- every running program of that product and major version, including windows the user
  opened by hand and programs left over from a failed start: they occupy the same seat;
- a program whose version Windows does not let the server read (shown as "version
  unknown") counts for its product;
- other products and other major versions do not count, nor do programs that have exited.

The server never closes a program it did not start to make room. Close one, or reuse an
existing session with `switch_model`.

To change the limit, ask the user first, then run once in PowerShell (here: 6 programs
per product version):

```powershell
[Environment]::SetEnvironmentVariable('STRUCTURAL_MCP_CSI_MAX_INSTANCES', '6', 'User')
```

This is a Windows user setting: it is permanent and applies to the next model opened,
without restarting the client or the server. Use `$null` instead of `'6'` to return to the
default. A value set in the client's MCP configuration is used only when the user setting
is absent. Launches are still started one at a time across all servers in the Windows
logon session.

Normal ReadWrite sessions continue to save by default on close. ReadOnly and
ReadOnlyWithAnalysis sessions cannot explicitly save through `close_model`.

After CSI confirms the close, `close_model` waits up to 15 seconds for the program's
process to end; normally that takes 1 to 2 seconds. If it is still running, the result has
`programExited: false` and a `warning` with the process ID. The session is closed and the
model was saved or not as requested, but the process still counts toward the limit of
running programs and may keep the model file locked. The server does not end it: tell the
user, who can look at it in Task Manager and decide.

On server shutdown, pending requests are cancelled and cleanup is scheduled after
any active call. If cleanup cannot complete within 10 seconds, shutdown reports the
timeout to stderr rather than waiting indefinitely. CSI processes are not forcibly
terminated. A ReadWrite model that is uncertain or needs approval is left open and shown for recovery when
the STA is responsive; it is not automatically saved.
