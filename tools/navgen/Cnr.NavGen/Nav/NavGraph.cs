namespace Cnr.NavGen.Nav;

/// <summary>A polygon of a set of tiles, in world coordinates.</summary>
public sealed record NavPoly(int Tile, int Index, (double X, double Y, double Z)[] Verts, ushort[] Neis)
{
    /// <summary>Shoelace area on xz.</summary>
    public double Area
    {
        get
        {
            var s = 0.0;
            for (var i = 0; i < Verts.Length; i++)
            {
                var (a, b) = (Verts[i], Verts[(i + 1) % Verts.Length]);
                s += a.X * b.Z - b.X * a.Z;
            }
            return Math.Abs(s) / 2;
        }
    }

    /// <summary>True when (x, z) is inside on xz and the poly is within <paramref name="dy"/> of y (its first vertex).</summary>
    public bool Contains(double x, double y, double z, double dy) => Math.Abs(Verts[0].Y - y) <= dy && Coverage.Inside(Verts, x, z);
}

/// <summary>Poly connectivity of a navmesh (design §4 step 1): internal neighbours, plus cross-tile portals on the
/// same border coordinate whose spans overlap and whose heights differ by at most the agent climb. Union-find gives
/// the components (what an agent can walk between without off-mesh links).</summary>
public sealed class NavGraph
{
    public IReadOnlyList<NavPoly> Polys { get; }
    /// <summary>Component id per poly (a representative poly index).</summary>
    public int[] Component { get; }
    public IReadOnlyDictionary<int, double> ComponentArea { get; }

    private NavGraph(List<NavPoly> polys, int[] comp)
    {
        Polys = polys;
        Component = comp;
        var area = new Dictionary<int, double>();
        for (var i = 0; i < polys.Count; i++) area[comp[i]] = area.GetValueOrDefault(comp[i]) + polys[i].Area;
        ComponentArea = area;
    }

    public static NavGraph Build(IReadOnlyList<VandTile> tiles, double climb = 0.4)
    {
        var polys = new List<NavPoly>();
        var first = new int[tiles.Count];
        for (var ti = 0; ti < tiles.Count; ti++)
        {
            first[ti] = polys.Count;
            var t = tiles[ti];
            for (var pi = 0; pi < t.Polys.Count; pi++)
            {
                var p = t.Polys[pi];
                polys.Add(new NavPoly(ti, pi, Enumerable.Range(0, p.VertCount).Select(j => t.Vert(p.Verts[j])).ToArray(), p.Neis[..p.VertCount]));
            }
        }
        var parent = Enumerable.Range(0, polys.Count).ToArray();
        int Find(int a)
        {
            while (parent[a] != a) { parent[a] = parent[parent[a]]; a = parent[a]; }
            return a;
        }
        void Union(int a, int b)
        {
            a = Find(a); b = Find(b);
            if (a != b) parent[a] = b;
        }
        var portals = new Dictionary<(int Axis, long Coord), List<(int Poly, double Lo, double Hi, double Y)>>();
        for (var gi = 0; gi < polys.Count; gi++)
        {
            var p = polys[gi];
            for (var j = 0; j < p.Neis.Length; j++)
            {
                var nb = p.Neis[j];
                if (nb >= 1 && nb <= 0x7fff)
                {
                    if (nb - 1 >= tiles[p.Tile].Polys.Count) throw new InvalidDataException($"tile {p.Tile} poly {p.Index}: neighbour {nb} out of range");
                    Union(gi, first[p.Tile] + nb - 1);
                }
                else if ((nb & Vand.ExtLink) != 0)
                {
                    var (a, b) = (p.Verts[j], p.Verts[(j + 1) % p.Verts.Length]);
                    var d = nb & 0xff;
                    var axis = d is 0 or 4 ? 0 : 2;
                    var coord = (long)Math.Round((axis == 0 ? a.X : a.Z) * 1000, MidpointRounding.ToEven);
                    var (la, lb) = axis == 0 ? (a.Z, b.Z) : (a.X, b.X);
                    if (!portals.TryGetValue((axis, coord), out var list)) portals[(axis, coord)] = list = [];
                    list.Add((gi, Math.Min(la, lb), Math.Max(la, lb), (a.Y + b.Y) / 2));
                }
            }
        }
        foreach (var list in portals.Values)
            for (var i = 0; i < list.Count; i++)
                for (var k = i + 1; k < list.Count; k++)
                {
                    var (g1, l1, h1, y1) = list[i];
                    var (g2, l2, h2, y2) = list[k];
                    if (polys[g1].Tile != polys[g2].Tile && Math.Min(h1, h2) - Math.Max(l1, l2) > 0.01 && Math.Abs(y1 - y2) <= climb) Union(g1, g2);
                }
        var comp = new int[polys.Count];
        for (var i = 0; i < comp.Length; i++) comp[i] = Find(i);
        return new NavGraph(polys, comp);
    }

    /// <summary>Component of the first poly (in tile, poly order) that holds the floor point, or null (off the mesh).</summary>
    public int? ComponentAt(double x, double y, double z, double dy = 1.0)
    {
        for (var i = 0; i < Polys.Count; i++)
            if (Polys[i].Contains(x, y, z, dy)) return Component[i];
        return null;
    }
}
