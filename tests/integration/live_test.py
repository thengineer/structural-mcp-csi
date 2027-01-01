"""Integration tests: drive the real server over MCP stdio against installed ETABS and SAP2000.

Run before every release on a machine with CSI products (GitHub runners have none):

    python tests/integration/live_test.py <path-to-structural-mcp-csi.exe> [--only etabs-23,sap2000-27] [--keep]

Each scenario builds its models from scratch in a temporary folder and never touches existing
models or CSI windows. Close your own ETABS/SAP2000 first: a CSI licence may allow only one
instance. The server under test runs with telemetry disabled.
"""
import argparse
import csv
import json
import os
import pathlib
import queue
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import traceback

CALL_TIMEOUT = 600  # seconds per tool call; the small test models need far less
CSI_IMAGES = {"etabs.exe", "sap2000.exe", "safe.exe", "csibridge.exe"}

# Per-product facts: table keys, field names and a small template that analyses quickly.
PROFILES = {
    "SAP2000": {
        "extension": ".sdb",
        "template": {"type": "frame2D", "frameType": "PortalFrame", "stories": 1, "storyHeight": 3.5,
                     "bays": 1, "bayWidth": 6},
        "frame_table": "Connectivity - Frame",
        # Holds the template's story height of 3.5 m as a coordinate.
        "height_table": "Joint Coordinates",
        "material_table": "Material Properties 01 - General",
        "section_table": "Frame Section Assignments",
        # SAP2000 27 misreports added objects in a hidden 2D template that has never been shown
        # (return code 1 with no name, although the object exists), so geometry uses a 3D frame.
        "geometry_template": {"type": "frame3D", "frameType": "OpenFrame", "stories": 1, "storyHeight": 3.5,
                              "baysX": 1, "bayWidthX": 6, "baysY": 1, "bayWidthY": 6},
        "new_beam": ((0, 5, 3.5), (6, 5, 3.5)),
        "refuses_duplicate_frames": True,
        # Has area sections, which the open frame does not.
        "slab_template": {"type": "frame3D", "frameType": "BeamSlab", "stories": 1, "storyHeight": 3.5,
                          "baysX": 1, "bayWidthX": 6, "baysY": 1, "bayWidthY": 6},
        "area_table": "Area Section Assignments",
        "pattern_type_field": "DesignType",
        "vertical_reaction": "F3",
        "load_table": "Joint Loads - Force",
        # Field names of one joint load; None = the first joint, "" = the dead load pattern.
        "load_row": {"Joint": None, "LoadPat": "", "CoordSys": "GLOBAL", "F1": "0", "F2": "0", "F3": "-10",
                     "M1": "0", "M2": "0", "M3": "0"},
    },
    "ETABS": {
        "extension": ".edb",
        "template": {"type": "steelDeck", "stories": 2, "typicalStoryHeight": 3.5, "bottomStoryHeight": 4,
                     "gridLinesX": 3, "gridLinesY": 3, "spacingX": 6, "spacingY": 6},
        "frame_table": "Beam Object Connectivity",
        "height_table": "Story Definitions",
        "material_table": "Material Properties - General",
        "section_table": "Frame Assignments - Section Properties",
        # Clear of the template's own beams: ETABS refuses a frame that duplicates one.
        "new_beam": ((0, 2.5, 4), (6, 2.5, 4)),
        "refuses_duplicate_frames": True,
        "swaps_frame_ends": True,
        "area_section": "Slab1",
        "pattern_type_field": "Type",
        "vertical_reaction": "FZ",
        "load_table": "Joint Loads Assignments - Force",
        "load_row": {"UniqueName": None, "LoadPattern": "", "FX": "0", "FY": "0", "FZ": "-10", "MX": "0", "MY": "0",
                     "MZ": "0", "XDim": "0", "YDim": "0"},
        "combo_table": "Load Combination Definitions",
        # None = the dead load case name of the model under test.
        "combo_row": {"Name": "IT-COMBO", "Type": "Linear Add", "IsAuto": "No", "LoadName": None, "SF": "1"},
    },
}


class ToolError(Exception):
    pass


class CheckFailed(Exception):
    pass


def check(condition, message):
    if not condition:
        raise CheckFailed(message)


class Server:
    """Minimal MCP stdio client with a timeout on every request."""

    def __init__(self, exe, log_path):
        # Your own CSI windows count toward the server's instance limit; tests use one at a time.
        env = dict(os.environ, STRUCTURAL_MCP_CSI_TELEMETRY_ENABLED="false", STRUCTURAL_MCP_CSI_AUTO_UPDATE="false",
                   STRUCTURAL_MCP_CSI_MAX_INSTANCES="20")
        self._log = open(log_path, "ab")
        self._process = subprocess.Popen([str(exe)], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                         stderr=self._log, text=True, encoding="utf-8", env=env)
        self._lines = queue.Queue()
        threading.Thread(target=self._pump, daemon=True).start()
        self._id = 0
        init = self._request("initialize", {"protocolVersion": "2025-06-18", "capabilities": {},
                                            "clientInfo": {"name": "live-test", "version": "1"}}, 60)
        self.version = init["serverInfo"]["version"]
        self._send({"jsonrpc": "2.0", "method": "notifications/initialized", "params": {}})

    def _pump(self):
        for line in self._process.stdout:
            self._lines.put(line)
        self._lines.put(None)

    def _send(self, message):
        self._process.stdin.write(json.dumps(message) + "\n")
        self._process.stdin.flush()

    def _request(self, method, params, timeout=CALL_TIMEOUT):
        self._id += 1
        ident = self._id
        self._send({"jsonrpc": "2.0", "id": ident, "method": method, "params": params})
        deadline = time.monotonic() + timeout
        while True:
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                raise TimeoutError(f"{method} did not answer within {timeout} s")
            try:
                line = self._lines.get(timeout=remaining)
            except queue.Empty:
                continue
            if line is None:
                raise ToolError("The server exited")
            message = json.loads(line)
            if message.get("id") != ident:
                continue
            if "error" in message:
                raise ToolError(f"{method}: {message['error'].get('message')}")
            return message["result"]

    def tool(self, name, **arguments):
        result = self._request("tools/call", {"name": name, "arguments": arguments})
        text = "".join(c.get("text", "") for c in result.get("content", []) if c.get("type") == "text")
        if result.get("isError"):
            raise ToolError(f"{name}: {text}")
        if not text:
            return None
        try:
            return json.loads(text)
        except json.JSONDecodeError:
            return text

    def close(self):
        try:
            self._process.stdin.close()
            self._process.wait(timeout=120)
        except Exception:
            self._process.kill()
            self._process.wait()
        finally:
            self._log.close()


class Scenario:
    """State for one scenario on one installation. Tracks sessions so failures still close them."""

    def __init__(self, server, installation, folder, name):
        self.server = server
        self.installation = installation
        self.id = installation["installationId"]
        self.product = installation["product"]
        self.profile = PROFILES[self.product]
        self.folder = folder / f"{self.id}-{name}"
        self.folder.mkdir(parents=True)
        self.sessions = set()
        self.steps = []

    def call(self, name, **arguments):
        started = time.monotonic()
        try:
            return self.server.tool(name, **arguments)
        finally:
            self.steps.append(f"{name} {time.monotonic() - started:.1f}s")

    def model(self, stem):
        return str(self.folder / f"{stem}{self.profile['extension']}")

    def opened(self, result, units=None):
        """Takes the result of a tool that opens or creates a model: the session ID and the units in effect."""
        check(isinstance(result, dict) and set(result) == {"sessionId", "units"}, f"Expected a session ID with units, got {result!r}")
        session_id, now = result["sessionId"], result["units"]
        check(isinstance(session_id, str) and len(session_id) == 36, f"Expected a session ID, got {session_id!r}")
        check(set(now) == {"force", "length", "temperature"} and all(now.values()), f"Units incomplete: {now}")
        check(units is None or (now["force"], now["length"], now["temperature"]) == units, f"Expected {units}, got {now}")
        self.sessions.add(session_id)
        return session_id

    def close(self, session_id, **arguments):
        result = self.call("close_model", sessionId=session_id, **arguments)
        self.sessions.discard(session_id)
        # CSI's own behaviour, so it is noted and not failed: the program did not end after closing.
        if isinstance(result, dict) and result.get("warning"):
            self.steps.append(f"close_model warning: {result['warning']}")

    def new_template_model(self, stem, template="template"):
        return self.opened(self.call("new_model_from_template", installationId=self.id, absModelPath=self.model(stem),
                                     template=self.profile.get(template) or self.profile["template"], units="kN_m_C"))

    def read_table(self, session_id, table_key, **arguments):
        directory = tempfile.mkdtemp(dir=self.folder, prefix="export-")
        exports = self.call("read_database", sessionId=session_id, absDirectory=directory, tableKeys=[table_key], **arguments)
        check(len(exports) == 1 and exports[0]["tableKey"] == table_key, f"Unexpected export {exports!r}")
        return directory, exports[0]["csvPath"], read_csv(exports[0]["csvPath"])

    def cleanup(self):
        for session_id in list(self.sessions):
            try:
                self.close(session_id, saveChanges=False)
            except Exception as error:  # report, but keep closing the rest
                self.steps.append(f"cleanup failed for {session_id}: {error}")


