# CSI model versions

Use `get_model_version(modelPath)` to read the product and saved-with release without launching CSI. The header records the last save. Opening and saving in a newer product can make a model unreadable by the older product. SAP2000 27.1 cannot open a model saved in 27.2.

| Product | Native file | Saved-with release |
| --- | --- | --- |
| SAP2000 | `.sdb` | Second 16-byte ASCII field |
| ETABS | `.edb` | Third 16-byte ASCII field |
| SAFE | `.fdb` | Assumed to follow the ETABS layout |
| CSiBridge (CSi Bridge) | `.bdb` | Layout unverified. Version inspection and opening stop before CSI launches. |

The first field identifies the product. The other numeric field can describe an earlier file format. For example, an ETABS header with `23.30` followed by `23.3.2` was saved in 23.3.2. The extension must agree with the header. Incomplete or unrecognized headers stop the open.

`open_model(modelPath)` reads the header itself. It compares the major, minor and patch numerically and also compares the executable build if the model records that fourth component. `list_installations()` lists the product release and available executable version. An installation ID such as `sap2000-27` alone cannot establish compatibility.

- An exact match opens directly in the requested mode. The default mode is `ReadOnly`.
- If the exact release is unavailable, the server offers the nearest installed newer release of the same product. An explicit `installationId` still goes through the version check. An older installation cannot open a newer model.
- Every upgrade requires a human response to an MCP confirmation form showing the source, releases and copy destination. Choosing **copy** makes a named native copy and saves the upgrade there. Choose a new name in an existing directory. Subsequent tools operate on the copy in the requested session mode.
- Only `ReadWrite` offers **inPlace**, which saves the upgrade to the original immediately. Both read-only modes require a copy for conversion. An exact-version open uses the source directly in every mode.
- Declining, cancelling or missing interactive confirmation stops the open. A client without form elicitation receives `upgrade_required`. Use the exact installation or retry from an interactive client. If CSI fails after creating an authorized copy, inspect the copy at the reported path before retrying.
