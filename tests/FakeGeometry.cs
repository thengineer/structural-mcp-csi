using CSiAPIv1;
using Moq;

namespace CsiMcp.Tests;

/// <summary>
/// Points, frames and areas in memory, behaving as measured in ETABS 23.3.2 and SAP2000 27.1.0 on 2026-12-23:
/// duplicates are refused with code 1, a frame shorter than the merge tolerance returns success and a name but is
/// not created (and its ends still read back), and ETABS stores ends in its own order.
/// </summary>
internal sealed class FakeGeometry
{
    private delegate int Units(ref eForce force, ref eLength length, ref eTemperature temperature);
    private delegate int Names(ref int count, ref string[] names);
    private delegate int SectionNames(ref int count, ref string[] names, eFramePropType type);
    private delegate int AddPoint(double x, double y, double z, ref string name, string user, string csys, bool mergeOff, int number);
    private delegate int Coordinates(string name, ref double x, ref double y, ref double z, string csys);
    private delegate int Restraint(string name, ref bool[] values);
    private delegate int SetRestraint(string name, ref bool[] values, eItemType type);
    private delegate int AddFrame(string i, string j, ref string name, string section, string user);
    private delegate int Ends(string name, ref string i, ref string j);
    private delegate int Section(string name, ref string section, ref string auto);
    private delegate int GetRelease(string name, ref bool[] i, ref bool[] j, ref double[] si, ref double[] sj);
    private delegate int SetRelease(string name, ref bool[] i, ref bool[] j, ref double[] si, ref double[] sj, eItemType type);
    private delegate int AddArea(int count, ref string[] points, ref string name, string section, string user);
    private delegate int Outline(string name, ref int count, ref string[] points);
    private delegate int Property(string name, ref string section);

    private const double Tolerance = 0.001;
    private int _next = 1;

    public Mock<cSapModel> Model { get; } = new();
    public Mock<cFile> File { get; } = new();
    public Dictionary<string, (double X, double Y, double Z)> Points { get; } = [];
    public Dictionary<string, (string I, string J, string Section)> Frames { get; } = [];
    public Dictionary<string, (string[] Points, string Section)> Areas { get; } = [];
    public Dictionary<string, (string I, string J)> Releases { get; } = [];
    private readonly Dictionary<string, string> _restraints = [];
    private readonly Dictionary<string, (string I, string J, string Section)> _phantoms = [];

    public int AddCalls { get; private set; }
    public Action? OnAdd { get; set; }
    public int RestraintReadCode { get; set; }
    public string[] Stuck { get; set; } = [];
    /// <summary>ETABS keeps the third point of a deleted triangle until the display is updated, and reports success.</summary>
    public string? KeptUntilRefresh { get; private set; }
    public int AddsPointsButReports { get; set; }
    public string? RefusedSection { get; set; }
    public string? RefusedPoint { get; set; }
    public Func<string[], bool> PhantomArea { get; set; } = _ => false;
    public bool SwapsEnds { get; set; }
    public string? ConnectsTo { get; set; }
    public bool IgnoresRestraints { get; set; }
    public string? Vanishes { get; set; }
    public double? Story { get; set; }
    public double Offset { get; set; }

    public string[] Original { get; private set; } = [];
    public string[] Everything => [.. Points.Keys.Select(p => "point " + p), .. Frames.Keys.Select(f => "frame " + f),
        .. Areas.Keys.Select(a => "area " + a), .. _phantoms.Keys.Select(p => "phantom " + p)];

    public FakeGeometry Existing(string name, double x, double y, double z)
    {
        Points[name] = (x, y, z);
        Original = Everything;
        return this;
    }

    public FakeGeometry ExistingFrame(string name, string i, string j)
    {
        Frames[name] = (i, j, "W14");
        Original = Everything;
        return this;
    }