def read_csv(path):
    with open(path, newline="", encoding="utf-8-sig") as file:
        return list(csv.DictReader(file))


def column(rows, *candidates):
    """First header equal to a candidate, else first containing one, case-insensitive."""
    headers = list(rows[0]) if rows else []
    for match in (str.__eq__, str.__contains__):
        for wanted in candidates:
            for header in headers:
                if match(header.lower(), wanted.lower()):
                    return header
    raise CheckFailed(f"No column like {candidates} in {headers}")


def same_release(saved, installed):
    return saved.split(".")[:2] == installed.split(".")[:2]


# ---------------------------------------------------------------------------- scenarios

def near(text, number):
    """True if a table cell holds this number to three digits."""
    try:
        return abs(float(text) - number) < 1e-3 * abs(number)
    except (TypeError, ValueError):
        return False


def lifecycle(s):
    """Create, set units, save, read the header, switch models in one instance, reopen."""
    first, second = s.model("first"), s.model("second")
    session = s.opened(s.call("new_blank_model", installationId=s.id, absModelPath=first, units="kN_m_C"), units=("kN", "m", "C"))
    info = s.call("model_info", sessionId=session)
    check(info["product"] == s.product and info["installationId"] == s.id, f"Wrong product: {info}")
    check(info["mode"] == "ReadWrite" and not info["isLocked"], f"New model not editable: {info}")
    check((info["units"]["force"], info["units"]["length"]) == ("kN", "m"), f"Units not kN/m: {info['units']}")
    units = s.call("set_present_units", sessionId=session, units="kip_ft_F")
    check((units["force"], units["length"]) == ("kip", "ft"), f"Units not kip/ft: {units}")
    s.close(session)
    check(os.path.exists(first), "Closing a ReadWrite session did not leave a saved model")

    header = s.call("get_model_version", absModelPath=first)
    check(header["product"] == s.product, f"Header product {header}")
    check(same_release(header["savedWithVersion"], s.installation["productVersion"]),
          f"Saved with {header['savedWithVersion']}, expected {s.installation['productVersion']}")

    # Without units a new model is in N, m, C.
    session = s.opened(s.call("new_blank_model", installationId=s.id, absModelPath=second), units=("N", "m", "C"))
    # The first model was saved in kip, ft, F.
    switched = s.call("switch_model", sessionId=session, absModelPath=first, mode="ReadOnly", saveChanges=True, units="kN_m_C")
    check(s.opened(switched, units=("kN", "m", "C")) == session, "switch_model did not keep the session ID")
    info = s.call("model_info", sessionId=session)
    check(os.path.samefile(info["modelPath"], first) and info["mode"] == "ReadOnly", f"Switch went wrong: {info}")
    check(switched["units"] == info["units"], f"switch_model named {switched['units']}, model_info {info['units']}")
    s.close(session)

    opened = s.call("open_model", absModelPath=second, mode="ReadWrite")
    session = s.opened(opened, units=("N", "m", "C"))
    info = s.call("model_info", sessionId=session)
    check(info["installationId"] == s.id, f"open_model chose {info['installationId']}, expected {s.id}")
    check(opened["units"] == info["units"], f"open_model named {opened['units']}, model_info {info['units']}")
    s.close(session, saveChanges=False)

    # A model opens in the units asked for, and in N, m, C without them, whatever it was saved in (CSI-032).
    third = s.model("third")
    s.close(s.new_template_model("third"))
    for units, expected, height in (("kN_m_C", ("kN", "m", "C"), 3.5), (None, ("N", "m", "C"), 3.5), ("kip_in_F", ("kip", "inch", "F"), 137.795)):
        opened = s.call("open_model", absModelPath=third, **({"units": units} if units else {}))
        session = s.opened(opened, units=expected)
        info = s.call("model_info", sessionId=session)
        check(opened["units"] == info["units"], f"open_model named {opened['units']}, model_info {info['units']}")
        _, _, rows = s.read_table(session, s.profile["height_table"])
        check(any(near(value, height) for row in rows for value in row.values()), f"No {height} in {s.profile['height_table']} of a model opened in {expected}")
        s.close(session)


def geometry_is_visible_to_tables(s):
    """add_geometry, then find the new beam in a table export without reopening (CSI-001)."""
    session = s.new_template_model("geometry", "geometry_template")
    _, _, assignments = s.read_table(session, s.profile["section_table"])
    check(assignments, "The template model has no frame section assignments")
    section_column = column(assignments, "AnalSect", "SectProp", "Sect")
    section = next(row[section_column] for row in assignments if row[section_column])
    (x1, y1, z1), (x2, y2, z2) = s.profile["new_beam"]
    tsv = s.folder / "beam.tsv"
    tsv.write_text(f"[units]\nm\n[nodes]\n{x1}\t{y1}\t{z1}\t_\t_\n{x2}\t{y2}\t{z2}\t_\t_\n"
                   f"[frames]\n1\t2\tIT-BEAM\t{section}\n", encoding="utf-8")
    resolved = s.call("add_geometry", sessionId=session, absTsvPath=str(tsv))
    check(os.path.exists(resolved), f"No resolved geometry file at {resolved}")
    _, _, frames = s.read_table(session, s.profile["frame_table"])
    check(any("IT-BEAM" in row.values() for row in frames), f"IT-BEAM missing from {s.profile['frame_table']}")
    if s.profile.get("refuses_duplicate_frames"):
        # The same beam again: refused, explained, rolled back, and the session stays usable.
        twin = s.folder / "twin.tsv"
        twin.write_text(tsv.read_text(encoding="utf-8").replace("IT-BEAM", "IT-TWIN"), encoding="utf-8")
        try:
            s.call("add_geometry", sessionId=session, absTsvPath=str(twin))
            raise CheckFailed("A duplicate of IT-BEAM was added")
        except ToolError as error:
            check("'IT-BEAM' already has its ends" in str(error), f"Unclear refusal: {error}")
        state = next(item for item in s.server.tool("list_sessions") if item["sessionId"] == session)
        check(state["integrity"] != "Uncertain", f"Session needs recovery: {state.get('integrityDetail')}")
        _, _, frames = s.read_table(session, s.profile["frame_table"])
        check(not any("IT-TWIN" in row.values() for row in frames), "IT-TWIN exists after the refusal")
    s.close(session, saveChanges=False)


def refused(s, name, **arguments):
    """The error text of a call that must fail."""
    try:
        s.call(name, **arguments)
    except ToolError as error:
        return str(error)
    raise CheckFailed(f"{name} succeeded with {arguments}")


def errors_say_what_to_do(s):
    """Wrong names get a hint."""
    session = s.new_template_model("errors", "geometry_template")
    _, _, assignments = s.read_table(session, s.profile["section_table"])
    section_column = column(assignments, "AnalSect", "SectProp", "Sect")
    section = next(row[section_column] for row in assignments if row[section_column])
    tsv = s.folder / "wrong-section.tsv"
    tsv.write_text(f"[units]\nm\n[nodes]\n0\t0\t9\t_\t_\n6\t0\t9\t_\t_\n[frames]\n1\t2\t_\t{section}x\n", encoding="utf-8")
    text = refused(s, "add_geometry", sessionId=session, absTsvPath=str(tsv))
    check("unknown_section: " in text and "Frame row 1" in text and f"'{section}'" in text, f"No section hint: {text}")
    text = refused(s, "read_database", sessionId=session, absDirectory=str(s.folder), tableKeys=[s.profile["frame_table"] + "s"])
    check("unknown_table: " in text and f"'{s.profile['frame_table']}'" in text, f"No table hint: {text}")
    s.close(session, saveChanges=False)


def rows_in(path, section):
    lines = pathlib.Path(path).read_text(encoding="utf-8").splitlines()
    start = lines.index(f"[{section}]") + 1
    end = next((k for k in range(start, len(lines)) if lines[k].startswith("[")), len(lines))
    return [line.split("\t") for line in lines[start:end]]


