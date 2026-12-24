namespace CsiMcp;

internal readonly record struct Location(double X, double Y, double Z)
{
    public static Location operator -(Location a, Location b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public double Length => Math.Sqrt(X * X + Y * Y + Z * Z);
    public bool IsNear(Location other, double tolerance) => (this - other).Length <= tolerance;
    public double Dot(Location b) => X * b.X + Y * b.Y + Z * b.Z;
    public Location Cross(Location b) => new(Y * b.Z - Z * b.Y, Z * b.X - X * b.Z, X * b.Y - Y * b.X);
}

internal static class GeometryShape
{
    /// <summary>
    /// Why an outline encloses no usable area, or null when neither known cause applies.
    /// <paramref name="lineRatio"/> is the largest height, relative to its length, that still counts as a line.
    /// Crossings are only looked for when no corner is further than <paramref name="flatness"/> from one plane.
    /// </summary>
    public static string? OutlineProblem(IReadOnlyList<Location> outline, double lineRatio, double flatness)
    {
        var origin = outline[0];
        var along = outline.Select(p => p - origin).MaxBy(p => p.Length);
        if (along.Length == 0) return "all its points are at one location";
        var normal = outline.Select(p => along.Cross(p - origin)).MaxBy(n => n.Length);
        if (normal.Length <= lineRatio * along.Length * along.Length) return "its points lie on or almost on one line";
        if (outline.Any(p => Math.Abs(normal.Dot(p - origin)) > flatness * normal.Length)) return null;

        // Compare edges in the coordinate plane that shows the outline largest.
        double nx = Math.Abs(normal.X), ny = Math.Abs(normal.Y), nz = Math.Abs(normal.Z);
        var flat = outline.Select(p => nz >= nx && nz >= ny ? (U: p.X, V: p.Y) : ny >= nx ? (U: p.X, V: p.Z) : (U: p.Y, V: p.Z)).ToArray();
        int n = flat.Length;
        for (int a = 0; a < n; a++)
            for (int b = a + 2; b < n; b++)
                if ((b + 1) % n != a && Cross(flat[a], flat[a + 1], flat[b], flat[(b + 1) % n]))
                    return $"its outline crosses itself between points {a + 1}-{a + 2} and {b + 1}-{(b + 1) % n + 1}";
        return null;
    }

    private static bool Cross((double U, double V) a, (double U, double V) b, (double U, double V) c, (double U, double V) d)
    {
        static int Side((double U, double V) p, (double U, double V) q, (double U, double V) r) =>
            Math.Sign((q.U - p.U) * (r.V - p.V) - (q.V - p.V) * (r.U - p.U));
        return Side(a, b, c) * Side(a, b, d) < 0 && Side(c, d, a) * Side(c, d, b) < 0;
    }

    /// <summary>How many of the named points have another point within the tolerance.</summary>
    public static int CountOverlapping(IReadOnlyDictionary<string, Location> all, IEnumerable<string> names, double tolerance)
    {
        double cell = Math.Max(tolerance, 1e-6);
        (long, long, long) Cell(Location p) => ((long)Math.Floor(p.X / cell), (long)Math.Floor(p.Y / cell), (long)Math.Floor(p.Z / cell));
        var cells = all.ToLookup(p => Cell(p.Value));
        return names.Count(name =>
        {
            if (!all.TryGetValue(name, out var at)) return false;
            var (x, y, z) = Cell(at);
            for (long i = x - 1; i <= x + 1; i++)
                for (long j = y - 1; j <= y + 1; j++)
                    for (long k = z - 1; k <= z + 1; k++)
                        if (cells[(i, j, k)].Any(p => p.Key != name && p.Value.IsNear(at, cell))) return true;
            return false;
        });
    }
}
