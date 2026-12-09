using Cnr.NavGen.Nav;

namespace Cnr.NavGen.Voxel;

/// <summary>How the collision soup is built from the voxels.</summary>
public sealed record CollisionOptions
{
    /// <summary>Shapes built with the research prototype's box approximation instead of their exact collider:
    /// HalfCube = lower half (state ignored), Slab = unrotated slab box, everything else = a full unit cube (culled like
    /// one). The regression rule (design §1.3): a shape that breaks the map-1 assertions falls back to its box here.</summary>
    public IReadOnlySet<VoxelShape> BoxShapes { get; init; } = new HashSet<VoxelShape>();
    /// <summary>A floor whose cell above is liquid gets unwalkable triangles (no walking along the bottom of water).</summary>
    public bool LiquidFloorsUnwalkable { get; init; } = true;
    /// <summary>Stock rule: air walls (0x1040) are collidable cubes with walkable tops. False = unwalkable tops (a later,
    /// user-decided variant).</summary>
    public bool AirWallTopsWalkable { get; init; } = true;

    /// <summary>Exact colliders for every shape (research comparison only: exact Fence_2 rails make Recast emit
    /// zero-area polys on maps 10, 32 and 51, which validation rejects).</summary>
    public static CollisionOptions Exact { get; } = new();

    /// <summary>What the generator uses: exact colliders, except Fence_2, which falls back to its box (design §1.3
    /// fallback rule: its thin rails at y .2-.4/.6-.8 produce degenerate polys).</summary>
    public static CollisionOptions Default { get; } = new() { BoxShapes = new HashSet<VoxelShape> { VoxelShape.Fence2 } };

    /// <summary>The research prototype's geometry (byte-identical map-1 tiles were first measured with it).</summary>
    public static CollisionOptions Prototype { get; } = new()
    {
        BoxShapes = Enum.GetValues<VoxelShape>().ToHashSet(),
        LiquidFloorsUnwalkable = false,
    };
}

/// <summary>Collision triangle soup of a decoded map, in world coordinates (= cell coordinates), with a per-triangle
/// area mask for Recast (design §1.3).</summary>
public sealed class CollisionMesh
{
    public required float[] Verts { get; init; }
    public required int[] Tris { get; init; }
    public required byte[] Areas { get; init; }
    public required SourceBounds Bounds { get; init; }
    public int TriangleCount => Tris.Length / 3;

    // unit-cube faces (−x, +x, −y, +y, −z, +z), outward winding; triangles (0,1,2) and (0,2,3)
    private static readonly (int Dx, int Dy, int Dz, int[] Quad)[] Faces =
    [
        (-1, 0, 0, [0, 0, 0, 0, 0, 1, 0, 1, 1, 0, 1, 0]),
        (1, 0, 0, [1, 0, 1, 1, 0, 0, 1, 1, 0, 1, 1, 1]),
        (0, -1, 0, [0, 0, 0, 1, 0, 0, 1, 0, 1, 0, 0, 1]),
        (0, 1, 0, [0, 1, 1, 1, 1, 1, 1, 1, 0, 0, 1, 0]),
        (0, 0, -1, [1, 0, 0, 0, 0, 0, 0, 1, 0, 1, 1, 0]),
        (0, 0, 1, [0, 0, 1, 1, 0, 1, 1, 1, 1, 0, 1, 1]),
    ];

    private sealed class Builder
    {
        public readonly List<float> V = [];
        public readonly List<int> T = [];
        public readonly List<byte> A = [];

        public void Tri(double ax, double ay, double az, double bx, double by, double bz, double cx, double cy, double cz, int ox, int oy, int oz, byte area)
        {
            var b = V.Count / 3;
            V.Add((float)ax + ox); V.Add((float)ay + oy); V.Add((float)az + oz);
            V.Add((float)bx + ox); V.Add((float)by + oy); V.Add((float)bz + oz);
            V.Add((float)cx + ox); V.Add((float)cy + oy); V.Add((float)cz + oz);
            T.Add(b); T.Add(b + 1); T.Add(b + 2);
            A.Add(area);
        }

        /// <summary>Adds cell-space triangles (9 doubles each) at cell (x, y, z).</summary>
        public void Add(ReadOnlySpan<double> t, int x, int y, int z, byte area)
        {
            for (var i = 0; i + 8 < t.Length; i += 9) Tri(t[i], t[i + 1], t[i + 2], t[i + 3], t[i + 4], t[i + 5], t[i + 6], t[i + 7], t[i + 8], x, y, z, area);
        }
    }

