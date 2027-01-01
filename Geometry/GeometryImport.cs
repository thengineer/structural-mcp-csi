using System.Globalization;
using System.Text;
using CSiAPIv1;
using ModelContextProtocol;
using static CsiMcp.CsiSession;

namespace CsiMcp;

/// <summary>
/// Adds a geometry file completely or not at all. A success code from CSI is not proof: ETABS 23 and SAP2000 27
/// return success and a name for a frame without length or an area without a valid outline, and create nothing.
/// Every object is therefore looked up in the model, and everything set on it is read back.
/// </summary>
internal sealed class GeometryImport
{
    private delegate int GetNames(ref int count, ref string[] names);
    private delegate int AddObject(ref string name);

    /// <summary>One object type in the model, with the names it had before the import and the rows added since.</summary>
    private sealed class Kind(string label, GetNames list, Func<int> count, Func<string, int> delete)
    {
        public string Label => label;
        public HashSet<string> Before { get; private set; } = [];
        /// <summary>Every name in the model, including new ones.</summary>
        public HashSet<string> Names { get; private set; } = [];
        /// <summary>New object names and the file rows they come from.</summary>
        public Dictionary<string, int> Rows { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int Count() => count();
        public int Delete(string name) => delete(name);

        public HashSet<string> Read()
        {
            int total = 0;
            string[] names = [];
            Check(list(ref total, ref names), $"List {label}s");
            // Some products return a null COM array for an empty object collection.
            return total == 0 ? new(StringComparer.OrdinalIgnoreCase) : names.Take(total).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        public void Load()
        {
            Before = Read();
            Names = new(Before, StringComparer.OrdinalIgnoreCase);
        }
    }

    private readonly CsiSession _session;
    private readonly cPointObj _points;
    private readonly cFrameObj _frames;
    private readonly cAreaObj _areas;
    private readonly Kind _point, _frame, _area;
    private readonly GeometryFile _file;
    private readonly RowProblems _problems = new();
    // Null marks a node that was not created.
    private readonly List<string?> _local = [];
    private readonly Stack<(Kind Kind, string Name)> _undo = new();
    private readonly Dictionary<string, Location?> _locations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string[]> _corners = new(StringComparer.OrdinalIgnoreCase);
    private double _scale = 1, _tolerance;
    private int _skipped, _reversed, _moved, _elsewhere;
    // The model no longer matches what CSI reported, so trying more rows would only add to the confusion.
    private bool _stop;

    private string Product => _session.Product;

    private GeometryImport(CsiSession session, string source)
    {
        _session = session;
        var model = session.SapModel;
        _points = model.PointObj;
        _frames = model.FrameObj;
        _areas = model.AreaObj;
        _point = new("point", _points.GetNameList, () => _points.Count(), name => _points.DeleteSpecialPoint(name));
        _frame = new("frame", _frames.GetNameList, () => _frames.Count(), name => _frames.Delete(name));
        _area = new("area", _areas.GetNameList, () => _areas.Count(), name => _areas.Delete(name));
        using var input = new StreamReader(source, new UTF8Encoding(false, true));
        _file = GeometryFile.Read(input, _problems);
    }

    /// <summary>Returns the path of the resolved file, followed by one line for each thing CSI did differently.</summary>
    public static string Add(CsiSession session, string path, CancellationToken cancellationToken = default)
    {
        session.RequireEditAccess();
        cancellationToken.ThrowIfCancellationRequested();
        if (session.SapModel.GetModelIsLocked()) throw new McpException("model_locked: Geometry requires an unlocked model.");
        string source = ToolPath.Absolute(path, "TSV file");
        var import = new GeometryImport(session, source);
        import.CheckFile();
        return import.Run(source, cancellationToken);
    }

    /// <summary>Finds every mistake that can be found without changing the model.</summary>
    private void CheckFile()
    {
        if (_file.Complete)
        {
            _point.Load();
            CheckNames(_file.Nodes.Select((row, index) => (index + 1, row.Name)), _point);
            if (_file.Frames.Count > 0)
            {
                _frame.Load();
                CheckNames(_file.Frames.Select(row => (row.Row, row.Name)), _frame);
                var sections = Sections((ref int count, ref string[] names) => _session.SapModel.PropFrame.GetNameList(ref count, ref names), "frame");
                foreach (var row in _file.Frames)
                {
                    CheckSection(row.Section, sections, "Frame", row.Row);
                    CheckRow("Frame", row.Row, () =>
                    {
                        if (Resolve(row.I) == Resolve(row.J)) throw new McpException("invalid_geometry_file: Frame endpoints must be distinct.");
                    });
                }
            }
            if (_file.Areas.Count > 0)
            {
                _area.Load();
                CheckNames(_file.Areas.Select(row => (row.Row, row.Name)), _area);
                var sections = Sections((ref int count, ref string[] names) => _session.SapModel.PropArea.GetNameList(ref count, ref names), "area");
                foreach (var row in _file.Areas)
                {
                    CheckSection(row.Section, sections, "Area", row.Row);
                    CheckRow("Area", row.Row, () =>
                    {
                        if (row.Points.Select(Resolve).Distinct().Count() != row.Points.Length)
                            throw new McpException("invalid_geometry_file: Area perimeter contains a repeated point.");
                    });
                }
            }
        }
        if (_file.Unit.Length > 0)
        {
            string length = ReadPresentUnits(_session.SapModel, "Read model units").Length;
            // Convert lengths locally so other sessions and unit-dependent design data are unaffected.
            _scale = GeometryFile.Metres(_file.Unit) / GeometryFile.Metres(length);
            // CSI merges and compares locations with this setting (1 mm unless the user changed it).
            double tolerance = 0;
            _tolerance = _session.SapModel.GetMergeTol(ref tolerance) == 0 && tolerance > 0 ? tolerance : 0.001 / GeometryFile.Metres(length);
            for (int i = 0; i < _file.Nodes.Count; i++)
            {
                if (_file.Nodes[i] == NodeRow.Unreadable) continue;
                var at = Requested(_file.Nodes[i]);
                if (!double.IsFinite(at.X) || !double.IsFinite(at.Y) || !double.IsFinite(at.Z))
                    _problems.Add($"Node row {i + 1}: ", new McpException("invalid_geometry_file: Coordinate exceeds model units range."));
            }
            if (_file.Complete) CheckShapes();
        }
        _problems.ThrowForFile();
    }

    /// <summary>
    /// ETABS 23 and SAP2000 27 both return success for these shapes and create nothing. Shapes on which they
    /// differ, such as very flat triangles, are left to the program.
    /// </summary>
    private void CheckShapes()
    {
        foreach (var row in _file.Frames)
            if (Planned(row.I) is { } i && Planned(row.J) is { } j && Resolve(row.I) != Resolve(row.J) && i.IsNear(j, _tolerance))
                _problems.Add($"Frame row {row.Row} ({row.I} to {row.J}): ", new McpException($"invalid_geometry_file: Too short for a frame: {TooShort(i, j)}."));
        foreach (var row in _file.Areas)
        {
            var outline = row.Points.Select(Planned).OfType<Location>().ToArray();
            if (outline.Length == row.Points.Length && row.Points.Select(Resolve).Distinct().Count() == outline.Length &&
                GeometryShape.OutlineProblem(outline, 1e-7, _tolerance) is { } problem)
                _problems.Add($"Area row {row.Row} ({string.Join(", ", row.Points)}): ", new McpException($"invalid_geometry_file: Not an area: {problem}."));
        }
    }

    private string TooShort(Location i, Location j) =>
        $"its ends are {Distance((i - j).Length)} apart, within the model's merge tolerance ({Distance(_tolerance)})";

    /// <summary>Where a reference will be, or null when it is invalid, which is reported separately.</summary>
    private Location? Planned(string reference)
    {
        try
        {
            string point = Resolve(reference);
            if (point.StartsWith('@')) return At(point[1..]);
            var row = _file.Nodes[_file.LocalIndex(reference)];
            return row == NodeRow.Unreadable ? null : Requested(row);
        }
        catch (McpException) { return null; }
    }

    private void CheckRow(string kind, int row, Action check)
    {
        try { check(); }
        catch (McpException ex) { _problems.Add($"{kind} row {row}: ", ex); }
    }

    private void CheckNames(IEnumerable<(int Row, string Name)> rows, Kind kind)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (row, name) in rows.Where(r => r.Name.Length > 0))
            if (kind.Before.Contains(name) || !seen.Add(name))
                _problems.Add($"{(kind == _point ? "Node" : kind == _frame ? "Frame" : "Area")} row {row}: ",
                    new McpException($"duplicate_name: Duplicate {kind.Label} name '{name}'."));
    }