    public FakeGeometry()
    {
        var points = new Mock<cPointObj>();
        var frames = new Mock<cFrameObj>();
        var areas = new Mock<cAreaObj>();
        var frameSections = new Mock<cPropFrame>();
        var areaSections = new Mock<cPropArea>();
        Model.SetupGet(m => m.PointObj).Returns(points.Object);
        Model.SetupGet(m => m.FrameObj).Returns(frames.Object);
        Model.SetupGet(m => m.AreaObj).Returns(areas.Object);
        Model.SetupGet(m => m.PropFrame).Returns(frameSections.Object);
        Model.SetupGet(m => m.PropArea).Returns(areaSections.Object);
        Model.SetupGet(m => m.File).Returns(File.Object);
        Model.Setup(m => m.GetPresentUnits_2(ref It.Ref<eForce>.IsAny, ref It.Ref<eLength>.IsAny, ref It.Ref<eTemperature>.IsAny))
            .Returns((Units)((ref eForce force, ref eLength length, ref eTemperature temperature) => { length = eLength.m; return 0; }));
        frameSections.Setup(s => s.GetNameList(ref It.Ref<int>.IsAny, ref It.Ref<string[]>.IsAny, It.IsAny<eFramePropType>()))
            .Returns((SectionNames)((ref int count, ref string[] names, eFramePropType _) => List(["W14", "NOTE"], ref count, ref names)));
        areaSections.Setup(s => s.GetNameList(ref It.Ref<int>.IsAny, ref It.Ref<string[]>.IsAny, It.IsAny<int>()))
            .Returns((AreaSectionNames)((ref int count, ref string[] names, int _) => List(["Slab"], ref count, ref names)));

        points.Setup(p => p.GetNameList(ref It.Ref<int>.IsAny, ref It.Ref<string[]>.IsAny))
            .Returns((Names)((ref int count, ref string[] names) =>
            {
                // Vanishes only once the import has added everything.
                if (Vanishes is { } name && Points.Count == 2) Points.Remove(name);
                return List(Points.Keys, ref count, ref names);
            }));
        points.Setup(p => p.Count()).Returns(() => Points.Count);
        points.Setup(p => p.AddCartesian(It.IsAny<double>(), It.IsAny<double>(), It.IsAny<double>(), ref It.Ref<string>.IsAny,
                It.IsAny<string>(), "Global", true, It.IsAny<int>()))
            .Returns((AddPoint)((double x, double y, double z, ref string name, string user, string _, bool _, int _) =>
            {
                AddCalls++;
                OnAdd?.Invoke();
                if (user == RefusedPoint) return 1;
                string added = AddsPointsButReports != 0 || user.Length == 0 ? Next() : user;
                Points[added] = (x + Offset, y, Story is { } story && Math.Abs(z - story) < Tolerance ? story : z);
                if (AddsPointsButReports != 0) return AddsPointsButReports;
                name = added;
                return 0;
            }));
        points.Setup(p => p.GetCoordCartesian(It.IsAny<string>(), ref It.Ref<double>.IsAny, ref It.Ref<double>.IsAny, ref It.Ref<double>.IsAny, "Global"))
            .Returns((Coordinates)((string name, ref double x, ref double y, ref double z, string _) =>
            {
                if (!Points.TryGetValue(name, out var at)) return 1;
                (x, y, z) = at;
                return 0;
            }));
        // As in SAP2000 27, which does not support reading all points at once.
        points.Setup(p => p.GetAllPoints(ref It.Ref<int>.IsAny, ref It.Ref<string[]>.IsAny, ref It.Ref<double[]>.IsAny,
            ref It.Ref<double[]>.IsAny, ref It.Ref<double[]>.IsAny, "Global")).Returns(-100);
        points.Setup(p => p.SetRestraint(It.IsAny<string>(), ref It.Ref<bool[]>.IsAny, It.IsAny<eItemType>()))
            .Returns((SetRestraint)((string name, ref bool[] values, eItemType _) => { if (!IgnoresRestraints) _restraints[name] = Text(values); return 0; }));
        points.Setup(p => p.GetRestraint(It.IsAny<string>(), ref It.Ref<bool[]>.IsAny))
            .Returns((Restraint)((string name, ref bool[] values) => { values = Bits(_restraints.GetValueOrDefault(name, "000000")); return RestraintReadCode; }));
        points.Setup(p => p.DeleteSpecialPoint(It.IsAny<string>(), It.IsAny<eItemType>()))
            .Returns((string name, eItemType _) => name == KeptUntilRefresh || (!Stuck.Contains(name) && Points.Remove(name)) ? 0 : 1);
        var view = new Mock<cView>();
        Model.SetupGet(m => m.View).Returns(view.Object);
        view.Setup(v => v.RefreshView(0, false)).Returns(() => { KeptUntilRefresh = null; return 0; });

        frames.Setup(f => f.GetNameList(ref It.Ref<int>.IsAny, ref It.Ref<string[]>.IsAny))
            .Returns((Names)((ref int count, ref string[] names) => List(Frames.Keys, ref count, ref names)));
        frames.Setup(f => f.Count(It.IsAny<string>())).Returns(() => Frames.Count);
        frames.Setup(f => f.AddByPoint(It.IsAny<string>(), It.IsAny<string>(), ref It.Ref<string>.IsAny, It.IsAny<string>(), It.IsAny<string>()))
            .Returns((AddFrame)((string i, string j, ref string name, string section, string user) =>
            {
                AddCalls++;
                if (section == RefusedSection || Frames.Values.Any(f => Near(f.I, i) && Near(f.J, j) || Near(f.I, j) && Near(f.J, i))) return 1;
                name = user.Length == 0 ? Next() : user;
                // A new point where another one already is: the frame is connected to the other one.
                (i, j) = (First(i), First(j));
                if (Near(i, j)) { _phantoms[name] = (i, i, section); return 0; }
                Frames[name] = SwapsEnds && Points[j].X < Points[i].X ? (j, i, section) : (i, ConnectsTo ?? j, section);
                Releases[name] = ("000000", "000000");
                return 0;
            }));
        frames.Setup(f => f.GetPoints(It.IsAny<string>(), ref It.Ref<string>.IsAny, ref It.Ref<string>.IsAny))
            .Returns((Ends)((string name, ref string i, ref string j) =>
            {
                if (!Frames.TryGetValue(name, out var f) && !_phantoms.TryGetValue(name, out f)) return 1;
                (i, j) = (f.I, f.J);
                return 0;
            }));
        frames.Setup(f => f.GetSection(It.IsAny<string>(), ref It.Ref<string>.IsAny, ref It.Ref<string>.IsAny))
            .Returns((Section)((string name, ref string section, ref string auto) => { section = Frames[name].Section; return 0; }));
        frames.Setup(f => f.GetReleases(It.IsAny<string>(), ref It.Ref<bool[]>.IsAny, ref It.Ref<bool[]>.IsAny, ref It.Ref<double[]>.IsAny, ref It.Ref<double[]>.IsAny))
            .Returns((GetRelease)((string name, ref bool[] i, ref bool[] j, ref double[] si, ref double[] sj) =>
            {
                (i, j, si, sj) = (Bits(Releases[name].I), Bits(Releases[name].J), new double[6], new double[6]);
                return 0;
            }));
        frames.Setup(f => f.SetReleases(It.IsAny<string>(), ref It.Ref<bool[]>.IsAny, ref It.Ref<bool[]>.IsAny, ref It.Ref<double[]>.IsAny, ref It.Ref<double[]>.IsAny, It.IsAny<eItemType>()))
            .Returns((SetRelease)((string name, ref bool[] i, ref bool[] j, ref double[] _, ref double[] _, eItemType _) => { Releases[name] = (Text(i), Text(j)); return 0; }));
        frames.Setup(f => f.Delete(It.IsAny<string>(), It.IsAny<eItemType>()))
            .Returns((string name, eItemType _) => Frames.Remove(name) || _phantoms.Remove(name) ? 0 : 1);

        areas.Setup(a => a.GetNameList(ref It.Ref<int>.IsAny, ref It.Ref<string[]>.IsAny))
            .Returns((Names)((ref int count, ref string[] names) => List(Areas.Keys, ref count, ref names)));
        areas.Setup(a => a.Count()).Returns(() => Areas.Count);
        areas.Setup(a => a.AddByPoint(It.IsAny<int>(), ref It.Ref<string[]>.IsAny, ref It.Ref<string>.IsAny, It.IsAny<string>(), It.IsAny<string>()))
            .Returns((AddArea)((int _, ref string[] outline, ref string name, string section, string user) =>
            {
                AddCalls++;
                var corners = outline;
                // Decided by row number, as the points are named in file order.
                if (PhantomArea(corners)) { name = Next(); return 0; }
                if (Areas.Values.Any(a => a.Points.Length == corners.Length && a.Points.All(p => corners.Any(c => Near(p, c))))) return 1;
                name = user.Length == 0 ? Next() : user;
                if (corners.Length == 3) KeptUntilRefresh = corners[2];
                corners = [.. corners.Select(First)];
                Areas[name] = (corners, section);
                return 0;
            }));
        areas.Setup(a => a.GetPoints(It.IsAny<string>(), ref It.Ref<int>.IsAny, ref It.Ref<string[]>.IsAny))
            .Returns((Outline)((string name, ref int count, ref string[] outline) =>
            {
                if (!Areas.TryGetValue(name, out var area)) return 1;
                (count, outline) = (area.Points.Length, area.Points);
                return 0;
            }));
        areas.Setup(a => a.GetProperty(It.IsAny<string>(), ref It.Ref<string>.IsAny))
            .Returns((Property)((string name, ref string section) => { section = Areas[name].Section; return 0; }));
        areas.Setup(a => a.Delete(It.IsAny<string>(), It.IsAny<eItemType>())).Returns((string name, eItemType _) => Areas.Remove(name) ? 0 : 1);
    }

    private delegate int AreaSectionNames(ref int count, ref string[] names, int type);

    private string Next()
    {
        while (Points.ContainsKey($"{_next}") || Frames.ContainsKey($"{_next}")) _next++;
        return $"{_next++}";
    }

    private bool Near(string a, string b)
    {
        var (p, q) = (Points[a], Points[b]);
        return Math.Sqrt(Math.Pow(p.X - q.X, 2) + Math.Pow(p.Y - q.Y, 2) + Math.Pow(p.Z - q.Z, 2)) <= Tolerance;
    }

    private string First(string point) => Points.Keys.First(other => Near(other, point));

    private static int List(IEnumerable<string> all, ref int count, ref string[] names)
    {
        names = [.. all];
        count = names.Length;
        return 0;
    }

    private static bool[] Bits(string mask) => mask.Select(c => c == '1').ToArray();
    private static string Text(bool[] bits) => new(bits.Select(b => b ? '1' : '0').ToArray());
}