    /// <summary>12 triangles of an axis-aligned box in cell space.</summary>
    public static double[] Box(double x0, double y0, double z0, double x1, double y1, double z1)
    {
        var mn = new[] { x0, y0, z0 };
        var mx = new[] { x1, y1, z1 };
        var r = new double[6 * 2 * 9];
        var o = 0;
        foreach (var (_, _, _, q) in Faces)
        {
            foreach (var corner in (ReadOnlySpan<int>)[0, 1, 2, 0, 2, 3])
                for (var a = 0; a < 3; a++) r[o++] = q[3 * corner + a] != 0 ? mx[a] : mn[a];
        }
        return r;
    }

    private sealed class Classifier
    {
        public readonly VoxelGrid G;
        public readonly BlockDescriptor?[] Desc;     // per cell
        public readonly bool[] Full;                 // culls like a full cube
        public readonly bool[] Solid;                // collidable
        public readonly bool[] Liquid;

        public Classifier(VoxelGrid g, BlockTable table, CollisionOptions o)
        {
            G = g;
            var n = g.Ids.Length;
            Desc = new BlockDescriptor?[n];
            Full = new bool[n]; Solid = new bool[n]; Liquid = new bool[n];
            var cache = new Dictionary<ushort, BlockDescriptor?>();
            for (var i = 0; i < n; i++)
            {
                var id = g.Ids[i];
                if (id == 0) continue;
                if (!cache.TryGetValue(id, out var d)) cache[id] = d = table.Resolve(id);
                if (d is null) continue;
                Desc[i] = d;
                Solid[i] = d.IsCollidable;
                Liquid[i] = d.IsLiquid;
                Full[i] = d.IsCollidable && (d.Shape is VoxelShape.Cube or VoxelShape.Terracotta
                    || (o.BoxShapes.Contains(d.Shape) && d.Shape is not (VoxelShape.HalfCube or VoxelShape.Slab)));
            }
        }

        public bool FullAt(int x, int y, int z) => G.InRange(x, y, z) && Full[G.Index(x, y, z)];
        public bool LiquidAt(int x, int y, int z) => G.InRange(x, y, z) && Liquid[G.Index(x, y, z)];
        public BlockDescriptor? At(int x, int y, int z) => G.InRange(x, y, z) ? Desc[G.Index(x, y, z)] : null;
    }

    public static CollisionMesh Build(VoxelGrid g, BlockTable table, CollisionOptions? options = null)
    {
        var o = options ?? CollisionOptions.Exact;
        var c = new Classifier(g, table, o);
        var b = new Builder();
        int minX = int.MaxValue, minY = int.MaxValue, minZ = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue, maxZ = int.MinValue;
        for (var x = 0; x < g.SizeX; x++)
            for (var y = 0; y < g.SizeY; y++)
                for (var z = 0; z < g.SizeZ; z++)
                {
                    var i = g.Index(x, y, z);
                    if (!c.Solid[i]) continue;
                    var d = c.Desc[i]!;
                    int wx = x + g.OriginX, wy = y, wz = z + g.OriginZ;
                    minX = Math.Min(minX, wx); minY = Math.Min(minY, wy); minZ = Math.Min(minZ, wz);
                    maxX = Math.Max(maxX, wx + 1); maxY = Math.Max(maxY, wy + 1); maxZ = Math.Max(maxZ, wz + 1);
                    var underLiquid = o.LiquidFloorsUnwalkable && c.LiquidAt(x, y + 1, z);
                    var area = underLiquid ? RecastBuild.Unwalkable : RecastBuild.WalkableCandidate;
                    if (c.Full[i])
                    {
                        var topArea = area;
                        if (!o.AirWallTopsWalkable && d.Id == BlockTable.AirWall) topArea = RecastBuild.Unwalkable;
                        foreach (var (dx, dy, dz, q) in Faces)
                        {
                            if (c.FullAt(x + dx, y + dy, z + dz)) continue;
                            var a = dy == 1 ? topArea : area;
                            b.Tri(q[0], q[1], q[2], q[3], q[4], q[5], q[6], q[7], q[8], wx, wy, wz, a);
                            b.Tri(q[0], q[1], q[2], q[6], q[7], q[8], q[9], q[10], q[11], wx, wy, wz, a);
                        }
                        continue;
                    }
                    var t = ShapeTriangles(c, d, x, y, z, g.Dirs[i], o);
                    if (t is not null) b.Add(t, wx, wy, wz, area);
                }
        if (minX == int.MaxValue) throw new InvalidDataException("the map has no collidable blocks");
        return new CollisionMesh
        {
            Verts = b.V.ToArray(), Tris = b.T.ToArray(), Areas = b.A.ToArray(),
            Bounds = new SourceBounds(minX, minY, minZ, maxX, maxY, maxZ),
        };
    }