    private static HashSet<string> Sections(GetNames list, string kind)
    {
        int count = 0;
        string[] names = [];
        Check(list(ref count, ref names), $"List {kind} sections");
        return (names ?? []).Take(count).ToHashSet(StringComparer.Ordinal);
    }

    private void CheckSection(string section, HashSet<string> sections, string kind, int row)
    {
        if (!sections.Contains(section))
            _problems.Add($"{kind} row {row}: ",
                new McpException($"unknown_section: Unknown {kind.ToLowerInvariant()} section '{section}'.{NameSelection.Hint(section, sections)}"));
    }

    /// <summary>A comparable form of a reference: the node's row number, or @ and the existing point's exact name.</summary>
    private string Resolve(string reference)
    {
        if (!reference.StartsWith('@')) return (_file.LocalIndex(reference) + 1).ToString(CultureInfo.InvariantCulture);
        if (!_point.Before.TryGetValue(reference[1..], out string? actual)) throw new McpException($"unknown_object: Unknown existing point '{reference}'.");
        return "@" + actual;
    }

    private string? Point(string reference) => reference.StartsWith('@') ? Resolve(reference)[1..] : _local[_file.LocalIndex(reference)];

    private Location Requested(NodeRow row) => new(row.X * _scale, row.Y * _scale, row.Z * _scale);

