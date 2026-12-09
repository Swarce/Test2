namespace Cnr.NavGen.Nav;

/// <summary>Walkable-area comparison between two navmeshes, as in the research: each mesh is rasterised to cells of
/// 1/6 m (xz) × 1/12 m (y) whose centre lies inside a poly; cells match when the other set has the same xz within ±1
/// y step.</summary>
public static class Coverage
{
    public readonly record struct Result(double StockM2, double GenM2, double Recall, double Precision, double IoU, double IoUxz);

    public static HashSet<(int X, int Z, int Y)> Raster(IEnumerable<VandTile> tiles)
    {
        var cells = new HashSet<(int, int, int)>();
        foreach (var t in tiles)
            foreach (var p in t.Polys)
            {
                var vs = Enumerable.Range(0, p.VertCount).Select(j => t.Vert(p.Verts[j])).ToArray();
                var iy = (int)Math.Round(vs[0].Y * 12, MidpointRounding.ToEven);
                double minX = vs.Min(v => v.X), maxX = vs.Max(v => v.X), minZ = vs.Min(v => v.Z), maxZ = vs.Max(v => v.Z);
                for (var ix = (int)Math.Floor(minX * 6); ix < (int)Math.Ceiling(maxX * 6); ix++)
                {
                    var cx = (ix + 0.5) / 6;
                    for (var iz = (int)Math.Floor(minZ * 6); iz < (int)Math.Ceiling(maxZ * 6); iz++)
                    {
                        var cz = (iz + 0.5) / 6;
                        if (Inside(vs, cx, cz)) cells.Add((ix, iz, iy));
                    }
                }
            }
        return cells;
    }

    public static bool Inside((double X, double Y, double Z)[] vs, double x, double z)
    {
        var c = false;
        var n = vs.Length;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            double xi = vs[i].X, zi = vs[i].Z, xj = vs[j].X, zj = vs[j].Z;
            if ((zi > z) != (zj > z) && x < (xj - xi) * (z - zi) / (zj - zi) + xi) c = !c;
        }
        return c;
    }

    public static Result Compare(HashSet<(int X, int Z, int Y)> stock, HashSet<(int X, int Z, int Y)> gen, int ytol = 1)
    {
        static bool Has(HashSet<(int, int, int)> s, (int X, int Z, int Y) c, int tol)
        {
            for (var d = -tol; d <= tol; d++) if (s.Contains((c.X, c.Z, c.Y + d))) return true;
            return false;
        }
        var tpR = stock.Count(c => Has(gen, c, ytol));
        var tpP = gen.Count(c => Has(stock, c, ytol));
        var s2 = stock.Select(c => (c.X, c.Z)).ToHashSet();
        var g2 = gen.Select(c => (c.X, c.Z)).ToHashSet();
        var inter = s2.Count(g2.Contains);
        return new Result(stock.Count / 36.0, gen.Count / 36.0, tpR / (double)Math.Max(1, stock.Count), tpP / (double)Math.Max(1, gen.Count),
            tpR / (double)Math.Max(1, stock.Count + gen.Count - tpR), inter / (double)Math.Max(1, s2.Count + g2.Count - inter));
    }

    /// <summary>Walkable area in m² (rasterised).</summary>
    public static double AreaM2(IEnumerable<VandTile> tiles) => Raster(tiles).Count / 36.0;
}