def geometry_is_checked_back(s):
    """What CSI does with swapped ends, duplicates and shapes it silently drops; measured directly on 2026-12-23."""
    session = s.new_template_model("readback", "slab_template" if "slab_template" in s.profile else "template")
    _, _, assignments = s.read_table(session, s.profile["section_table"])
    section_column = column(assignments, "AnalSect", "SectProp", "Sect")
    steel = next(row[section_column] for row in assignments if row[section_column])
    slab = s.profile.get("area_section")
    if not slab:
        _, _, areas = s.read_table(session, s.profile["area_table"])
        slab = next(row[column(areas, "Section", "Sect")] for row in areas)
    z = s.profile["new_beam"][0][2]

    def tsv(name, nodes, frames=(), areas=()):
        path = s.folder / f"{name}.tsv"
        blocks = ["[units]\nm", "[nodes]\n" + "\n".join("\t".join(map(str, (*node, *("_",) * (5 - len(node))))) for node in nodes)]
        blocks += ["[frames]\n" + "\n".join("\t".join(row) for row in frames)] if frames else []
        blocks += ["[areas]\n" + "\n".join("\t".join(row) for row in areas)] if areas else []
        path.write_text("\n".join(blocks) + "\n", encoding="utf-8")
        return str(path)

    # A beam toward smaller x and a column from top to bottom: accepted, releases stay at their points.
    first, *notes = s.call("add_geometry", sessionId=session, absTsvPath=tsv(
        "swapped", [(5, 1, z, "HI-X"), (2, 1, z, "LO-X"), (1, 5, z, "TOP"), (1, 5, 0, "BASE")],
        [("1", "2", "IT-BACK", steel, "000011", "000001"), ("3", "4", "IT-DOWN", steel, "000001", "000011")])).splitlines()
    for i, j, name, _, at_i, at_j in rows_in(first, "frames"):
        releases = {i: at_i, j: at_j}
        wanted = {"IT-BACK": {"@HI-X": "000011", "@LO-X": "000001"}, "IT-DOWN": {"@TOP": "000001", "@BASE": "000011"}}[name]
        check(releases == wanted, f"{name} has releases {releases}, requested {wanted}")
    swapped = [note for note in notes if f"2 frame orientations were normalized by {s.product}" in note]
    check(bool(swapped) == bool(s.profile.get("swaps_frame_ends")), f"Unexpected notes: {notes}")

    # Shapes both programs would silently drop are found in the file.
    text = refused(s, "add_geometry", sessionId=session, absTsvPath=tsv(
        "shapes", [(3, 3, z), (3, 3, z), (1, 7, z), (3, 7, z), (5, 7, z), (3, 9, z), (1, 9, z)],
        [("1", "2", "_", steel)], [("_", slab, "3", "4", "5"), ("_", slab, "3", "6", "4", "7")]))
    check("3 problems in the geometry file. Nothing was added." in text, f"Shapes not found: {text}")

    # Good rows among refused ones, with a triangle, whose points ETABS is slow to give up: all bad rows named, nothing added.
    # ETABS moves both ends of IT-NULL onto the story between them and then drops it; SAP2000 drops the flat triangle instead.
    snaps = bool(s.profile.get("swaps_frame_ends"))
    gap = 0.0008 if snaps else 0.1
    nodes = [(2, 1, z), (5, 1, z), (2, 1.0005, z), (3, 3, z + gap), (3, 3, z - gap),
             (1, 7, z), (3, 7, z), (3, 9, z), (1, 9, z), (4, 11, z), (6, 11, z), (6, 13, z), (8, 11.005, z)]
    frames = [("1", "2", "_", steel), ("2", "3", "_", steel), ("4", "5", "IT-NULL", steel), ("6", "8", "IT-GOOD", steel)]
    areas = [("IT-SLAB", slab, "6", "7", "8", "9"), ("_", slab, "8", "7", "6", "9"), ("_", slab, "10", "11", "12"), ("_", slab, "10", "11", "13")]
    text = refused(s, "add_geometry", sessionId=session, absTsvPath=tsv("refused", nodes, frames, areas))
    for row, reason in (("Frame row 1 ", "frame 'IT-BACK' already"), ("Frame row 2 ", "frame 'IT-BACK' already"),
                        ("Area row 2 ", "area row 1 of this file"),
                        ("Frame row 3 ", "its ends are 0 m apart") if snaps else ("Area row 4 ", "almost on one line")):
        line = next((line for line in text.splitlines() if line.startswith(row)), "")
        check("Likely reason: " in line and reason in line, f"{row}not explained: {text}")
    check("Nothing was added. 4 of 21 rows failed." in text, f"Wrong count: {text}")
    state = next(item for item in s.server.tool("list_sessions") if item["sessionId"] == session)
    check(state["integrity"] != "Uncertain", f"Session needs recovery: {state.get('integrityDetail')}")

    # The corrected file can use the same names, also the one CSI returned for a frame it never created.
    fixed, *notes = s.call("add_geometry", sessionId=session, absTsvPath=tsv(
        "fixed", [(3.5, 3, z), (4, 3, z), (1, 7, z), (3, 7, z), (3, 9, z), (1, 9, z), (4, 3, z)],
        [("1", "2", "IT-NULL", steel), ("3", "5", "IT-GOOD", steel)], [("IT-SLAB", slab, "3", "4", "5", "6")])).splitlines()
    check([row[2] for row in rows_in(fixed, "frames")] == ["IT-NULL", "IT-GOOD"], "The names were not free again")
    check(notes == ["2 new points share their location with another point and were not merged."], f"Unexpected notes: {notes}")

    # A new point on top of one that a beam uses: the new beam goes to that one, which matters for supports.
    joined, *notes = s.call("add_geometry", sessionId=session, absTsvPath=tsv(
        "joined", [(5, 1, z, "IT-TWIN-POINT"), (5, 0.5, z, "IT-FAR")], [("1", "2", "IT-JOINED", steel, "000011", "000001")])).splitlines()
    (i, j, _, _, at_i, at_j), = rows_in(joined, "frames")
    check({i: at_i, j: at_j} == {"@HI-X": "000011", "@IT-FAR": "000001"}, f"IT-JOINED: {i} {at_i}, {j} {at_j}")
    check(any("1 frame or area corner was connected by" in note for note in notes), f"Unexpected notes: {notes}")
    s.close(session, saveChanges=False)


def failed_point_advice_works(s):
    """SAP2000 27 reports a failure for points in a hidden 2D model (CSI-013). Follow the advice in the error."""
    session = s.new_template_model("hidden-2d")
    path = s.model("hidden-2d")
    tsv = s.folder / "point.tsv"
    tsv.write_text("[units]\nm\n[nodes]\n1.5\t0\t9\t_\t_\n", encoding="utf-8")
    try:
        s.call("add_geometry", sessionId=session, absTsvPath=str(tsv))
        s.close(session, saveChanges=False)
        return  # This release does not have the defect.
    except ToolError as error:
        check("object_add_failed: " in str(error) and "visible=true" in str(error), f"Unclear failure: {error}")
    s.close(session, saveChanges=False)
    session = s.opened(s.call("open_model", absModelPath=path, installationId=s.id, mode="ReadWrite", visible=True))
    s.call("add_geometry", sessionId=session, absTsvPath=str(tsv))
    s.close(session, saveChanges=False)


def table_edit_round_trip(s):
    """Export for editing, add a load pattern, apply, and read it back."""
    session = s.opened(s.call("new_blank_model", installationId=s.id, absModelPath=s.model("tables"), units="kN_m_C"))
    table = "Load Pattern Definitions"
    directory, path, rows = s.read_table(session, table, mode="ForEditing")
    check(rows, "No load patterns exported")
    name = column(rows, "LoadPat", "Name")
    added = {key: "" for key in rows[0]} | {name: "IT_LIVE", s.profile["pattern_type_field"]: "Live", "SelfWtMult": "0"}
    for key in ("IsAuto",):
        if key in added:
            added[key] = "No"
    with open(path, encoding="utf-8-sig", newline="") as file:
        had_bom = open(path, "rb").read(3) == b"\xef\xbb\xbf"
        header = next(csv.reader(file))
    with open(path, "w", encoding="utf-8-sig" if had_bom else "utf-8", newline="") as file:
        writer = csv.DictWriter(file, fieldnames=header)
        writer.writeheader()
        writer.writerows(rows + [added])
    result = s.call("apply_database", sessionId=session, absDirectory=directory, tableKeys=[table])
    check(result["fatalErrors"] == 0 and result["errors"] == 0, f"Import errors: {result}")
    check(table in result["verifiedTableKeys"] and not result.get("approval"), f"Import not verified: {result}")
    _, _, after = s.read_table(session, table)
    check(any(row[name] == "IT_LIVE" for row in after), "IT_LIVE missing after import")

    # A CSV that leaves a row out deletes it, which has to be asked for.
    directory, path, rows = s.read_table(session, table, mode="ForEditing")
    with open(path, "rb") as file:
        had_bom = file.read(3) == b"\xef\xbb\xbf"
    with open(path, "w", encoding="utf-8-sig" if had_bom else "utf-8", newline="") as file:
        writer = csv.DictWriter(file, fieldnames=list(rows[0]))
        writer.writeheader()
        writer.writerows(row for row in rows if row[name] != "IT_LIVE")
    try:
        s.call("apply_database", sessionId=session, absDirectory=directory, tableKeys=[table])
        raise CheckFailed("A CSV without IT_LIVE was applied without deleteMissingRows")
    except ToolError as error:
        check("IT_LIVE" in str(error) and "deleteMissingRows" in str(error), f"Unclear refusal: {error}")
    _, _, kept = s.read_table(session, table)
    check(any(row[name] == "IT_LIVE" for row in kept), "IT_LIVE was deleted by a refused apply")
    result = s.call("apply_database", sessionId=session, absDirectory=directory, tableKeys=[table], deleteMissingRows=True)
    check(result["fatalErrors"] == 0 and result["errors"] == 0 and table in result["verifiedTableKeys"], f"Delete: {result}")
    _, _, after = s.read_table(session, table)
    check(not any(row[name] == "IT_LIVE" for row in after), "IT_LIVE still there after deleteMissingRows")
    s.close(session, saveChanges=False)


