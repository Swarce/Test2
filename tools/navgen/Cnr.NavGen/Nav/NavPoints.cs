using Cnr.NavGen.Voxel;

namespace Cnr.NavGen.Nav;

/// <summary>Birth (spawn) marker blocks of the map data (design §4 step 2).</summary>
public static class BirthBlocks
{
    public static readonly IReadOnlyList<(string Name, int Id)> Lists =
    [
        ("cop", 0x8001), ("robber", 0x8002), ("solo", 0x8003), ("hider", 0x8008), ("seeker", 0x8009), ("human", 0x8017), ("zombie", 0x8117),
    ];

    /// <summary>Every birth id the generator anchors points to (the lists above plus 0x8005).</summary>
    public static readonly IReadOnlySet<int> All = Lists.Select(l => l.Id).Append(0x8005).ToHashSet();

    /// <summary>Floor points (cell + (0.5, 0, 0.5), world) of the cells holding <paramref name="ids"/>, in grid order.</summary>
    public static List<(int Id, double X, double Y, double Z)> Find(VoxelGrid g, IReadOnlySet<int> ids)
    {
        var r = new List<(int, double, double, double)>();
        for (var x = 0; x < g.SizeX; x++)
            for (var y = 0; y < g.SizeY; y++)
                for (var z = 0; z < g.SizeZ; z++)
                {
                    int id = g.Ids[g.Index(x, y, z)];
                    if (ids.Contains(id)) r.Add((id, x + g.OriginX + 0.5, y, z + g.OriginZ + 0.5));
                }
        return r;
    }
}

public sealed record NavPointsOptions
{
    public double Grid { get; init; } = 0.5;          // sample spacing (m)
    public double CoverSpacing { get; init; } = 7.0;  // min 3D spacing between cover points
    public double FillSpacing { get; init; } = 6.0;   // fill until every sample is this close to a point
    public int MaxPoints { get; init; } = 180;        // cnr_find_cover scans the first 192
    public double MinComponentM2 { get; init; } = 4.0;
    public double CoverEdgeDistance { get; init; } = 1.0;
    public double FillMinEdgeDistance { get; init; } = 0.3;
    public double Climb { get; init; } = 0.4;
    public static NavPointsOptions Default { get; } = new();
}

/// <summary>Generated NavPoints of one map. <see cref="Points"/> are world navmesh positions (y = nav surface); the
/// prefab child local position is <see cref="NavPoints.ToLocal"/> of each.</summary>
public sealed record NavPointsResult(IReadOnlyList<(double X, double Y, double Z)> Points, int CoverPoints, int Samples, int ComponentsKept,
    int ComponentsTotal, bool MainFromBirths, double KeptM2, double TotalM2, double MaxNearest, double FractionWithin10, double FractionWithin25);

/// <summary>NavPoints generation (design §4; port of the research prototype navpoints.py, deterministic with a fixed
/// seed per map): points on the components the birth blocks stand on, a wall-hugging cover subset first, then
/// farthest-point fill until every reachable sample is within 6 m of a point, capped at 180.</summary>
public static class NavPoints
{
    /// <summary>NewMapEngineOffsetXYZ component (0x34AC7A4 = fmov 0.5 ×3): the prefab is instantiated there.</summary>
    public const double EngineOffset = 0.5;
    public const double NavAboveTop = 1.0 / 12.0;

    /// <summary>World navmesh point → NavPoint localPosition (block top, minus the instantiate offset).</summary>
    public static (float X, float Y, float Z) ToLocal((double X, double Y, double Z) p) =>
        ((float)(p.X - EngineOffset), (float)(p.Y - NavAboveTop - EngineOffset), (float)(p.Z - EngineOffset));

    public static NavPointsResult Generate(NavGraph graph, VoxelGrid grid, BlockTable blocks, int seed, NavPointsOptions? options = null)
    {
        var o = options ?? NavPointsOptions.Default;
        var P = graph.Polys;
        var comp = graph.Component;
        var area = graph.ComponentArea;

        var main = new HashSet<int>();
        var births = BirthBlocks.Find(grid, BirthBlocks.All);
        foreach (var (_, sx, sy, sz) in births)
            for (var gi = 0; gi < P.Count; gi++)
                if (P[gi].Contains(sx, sy, sz, 1.0)) main.Add(comp[gi]);
        var fromBirths = main.Count > 0;
        if (!fromBirths && area.Count > 0)
            main.Add(area.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).First().Key);
        var keep = main.Where(c => area[c] >= o.MinComponentM2).ToHashSet();