    private static double[] Concat(params double[][] parts) => parts.SelectMany(p => p).ToArray();

    /// <summary>Cell-space triangles of one non-full-cube block (design §1.3 / nav_voxel §5).</summary>
    private static double[]? ShapeTriangles(Classifier c, BlockDescriptor d, int x, int y, int z, int direction, CollisionOptions o)
    {
        if (o.BoxShapes.Contains(d.Shape))
        {
            return d.Shape switch
            {
                VoxelShape.HalfCube => Box(0, 0, 0, 1, 0.5, 1),
                VoxelShape.Slab => Box(d.SlabMin.X, d.SlabMin.Y, d.SlabMin.Z, d.SlabMax.X, d.SlabMax.Y, d.SlabMax.Z),
                _ => Box(0, 0, 0, 1, 1, 1), // not reached: boxed shapes are full cubes
            };
        }
        var rot = BlockRules.RotationOf(d, direction);
        double[]? t;
        switch (d.Shape)
        {
            case VoxelShape.HalfCube:
                {
                    var lo = BlockRules.StateOf(d, direction) == 1 ? 0.5 : 0.0;
                    return Box(0, lo, 0, 1, lo + 0.5, 1);
                }
            case VoxelShape.Slab:
            case VoxelShape.Door:
                t = Box(d.SlabMin.X, d.SlabMin.Y, d.SlabMin.Z, d.SlabMax.X, d.SlabMax.Y, d.SlabMax.Z);
                break;
            case VoxelShape.Stair:
                t = Concat(Box(0, 0, 0, 1, 0.5, 1), Box(0, 0.5, 0, 1, 1, 0.5));
                break;
            case VoxelShape.Quad:
                t = [1, 0, .99, 0, 0, .99, 0, 1, .99, 1, 0, .99, 0, 1, .99, 1, 1, .99];
                break;
            case VoxelShape.Mesh:
                if (d.MeshTriangles is null) return null;
                t = d.MeshTriangles.Select((v, k) => (double)v + (k % 3) switch { 0 => d.Offset.X, 1 => d.Offset.Y, _ => d.Offset.Z }).ToArray();
                break;
            case VoxelShape.Fence1:
            case VoxelShape.Fence2:
            case VoxelShape.Fence3:
                return Fence(c, d, x, y, z);
            case VoxelShape.Sign:
                t = Box(0, 0.25, 0.875, 1, 0.75, 1);
                break;
            default:
                return null;
        }
        Rotation.Apply(t, rot);
        return t;
    }

    /// <summary>Post plus arms toward connecting neighbours (same fence shape or a full cube; the connection rule is
    /// inferred).</summary>
    private static double[] Fence(Classifier c, BlockDescriptor d, int x, int y, int z)
    {
        bool Conn(int dx, int dz)
        {
            var n = c.At(x + dx, y, z + dz);
            return n is not null && n.Collision && (n.Shape == d.Shape || n.Shape is VoxelShape.Cube or VoxelShape.Terracotta);
        }
        bool left = Conn(-1, 0), right = Conn(1, 0), back = Conn(0, -1), forward = Conn(0, 1);
        var parts = new List<double[]>();
        (double, double)[] rails;
        double t0, t1;
        if (d.Shape is VoxelShape.Fence1 or VoxelShape.Fence2)
        {
            parts.Add(Box(.4, 0, .4, .6, 1, .6));
            rails = d.Shape == VoxelShape.Fence1 ? [(.4, .6)] : [(.2, .4), (.6, .8)];
            (t0, t1) = d.Shape == VoxelShape.Fence1 ? (.4, .6) : (.45, .55);
        }
        else
        {
            rails = [(0.0, 1.0)];
            (t0, t1) = (.46875, .53125);
        }
        double x0 = left ? 0 : .5, x1 = right ? 1 : .5, z0 = back ? 0 : .5, z1 = forward ? 1 : .5;
        if (d.Shape == VoxelShape.Fence3 && !(left || right || back || forward)) (x0, x1, z0, z1) = (0, 1, 0, 1);
        foreach (var (y0, y1) in rails)
        {
            if (x1 - x0 > 1e-6) parts.Add(Box(x0, y0, t0, x1, y1, t1));
            if (z1 - z0 > 1e-6) parts.Add(Box(t0, y0, z0, t1, y1, z1));
        }
        return parts.SelectMany(p => p).ToArray();
    }
}