def rows_csi_keeps(s):
    """Delete materials that are still in use: CSI keeps them, and the session stays usable."""
    session = s.new_template_model("kept")
    table = s.profile["material_table"]
    directory, path, rows = s.read_table(session, table, mode="ForEditing")
    check(len(rows) > 1, f"Template has too few materials: {rows}")
    with open(path, "rb") as file:
        had_bom = file.read(3) == b"\xef\xbb\xbf"
    with open(path, "w", encoding="utf-8-sig" if had_bom else "utf-8", newline="") as file:
        writer = csv.DictWriter(file, fieldnames=list(rows[0]))
        writer.writeheader()
        writer.writerows(rows[:1])
    result = s.call("apply_database", sessionId=session, absDirectory=directory, tableKeys=[table], deleteMissingRows=True)
    check(result["fatalErrors"] == 0 and result["errors"] == 0 and not result["unverifiedTableKeys"], f"Apply: {result}")
    differences = result.get("tablesWithDifferences") or []
    check(len(differences) == 1 and differences[0]["tableKey"] == table, f"No differences reported: {result}")
    name = next(iter(rows[0]))
    before = {row[name] for row in rows[1:]}
    kept = set(differences[0]["rowsKeptByCsi"])
    check(kept and kept <= before, f"Kept rows {kept} are not rows from before the apply {before}")
    check(not set(differences[0]["rowsAddedByCsi"]) & before, f"Added rows existed before: {differences[0]}")
    warnings = result.get("csiWarnings") or []
    check(all(any(label in text for text in warnings) for label in kept), f"No warning names {kept}: {warnings}")
    _, _, after = s.read_table(session, table)
    check({row[name] for row in after} == {rows[0][name]} | kept | set(differences[0]["rowsAddedByCsi"]), f"Read-back: {after}")
    check(not result.get("approval") and integrity(s, session) == "Modified", f"Kept rows need no approval: {result}")
    s.close(session, saveChanges=False)


def integrity(s, session):
    return next(i for i in s.server.tool("list_sessions") if i["sessionId"] == session)["integrity"]


WAITS = "The model now waits for the user's approval"
OPTIONS = "Your decision: Do something else / Approve / Close the model without saving"


def user_text(asked):
    """What the user is shown of an approve_changes result: the text between the instructions to the agent and the options."""
    message = asked["message"]
    check(asked["status"] == "open" and message.endswith("\n\n" + OPTIONS), f"No question in {asked}")
    return message[message.index("\n\n") + 2:-len(OPTIONS) - 2]


def approve(s, session, result, note="Kept what the program stored."):
    """Answer as a user would in the chat: this test client shows no forms."""
    message = result.get("approval", {}).get("message", "")
    # The import asks nobody. It says what is open and that approve_changes asks the user.
    check(result.get("approval", {}).get("status") == "open" and message.startswith(WAITS), f"Import result: {result}")
    # An answer before the text was shown to anyone approves nothing.
    asked = s.call("approve_changes", sessionId=session, note=note, userAnswer="Approve")
    text = user_text(asked)
    check(integrity(s, session) == "NeedsApproval", f"Approved without a question: {asked}")
    answer = s.call("approve_changes", sessionId=session, userAnswer="Approve")
    check(answer["status"] == "approved" and integrity(s, session) == "Modified", f"Approval: {answer}")
    return text


def waiting(s, session):
    """Neither saving, closing nor going on works around a model that waits for the user's approval."""
    check(integrity(s, session) == "NeedsApproval", "The model does not wait for approval")
    for tool, arguments in (("close_model", {"saveChanges": True}), ("close_model", {"saveChanges": False}), ("run_analysis", {})):
        try:
            s.call(tool, sessionId=session, **arguments)
            raise CheckFailed(f"{tool} {arguments} ran without approval")
        except ToolError as error:
            check("approval_required" in str(error), f"{tool}: {error}")


def ignored(s, session, result, table, field):
    """CSI kept the old value: reported, not verified, and nothing to approve."""
    cells = [c for t in result.get("editsNotApplied") or [] if t["tableKey"] == table for c in t["cells"]]
    check([c["field"] for c in cells] == [field] and "the old value stays" in cells[0]["note"], f"Ignored edit not reported: {result}")
    check(table in result["unverifiedTableKeys"] and not result.get("mismatches") and not result.get("approval"), f"Ignored edit: {result}")
    check(integrity(s, session) == "Modified", f"An ignored edit made the model wait for approval: {integrity(s, session)}")
    print(f"      ignored edit: {field} {cells[0]['submitted']} -> {cells[0]['readBack']}")


def analysis_and_results(s):
    """Run analysis, check case status, read reactions, refresh, unlock."""
    session = s.new_template_model("analysis")
    run = s.call("run_analysis", sessionId=session)
    check(run["outcome"] == "Completed" and run["solverCompleted"] and run["logFresh"], f"Analysis: {run}")
    errors = [d for d in run["diagnostics"] if d["severity"].lower() in ("error", "fatal")]
    check(not errors, f"Solver errors: {errors}")
    selections = s.call("list_result_selections", sessionId=session)
    dead = next((c for c in selections["cases"] if c.lower() == "dead"), None)
    check(dead, f"No dead load case in {selections['cases']}")
    info = s.call("model_info", sessionId=session)
    check(info["isLocked"], "Model not locked after analysis")
    check(any(c["caseName"] == dead and c["status"] == "Finished" for c in info["cases"]), f"Cases: {info['cases']}")
    _, _, reactions = s.read_table(session, "Joint Reactions", cases=[dead])
    check(reactions, "No joint reactions")
    vertical = column(reactions, s.profile["vertical_reaction"])
    total = sum(float(row[vertical]) for row in reactions)
    check(total > 0, f"Vertical reactions under {dead} sum to {total}, expected an upward total")
    refreshed = s.call("refresh_analysis", sessionId=session)
    check(refreshed["outcome"] == "Completed", f"refresh_analysis: {refreshed}")
    unlocked = s.call("unlock_model", sessionId=session)
    check(unlocked["changed"] and not unlocked["isLocked"], f"unlock_model: {unlocked}")
    s.close(session, saveChanges=False)


def edit_table(s, session, table, edit, **arguments):
    """Export, change the rows with edit(rows), apply, and return the result."""
    directory, path, rows = s.read_table(session, table, mode="ForEditing")
    with open(path, encoding="utf-8-sig", newline="") as file:
        header = next(csv.reader(file))
    rows = edit(rows) or rows
    with open(path, "w", encoding="utf-8", newline="") as file:
        writer = csv.DictWriter(file, fieldnames=header, restval="")
        writer.writeheader()
        writer.writerows(rows)
    return s.call("apply_database", sessionId=session, absDirectory=directory, tableKeys=[table], **arguments)


