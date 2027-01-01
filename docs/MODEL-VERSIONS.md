# CSI model versions

Use `get_model_version(absModelPath)` to read the product and saved-with release without launching CSI. The header records the last save. Opening and saving in a newer product can make a model unreadable by the older product. SAP2000 27.1 cannot open a model saved in 27.2.

| Product | Native file | Saved-with release |
| --- | --- | --- |
| SAP2000 | `.sdb` | Second 16-byte ASCII field |
| ETABS | `.edb` | Third 16-byte ASCII field |
| SAFE | `.fdb` | Assumed to follow the ETABS layout |
| CSiBridge (CSi Bridge) | `.bdb` | Layout unverified. Version inspection and opening stop before CSI launches. |

The first field identifies the product. The other numeric field can describe an earlier file format. For example, an ETABS header with `23.30` followed by `23.3.2` was saved in 23.3.2. The extension must agree with the header. Incomplete or unrecognized headers stop the open.

`open_model(absModelPath)` reads the header itself. It compares the major, minor and patch numerically and also compares the executable build if the model records that fourth component. `list_installations()` lists the product release and available executable version. An installation ID such as `sap2000-27` alone cannot establish compatibility.

- An exact match opens directly in the requested mode. The default mode is `ReadOnly`.
- If the exact release is unavailable, the server offers the nearest installed newer release of the same product. An explicit `installationId` still goes through the version check. An older installation cannot open a newer model.
- Every upgrade needs the user's agreement, through a confirmation form or the `upgrade` argument of `open_model`: `none` (default), `copy` or `inPlace`.
- With `upgrade=none`, a client with MCP form elicitation shows a confirmation form with the source, releases and copy destination. The server waits 2 minutes for an answer (`STRUCTURAL_MCP_CSI_UPGRADE_TIMEOUT_SECONDS` overrides this). No answer gives `upgrade_timeout`; a declined or cancelled form gives `upgrade_declined`. A client without form elicitation gets `upgrade_required` at once. Each error names the releases and the suggested copy path.
- After `upgrade_required` or `upgrade_timeout`, ask the user, then retry with `upgrade=copy` or `upgrade=inPlace`. Do not set `upgrade` without the user's agreement. The argument is ignored when no upgrade is needed.
- **copy** makes a named native copy and saves the upgrade there. The default is `<name>-<product>-<release>` beside the original; `upgradeCopyPath` (absolute, only with `upgrade=copy`) or the form's path field chooses another. Choose a new name in an existing directory. Subsequent tools operate on the copy in the requested session mode.
- Only `ReadWrite` allows **inPlace**, which saves the upgrade to the original immediately. Both read-only modes require a copy for conversion. An exact-version open uses the source directly in every mode.
- Both routes use the same checks: the header is re-read before copying, CSI saves the upgrade immediately and the saved header is verified. If CSI fails after creating an authorized copy, inspect the copy at the reported path before retrying.
- `switch_model` never upgrades. Use `open_model`.
