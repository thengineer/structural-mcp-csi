# CSI geometry file format

Call `add_geometry(sessionId, path)` in an unlocked `ReadWrite` session. This is the primary route for creating shared nodes, frames and areas. After verified insertion the native model is saved immediately, then the tool returns the path to a separate resolved file beside the input. Closing with discard cannot undo that save. If saving fails, the resolved file remains available for recovery. The specification is available on server `structural-mcp-csi` at `csi://geometry/schema`.

Use UTF-8 and literal tabs between fields. Section markers occupy their own lines. Write data rows without column headers. Blank lines are allowed. Include `[units]` once and include only the geometry sections you need. The braces below mark optional inputs in this reference.

```text
[units]
length_unit
[nodes]
x	y	z	{name}	{restraints}
[frames]
point_i	point_j	{name}	section_name	{releases}
point_i	point_j	{name}	section_name	{releases_i}	{releases_j}
[areas]
{name}	section_name	point_1	point_2	point_3	…	point_n
```

- **Units.** Use one of `inch`, `ft`, `micron`, `mm`, `cm`, or `m`. Node coordinates are finite global XYZ coordinates. Use a period as the decimal separator.
- **Names.** Write `_` to ask CSI to assign an object name. Write `"_"` for the literal name `_`. Names and section names may contain spaces. To quote a name, surround it with double quotes and double any embedded quote. Tabs and line breaks are field and record boundaries.
- **References.** A positive integer is a 1-based data-row number within this file's nodes block. Node numbers are implicit and last only for this import. `@name` refers to a point that already exists in the model. Thus `1`, `@1`, and `@_` mean local node 1, existing point named 1, and existing point named underscore. Each node row creates a distinct point. Use an existing point reference to connect to it.
- **Sections and connectivity.** Frame and area sections must already exist. A frame has two distinct endpoints. An area has at least three distinct perimeter points in boundary order. A file can add frames or areas using existing points alone.
- **Masks.** Use six bits in local-axis order U1 U2 U3 R1 R2 R3. A node bit of 1 restrains that degree of freedom. A frame-end bit of 1 releases it. Use `_` for the CSI default or `000000` to explicitly set all six bits to zero. Write a placeholder for every unused optional position. Empty cells are invalid.
- **Frame ends.** Omit both release fields for CSI defaults (four fields total). One release field applies to both ends. Two release fields specify I and J independently, including mixed inputs such as `_` followed by `000011`.

**SAP2000 27, 2D models.** In a 2D model whose window has never been shown, SAP2000 27.1 creates a point but reports a failure (return code 1) and returns no name. `add_geometry` then stops with `object_add_failed`. Close the model with `saveChanges: false`, open it with `visible: true`, and run the import again. Models from 3D templates are not affected.

```text
[units]
ft
[nodes]
0	0	12	_	_
20	0	12	_	_
20	15	12	Corner A	_
[frames]
1	2	_	W12X26	000011
2	@J42	_	W12X26	_	000001
[areas]
_	Slab6	1	2	3
```

The resolved file contains the actual CSI names, coordinates, sections, and masks. Connectivity uses `@name` throughout, and every frame has explicit I and J masks. Read it as a record of created geometry. Submitting a resolved file as a new import requests additional objects.