def ordinary_edits_verify(s):
    """Edits typed the way people type them verify, although CSI stores and completes them its own way."""
    session = s.new_template_model("edits")
    s.call("set_present_units", sessionId=session, units="kip_in_F")
    etabs = s.product == "ETABS"

    def verified(label, table, edit, **arguments):
        result = edit_table(s, session, table, edit, **arguments)
        # SAP2000 may add its default materials along the way; the submitted rows still have to be right.
        if result["unverifiedTableKeys"] or result.get("mismatches") or etabs and table not in result["verifiedTableKeys"]:
            log = pathlib.Path(result["importLogPath"]).read_text(encoding="utf-8", errors="replace")
            raise CheckFailed(f"{label}: {integrity(s, session)}, {result.get('mismatches')}, errors {result['errors']}: {log[-1500:]}")
        flagged = [f"{f['field']} ({f['note']}, {f['cellCount']}): {'; '.join(f['examples'])}" for t in result.get("knownChanges") or [] for f in t["fields"]]
        print(f"      {label}: flagged {flagged or 'nothing'}")
        check(not result.get("approval") and integrity(s, session) == "Modified", f"{label} needs approval: {result.get('approval')}")
        return result

    materials = "Material Properties - Basic Mechanical Properties" if etabs else "Material Properties 02 - Basic Mechanical Properties"
    verified("unedited materials", materials, lambda rows: None)
    # Both programs list materials by name, whatever order they were submitted in.
    result = verified("materials in reverse order", materials, lambda rows: rows[::-1])
    check("the list came back in another order" in pathlib.Path(result["importLogPath"]).read_text(encoding="utf-8", errors="replace"), "Order not in the log")
    # Both programs store the mass with other digits from the eighth on, and "snow" as "Snow".
    verified("typed unit mass", materials, lambda rows: rows[0].update(UnitMass="2.2483325E-07"))
    result = verified("lower-case load type", "Load Pattern Definitions", lambda rows: rows + [
        {next(iter(rows[0])): "IT_SNOW", s.profile["pattern_type_field"]: "snow", "SelfWtMult": "0"}])
    check("other capitalization" in pathlib.Path(result["importLogPath"]).read_text(encoding="utf-8", errors="replace"), "Snow not in the log")
    verified("elastic modulus", materials, lambda rows: rows[0].update(E1="5000"))
    result = verified("unit weight", materials, lambda rows: rows[0].update(UnitWeight="0.0001"))
    # ETABS derives the mass from the weight; SAP2000 keeps the two apart.
    listed = [f["field"] for t in result.get("knownChanges") or [] for f in t["fields"]]
    check(not etabs or "UnitMass" in listed, f"New mass not listed: {result}")

    groups, members = ("Group Definitions", "Group Assignments") if etabs else ("Groups 1 - Definitions", "Groups 2 - Assignments")
    verified("groups with a name only", groups, lambda rows: rows + [{"GroupName" if "GroupName" in rows[0] else next(iter(rows[0])): g} for g in ("G1", "G2")])
    if etabs:
        beams = [row["UniqueName"] for row in s.read_table(session, s.profile["frame_table"], mode="ForEditing")[2]][:2]
        verified("group members", members, lambda rows: rows + [{"GroupName": g, "ObjectType": "Line", "UniqueName": b} for g in ("G2", "G1") for b in reversed(beams)])
        loads = "Frame Loads Assignments - Distributed"
        verified("frame loads", loads, lambda rows: rows + [
            {"UniqueName": b, "LoadPattern": p, "LoadType": "Force", "Dir": "Gravity", "DistType": "Relative", "RelDistA": "0", "RelDistB": "1",
             "ForceA": "0.1", "ForceB": "0.1"} for b in reversed(beams) for p in ("Live", "Dead")])
        verified("one frame load", loads, lambda rows: rows[0].update(ForceA="0.25"))
        verified("concrete section", "Frame Section Property Definitions - Concrete Rectangular",
                 lambda rows: rows + [{"Name": "C12x24", "Material": "4000Psi", "t3": "24", "t2": "12", "AMod": "0.70", "I3Mod": "0.350"}])
        verified("load combination", "Load Combination Definitions", lambda rows: rows + [
            {"Name": "U2", "Type": "Linear Add", "IsAuto": "No", "LoadName": "Dead", "SF": "1.20"}, {"Name": "U2", "LoadName": "Live", "SF": "1.60"},
            {"Name": "A1", "Type": "Envelope", "IsAuto": "No", "LoadName": "U2", "SF": "1"}, {"Name": "A1", "LoadName": "Dead", "SF": "1"}])
        # ETABS shows the damping once per function.
        result = verified("spectrum with damping on every row", "Functions - Response Spectrum - User Defined", lambda rows: rows + [
            {"Name": "IT-RS", "Period": f"{i}", "Value": f"{1 / (i + 1):.3f}", "DampRatio": "0.05"} for i in range(4)])
        check(any(f["field"] == "DampRatio" and "once" in f["note"] and f["cellCount"] == 3 for t in result["knownChanges"] for f in t["fields"]), f"Damping: {result}")
        verified("auto select list", "Frame Section Property Definitions - Auto Select List", lambda rows: rows + [
            {"Name": "AS1", "DesignType": "Steel", "FromFile": "No", "StartSect": "Median", "IncludedSec": "W10X100"}, {"Name": "AS1", "IncludedSec": "W12X26"}])
        verified("steel sections", "Frame Section Property Definitions - Steel I/Wide Flange", lambda rows: None)
        # A new row that takes the place of a table's only row gets its GUID from ETABS, like any other new row.
        piers = "Pier Label Definitions"
        only = s.read_table(session, piers, mode="ForEditing")[2]
        check(len(only) == 1 and only[0]["GUID"], f"Expected one pier label with a GUID: {only}")
        result = verified("new row in place of the only one", piers, lambda rows: [{"Name": "CORE", "Color": "Blue"}], deleteMissingRows=True)
        check(piers in result["verifiedTableKeys"], f"Not verified: {result}")
        # GUIDs are the program's internal IDs: written to the import log, never reported, and nobody has to keep them.
        check("GUID" not in json.dumps(result.get("knownChanges") or []), f"GUID reported: {result}")
        check("internal ID" in pathlib.Path(result["importLogPath"]).read_text(encoding="utf-8", errors="replace"), "GUID not in the log")
        result = verified("same name without its GUID", piers, lambda rows: rows[0].update(GUID="", Color="Red"))
        check(piers in result["verifiedTableKeys"], f"Not verified: {result}")
        verified("same name with a GUID of its own", piers, lambda rows: rows[0].update(GUID="0f8fad5b-d9cb-469f-a165-70867728950e"))
        # ETABS 23 ignores a steel code name it does not know and reports no error: the old code stays.
        control = "Program Control"
        result = edit_table(s, session, control, lambda rows: rows[0].update(StlFrmCode="EN 1993-1-1-2005"))
        ignored(s, session, result, control, "StlFrmCode")
        # Another name it knows, but stores under its own. That is a value nobody submitted, so the model waits for approval.
        result = edit_table(s, session, control, lambda rows: rows[0].update(StlFrmCode="Eurocode 3-2005"))
        cells = [c for t in result.get("mismatches") or [] for c in t["cells"]]
        check([c["field"] for c in cells] == ["StlFrmCode"] and "it stored another one" in cells[0]["note"], f"Other code name not flagged: {result}")
        check(result["approval"]["status"] == "open" and result["approval"]["message"].startswith(WAITS), f"Import result: {result}")
        waiting(s, session)
        # The assistant corrects its own slip with the name ETABS uses. Nobody has to be asked.
        stored = cells[0]["readBack"]
        result = edit_table(s, session, control, lambda rows: rows[0].update(StlFrmCode=stored))
        check(integrity(s, session) == "NeedsApproval" and result.get("approval"), f"Importing the stored value again settled it: {result}")
        other = "AISC 360-16" if stored != "AISC 360-16" else "AISC 360-10"
        result = edit_table(s, session, control, lambda rows: rows[0].update(StlFrmCode=other))
        check(control in result["verifiedTableKeys"] and not result.get("approval") and integrity(s, session) == "Modified", f"Correction: {result}")
    else:
        verified("concrete section", "Frame Section Properties 01 - General",
                 lambda rows: rows + [{"SectionName": "R12x24", "Material": "4000Psi", "Shape": "Rectangular", "t3": "24", "t2": "12"}])
        # SAP2000 27.1 defect: it keeps its own expected concrete strength and reports no error. That must never verify.
        result = edit_table(s, session, "Material Properties 03b - Concrete Data", lambda rows: rows[0].update(eFc="5.5"))
        cells = [c for t in result.get("mismatches") or [] for c in t["cells"]]
        check([c["field"] for c in cells] == ["eFc"] and "it stored another one" in cells[0]["note"], f"Replaced strength not flagged: {result}")
        waiting(s, session)
        approve(s, session, result)
        # From then on it ignores the edit: its value stays. Nothing in the model changed, so nothing is asked.
        concrete = "Material Properties 03b - Concrete Data"
        ignored(s, session, edit_table(s, session, concrete, lambda rows: rows[0].update(eFc="6.5")), concrete, "eFc")
    s.close(session, saveChanges=False)


