namespace Cnr.NavGen.Nav;

/// <summary>Generator-side checks. libunity only checks magic, version and size and then trusts the data, so a
/// malformed tile would crash or misbehave on the phone instead of being rejected; nothing is written unless every
/// check passes (design §3.2, §3.5).</summary>
public static class VandValidate
{
    public const double TileWorld = 256 / 6.0;

    /// <summary>Errors of one encoded tile (empty = valid).</summary>
    public static List<string> Validate(byte[] blob)
    {
        VandTile t;
        try { t = Vand.Decode(blob); }
        catch (InvalidDataException e) { return [$"addTile reject: {e.Message}"]; }
        return Validate(t);
    }

    public static List<string> Validate(VandTile t)
    {
        var errs = new List<string>();
        var nv = t.VertCount;
        var np = t.Polys.Count;
        if (t.Layer != 0) errs.Add("layer != 0");
        if (nv > 0xffff) errs.Add("vertCount > 0xffff");
        if (np > 0xffff) errs.Add("polyCount > 0xffff (poly index is the low 16 bits of a ref)");
        if (t.DetailMeshes.Count != np) errs.Add("detailMeshCount != polyCount");
        if (t.BvTree.Count > 0 && t.BvTree.Count < 2 * np - 1) errs.Add("bv tree too small");
        double x0 = t.X * TileWorld, z0 = t.Y * TileWorld;
        (int Axis, double C) Side(int d) => d switch
        {
            0 => (0, x0 + TileWorld),
            2 => (2, z0 + TileWorld),
            4 => (0, x0),
            6 => (2, z0),
            _ => (-1, 0),
        };
        for (var a = 0; a < 3; a++)
            for (var i = 0; i < nv; i++)
            {
                double v = t.Verts[3 * i + a];
                if (v < t.BMin[a] - 1e-3 || v > t.BMax[a] + 1e-3) { errs.Add($"vertex outside header bounds axis {a}"); break; }
            }
        for (var pi = 0; pi < np; pi++)
        {
            var p = t.Polys[pi];
            int n = p.VertCount;
            if (n < 3 || n > Vand.MaxVertsPerPoly) { errs.Add($"poly {pi} vertCount {n}"); continue; }
            if (Enumerable.Range(0, n).Any(j => p.Verts[j] >= nv)) { errs.Add($"poly {pi} vert index out of range"); continue; }
            for (var j = n; j < Vand.MaxVertsPerPoly; j++)
                if (p.Verts[j] != 0 || p.Neis[j] != 0) { errs.Add($"poly {pi} unused slot {j} not 0"); break; }
            if (p.Flags != 1u << p.Area) errs.Add($"poly {pi} flags != 1<<area");
            if (p.Area != 0 || p.Type != 0 || p.Pad != 0) errs.Add($"poly {pi} area/type/pad not 0");
            var vs = Enumerable.Range(0, n).Select(j => t.Vert(p.Verts[j])).ToArray();
            double area2 = 0;
            for (var i = 0; i < n; i++) area2 += vs[i].X * vs[(i + 1) % n].Z - vs[(i + 1) % n].X * vs[i].Z;
            if (area2 >= 0) errs.Add($"poly {pi} winding (area2={area2})");
            for (var j = 0; j < n; j++)
            {
                var nb = p.Neis[j];
                if ((nb & Vand.ExtLink) != 0)
                {
                    var (ax, c) = Side(nb & 0xff);
                    if (ax < 0 || (nb & 0x7f00) != 0) { errs.Add($"poly {pi} bad ext dir {nb & 0xff}"); continue; }
                    var a = ax == 0 ? vs[j].X : vs[j].Z;
                    var b = ax == 0 ? vs[(j + 1) % n].X : vs[(j + 1) % n].Z;
                    if (Math.Abs(a - c) > 1e-3 || Math.Abs(b - c) > 1e-3) errs.Add($"poly {pi} ext edge {j} not on tile border");
                }
                else if (nb != 0)
                {
                    if (nb - 1 >= np) { errs.Add($"poly {pi} nei out of range"); continue; }
                    var q = t.Polys[nb - 1];
                    var e0 = p.Verts[(j + 1) % n];
                    var e1 = p.Verts[j];
                    var ok = false;
                    for (var i = 0; i < q.VertCount && q.VertCount <= Vand.MaxVertsPerPoly; i++)
                        if (q.Verts[i] == e0 && q.Verts[(i + 1) % q.VertCount] == e1) { ok = q.Neis[i] == pi + 1; break; }
                    if (!ok) errs.Add($"poly {pi} nei {j} not symmetric");
                }
            }
        }
        var ndv = t.DetailVerts.Length / 3;
        for (var pi = 0; pi < t.DetailMeshes.Count; pi++)
        {
            var d = t.DetailMeshes[pi];
            if ((long)d.TriBase + d.TriCount > t.DetailTris.Count || (long)d.VertBase + d.VertCount > ndv) errs.Add($"detail {pi} out of range");
        }
        if (t.BvTree.Count > 0)
        {
            var leaves = t.BvTree.Where(b => b.I >= 0 && (b.BMax[0] | b.BMax[1] | b.BMax[2]) != 0).Select(b => b.I).Order().ToList();
            if (!leaves.SequenceEqual(Enumerable.Range(0, np))) errs.Add("bv leaves do not cover polys exactly once");
        }
        return errs;
    }

