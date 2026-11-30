namespace AIManagement.Api.services;

/// <summary>
/// Minimal replacement for the two Shapely operations lane_assignment.py relies on:
///   Polygon(coords).contains(Point)                      -> Contains(x, y)
///   Polygon.intersection(horizontal LineString) + bounds -> Span(x, y)
/// Semantics match Shapely: Contains is TRUE only for strictly interior points
/// (a point exactly on an edge or vertex is NOT contained).
/// </summary>
public sealed class LanePolygon
{
    /// <summary>Closed ring (first vertex repeated at the end), like shapely's exterior.coords.</summary>
    public (double X, double Y)[] Ring { get; }

    public double MinX { get; }
    public double MinY { get; }
    public double MaxX { get; }
    public double MaxY { get; }

    public LanePolygon(IEnumerable<(double X, double Y)> points)
    {
        var pts = points.ToList();
        if (pts.Count > 1 && pts[0] == pts[^1]) pts.RemoveAt(pts.Count - 1); // already closed
        if (pts.Count < 3)
            throw new ArgumentException("A lane polygon needs at least 3 distinct points.", nameof(points));

        pts.Add(pts[0]); // close the ring
        Ring = pts.ToArray();
        MinX = Ring.Min(p => p.X); MaxX = Ring.Max(p => p.X);
        MinY = Ring.Min(p => p.Y); MaxY = Ring.Max(p => p.Y);
    }

    /// <summary>shapely Polygon.contains(Point(x, y)): strictly inside, boundary excluded.</summary>
    public bool Contains(double x, double y)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y)) return false;
        if (x < MinX || x > MaxX || y < MinY || y > MaxY) return false;

        bool inside = false;
        for (int i = 0; i < Ring.Length - 1; i++)
        {
            var a = Ring[i];
            var b = Ring[i + 1];

            double cross = (b.X - a.X) * (y - a.Y) - (b.Y - a.Y) * (x - a.X);

            // Exactly on this edge -> boundary -> not "contained".
            if (cross == 0
                && x >= Math.Min(a.X, b.X) && x <= Math.Max(a.X, b.X)
                && y >= Math.Min(a.Y, b.Y) && y <= Math.Max(a.Y, b.Y))
                return false;

            // Even-odd ray cast to the right (+x). Edge straddles the horizontal line through y?
            if ((a.Y > y) != (b.Y > y))
            {
                // Point is left of the crossing: upward edge -> cross > 0, downward edge -> cross < 0.
                bool pointLeftOfEdge = b.Y > a.Y ? cross > 0 : cross < 0;
                if (pointLeftOfEdge) inside = !inside;
            }
        }
        return inside;
    }

    /// <summary>
    /// LaneAssigner._span: left and right edge of the polygon on the horizontal line through y,
    /// choosing the piece of that line which contains x. Null if no piece contains x.
    /// </summary>
    public (double Left, double Right)? Span(double x, double y)
    {
        var intervals = new List<(double L, double R)>();
        var crossings = new List<double>();

        for (int i = 0; i < Ring.Length - 1; i++)
        {
            var a = Ring[i];
            var b = Ring[i + 1];

            if (a.Y == y && b.Y == y)
            {
                // Edge lying along the scan line is part of the intersection.
                intervals.Add((Math.Min(a.X, b.X), Math.Max(a.X, b.X)));
                continue;
            }
            // Half-open rule keeps the crossing parity correct when the line hits a vertex.
            if ((a.Y <= y) != (b.Y <= y))
                crossings.Add(a.X + (y - a.Y) * (b.X - a.X) / (b.Y - a.Y));
        }

        crossings.Sort();
        for (int i = 0; i + 1 < crossings.Count; i += 2)
            intervals.Add((crossings[i], crossings[i + 1]));

        // Merge overlapping / touching pieces.
        intervals.Sort((p, q) => p.L.CompareTo(q.L));
        var merged = new List<(double L, double R)>();
        foreach (var iv in intervals)
        {
            if (merged.Count > 0 && iv.L <= merged[^1].R)
                merged[^1] = (merged[^1].L, Math.Max(merged[^1].R, iv.R));
            else
                merged.Add(iv);
        }

        foreach (var (l, r) in merged)
            if (l <= x && x <= r) return (l, r);
        return null;
    }
}