def approval_by_the_user(s):
    """A value the program did not accept waits for the user: tables stay open, and only the user approves or closes the model."""
    etabs = s.product == "ETABS"
    # SAP2000 stores "true" in a Yes/No field as No. Its eFc defect is no use here: it takes the value in a model just opened.
    table, field, value = ("Program Control", "StlFrmCode", "Eurocode 3-2005") if etabs else ("Groups 1 - Definitions", "Selection", "true")
    model = s.model("approval")

    def set_value(rows):
        if etabs:
            rows[0].update({field: value})
            return rows
        return rows + [{"GroupName": "IT_G", field: value}]

    def changed_by_the_program(session):
        result = edit_table(s, session, table, set_value)
        cells = [c for t in result.get("mismatches") or [] for c in t["cells"]]
        check([c["field"] for c in cells] == [field] and result["approval"]["message"].startswith(WAITS), f"Not flagged: {result}")
        waiting(s, session)
        return result

    session = s.new_template_model("approval")
    s.call("set_present_units", sessionId=session, units="kip_in_F")
    s.close(session)
    saved = (os.path.getsize(model), os.path.getmtime(model))
    session = s.opened(s.call("open_model", absModelPath=model, mode="ReadWrite", units="kip_in_F"))
    changed_by_the_program(session)
    # Another table is edited while the approval is open: nothing is refused, and the model keeps waiting.
    patterns = "Load Pattern Definitions"
    result = edit_table(s, session, patterns, lambda rows: rows + [{next(iter(rows[0])): "IT_WAIT", s.profile["pattern_type_field"]: "Snow", "SelfWtMult": "0"}])
    check(patterns in result["verifiedTableKeys"] and result["approval"]["status"] == "open", f"Edit of another table: {result}")
    waiting(s, session)
    # The agent has to say what it did. The text then names the value three times, the note and the other table.
    try:
        s.call("approve_changes", sessionId=session)
        raise CheckFailed("approve_changes asked without a note")
    except ToolError as error:
        check("invalid_input" in str(error), f"approve_changes without a note: {error}")
    asked = s.call("approve_changes", sessionId=session, note="Kept what the program stored.")
    text = user_text(asked)
    print("      " + text.replace("\n", "\n      "))
    lines = text.split("\n")
    check(lines[0] == f"{s.product} did not accept a value the AI assistant set. Verify what the AI assistant did to fix it.", f"First line: {lines[0]}")
    check(lines[1].startswith(f'"{table}", ') and f', "{field}"' in lines[1] and lines[1].endswith(f" (AI assistant-->{s.product}-->current)"), f"Value line: {lines[1]}")
    values = lines[1].rsplit(" (", 1)[0].rsplit(": ", 1)[1].split(" --> ")
    check(len(values) == 3 and values[0] == value and values[1] == values[2] != value, f"Values: {values}")
    check(lines[2:] == ["The AI assistant's note: Kept what the program stored.", "Also changed since then:", f'* "{patterns}" (1 row)'], f"Rest of the text: {lines[2:]}")
    check("CSI" not in text and "hold" not in text.lower(), f"The server's own words in the user's text: {text}")
    check(integrity(s, session) == "NeedsApproval", "Asking approved it")
    # The user closes the model without saving: the server does it at once, and the file is as it was saved.
    closed = s.call("approve_changes", sessionId=session, userAnswer="Close")
    s.sessions.discard(session)
    check(closed["status"] == "closed", f"Close by the user: {closed}")
    check(session not in [i["sessionId"] for i in s.server.tool("list_sessions")], "The session is still listed")
    check((os.path.getsize(model), os.path.getmtime(model)) == saved, "The model file changed although nothing was saved")

    # Again, and this time the user approves: the model is saved with what the program stored.
    session = s.opened(s.call("open_model", absModelPath=model, mode="ReadWrite", units="kip_in_F"))
    _, _, rows = s.read_table(session, patterns)
    check(not any("IT_WAIT" in row.values() for row in rows), "The unsaved load pattern is in the reopened model")
    approve(s, session, changed_by_the_program(session))
    s.close(session)
    check(os.path.getmtime(model) > saved[1], "The approved model was not saved")


def wrong_values_are_explained(s):
    """Values CSI does not know: its message is placed in the submitted row and comes with its own description of the field.

    Measured on ETABS 23.3.2 and SAP2000 27.1.0. The return code is 0 every time, and nothing is corrected."""
    session = s.new_template_model("wrong-values", "geometry_template")
    etabs = s.product == "ETABS"

    def described(result, table, field, *words):
        texts = [d["description"] for d in result.get("fieldDescriptions") or [] if (d["tableKey"], d["field"]) == (table, field)]
        check(len(texts) == 1 and all(word.lower() in texts[0].lower() for word in words),
              f"{table}.{field} is not described with {words}: {result.get('fieldDescriptions')}")

    def placed(result, key, *parts):
        check(sum(all(part in line for part in parts) for line in result.get(key) or []) == 1, f"No {key} line with {parts}: {result.get(key)}")

    def changed(result):
        return [(c["row"], c["field"], c["submitted"], c["readBack"]) for t in result.get("mismatches") or [] for c in t["cells"]]

    def taken(label, result):
        check(result["errors"] == 0 and not result["unverifiedTableKeys"] and not result.get("mismatches") and not result.get("approval"), f"{label}: {result}")

    def skipped(label, result, table, row, field, wrong, right):
        check(result["returnCode"] == 0 and result["errors"] == 1 and result.get("rowsNotAdded") == [{"tableKey": table, "rows": [row]}]
              and not result.get("mismatches") and not result["unverifiedTableKeys"], f"{label}: {result}")
        placed(result, "csiErrors", f"{table}, {row}, {field} '{wrong}'", "record skipped")
        described(result, table, field, right)
        # The model is as before for that row: nothing to approve, and work goes on.
        check(not result.get("approval") and integrity(s, session) == "Modified", f"{label} needs approval: {result}")

    # CSI documents the values of many fields. The two programs name an earthquake differently.
    patterns, kind, name = "Load Pattern Definitions", s.profile["pattern_type_field"], "Name" if etabs else "LoadPat"
    quake = "Seismic" if etabs else "Quake"
    fields = {f["fieldKey"]: f.get("description") or "" for f in s.call("get_table_fields", installationId=s.id, tableKey=patterns, sessionId=session)}
    check("Snow" in fields[kind] and quake in fields[kind], f"The load pattern types are not described: {fields[kind]!r}")

    def pattern(label, value):
        return {name: label, kind: value, "SelfWtMult": "0"} | ({"IsAuto": "No"} if etabs else {})

    taken(quake, edit_table(s, session, patterns, lambda rows: rows + [pattern("IT_A", "Live"), pattern("IT_Q", quake)]))

    # An existing pattern gets a type CSI does not know. ETABS deletes the pattern; SAP2000 makes it Dead.
    result = edit_table(s, session, patterns, lambda rows: next(row for row in rows if row[name] == "IT_A").update({kind: "Earthquake"}))
    check(result["returnCode"] == 0 and result["fatalErrors"] == 0, f"Unknown pattern type: {result}")
    placed(result, "csiErrors" if etabs else "csiWarnings", "(IT_A)", f"{kind} 'Earthquake'", "not recognized")
    described(result, patterns, kind, quake, "Snow")
    if etabs:
        check(result["errors"] == 1 and result["mismatches"][0].get("missingRows") == ["IT_A"], f"Deleted pattern: {result}")
    else:
        check(changed(result) == [("IT_A", kind, "Earthquake", "Dead")], f"Default pattern type: {result}")
    check("reported: row" in result["approval"]["message"] and "not recognized" in result["approval"]["message"], f"Question without CSI's message: {result['approval']}")
    approve(s, session, result)

    # A Yes/No field takes Yes and No. Both programs store No for true and say nothing. ETABS does not name the two values here.
    groups, group, flag = ("Group Definitions", "Name", "Steel") if etabs else ("Groups 1 - Definitions", "GroupName", "Selection")
    result = edit_table(s, session, groups, lambda rows: rows + [{group: "IT_G", flag: "true"}])
    check(changed(result) == [("IT_G", flag, "true", "No")] and not result.get("csiErrors"), f"true in a Yes/No field: {result}")
    described(result, groups, flag, *(() if etabs else ("Yes", "No")))
    approve(s, session, result)

    # A new row with an unknown value is skipped, and the rows around it are added. CSI counts its records as submitted.
    members, right, wrong, label = ("Group Assignments", "Line", "Frame", "UniqueName") if etabs else ("Groups 2 - Assignments", "Frame", "Beam", "ObjectLabel")
    frames = s.read_table(session, s.profile["frame_table"], mode="ForEditing")[2]
    names = [row[column(frames, "UniqueName", "Frame")] for row in frames][:3]
    before = []

    def add(types):
        def edit(rows):
            before[:] = rows
            return rows + [{"GroupName": "IT_G", "ObjectType": kind_, label: n} for kind_, n in zip(types, names)]
        return edit

    result = edit_table(s, session, members, add((right, wrong, right)))
    skipped("group member", result, members, f"row {len(before) + 2} (IT_G)", "ObjectType", wrong, right)
    after = s.read_table(session, members, mode="ForEditing")[2]
    check(sorted(row[label] for row in after if row["GroupName"] == "IT_G") == sorted([names[0], names[2]]), f"Members of IT_G: {after}")
    # With the word from the description the row goes in.
    names = names[1:2]
    taken(right, edit_table(s, session, members, add((right,))))

    if etabs:
        # A design combination is of the type "Steel Frame", not "Steel".
        design = "Steel Design Load Combination Data"
        taken("combination", edit_table(s, session, s.profile["combo_table"], lambda rows: rows + [
            {"Name": "IT-C", "Type": "Linear Add", "IsAuto": "No", "LoadName": "Dead", "SF": "1"}]))

        def combo(design_type):
            def edit(rows):
                before[:] = rows
                return rows + [{"DesignType": design_type, "ComboType": "Strength", "ComboName": "IT-C"}]
            return edit

        result = edit_table(s, session, design, combo("Steel"))
        skipped("design combination", result, design, f"row {len(before) + 1} (Steel)", "DesignType", "Steel", "Steel Frame")
        taken("Steel Frame", edit_table(s, session, design, combo("Steel Frame")))
    else:
        # SAP2000 27.1 reports "record skipped" for a frame section with an unknown shape and still adds a section of
        # that name: its default, Rectangular 0.5 m by 0.3 m, whatever was submitted. The model is read back, so
        # these are changed values for the user to judge and not a skipped row.
        sections = "Frame Section Properties 01 - General"
        result = edit_table(s, session, sections, lambda rows: rows + [
            {"SectionName": "IT_S", "Material": rows[0]["Material"], "Shape": "Nonsense", "t3": "0.7", "t2": "0.4"}])
        placed(result, "csiErrors", "(IT_S)", "Shape 'Nonsense'", "record skipped")
        check(changed(result) == [("IT_S", "Shape", "Nonsense", "Rectangular"), ("IT_S", "t3", "0.7", "0.5"), ("IT_S", "t2", "0.4", "0.3")]
              and not result.get("rowsNotAdded"), f"Unknown shape: {result}")
        described(result, sections, "Shape", "Rectangular")
        approve(s, session, result)
    s.close(session, saveChanges=False)


