# CLAUDE.md

## Pull requests

PR titles become the release notes (`.github/release.yml` groups them by label), and the readers are
structural engineers, not developers. When opening a PR:

- Write the title as what changes for an ETABS/SAP2000 user, in their terms, sentence case, imperative.
  Good: "Read and edit SAP2000 tables in the model's own units". Bad: "Fix sap units", "Refactor TableService".
- Add exactly one label: `enhancement` (new capability), `bug` (fix), `documentation`, or `internal`
  (CI, telemetry, refactoring, tests: anything a user would not notice; excluded from the notes).