    private string Run(string source, CancellationToken cancellationToken)
    {
        string output = Path.Combine(Path.GetDirectoryName(source)!, $"{Path.GetFileNameWithoutExtension(source)}.resolved.{Guid.NewGuid():N}.tsv");
        string stage = output + ".tmp";
        var result = new List<string> { output };
        try
        {
            using (var writer = new StreamWriter(new FileStream(stage, FileMode.CreateNew, FileAccess.Write), new UTF8Encoding(false)))
            {
                writer.WriteLine("[units]");
                writer.WriteLine(_file.Unit);
                if (_file.Nodes.Count > 0) writer.WriteLine("[nodes]");
                foreach (var row in _file.Nodes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int number = _local.Count + 1;
                    _local.Add(null);
                    Try($"Node row {number}: ", () => AddNode(row, number, writer));
                }
                if (_file.Frames.Count > 0) writer.WriteLine("[frames]");
                foreach (var row in _file.Frames)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (Point(row.I) is { } i && Point(row.J) is { } j)
                        Try($"Frame row {row.Row} ({row.I} to {row.J}): ", () => AddFrame(row, i, j, writer));
                    else _skipped++;
                }
                if (_file.Areas.Count > 0) writer.WriteLine("[areas]");
                foreach (var row in _file.Areas)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var perimeter = row.Points.Select(Point).OfType<string>().ToArray();
                    if (perimeter.Length == row.Points.Length)
                        Try($"Area row {row.Row} ({string.Join(", ", row.Points)}): ", () => AddArea(row, perimeter, writer));
                    else _skipped++;
                }
            }
            if (_problems.Count == 0) result.AddRange(CheckModel());
            if (_problems.Count > 0)
            {
                string skipped = _skipped == 0 ? "" : $" {_skipped} more that use{(_skipped == 1 ? "s" : "")} a failed node {(_skipped == 1 ? "was" : "were")} not tried.";
                throw _problems.ToException($"{_problems.Count} of {_file.Nodes.Count + _file.Frames.Count + _file.Areas.Count} rows failed.{skipped}\n");
            }
            File.Move(stage, output);
            if (_undo.Count > 0) _session.MarkModified();
        }
        catch (Exception failure)
        {
            string? unknown = RollBack();
            if (unknown != null) _session.MarkUncertain($"Geometry rollback could not verify restoration. {unknown}");
            if (failure is OperationCanceledException && unknown == null) throw;
            string outcome = unknown ?? "Nothing was added.";
            throw ToolErrors.Wrap($"Geometry import failed. {outcome} ", failure);
        }
        finally { Cleanup.DeleteTemporaryFile(stage); }
        // Saving is a separate commit boundary: do not roll back verified geometry
        // if CSI may already have persisted it, or delete the resolved read-back.
        try { _session.Save(); }
        catch (Exception ex)
        {
            _session.MarkUncertain($"Geometry inserted; save outcome could not be verified: {ToolErrors.Text(ex)} Resolved geometry: {output}");
            throw new McpException($"save_failed: {_session.IntegrityDetail}", ex);
        }
        return string.Join('\n', result);
    }

    /// <summary>Keeps going after a failed row, so one error can name all of them.</summary>
    private void Try(string where, Action add)
    {
        try { add(); }
        catch (McpException ex) when (!_stop) { _problems.Add(where, ex); }
        catch (McpException ex) { throw ToolErrors.Wrap(where, ex); }
    }

    /// <summary>Adds one object and returns its name only when the model really gained it.</summary>
    private string Create(Kind kind, int row, string requested, AddObject add, Func<(string? Reason, bool Duplicate)> explain)
    {
        int before = kind.Count();
        string name = "";
        int code = add(ref name);
        if (kind.Count() == before)
        {
            // A name returned for nothing stays taken until it is deleted, and a retry would get another one.
            if (code == 0 && !string.IsNullOrEmpty(name) && !kind.Names.Contains(name))
            {
                try { kind.Delete(name); }
                catch (Exception) { /* The object lists decide whether the model was restored. */ }
            }
            string outcome = code != 0 ? $"{Product} refused it (CSI return code {code})" : $"{Product} reported success but created no {kind.Label}";
            var (reason, duplicate) = _problems.WillList ? explain() : default;
            string likely = reason is null ? "No likely reason was found." : $"Likely reason: {reason}.";
            throw duplicate ? new McpException($"duplicate_object: {outcome}. {likely}") : new McpException($"object_add_failed: {outcome}. {likely}");
        }
        if (code != 0 || string.IsNullOrEmpty(name) || !kind.Names.Add(name))
        {
            _stop = true;
            throw Unidentified(kind, code);
        }
        kind.Rows[name] = row;
        _undo.Push((kind, name));
        if (requested.Length > 0 && requested != name)
            throw new McpException($"readback_mismatch: {Product} named the {kind.Label} '{name}', requested '{requested}'.");
        return name;
    }

    /// <summary>The model gained an object, but CSI reported a failure or did not say which one it is.</summary>
    private McpException Unidentified(Kind kind, int code)
    {
        string text = code != 0
            ? $"object_add_failed: {Product} reported a failure (CSI return code {code})"
            : $"object_add_failed: {Product} reported success without a new name";
        try
        {
            var added = kind.Read().Except(kind.Names, StringComparer.OrdinalIgnoreCase).ToArray();
            text += added.Length > 0 ? $" but added {kind.Label} {Quote(added)}." : $" but the number of {kind.Label}s changed.";
        }
        catch (Exception) { text += "."; }
        // SAP2000 27.1 does this only while the window has never been shown, in 2D models (CSI-013).
        if (code == 1 && kind == _point && _session.InstallationId.StartsWith("sap2000-27", StringComparison.Ordinal) && _session.IsHidden)
            text += " SAP2000 27 is known to report this for 2D models whose window has never been shown, even though it creates the point." +
                " If this is a 2D model: close_model with saveChanges=false, open_model again with visible=true, then retry.";
        return new McpException(text);
    }

    private void AddNode(NodeRow row, int number, TextWriter writer)
    {
        var wanted = Requested(row);
        string name = Create(_point, number, row.Name,
            (ref string added) => _points.AddCartesian(wanted.X, wanted.Y, wanted.Z, ref added, row.Name, "Global", true), () => (null, false));
        _local[number - 1] = name;
        if (row.Restraints != null)
        {
            var mask = Bits(row.Restraints);
            Check(_points.SetRestraint(name, ref mask), "Set restraints", "object_add_failed");
        }
        bool[] actual = [];
        Check(_points.GetRestraint(name, ref actual), "Read restraints");
        string applied = Mask(actual, row.Restraints, "restraints");
        double x = 0, y = 0, z = 0;
        Check(_points.GetCoordCartesian(name, ref x, ref y, ref z, "Global"), "Read coordinates");
        var at = new Location(x, y, z);
        _locations[name] = at;
        // ETABS moves a point within the merge tolerance of a story onto that story.
        double rounding = 1e-6 * Math.Max(1, wanted.Length);
        if (!at.IsNear(wanted, rounding))
        {
            if (!at.IsNear(wanted, _tolerance + rounding))
                throw new McpException($"readback_mismatch: {Product} put the point at {Text(at)}, requested {Text(wanted)}.");
            _moved++;
        }
        Write(writer, Format(x / _scale), Format(y / _scale), Format(z / _scale), GeometryFile.EncodeName(name), applied);
    }

    private void AddFrame(FrameRow row, string pi, string pj, TextWriter writer)
    {
        string name = Create(_frame, row.Row, row.Name,
            (ref string added) => _frames.AddByPoint(pi, pj, ref added, row.Section, row.Name), () => ExplainFrame(pi, pj));
        // Read the ends before setting releases: ETABS stores a frame from its lower end, then from smaller x, then smaller y.
        string i = "", j = "", prop = "", auto = "";
        Check(_frames.GetPoints(name, ref i, ref j), "Read frame ends");
        bool reversed = !(IsAt(i, pi) && IsAt(j, pj));
        if (reversed && !(IsAt(i, pj) && IsAt(j, pi)))
            throw new McpException($"readback_mismatch: {Product} connected the frame from point '{i}' to '{j}', requested '{pi}' to '{pj}'.");
        Check(_frames.GetSection(name, ref prop, ref auto), "Read frame section");
        if (prop != row.Section && auto != row.Section)
            throw new McpException($"readback_mismatch: {Product} assigned section '{prop}', requested '{row.Section}'.");
        // The releases belong to the points in the file, whichever end CSI calls I.
        var (wantedI, wantedJ) = reversed ? (row.End, row.Start) : (row.Start, row.End);
        bool[] start = [], end = [];
        double[] si = [], sj = [];
        Check(_frames.GetReleases(name, ref start, ref end, ref si, ref sj), "Read default releases");
        if (wantedI != null || wantedJ != null)
        {
            if (wantedI != null) start = Bits(wantedI);
            if (wantedJ != null) end = Bits(wantedJ);
            Check(_frames.SetReleases(name, ref start, ref end, ref si, ref sj), "Set releases", "object_add_failed");
            Check(_frames.GetReleases(name, ref start, ref end, ref si, ref sj), "Read releases");
        }
        string maskI = Mask(start, wantedI, $"releases at point '{i}'"), maskJ = Mask(end, wantedJ, $"releases at point '{j}'");
        Write(writer, "@" + i, "@" + j, GeometryFile.EncodeName(name), GeometryFile.EncodeName(auto == row.Section ? auto : prop), maskI, maskJ);
        if (reversed) _reversed++;
        _elsewhere += new[] { i, j }.Except([pi, pj]).Count();
    }

    private void AddArea(AreaRow row, string[] requested, TextWriter writer)
    {
        string name = Create(_area, row.Row, row.Name, (ref string added) =>
        {
            var perimeter = requested.ToArray();
            return _areas.AddByPoint(perimeter.Length, ref perimeter, ref added, row.Section, row.Name);
        }, () => ExplainArea(requested));
        int count = 0;
        string prop = "";
        string[] boundary = [];
        Check(_areas.GetPoints(name, ref count, ref boundary), "Read area outline");
        Check(_areas.GetProperty(name, ref prop), "Read area section");
        if (count != requested.Length || !boundary.Zip(requested).All(corner => IsAt(corner.First, corner.Second)))
            throw new McpException($"readback_mismatch: {Product} stored the outline {Quote(boundary)}, requested {Quote(requested)}.");
        if (prop != row.Section) throw new McpException($"readback_mismatch: {Product} assigned section '{prop}', requested '{row.Section}'.");
        Write(writer, [GeometryFile.EncodeName(name), GeometryFile.EncodeName(prop), .. boundary.Select(p => "@" + p)]);
        _elsewhere += boundary.Except(requested).Count();
    }

    /// <summary>
    /// Whether CSI used the requested point or another one at its location. Given a new point where another one
    /// already is, both programs connect the frame or area to the other one.
    /// </summary>
    private bool IsAt(string actual, string requested) =>
        actual == requested || At(actual) is { } a && At(requested) is { } b && a.IsNear(b, _tolerance);

    /// <summary>
    /// Looks up every new object in CSI's own lists, which know a new object before the model is saved.
    /// Reading an object's properties is not enough: CSI also answers for a frame it did not create.
    /// </summary>
    private List<string> CheckModel()
    {
        var notes = new List<string>();
        foreach (var kind in new[] { _point, _frame, _area }.Where(kind => kind.Rows.Count > 0))
        {
            var listed = kind.Read();
            foreach (var (name, row) in kind.Rows.Where(added => !listed.Contains(added.Key)))
                _problems.Add($"{(kind == _point ? "Node" : kind == _frame ? "Frame" : "Area")} row {row}: ",
                    new McpException($"readback_mismatch: {Product} does not list the new {kind.Label} '{name}'."));
            var extra = listed.Except(kind.Names, StringComparer.OrdinalIgnoreCase).ToArray();
            if (extra.Length > 0) notes.Add($"{Product} also added {kind.Label}s that are not in the file: {Quote(extra)}.");
        }
        if (_problems.Count > 0) return notes;
        if (_reversed > 0) notes.Add($"{Were(_reversed, "frame orientation")} normalized by {Product}. See the resolved file.");
        if (_elsewhere > 0) notes.Add($"{Were(_elsewhere, "frame or area corner")} connected by {Product} to another point at the same location, not to the new one. Restraints set on the new point do not act there. See the resolved file.");
        if (_moved > 0) notes.Add($"{Were(_moved, "point")} moved by {Product} within the model's merge tolerance ({Distance(_tolerance)}). See the resolved file.");
        if (_point.Rows.Count > 0)
        {
            int overlapping = GeometryShape.CountOverlapping(AllLocations(), _point.Rows.Keys, _tolerance);
            if (overlapping > 0) notes.Add($"{overlapping} new point{(overlapping == 1 ? " shares its" : "s share their")} location with another point and {(overlapping == 1 ? "was" : "were")} not merged.");
        }
        return notes;
    }

    private static string Were(int count, string what) => $"{count} {what}{(count == 1 ? " was" : "s were")}";

    /// <summary>Removes the new objects and returns null, or says what could not be verified.</summary>
    private string? RollBack()
    {
        // Remove dependants before their points. Never delete a point referenced with @.
        void Delete(Func<Kind, string, bool> which)
        {
            foreach (var (kind, name) in _undo.Where(added => which(added.Kind, added.Name)))
            {
                try { kind.Delete(name); }
                catch (Exception) { /* The object lists below decide. */ }
            }
        }
        Delete((_, _) => true);
        try
        {
            // After deleting a triangular area, ETABS 23 reports success for its third point but keeps it until the display is updated.
            var points = _point.Read();
            if (_point.Rows.Keys.Any(points.Contains))
            {
                _session.SapModel.View.RefreshView(0, false);
                Delete((kind, name) => kind == _point && points.Contains(name));
            }
            var differences = new List<string>();
            foreach (var kind in new[] { _point, _frame, _area })
            {
                if (kind == _frame && _file.Frames.Count == 0 || kind == _area && _file.Areas.Count == 0) continue;
                var now = kind.Read();
                var left = now.Except(kind.Before, StringComparer.OrdinalIgnoreCase).ToArray();
                var gone = kind.Before.Except(now, StringComparer.OrdinalIgnoreCase).ToArray();
                if (left.Length > 0) differences.Add($"Still in the model: {kind.Label} {Quote(left)}.");
                if (gone.Length > 0) differences.Add($"No longer in the model: {kind.Label} {Quote(gone)}.");
            }
            return differences.Count == 0 ? null : string.Join(' ', differences);
        }
        catch (Exception ex) { return $"The objects in the model could not be read: {ToolErrors.Text(ex)}"; }
    }

    // ---- Likely reasons. CSI gives none, so these compare the row with what is in the model.

    private (string?, bool) ExplainFrame(string pi, string pj)
    {
        try
        {
            if (At(pi) is not { } i || At(pj) is not { } j) return default;
            if (i.IsNear(j, _tolerance))
                return (TooShort(i, j), false);
            string? twin = _frame.Names.FirstOrDefault(name => Corners(_frame, name) is [var a, var b] &&
                At(a) is { } first && At(b) is { } second &&
                (first.IsNear(i, _tolerance) && second.IsNear(j, _tolerance) || first.IsNear(j, _tolerance) && second.IsNear(i, _tolerance)));
            return twin is null ? default : ($"{Existing(_frame, twin)} already has its ends at these two locations", true);
        }
        catch (Exception) { return default; }
    }

    private (string?, bool) ExplainArea(string[] perimeter)
    {
        try
        {
            var outline = perimeter.Select(At).OfType<Location>().ToArray();
            if (outline.Length != perimeter.Length) return default;
            if (GeometryShape.OutlineProblem(outline, 0.01, double.MaxValue) is { } problem) return (problem, false);
            string? twin = _area.Names.FirstOrDefault(name =>
            {
                var corners = Corners(_area, name);
                if (corners.Length != outline.Length) return false;
                var other = corners.Select(At).OfType<Location>().ToArray();
                return other.Length == outline.Length && outline.All(p => other.Any(q => q.IsNear(p, _tolerance)));
            });
            return twin is null ? default : ($"{Existing(_area, twin)} already has its corners at these locations", true);
        }
        catch (Exception) { return default; }
    }

    // A rejected import is rolled back, so name the row instead of an object that will not exist.
    private static string Existing(Kind kind, string name) =>
        kind.Rows.TryGetValue(name, out int row) ? $"{kind.Label} row {row} of this file" : $"{kind.Label} '{name}'";

    private string[] Corners(Kind kind, string name)
    {
        if (_corners.TryGetValue(kind.Label + name, out var known)) return known;
        string i = "", j = "";
        int count = 0;
        string[] outline = [];
        string[] corners = kind == _frame
            ? _frames.GetPoints(name, ref i, ref j) == 0 ? [i, j] : []
            : _areas.GetPoints(name, ref count, ref outline) == 0 ? outline ?? [] : [];
        return _corners[kind.Label + name] = corners;
    }

    private Location? At(string point)
    {
        if (_locations.TryGetValue(point, out var known)) return known;
        double x = 0, y = 0, z = 0;
        return _locations[point] = _points.GetCoordCartesian(point, ref x, ref y, ref z, "Global") == 0 ? new Location(x, y, z) : null;
    }

    private Dictionary<string, Location> AllLocations()
    {
        int count = 0;
        string[] names = [];
        double[] x = [], y = [], z = [];
        // One call in ETABS. SAP2000 27 does not support it (-100), so ask for each point there.
        if (_points.GetAllPoints(ref count, ref names, ref x, ref y, ref z, "Global") == 0 && names?.Length >= _point.Names.Count)
            return Enumerable.Range(0, count).ToDictionary(k => names[k], k => new Location(x[k], y[k], z[k]), StringComparer.OrdinalIgnoreCase);
        var all = new Dictionary<string, Location>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in _point.Names) if (At(name) is { } at) all[name] = at;
        return all;
    }

    private string Distance(double value) => $"{(value / _scale).ToString("G4", CultureInfo.InvariantCulture)} {_file.Unit}";
    private string Text(Location at) => string.Create(CultureInfo.InvariantCulture, $"({at.X / _scale:G9}, {at.Y / _scale:G9}, {at.Z / _scale:G9}) {_file.Unit}");
    private static string Quote(string[] names) => string.Join(", ", names.Take(5).Select(name => $"'{name}'")) + (names.Length > 5 ? $" and {names.Length - 5} more" : "");
    private static bool[] Bits(string mask) => mask.Select(x => x == '1').ToArray();

    private string Mask(bool[] bits, string? requested, string what)
    {
        string actual = new(bits.Select(x => x ? '1' : '0').ToArray());
        if (actual.Length != 6 || (requested != null && requested != actual))
            throw new McpException($"readback_mismatch: {Product} stored {what} as '{actual}', requested '{requested ?? "_"}'.");
        return actual;
    }

    private static string Format(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    private static void Write(TextWriter writer, params string[] values)
    {
        if (values.Any(v => v.IndexOfAny(['\r', '\n', '\t']) >= 0)) throw new McpException("csi_error: CSI returned a name containing a field separator.");
        writer.WriteLine(string.Join('\t', values));
    }
}
