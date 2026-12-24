using System.Globalization;
using System.Text;
using CSiAPIv1;
using ModelContextProtocol;
using static CsiMcp.CsiSession;

namespace CsiMcp;

internal static class GeometryImport
{
    private delegate int GetNames(ref int count, ref string[] names);

    private static HashSet<string> ObjectNames(GetNames get, string kind)
    {
        int count = 0;
        string[] names = [];
        Check(get(ref count, ref names), $"List existing {kind}");
        // Some products return a null COM array for an empty object collection.
        return count == 0 ? new(StringComparer.OrdinalIgnoreCase) : names.Take(count).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public static string Add(CsiSession session, string path, CancellationToken cancellationToken = default)
    {
        session.RequireEditAccess();
        cancellationToken.ThrowIfCancellationRequested();
        var model = session.SapModel;
        if (model.GetModelIsLocked()) throw new McpException("model_locked: Geometry requires an unlocked model.");
        string source = Path.GetFullPath(path);
        GeometryFile file;
        using (var input = new StreamReader(source, new UTF8Encoding(false, true))) file = GeometryFile.Read(input);

        var points = model.PointObj;
        var frames = model.FrameObj;
        var areas = model.AreaObj;
        int count = 0;
        string[] names = [];
        var existing = ObjectNames(points.GetNameList, "points");
        var pointNames = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);
        var frameNames = file.Frames.Count > 0 ? ObjectNames(frames.GetNameList, "frames") : [];
        var areaNames = file.Areas.Count > 0 ? ObjectNames(areas.GetNameList, "areas") : [];
        ValidateRequestedNames(file.Nodes.Select(row => row.Name), existing, "point");
        ValidateRequestedNames(file.Frames.Select(row => row.Name), frameNames, "frame");
        ValidateRequestedNames(file.Areas.Select(row => row.Name), areaNames, "area");
        string ValidatePoint(string reference)
        {
            if (!reference.StartsWith('@')) return (file.LocalIndex(reference) + 1).ToString(CultureInfo.InvariantCulture);
            if (!existing.TryGetValue(reference[1..], out string? actual)) throw new McpException($"unknown_object: Unknown existing point '{reference}'.");
            return "@" + actual;
        }
        if (file.Frames.Count > 0)
        {
            Check(model.PropFrame.GetNameList(ref count, ref names), "List frame sections");
            var sections = (names ?? []).Take(count).ToHashSet(StringComparer.Ordinal);
            CheckRows(file.Frames, "Frame", row =>
            {
                if (!sections.Contains(row.Section))
                    throw new McpException($"unknown_section: Unknown frame section '{row.Section}'.{NameSelection.Hint(row.Section, sections)}");
                if (ValidatePoint(row.I) == ValidatePoint(row.J)) throw new McpException("invalid_geometry_file: Frame endpoints must be distinct.");
            });
        }
        if (file.Areas.Count > 0)
        {
            Check(model.PropArea.GetNameList(ref count, ref names), "List area sections");
            var sections = (names ?? []).Take(count).ToHashSet(StringComparer.Ordinal);
            CheckRows(file.Areas, "Area", row =>
            {
                if (!sections.Contains(row.Section))
                    throw new McpException($"unknown_section: Unknown area section '{row.Section}'.{NameSelection.Hint(row.Section, sections)}");
                if (row.Points.Select(ValidatePoint).Distinct().Count() != row.Points.Length)
                    throw new McpException("invalid_geometry_file: Area perimeter contains a repeated point.");
            });
        }

        string length = ReadPresentUnits(model, "Read model units").Length;
        // Convert lengths locally so other sessions and unit-dependent design data are unaffected.
        double scale = GeometryFile.Metres(file.Unit) / GeometryFile.Metres(length);
        double Coordinate(double value) => double.IsFinite(value * scale) ? value * scale : throw new McpException("invalid_geometry_file: Coordinate exceeds model units range.");
        foreach (var node in file.Nodes) { Coordinate(node.X); Coordinate(node.Y); Coordinate(node.Z); }

        var local = new List<string>();
        string Point(string reference) => reference.StartsWith('@') ? ValidatePoint(reference)[1..] : local[file.LocalIndex(reference)];
        var undo = new Stack<(string Name, Func<int> Delete)>();
        string output = Path.Combine(Path.GetDirectoryName(source)!, $"{Path.GetFileNameWithoutExtension(source)}.resolved.{Guid.NewGuid():N}.tsv");
        string stage = output + ".tmp";
        bool creationUnverified = false;
        try
        {
            using (var writer = new StreamWriter(new FileStream(stage, FileMode.CreateNew, FileAccess.Write), new UTF8Encoding(false)))
            {
                writer.WriteLine("[units]");
                writer.WriteLine(file.Unit);
                if (file.Nodes.Count > 0) writer.WriteLine("[nodes]");
                foreach (var row in file.Nodes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string name = "";
                    creationUnverified = true;
                    int created = points.AddCartesian(Coordinate(row.X), Coordinate(row.Y), Coordinate(row.Z), ref name, row.Name, "Global", true);
                    if (created != 0) throw PointFailure(session, points, pointNames, local.Count + 1, created);
                    if (name.Length == 0 || !pointNames.Add(name))
                        throw new McpException("object_add_failed: CSI did not return a distinct new point.");
                    local.Add(name);
                    undo.Push((name, () => points.DeleteSpecialPoint(name)));
                    creationUnverified = false;
                    VerifyName(row.Name, name);
                    if (row.Restraints != null)
                    {
                        var mask = Bits(row.Restraints);
                        Check(points.SetRestraint(name, ref mask), $"Set restraints on {name}");
                    }
                    bool[] actual = [];
                    Check(points.GetRestraint(name, ref actual), $"Read restraints on {name}");
                    string applied = Mask(actual, row.Restraints);
                    double x = 0, y = 0, z = 0;
                    Check(points.GetCoordCartesian(name, ref x, ref y, ref z, "Global"), $"Read coordinates of {name}");
                    Write(writer, Format(x / scale), Format(y / scale), Format(z / scale), GeometryFile.EncodeName(name), applied);
                }
                if (file.Frames.Count > 0) writer.WriteLine("[frames]");
                foreach (var row in file.Frames)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string name = "", pi = Point(row.I), pj = Point(row.J);
                    creationUnverified = true;
                    int added = frames.AddByPoint(pi, pj, ref name, row.Section, row.Name);
                    if (added != 0)
                    {
                        // An unchanged frame list shows that CSI created nothing, so the refusal is a known outcome.
                        if (SameNames(frames.GetNameList, frameNames)) creationUnverified = false;
                        string? twin = creationUnverified ? null : FrameWithSameEnds(points, frames, frameNames, pi, pj);
                        if (twin != null)
                            throw new McpException($"duplicate_object: Add frame {pi} to {pj} failed: frame '{twin}' already has its ends at these two locations, " +
                                $"and {session.Installation.Product} did not add a duplicate.");
                        Check(added, $"Add frame {pi} to {pj}", "object_add_failed");
                    }
                    if (name.Length == 0 || !frameNames.Add(name)) throw new McpException("object_add_failed: CSI did not return a distinct new frame.");
                    undo.Push((name, () => frames.Delete(name)));
                    creationUnverified = false;
                    VerifyName(row.Name, name);
                    bool[] start = [], end = [];
                    double[] si = [], sj = [];
                    Check(frames.GetReleases(name, ref start, ref end, ref si, ref sj), $"Read default releases on {name}");
                    if (row.Start != null || row.End != null)
                    {
                        if (row.Start != null) start = Bits(row.Start);
                        if (row.End != null) end = Bits(row.End);
                        Check(frames.SetReleases(name, ref start, ref end, ref si, ref sj), $"Set releases on {name}");
                        Check(frames.GetReleases(name, ref start, ref end, ref si, ref sj), $"Read releases on {name}");
                    }
                    string i = "", j = "", prop = "", auto = "";
                    Check(frames.GetPoints(name, ref i, ref j), $"Read frame ends of {name}");
                    Check(frames.GetSection(name, ref prop, ref auto), $"Read frame section of {name}");
                    if (i != pi || j != pj || (prop != row.Section && auto != row.Section))
                        throw new McpException($"readback_mismatch: Frame {name} failed connectivity or section read-back.");
                    Write(writer, "@" + i, "@" + j, GeometryFile.EncodeName(name), GeometryFile.EncodeName(auto == row.Section ? auto : prop),
                        Mask(start, row.Start), Mask(end, row.End));
                }
                if (file.Areas.Count > 0) writer.WriteLine("[areas]");
                foreach (var row in file.Areas)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string name = "";
                    var perimeter = row.Points.Select(Point).ToArray();
                    var requested = perimeter.ToArray();
                    creationUnverified = true;
                    Check(areas.AddByPoint(perimeter.Length, ref perimeter, ref name, row.Section, row.Name), $"Add area {file.Areas.IndexOf(row) + 1}", "object_add_failed");
                    if (name.Length == 0 || !areaNames.Add(name)) throw new McpException("object_add_failed: CSI did not return a distinct new area.");
                    undo.Push((name, () => areas.Delete(name)));
                    creationUnverified = false;
                    VerifyName(row.Name, name);
                    int n = 0; string prop = ""; string[] boundary = [];
                    Check(areas.GetPoints(name, ref n, ref boundary), $"Read area boundary of {name}");
                    Check(areas.GetProperty(name, ref prop), $"Read area section of {name}");
                    if (n != requested.Length || !boundary.SequenceEqual(requested) || prop != row.Section)
                        throw new McpException($"readback_mismatch: Area {name} failed connectivity or section read-back.");
                    Write(writer, [GeometryFile.EncodeName(name), GeometryFile.EncodeName(prop), .. boundary.Select(p => "@" + p)]);
                }
            }
            File.Move(stage, output);
            if (undo.Count > 0) session.MarkModified();
        }
        catch (Exception failure)
        {
            // Remove dependants before their points. Never delete a point referenced with @.
            var residual = new List<string>();
            foreach (var item in undo)
            {
                try { if (item.Delete() != 0) residual.Add(item.Name); }
                catch { residual.Add(item.Name); }
            }
            string detail = residual.Count > 0 ? $" CSI could not remove: {string.Join(", ", residual)}." : "";
            if (creationUnverified) detail += " CSI object creation outcome could not be verified.";
            if (residual.Count > 0 || creationUnverified)
                session.MarkUncertain($"Geometry rollback could not verify restoration.{detail}");
            if (failure is OperationCanceledException && residual.Count == 0 && !creationUnverified) throw;
            throw ToolErrors.Wrap("Geometry import failed: ", failure, detail);
        }
        finally { Cleanup.DeleteTemporaryFile(stage); }
        // Saving is a separate commit boundary: do not roll back verified geometry
        // if CSI may already have persisted it, or delete the resolved read-back.
        try { session.Save(); }
        catch (Exception ex)
        {
            session.MarkUncertain($"Geometry inserted; save outcome could not be verified: {ToolErrors.Text(ex)} Resolved geometry: {output}");
            throw new McpException($"save_failed: {session.IntegrityDetail}", ex);
        }
        return output;
    }

    private static void CheckRows<T>(List<T> rows, string kind, Action<T> check)
    {
        for (int i = 0; i < rows.Count; i++)
        {
            try { check(rows[i]); }
            catch (McpException ex) { throw ToolErrors.Wrap($"{kind} row {i + 1}: ", ex); }
        }
    }

    /// <summary>Says what CSI reported and what the point list shows, so the user can check it in the program.</summary>
    private static McpException PointFailure(CsiSession session, cPointObj points, HashSet<string> known, int row, int code)
    {
        string text = $"object_add_failed: Add point {row} failed (CSI return code {code}).";
        try
        {
            var added = ObjectNames(points.GetNameList, "points").Except(known, StringComparer.OrdinalIgnoreCase).ToArray();
            if (added.Length > 0)
                text += $" {session.Product} reported a failure but added point {string.Join(", ", added.Take(5).Select(name => $"'{name}'"))}.";
        }
        catch (Exception) { /* The reported failure is still useful without the list. */ }
        // SAP2000 27.1 does this only while the window has never been shown, in 2D models (BACKLOG CSI-013).
        if (code == 1 && session.InstallationId.StartsWith("sap2000-27", StringComparison.Ordinal) && session.IsHidden)
            text += " SAP2000 27 is known to report this for 2D models whose window has never been shown, even though it creates the point." +
                " If this is a 2D model: close_model with saveChanges=false, open_model again with visible=true, then retry.";
        return new McpException(text);
    }

    private static bool SameNames(GetNames get, HashSet<string> expected)
    {
        try { return ObjectNames(get, "objects").SetEquals(expected); }
        catch { return false; }
    }

    /// <summary>An existing frame whose two ends are at the locations of the given points, in either direction.</summary>
    private static string? FrameWithSameEnds(cPointObj points, cFrameObj frames, IEnumerable<string> existing, string pi, string pj)
    {
        try
        {
            var cache = new Dictionary<string, (double X, double Y, double Z)?>(StringComparer.Ordinal);
            (double X, double Y, double Z)? At(string point)
            {
                if (cache.TryGetValue(point, out var known)) return known;
                double x = 0, y = 0, z = 0;
                return cache[point] = points.GetCoordCartesian(point, ref x, ref y, ref z, "Global") == 0 ? (x, y, z) : null;
            }
            static bool Near(double a, double b) => Math.Abs(a - b) <= 1e-6 * Math.Max(1, Math.Abs(a));
            bool Same(string first, string second) => At(first) is { } a && At(second) is { } b && Near(a.X, b.X) && Near(a.Y, b.Y) && Near(a.Z, b.Z);
            foreach (string frame in existing)
            {
                string i = "", j = "";
                if (frames.GetPoints(frame, ref i, ref j) != 0) continue;
                if ((Same(i, pi) && Same(j, pj)) || (Same(i, pj) && Same(j, pi))) return frame;
            }
        }
        catch { /* The plain CSI failure is reported when the cause cannot be established. */ }
        return null;
    }

    private static void ValidateRequestedNames(IEnumerable<string> requested, HashSet<string> existing, string kind)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in requested.Where(name => name.Length > 0))
            if (existing.Contains(name) || !seen.Add(name)) throw new McpException($"duplicate_name: Duplicate {kind} name '{name}'.");
    }

    private static void VerifyName(string requested, string actual)
    {
        if (requested.Length > 0 && requested != actual)
            throw new McpException($"readback_mismatch: CSI assigned '{actual}' to an object requested as '{requested}'.");
    }

    private static bool[] Bits(string mask) => mask.Select(x => x == '1').ToArray();
    private static string Mask(bool[] bits, string? requested)
    {
        string actual = new(bits.Select(x => x ? '1' : '0').ToArray());
        if (actual.Length != 6 || (requested != null && requested != actual)) throw new McpException($"readback_mismatch: CSI mask read-back was '{actual}', requested '{requested}'.");
        return actual;
    }
    private static string Format(double value) => value.ToString("R", CultureInfo.InvariantCulture);
    private static void Write(TextWriter writer, params string[] values)
    {
        if (values.Any(v => v.IndexOfAny(['\r', '\n', '\t']) >= 0)) throw new McpException("csi_error: CSI returned a name containing a field separator.");
        writer.WriteLine(string.Join('\t', values));
    }
}
