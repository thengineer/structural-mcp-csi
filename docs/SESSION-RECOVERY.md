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
| `NeedsApproval` | CSI made a major change that a table import did not ask for, and the user has not approved it yet. See below. |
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
three levels:

| Level | Differences | What happens |
| --- | --- | --- |
| Numerics | The same number written differently (`1.20` and `1.2`), numbers that agree to six digits, other capitalization (`snow` and `Snow`) | Accepted. All but the first are written to the import log |
| Minor | Shear modulus and unit mass that agree with the other values in the row, new colors and internal IDs, filled-in empty cells (`knownChanges`); rows CSI kept because they are in use, or added on its own (`tablesWithDifferences`) | Flagged with the values. Tell the user and judge whether it matters. The session stays usable |
| Major | Any other changed value, a possible unit error, an ignored edit, missing rows, another row order (`mismatches`) | The user has to approve |

`approval` in the result says where this stands. Where the client can show forms, the
server asks the user directly. Otherwise it returns the question: show it word for word
and call `approve_changes` with `userApproved: true` only after the user agreed. The server
cannot check that an agent really asked. An approval is written to the import log and covers
only the differences in that question.

Until then the session is `NeedsApproval`: reading works, but editing, analysis, design and
saving are refused, also when closing. There are three ways out:

- The user approves.
- Correct the same tables: `read_database` with `ForEditing`, then `apply_database`. The result
  is compared with the first import, so a wrong value that is still there stays open.
- Ask the user, then `close_model` with `saveChanges: false`. This also discards all other
  unsaved changes.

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

Set `STRUCTURAL_MCP_CSI_MAX_INSTANCES` to a positive integer (default `3`) to limit the
number of CSI application processes across products. structural-mcp-csi serializes launches
across servers in the Windows logon session and refuses additional launches when
the cap is reached. Manually launched or orphaned CSI processes also count while
running; exited processes do not consume a slot. The server never kills an
unidentified process to free a slot.

Normal ReadWrite sessions continue to save by default on close. ReadOnly and
ReadOnlyWithAnalysis sessions cannot explicitly save through `close_model`.

On server shutdown, pending requests are cancelled and cleanup is scheduled after
any active call. If cleanup cannot complete within 10 seconds, shutdown reports the
timeout to stderr rather than waiting indefinitely. CSI processes are not forcibly
terminated. A ReadWrite model that is uncertain or needs approval is left open and shown for recovery when
the STA is responsive; it is not automatically saved.