        // samples (0.5 m grid inside each kept poly, at the poly's y) and boundary edges (nei 0) of the kept polys
        var S = new List<(double X, double Y, double Z)>();
        var edges = new List<(double Ax, double Az, double Bx, double Bz, double Y)>();
        for (var gi = 0; gi < P.Count; gi++)
        {
            if (!keep.Contains(comp[gi])) continue;
            var vs = P[gi].Verts;
            Samples(vs, o.Grid, S);
            for (var j = 0; j < vs.Length; j++)
                if (P[gi].Neis[j] == 0)
                {
                    var (a, b) = (vs[j], vs[(j + 1) % vs.Length]);
                    edges.Add((a.X, a.Z, b.X, b.Z, a.Y));
                }
        }
        var keptM2 = keep.Sum(c => area[c]);
        var totalM2 = area.Values.Sum();
        if (S.Count == 0) return new NavPointsResult([], 0, 0, keep.Count, area.Count, fromBirths, keptM2, totalM2, double.PositiveInfinity, 0, 0);

        // distance from each sample to the nearest boundary edge on its level (only distances up to the cover radius
        // matter: farther is "far"), and that edge's outward normal (polys wind clockwise seen from above: outward is
        // the left normal (−dz, dx))
        var reach = Math.Max(o.CoverEdgeDistance, o.FillMinEdgeDistance);
        var cell = Math.Max(reach, 0.5);
        var hash = new Dictionary<(int, int), List<int>>();
        for (var e = 0; e < edges.Count; e++)
        {
            var (ax, az, bx, bz, _) = edges[e];
            int x0 = (int)Math.Floor(Math.Min(ax, bx) / cell), x1 = (int)Math.Floor(Math.Max(ax, bx) / cell);
            int z0 = (int)Math.Floor(Math.Min(az, bz) / cell), z1 = (int)Math.Floor(Math.Max(az, bz) / cell);
            for (var cx = x0; cx <= x1; cx++)
                for (var cz = z0; cz <= z1; cz++)
                {
                    if (!hash.TryGetValue((cx, cz), out var l)) hash[(cx, cz)] = l = [];
                    l.Add(e);
                }
        }
        var dist = new double[S.Count];
        var nrm = new (double X, double Z)[S.Count];
        for (var i = 0; i < S.Count; i++)
        {
            var (px, py, pz) = S[i];
            var best = double.PositiveInfinity;
            var bestE = int.MaxValue;
            int ccx = (int)Math.Floor(px / cell), ccz = (int)Math.Floor(pz / cell);
            for (var cx = ccx - 1; cx <= ccx + 1; cx++)
                for (var cz = ccz - 1; cz <= ccz + 1; cz++)
                {
                    if (!hash.TryGetValue((cx, cz), out var l)) continue;
                    foreach (var e in l)
                    {
                        var (ax, az, bx, bz, ey) = edges[e];
                        if (Math.Abs(py - ey) >= 0.5) continue;
                        double dx = bx - ax, dz = bz - az;
                        var l2 = Math.Max(dx * dx + dz * dz, 1e-9);
                        var t = Math.Clamp(((px - ax) * dx + (pz - az) * dz) / l2, 0, 1);
                        var d = Math.Sqrt((px - (ax + t * dx)) * (px - (ax + t * dx)) + (pz - (az + t * dz)) * (pz - (az + t * dz)));
                        if (d < best || (d == best && e < bestE)) { best = d; bestE = e; }
                    }
                }
            if (best > reach) { dist[i] = double.PositiveInfinity; continue; }
            dist[i] = best;
            var (eax, eaz, ebx, ebz, _) = edges[bestE];
            double ex = ebx - eax, ez = ebz - eaz;
            var len = Math.Max(Math.Sqrt(ex * ex + ez * ez), 1e-9);
            nrm[i] = (-ez / len, ex / len);
        }

        bool Solid(int wx, int wy, int wz)
        {
            int x = wx - grid.OriginX, z = wz - grid.OriginZ;
            if (!grid.InRange(x, wy, z)) return false;
            return blocks.Resolve(grid.Ids[grid.Index(x, wy, z)])?.IsCollidable == true;
        }
        bool WallAt(double x, double y, double z, double nx, double nz)
        {
            var top = y - NavAboveTop;
            foreach (var h in (ReadOnlySpan<double>)[0.5, 1.5])
                if (!Solid((int)Math.Floor(x + nx * 0.9), (int)Math.Floor(top + h), (int)Math.Floor(z + nz * 0.9))) return false;
            return true;
        }