    /// <summary>Errors of a tile set that belongs to one NavMeshData: duplicate (x, y) (libunity has no duplicate
    /// check) plus each tile's own errors.</summary>
    public static List<string> ValidateSet(IReadOnlyList<VandTile> tiles)
    {
        var errs = new List<string>();
        var dup = tiles.GroupBy(t => (t.X, t.Y)).Where(g => g.Count() > 1).ToList();
        foreach (var g in dup) errs.Add($"duplicate tile ({g.Key.X},{g.Key.Y})");
        foreach (var t in tiles) errs.AddRange(Validate(t).Select(e => $"tile ({t.X},{t.Y}): {e}"));
        return errs;
    }

    private static IEnumerable<(int Dir, double Lo, double Hi, double Y, int Poly)> ExtEdges(VandTile t)
    {
        for (var pi = 0; pi < t.Polys.Count; pi++)
        {
            var p = t.Polys[pi];
            int n = p.VertCount;
            for (var j = 0; j < n; j++)
            {
                var nb = p.Neis[j];
                if ((nb & Vand.ExtLink) == 0) continue;
                var d = nb & 0xff;
                var a = t.Vert(p.Verts[j]);
                var b = t.Vert(p.Verts[(j + 1) % n]);
                var (la, lb) = d is 0 or 4 ? (a.Z, b.Z) : (a.X, b.X);
                yield return (d, Math.Min(la, lb), Math.Max(la, lb), (a.Y + b.Y) / 2, pi);
            }
        }
    }

    /// <summary>Cross-tile check (warning only): every portal edge should overlap an opposite portal of the neighbour
    /// tile within the agent climb, as Detour's connectExtLinks needs. Stock map 33 has 2 unmatched slivers.</summary>
    public static List<string> ValidateMesh(IReadOnlyList<VandTile> tiles, double climb = 0.4)
    {
        var warns = new List<string>();
        var by = new Dictionary<(int, int), VandTile>();
        foreach (var t in tiles) if (!by.TryAdd((t.X, t.Y), t)) warns.Add("duplicate tile (x,y)");
        var edges = by.ToDictionary(kv => kv.Key, kv => ExtEdges(kv.Value).ToList());
        foreach (var ((x, y), _) in by)
            foreach (var (d, lo, hi, yy, pi) in edges[(x, y)])
            {
                var (sx, sy) = d switch { 0 => (1, 0), 2 => (0, 1), 4 => (-1, 0), _ => (0, -1) };
                if (!edges.TryGetValue((x + sx, y + sy), out var nbe)) { warns.Add($"tile {x},{y} poly {pi} ext dir {d}: no neighbour tile"); continue; }
                var opp = (d + 4) % 8;
                if (!nbe.Any(e => e.Dir == opp && Math.Min(hi, e.Hi) - Math.Max(lo, e.Lo) > 1e-3 && Math.Abs(e.Y - yy) <= climb))
                    warns.Add($"tile {x},{y} poly {pi} ext dir {d}: no matching portal");
            }
        return warns;
    }
}
