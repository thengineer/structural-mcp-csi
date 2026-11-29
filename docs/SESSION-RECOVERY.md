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
| `Uncertain` | A mutation, read-back, rollback, or settings restoration failed and the resulting state could not be established. |

These are server-observed operation states, not independent structural validation.
Manual changes in a CSI window are not tracked by this mechanism.

When integrity is uncertain, further modifications and automatic ReadWrite saves
are blocked. Existing editing exports are invalidated. Read-only inspection remains
available, except operations that need to change settings or stage table edits.

## Recovery

1. Check `list_sessions` or `model_info` for the recorded reason. For a failed table
   apply, inspect the import log and verified/unverified table keys.
2. Use `show_model_for_recovery` with the session ID to reveal the owned CSI
   application. Inspect its current state and any partial changes.
3. After review, call `close_model` with `saveChanges: true` to accept and save the
   current state of a ReadWrite model, or `saveChanges: false` to close without an
   additional save. The latter discards unsaved changes; it cannot undo earlier
   solver saves or other already-persisted writes. Reopen the model for further work.

Normal ReadWrite sessions continue to save by default on close. ReadOnly and
ReadOnlyWithAnalysis sessions cannot explicitly save through `close_model`.

On server shutdown, pending requests are cancelled and cleanup is scheduled after
any active call. If cleanup cannot complete within 10 seconds, shutdown reports the
timeout to stderr rather than waiting indefinitely. CSI processes are not forcibly
terminated. An uncertain ReadWrite model is left open and shown for recovery when
the STA is responsive; it is not automatically saved.