        var rng = new SplitMix64((ulong)seed);
        var pts = new List<(double X, double Y, double Z)>();
        static double D2((double X, double Y, double Z) a, (double X, double Y, double Z) b) =>
            (a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y) + (a.Z - b.Z) * (a.Z - b.Z);

        // pass 1: cover candidates = samples near a boundary whose far side is a wall, random order, spaced
        var near = Enumerable.Range(0, S.Count).Where(i => dist[i] <= o.CoverEdgeDistance).ToArray();
        rng.Shuffle(near);
        foreach (var i in near)
        {
            if (pts.Count >= o.MaxPoints / 2) break;
            var s = S[i];
            if (!WallAt(s.X, s.Y, s.Z, nrm[i].X, nrm[i].Z)) continue;
            if (pts.All(q => D2(s, q) >= o.CoverSpacing * o.CoverSpacing)) pts.Add(s);
        }
        var cover = pts.Count;

        // pass 2: farthest-point sampling over samples away from the boundary
        var cand = Enumerable.Range(0, S.Count).Where(i => dist[i] >= o.FillMinEdgeDistance).ToArray();
        if (cand.Length == 0) cand = Enumerable.Range(0, S.Count).ToArray();
        var dmin = new double[cand.Length];
        if (pts.Count == 0)
        {
            var c0 = S[cand[rng.Next(cand.Length)]];
            pts.Add(c0);
        }
        for (var k = 0; k < cand.Length; k++)
        {
            var best = double.PositiveInfinity;
            foreach (var q in pts) best = Math.Min(best, D2(S[cand[k]], q));
            dmin[k] = Math.Sqrt(best);
        }
        while (pts.Count < o.MaxPoints)
        {
            var far = 0;
            for (var k = 1; k < cand.Length; k++) if (dmin[k] > dmin[far]) far = k;
            if (dmin[far] < o.FillSpacing) break;
            var p = S[cand[far]];
            pts.Add(p);
            for (var k = 0; k < cand.Length; k++) dmin[k] = Math.Min(dmin[k], Math.Sqrt(D2(S[cand[k]], p)));
        }

        // coverage of every reachable sample
        double maxNearest = 0;
        int within10 = 0, within25 = 0;
        foreach (var s in S)
        {
            var best = double.PositiveInfinity;
            foreach (var q in pts) best = Math.Min(best, D2(s, q));
            var d = Math.Sqrt(best);
            maxNearest = Math.Max(maxNearest, d);
            if (d < 10) within10++;
            if (d < 25) within25++;
        }
        return new NavPointsResult(pts, cover, S.Count, keep.Count, area.Count, fromBirths, keptM2, totalM2, maxNearest,
            within10 / (double)S.Count, within25 / (double)S.Count);
    }

    private static void Samples((double X, double Y, double Z)[] vs, double grid, List<(double, double, double)> output)
    {
        double minX = vs.Min(v => v.X), maxX = vs.Max(v => v.X), minZ = vs.Min(v => v.Z), maxZ = vs.Max(v => v.Z);
        var x0 = Math.Floor(minX / grid) * grid + grid / 2;
        var z0 = Math.Floor(minZ / grid) * grid + grid / 2;
        for (var x = x0; x < maxX; x += grid)
            for (var z = z0; z < maxZ; z += grid)
                if (Coverage.Inside(vs, x, z)) output.Add((x, vs[0].Y, z));
    }
}

/// <summary>Small explicit PRNG (SplitMix64) so the generated points do not depend on a runtime's Random.</summary>
public sealed class SplitMix64(ulong seed)
{
    private ulong _s = seed;

    public ulong NextU64()
    {
        var z = _s += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    /// <summary>Uniform integer in [0, n).</summary>
    public int Next(int n) => n <= 0 ? throw new ArgumentOutOfRangeException(nameof(n)) : (int)(NextU64() % (ulong)n);

    public void Shuffle<T>(T[] a)
    {
        for (var i = a.Length - 1; i > 0; i--)
        {
            var j = Next(i + 1);
            (a[i], a[j]) = (a[j], a[i]);
        }
    }
}