def append_row(path, values):
    """Add one row to an exported CSV, keeping its header and byte-order mark."""
    with open(path, "rb") as file:
        had_bom = file.read(3) == b"\xef\xbb\xbf"
    with open(path, encoding="utf-8-sig", newline="") as file:
        rows = list(csv.reader(file))
    header = rows[0]
    unknown = set(values) - set(header)
    check(not unknown, f"No columns {sorted(unknown)} in {header}")
    rows.append([values.get(key, "") for key in header])
    with open(path, "w", encoding="utf-8-sig" if had_bom else "utf-8", newline="") as file:
        csv.writer(file).writerows(rows)


def empty_tables(s):
    """Fill an empty table, empty it again, and learn why result tables have no rows."""
    session = s.new_template_model("empty", "geometry_template")
    table = s.profile["load_table"]
    reactions, cuts = "Joint Reactions", "Section Cut Forces - Analysis"

    def show(*tables, **arguments):
        directory = tempfile.mkdtemp(dir=s.folder, prefix="export-")
        exports = s.call("read_database", sessionId=session, absDirectory=directory, tableKeys=list(tables), **arguments)
        return {e["tableKey"]: (e["rowCount"], e.get("emptyReason") or "") for e in exports}

    def state():
        return next(i for i in s.server.tool("list_sessions") if i["sessionId"] == session)["integrity"]

    supports = "Joint Restraint Assignments" if s.product == "SAP2000" else "Joint Assignments - Restraints"
    shown = show(reactions, cuts, table, supports)
    check(all(shown[k][0] == 0 and shown[k][1].startswith("Not analyzed") for k in (reactions, cuts)), f"Before analysis: {shown}")
    check(shown[table][0] == 0 and "no data of this kind" in shown[table][1], f"Empty loads: {shown}")
    check(shown[supports][0] > 0 and not shown[supports][1], f"Filled table: {shown}")

    _, _, joints = s.read_table(session, supports)
    joint = joints[0][column(joints, "UniqueName", "Joint")]
    dead = next(c for c in s.call("list_result_selections", sessionId=session)["cases"] if c.lower() == "dead")
    directory, path, rows = s.read_table(session, table, mode="ForEditing")
    check(rows == [], f"Loads in a new model: {rows}")
    append_row(path, {k: joint if v is None else v or dead for k, v in s.profile["load_row"].items()})
    result = s.call("apply_database", sessionId=session, absDirectory=directory, tableKeys=[table])
    check(result["errors"] == 0 and result["verifiedTableKeys"] == [table], f"Load not verified: {result}")
    check(state() == "Modified", f"Session is {state()} after adding a load")
    directory, path, rows = s.read_table(session, table, mode="ForEditing")
    force = s.profile["vertical_reaction"]
    check(len(rows) == 1 and float(rows[0][force]) == -10, f"Load read back: {rows}")

    with open(path, "rb") as file:
        header = file.readline()
    pathlib.Path(path).write_bytes(header)
    result = s.call("apply_database", sessionId=session, absDirectory=directory, tableKeys=[table], deleteMissingRows=True)
    check(result["errors"] == 0 and result["verifiedTableKeys"] == [table], f"Deletion not verified: {result}")
    check(state() == "Modified" and show(table)[table][0] == 0, "The load is still there")

    run = s.call("run_analysis", sessionId=session, cases=[dead])
    check(run["outcome"].startswith("Completed"), f"Analysis: {run}")
    shown = show(reactions, cuts)
    # SAP2000 selects no case for display after an analysis; ETABS 23 selects the finished ones.
    if s.product == "SAP2000":
        check(shown[reactions][0] == 0 and "selected for display" in shown[reactions][1] and dead in shown[reactions][1], f"No case selected: {shown}")
    else:
        check(shown[reactions][0] > 0 and not shown[reactions][1], f"Reactions: {shown}")
    check(shown[cuts][0] == 0 and shown[cuts][1].startswith("Analyzed") and "modal" in shown[cuts][1].lower(), f"No section cuts: {shown}")
    shown = show(reactions, cuts, cases=[dead])
    check(shown[reactions][0] > 0 and shown[cuts][0] == 0 and shown[cuts][1].startswith("Analyzed"), f"With {dead}: {shown}")
    s.close(session, saveChanges=False)


def first_joint_in_an_empty_table(s):
    """SAP2000 27 gives the joint table another header once it has rows; that must not look like a change."""
    session = s.opened(s.call("new_blank_model", installationId=s.id, absModelPath=s.model("joint"), units="kN_m_C"))
    table = "Joint Coordinates"
    directory, path, rows = s.read_table(session, table, mode="ForEditing")
    check(rows == [], f"Joints in a blank model: {rows}")
    append_row(path, {"Joint": "1", "CoordSys": "GLOBAL", "CoordType": "Cartesian", "XorR": "1", "Y": "2", "Z": "3", "SpecialJt": "Yes"})
    result = s.call("apply_database", sessionId=session, absDirectory=directory, tableKeys=[table])
    check(result["errors"] == 0 and result["verifiedTableKeys"] == [table], f"Joint not verified: {result}")

    directory, path, rows = s.read_table(session, table, mode="ForEditing")
    check(len(rows) == 1, f"Joints after adding one: {rows}")
    with open(path, encoding="utf-8-sig", newline="") as file:
        header = file.readline()
    with open(path, "w", encoding="utf-8", newline="") as file:
        file.write(header)
    result = s.call("apply_database", sessionId=session, absDirectory=directory, tableKeys=[table], deleteMissingRows=True)
    check(result["errors"] == 0 and result["verifiedTableKeys"] == [table], f"Deleting the last joint not verified: {result}")
    _, _, rows = s.read_table(session, table, mode="ForEditing")
    check(rows == [], f"Joints after deleting the last one: {rows}")
    s.close(session, saveChanges=False)


def run_chosen_cases(s):
    """Run one case only, check the others did not run and the model's run flags came back."""
    session = s.new_template_model("cases")
    before = {c["caseName"]: c["run"] for c in s.call("model_info", sessionId=session)["cases"]}
    check(len(before) > 1 and all(isinstance(flag, bool) for flag in before.values()), f"Run flags: {before}")
    dead = next((name for name in before if name.lower() == "dead"), None)
    check(dead, f"No dead load case in {list(before)}")
    run = s.call("run_analysis", sessionId=session, cases=[dead.lower()[:2] + "*"])
    check(run["outcome"].startswith("Completed") and run["requestedCases"] == [dead], f"Analysis: {run}")
    status = {c["caseName"]: c["status"] for c in run["cases"]}
    check(status[dead] == "Finished", f"{dead} did not finish: {status}")
    others = [name for name in before if name != dead and before[name] and not name.startswith("~")]
    check(others and all(status[name] != "Finished" for name in others), f"Cases that should not have run: {status}")
    # ETABS adds internal cases such as ~LLRF when it analyses; compare the ones that existed before.
    after = {c["caseName"]: c["run"] for c in run["cases"] if c["caseName"] in before}
    check(after == before, f"Run flags changed from {before}: {run['cases']}")
    _, _, reactions = s.read_table(session, "Joint Reactions", cases=[dead.upper()])
    check(reactions, "No joint reactions")
    try:
        s.read_table(session, "Joint Reactions", cases=[others[0]])
        raise CheckFailed(f"Exporting {others[0]}, which did not run, gave no error")
    except ToolError as error:
        check("run_analysis" in str(error), f"Unclear error for a case without results: {error}")
    # Without cases the model's own flags apply again, and the earlier results stay.
    run = s.call("run_analysis", sessionId=session)
    check(run["outcome"].startswith("Completed"), f"Second analysis: {run}")
    check(all(c["status"] == "Finished" for c in run["cases"] if before.get(c["caseName"])), f"Cases: {run['cases']}")
    s.close(session, saveChanges=False)


