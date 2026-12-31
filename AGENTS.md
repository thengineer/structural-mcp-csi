# AGENTS.md

## Pull requests

PR titles become the release notes (`.github/release.yml` groups them by label), and the readers are
structural engineers, not developers. When opening a PR:

- Write the title as what changes for an ETABS/SAP2000 user, in their terms, sentence case, imperative.
  Good: "Read and edit SAP2000 tables in the model's own units". Bad: "Fix sap units", "Refactor TableService".
- Add exactly one label: `enhancement` (new capability), `bug` (fix), `documentation`, or `internal`
  (CI, telemetry, refactoring, tests: anything a user would not notice; excluded from the notes).

## When ETABS or SAP2000 behaves unexpectedly

CSI programs sometimes refuse a change, alter it, or add something nobody asked for. The server
reports that; it does not correct it.

1. **Do not compensate.** Never change what the user asked for, or what ends up in the model, to
   make up for CSI behavior. Example: SAP2000 adds default materials during a table import; the
   server lists them and does not delete them.
2. **Say what happened and why**, in terms the user can check in the program. Example: "frame 'B12'
   already has its ends at these two locations, and ETABS did not add a duplicate", not only
   "CSI return code 1".
3. **Don't take responsibility for what CSI changes.** Sort every deviation; when in doubt, it is major:
   - **Numerics only** (numbers that agree to six digits, "snow" stored as "Snow"): accept and log it.
   - **Minor engineering change** (frame orientation normalized, unit mass adjusted to the unit
     weight) **or an ignored edit** (the old value stays): flag it to the client with both values.
     Work continues.
   - **Major engineering change** (changed Young's modulus, moved hinge, possible unit error, an
     edit replaced with CSI's own value): the model cannot be edited further, analyzed, designed
     or saved until the client corrects it or the engineer approves it. Closing and reopening
     must not get around this.

   If the model's state is unknown, the session is `Uncertain` and stays blocked.
4. **Leave CSI defects alone; fix only our own use of the API.** Document a defect where it is
   met (a test comment, a knowledge note) and do not build a workaround. Reading a return value
   correctly, or restoring a setting the server itself changed, is not a workaround.
5. **Check back everything CSI says it did.** A success code is not proof, for objects or for the
   properties set on them. Look a new object up in the program's own object list first, then compare
   its properties. Example: ETABS and SAP2000 return success and a name for a frame without length,
   answer when asked for its section, and never create it.

A test for borderline cases: would a user doing the same thing by hand in the program see this
behavior? If yes, report it. If it happens only because of how the server calls CSI, fix the server.
