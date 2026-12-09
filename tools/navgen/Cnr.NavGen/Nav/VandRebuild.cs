namespace Cnr.NavGen.Nav;

/// <summary>Regenerates the derived tile sections (detail meshes/tris and the BV tree) from header + verts + polys the
/// way the stock bake did; byte-identical on all 8 stock tiles of the game (design §3.4, measured in the research).</summary>
public static class VandRebuild
{
    /// <summary>Replaces DetailMeshes, DetailVerts, DetailTris and BvTree of <paramref name="t"/>.</summary>
    public static VandTile Rebuild(VandTile t)
    {
        BuildDetail(t);
        t.BvTree = BuildBvTree(t);
        return t;
    }

    private static double Dist2D((double X, double Y, double Z) a, (double X, double Y, double Z) b)
    {
        double dx = a.X - b.X, dz = a.Z - b.Z;
        return Math.Sqrt(dx * dx + dz * dz); // the old Recast vdist2: Euclidean, not squared
    }

    /// <summary>Recast triangulateHull in the form Unity 2022.3 uses for a flat poly without detail samples:
    /// hull = [n−1, 0, 1, …, n−2], start = hull[0], no shortest-ear search, advance by 2D Euclidean distance.
    /// Returns poly-local triangles with edge flags (2 bits per edge: ab, bc, ca; 1 = on the poly boundary).</summary>
    public static List<VandDetailTri> TriangulatePoly(IReadOnlyList<(double X, double Y, double Z)> vs)
    {
        var n = vs.Count;
        var hull = new int[n];
        hull[0] = n - 1;
        for (var i = 1; i < n; i++) hull[i] = i - 1;
        int Next(int i) => (i + 1) % n;
        int Prev(int i) => (i - 1 + n) % n;
        var tris = new List<(int A, int B, int C)>();
        int left = 1, right = n - 1;
        tris.Add((hull[0], hull[left], hull[right]));
        while (Next(left) != right)
        {
            int nl = Next(left), nr = Prev(right);
            var dl = Dist2D(vs[hull[left]], vs[hull[nl]]) + Dist2D(vs[hull[nl]], vs[hull[right]]);
            var dr = Dist2D(vs[hull[right]], vs[hull[nr]]) + Dist2D(vs[hull[left]], vs[hull[nr]]);
            if (dl < dr) { tris.Add((hull[left], hull[nl], hull[right])); left = nl; }
            else { tris.Add((hull[left], hull[nr], hull[right])); right = nr; }
        }
        int Ef(int a, int b) { var d = ((b - a) % n + n) % n; return d == 1 || d == n - 1 ? 1 : 0; }
        return tris.Select(x => new VandDetailTri((ushort)x.A, (ushort)x.B, (ushort)x.C,
            (ushort)(Ef(x.A, x.B) | Ef(x.B, x.C) << 2 | Ef(x.C, x.A) << 4))).ToList();
    }

    private static void BuildDetail(VandTile t)
    {
        t.DetailMeshes = [];
        t.DetailTris = [];
        t.DetailVerts = [];
        foreach (var p in t.Polys)
        {
            var vs = Enumerable.Range(0, p.VertCount).Select(j => t.Vert(p.Verts[j])).ToList();
            var tr = TriangulatePoly(vs);
            t.DetailMeshes.Add(new VandDetailMesh(0, (uint)t.DetailTris.Count, 0, (ushort)tr.Count));
            t.DetailTris.AddRange(tr);
        }
    }

    private sealed class BvItem
    {
        public readonly int[] BMin = new int[3];
        public readonly int[] BMax = new int[3];
        public int I;
    }

    private static int Clamp16(long x) => (int)Math.Max(0, Math.Min(0xffff, x));

    /// <summary>Quantized poly bounds. x/z: round-half-even((v − tile.bmin)·q); y: whole-unit slab
    /// 6·floor(ymin − bmin.y) .. 6·floor(ymax − bmin.y) + 6 (conservative; matches every stock leaf).</summary>
    private static BvItem Item(VandTile t, VandPoly p, int index)
    {
        double q = t.BvQuantFactor;
        var lo = new[] { double.MaxValue, double.MaxValue, double.MaxValue };
        var hi = new[] { double.MinValue, double.MinValue, double.MinValue };
        for (var j = 0; j < p.VertCount; j++)
        {
            var k = p.Verts[j];
            for (var a = 0; a < 3; a++)
            {
                double v = t.Verts[3 * k + a];
                lo[a] = Math.Min(lo[a], v); hi[a] = Math.Max(hi[a], v);
            }
        }
        for (var a = 0; a < 3; a++) { lo[a] -= t.BMin[a]; hi[a] -= t.BMin[a]; }
        var s = (int)Math.Round(q);
        var it = new BvItem { I = index };
        it.BMin[0] = Clamp16((long)Math.Round(lo[0] * q));
        it.BMin[1] = Clamp16((long)Math.Floor(lo[1] + 1e-4) * s);
        it.BMin[2] = Clamp16((long)Math.Round(lo[2] * q));
        it.BMax[0] = Clamp16((long)Math.Round(hi[0] * q));
        it.BMax[1] = Clamp16((long)Math.Floor(hi[1] + 1e-4) * s + s);
        it.BMax[2] = Clamp16((long)Math.Round(hi[2] * q));
        return it;
    }