def results_by_case_and_combination(s):
    """Export results by case, by combination and by both. ETABS only:
    the combination row of this test is written for ETABS."""
    session = s.new_template_model("selection")
    selections = s.call("list_result_selections", sessionId=session)
    dead = next((c for c in selections["cases"] if c.lower() == "dead"), None)
    check(dead, f"No dead load case in {selections['cases']}")
    table = s.profile["combo_table"]
    directory, path, _ = s.read_table(session, table, mode="ForEditing")
    append_row(path, {key: dead if value is None else value for key, value in s.profile["combo_row"].items()})
    result = s.call("apply_database", sessionId=session, absDirectory=directory, tableKeys=[table])
    check(result["fatalErrors"] == 0 and result["errors"] == 0, f"Import errors: {result}")
    check(not result.get("approval"), f"Ordinary edit needs approval: {result}")
    selections = s.call("list_result_selections", sessionId=session)
    check("IT-COMBO" in selections["combos"], f"IT-COMBO missing from {selections['combos']}")
    run = s.call("run_analysis", sessionId=session)
    check(run["outcome"].startswith("Completed"), f"Analysis: {run}")

    def output_cases(**arguments):
        _, _, rows = s.read_table(session, "Joint Reactions", **arguments)
        check(rows, f"No joint reactions for {arguments}")
        return {row[column(rows, "OutputCase")] for row in rows}

    check(output_cases(cases=[dead]) == {dead}, "cases alone returned other output cases")
    check(output_cases(combos=["it-*"]) == {"IT-COMBO"}, "combination wildcard mismatch")
    check(output_cases(combos=["IT-COMBO"]) == {"IT-COMBO"}, "combos alone returned other output cases")
    check(output_cases(cases=[dead], combos=["IT-COMBO"]) == {dead, "IT-COMBO"}, "cases with combos mismatch")
    # The export must leave the model's own display selection as it found it, so repeat once.
    check(output_cases(cases=[dead], combos=[]) == {dead}, "second cases-only export mismatch")
    s.close(session, saveChanges=False)


def etabs_stories(s):
    """Replace the story layout and read it back."""
    session = s.opened(s.call("new_blank_model", installationId=s.id, absModelPath=s.model("stories"), units="kN_m_C"))
    layout = s.call("set_story_definitions", sessionId=session, baseElevation=0,
                    stories=[{"name": "IT-L1", "height": 4}, {"name": "IT-L2", "height": 3}])
    levels = {level["name"]: level for level in layout["stories"]}
    check(abs(levels["IT-L1"]["elevation"] - 4) < 1e-6 and abs(levels["IT-L2"]["elevation"] - 7) < 1e-6,
          f"Story elevations: {layout}")
    info = s.call("model_info", sessionId=session)
    check({"IT-L1", "IT-L2"} <= set(info["storyNames"] or []), f"Story names: {info['storyNames']}")
    s.close(session, saveChanges=False)


SCENARIOS = [
    ("lifecycle", lifecycle, {"SAP2000", "ETABS"}),
    ("geometry-tables", geometry_is_visible_to_tables, {"SAP2000", "ETABS"}),
    ("clear-errors", errors_say_what_to_do, {"SAP2000", "ETABS"}),
    ("geometry-readback", geometry_is_checked_back, {"SAP2000", "ETABS"}),
    ("failed-point", failed_point_advice_works, {"SAP2000"}),
    ("table-edit", table_edit_round_trip, {"SAP2000", "ETABS"}),
    ("empty-tables", empty_tables, {"SAP2000", "ETABS"}),
    ("first-joint", first_joint_in_an_empty_table, {"SAP2000"}),
    ("kept-rows", rows_csi_keeps, {"SAP2000", "ETABS"}),
    ("ordinary-edits", ordinary_edits_verify, {"SAP2000", "ETABS"}),
    ("approval", approval_by_the_user, {"SAP2000", "ETABS"}),
    ("wrong-values", wrong_values_are_explained, {"SAP2000", "ETABS"}),
    ("analysis", analysis_and_results, {"SAP2000", "ETABS"}),
    ("case-selection", run_chosen_cases, {"SAP2000", "ETABS"}),
    ("result-selection", results_by_case_and_combination, {"ETABS"}),
    ("etabs-stories", etabs_stories, {"ETABS"}),
]


# ---------------------------------------------------------------------------- runner

def csi_processes(products=None):
    output = subprocess.run(["tasklist", "/FO", "CSV", "/NH"], capture_output=True, text=True, check=True).stdout
    return {int(row[1]): row[0] for row in csv.reader(output.splitlines()) if row and row[0].lower() in CSI_IMAGES
            and (products is None or row[0].lower().removesuffix(".exe") in products)}


def wait_for_exit(before, products, seconds=90):
    deadline = time.monotonic() + seconds
    while True:
        leftover = {pid: name for pid, name in csi_processes(products).items() if pid not in before}
        if not leftover or time.monotonic() > deadline:
            return leftover
        time.sleep(2)


def choose(installations, only):
    if only:
        chosen = [i for i in installations if i["installationId"] in only]
        missing = set(only) - {i["installationId"] for i in chosen}
        if missing:
            sys.exit(f"Not installed: {', '.join(sorted(missing))}")
        return chosen
    newest = {}
    for installation in installations:
        if installation["product"] in PROFILES:
            key = installation["product"]
            version = tuple(int(p) for p in (installation["productVersion"] or "0").split("."))
            if key not in newest or version > newest[key][0]:
                newest[key] = (version, installation)
    return [entry[1] for entry in newest.values()]


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("executable", type=pathlib.Path)
    parser.add_argument("--only", help="Comma-separated installation IDs (default: newest ETABS and SAP2000)")
    parser.add_argument("--scenario", help="Comma-separated scenario names (default: all)")
    parser.add_argument("--skip", default="", help="Comma-separated scenario or installation:scenario entries to skip, "
                                                    "e.g. for known issues: sap2000-27:geometry-tables")
    parser.add_argument("--keep", action="store_true", help="Keep the test models even when everything passes")
    args = parser.parse_args()
    exe = args.executable.resolve()
    check(exe.exists(), f"{exe} not found")

    folder = pathlib.Path(tempfile.mkdtemp(prefix="structural-mcp-csi-live-"))
    log_path = folder / "server.log"
    wanted = set(args.scenario.split(",")) if args.scenario else None
    skipped = {entry.strip() for entry in args.skip.split(",") if entry.strip()}
    results = []
    probe = Server(exe, log_path)
    installations = choose(probe.tool("list_installations"), set(args.only.split(",")) if args.only else None)
    probe.close()

    # Existing CSI processes are never touched; they only must not be a product under test.
    running = csi_processes()
    products = {i["product"].lower() for i in installations}
    blocking = {pid: name for pid, name in running.items() if name.lower().removesuffix(".exe") in products}
    if blocking:
        shutil.rmtree(folder, ignore_errors=True)
        sys.exit("Close these CSI programs first (a licence may allow only one instance): "
                 + ", ".join(f"{name} (PID {pid})" for pid, name in blocking.items()))
    print(f"Server {probe.version}; testing {', '.join(i['installationId'] for i in installations)}; models in {folder}")

    for installation in installations:
        server = Server(exe, log_path)
        try:
            for name, scenario, products in SCENARIOS:
                if installation["product"] not in products or (wanted and name not in wanted):
                    continue
                if name in skipped or f"{installation['installationId']}:{name}" in skipped:
                    print(f"  SKIP  {installation['installationId']:<12} {name}")
                    continue
                state = Scenario(server, installation, folder, name)
                started = time.monotonic()
                try:
                    scenario(state)
                    outcome, detail = "PASS", ""
                except (CheckFailed, ToolError, TimeoutError) as error:
                    outcome, detail = "FAIL", str(error)
                except Exception:
                    outcome, detail = "FAIL", traceback.format_exc(limit=3)
                finally:
                    state.cleanup()
                if server_sessions := server.tool("list_sessions"):
                    outcome, detail = "FAIL", (detail + f" Sessions left open: {server_sessions}").strip()
                seconds = time.monotonic() - started
                results.append({"installation": installation["installationId"], "scenario": name, "outcome": outcome,
                                "seconds": round(seconds, 1), "detail": detail, "steps": state.steps})
                print(f"  {outcome}  {installation['installationId']:<12} {name:<16} {seconds:6.1f}s  {detail[:300]}")
        finally:
            server.close()
        # Only this product: a second run may be testing the other one at the same time.
        leftover = wait_for_exit(running, {installation["product"].lower()})
        if leftover:
            results.append({"installation": installation["installationId"], "scenario": "process-cleanup",
                            "outcome": "FAIL", "detail": f"CSI processes still running: {leftover}"})
            print(f"  FAIL  {installation['installationId']:<12} process-cleanup  still running: {leftover}")

    (folder / "report.json").write_text(json.dumps(results, indent=2), encoding="utf-8")
    failed = [r for r in results if r["outcome"] != "PASS"]
    print(f"\n{len(results) - len(failed)} passed, {len(failed)} failed.")
    if failed or args.keep:
        print(f"Models, server log and report.json kept in {folder}")
    else:
        shutil.rmtree(folder, ignore_errors=True)
    sys.exit(1 if failed else 0)


if __name__ == "__main__":
    main()
