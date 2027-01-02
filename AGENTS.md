# AGENTS.md

## Build and test

Run from the repository root. `docs/BUILD-PUBLISH.md` has the prerequisites and the details.

```powershell
dotnet build structural-mcp-csi.csproj -c Release
dotnet test tests/CsiMcp.Tests.csproj -c Release
dotnet publish structural-mcp-csi.csproj -c Release -p:PublishProfile=Local   # to bin/publish/<Version>/
python tests/integration/live_test.py <path-to-structural-mcp-csi.exe> --only etabs-23 --scenario lifecycle,approval
```

- The unit tests need no CSI program. The live tests drive the published server against installed
  ETABS and SAP2000. Each scenario takes minutes and occupies the programs.
- **Run only the live scenarios a change touches.** Their names are in `SCENARIOS` in
  `tests/integration/live_test.py`. Say in the PR which ones ran and on which program. The whole
  suite on both programs is for release testing.
- After changing a tool's name, parameters or description, run `./scripts/Update-ReadmeTools.ps1`.
  CI fails when the README tool list differs from the server, and when the tool list outgrows its
  size budget (`scripts/ci/Test-ToolListSize.ps1`).

## Where things are

| Folder | What is in it |
| --- | --- |
| `Mcp/` | The tools and resources a client sees (`Endpoints.cs`), errors and their fixed codes (`ToolErrors.cs`), the forms shown to the user, problem reports, the local log |
| `Csi/` | Starting and closing CSI programs, sessions and their state (`CsiSessions.cs`, `CsiSession.cs`), the one thread all CSI calls run on (`StaDispatcher.cs`), analysis, design, model files |
| `Tables/` | Table export and import as CSV, and the read-back that compares what CSI stored with what was sent (`ReadBack.cs`, `OpenDifferences.cs`) |
| `Geometry/` | `add_geometry`: the geometry file, adding objects and checking them back |
| `Telemetry/` | Usage data: what is sent, and the only values it may contain |
| `AutoUpdates/` | How the server was installed, and automatic updates |
| `Windows/` | Screenshots, and the one ETABS dialog the server answers |
| `docs/` | Build instructions, and the guides the server gives to clients as `csi://` resources (embedded at build time) |
| `tests/` | Unit tests. `tests/integration/live_test.py` is the live suite |
| `scripts/` | Installation, release and CI scripts |
| `plugins/`, `packaging/` | The Claude Code plugin with its skill, and the MCPB manifest |

Tool signatures must not use CSI types; see `docs/BUILD-PUBLISH.md`.

## Done means

- `dotnet test` passes, and new behavior has a unit test.
- A change to what the server does with ETABS or SAP2000 ran live on the programs it touches.
- The README tool list and the guides under `docs/` say what the code now does.
- A change to what usage data is sent is described in `PRIVACY.md`.
- The PR title and label follow the rules below.

## Working in this repository

- **Stage files by name.** Never use `git add -A` or `git add .`: the maintainer edits the same
  checkout while agents work. If a file you did not touch shows as modified, leave it alone and say so.
- **Find out what CSI programs really do before designing around it.** Try it through the API on a
  disposable model. CSI's documentation alone is not enough. Bring what you measured to the decision.

## CSI's software

CSI's license agreement forbids reverse engineering its software and passing it on.

- Do not decompile or disassemble CSI's binaries. Learn how the programs behave from CSI's API help,
  release notes and knowledge base, and by observing them from outside.
- `CSiAPIv1.dll` is a compile-time reference only. It is never copied to the output or shipped, and
  CI checks that.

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