    /// <summary>Detour createBVTree/subdivide with the MSVC CRT qsort (the stock assets were baked on Windows; qsort
    /// is not stable, so tie order matters). 2n−1 nodes, padded with zero nodes to 2n.</summary>
    public static List<VandBvNode> BuildBvTree(VandTile t)
    {
        var items = t.Polys.Select((p, i) => Item(t, p, i)).ToArray();
        var nodes = new List<VandBvNode>();
        if (items.Length > 0) Subdivide(items, 0, items.Length, nodes);
        while (nodes.Count < 2 * t.Polys.Count) nodes.Add(new VandBvNode());
        return nodes;
    }

    private static void Subdivide(BvItem[] items, int imin, int imax, List<VandBvNode> nodes)
    {
        var inum = imax - imin;
        var icur = nodes.Count;
        var node = new VandBvNode();
        nodes.Add(node);
        if (inum == 1)
        {
            var it = items[imin];
            for (var a = 0; a < 3; a++) { node.BMin[a] = (ushort)it.BMin[a]; node.BMax[a] = (ushort)it.BMax[a]; }
            node.I = it.I;
            return;
        }
        var bmin = new int[3];
        var bmax = new int[3];
        for (var a = 0; a < 3; a++)
        {
            bmin[a] = int.MaxValue; bmax[a] = int.MinValue;
            for (var k = imin; k < imax; k++) { bmin[a] = Math.Min(bmin[a], items[k].BMin[a]); bmax[a] = Math.Max(bmax[a], items[k].BMax[a]); }
            node.BMin[a] = (ushort)bmin[a]; node.BMax[a] = (ushort)bmax[a];
        }
        int dx = bmax[0] - bmin[0], dy = bmax[1] - bmin[1], dz = bmax[2] - bmin[2];
        var axis = 0;
        var m = dx;
        if (dy > m) { axis = 1; m = dy; }
        if (dz > m) axis = 2;
        MsvcQsort.Sort(items.AsSpan(imin, inum), x => x.BMin[axis]);
        var isplit = imin + inum / 2;
        Subdivide(items, imin, isplit, nodes);
        Subdivide(items, isplit, imax, nodes);
        node.I = -(nodes.Count - icur);
    }
}

/// <summary>Behavioural emulation of the Microsoft CRT qsort (median-of-three quicksort, selection "shortsort" for
/// partitions of 8 or fewer, explicit stack). Written from the published algorithm; used only so that BV trees match
/// tiles baked by a Windows editor.</summary>
public static class MsvcQsort
{
    private const int Cutoff = 8;

    public static void Sort<T>(Span<T> a, Func<T, int> key)
    {
        if (a.Length < 2) return;
        var stack = new Stack<(int, int)>();
        int lo = 0, hi = a.Length - 1;
        while (true)
        {
            var size = hi - lo + 1;
            if (size <= Cutoff)
            {
                while (hi > lo)
                {
                    var max = lo;
                    for (var p = lo + 1; p <= hi; p++) if (key(a[p]) > key(a[max])) max = p;
                    (a[max], a[hi]) = (a[hi], a[max]);
                    hi--;
                }
            }
            else
            {
                var mid = lo + size / 2;
                if (key(a[lo]) > key(a[mid])) (a[lo], a[mid]) = (a[mid], a[lo]);
                if (key(a[lo]) > key(a[hi])) (a[lo], a[hi]) = (a[hi], a[lo]);
                if (key(a[mid]) > key(a[hi])) (a[mid], a[hi]) = (a[hi], a[mid]);
                int loguy = lo, higuy = hi;
                while (true)
                {
                    if (mid > loguy) { do loguy++; while (loguy < mid && key(a[loguy]) <= key(a[mid])); }
                    if (mid <= loguy) { do loguy++; while (loguy <= hi && key(a[loguy]) <= key(a[mid])); }
                    do higuy--; while (higuy > mid && key(a[higuy]) > key(a[mid]));
                    if (higuy < loguy) break;
                    (a[loguy], a[higuy]) = (a[higuy], a[loguy]);
                    if (mid == higuy) mid = loguy;
                }
                higuy++;
                if (mid < higuy) { do higuy--; while (higuy > mid && key(a[higuy]) == key(a[mid])); }
                if (mid >= higuy) { do higuy--; while (higuy > lo && key(a[higuy]) == key(a[mid])); }
                if (higuy - lo >= hi - loguy)
                {
                    if (lo < higuy) stack.Push((lo, higuy));
                    if (loguy < hi) { lo = loguy; continue; }
                }
                else
                {
                    if (loguy < hi) stack.Push((loguy, hi));
                    if (lo < higuy) { hi = higuy; continue; }
                }
            }
            if (stack.Count == 0) break;
            (lo, hi) = stack.Pop();
        }
    }
}
