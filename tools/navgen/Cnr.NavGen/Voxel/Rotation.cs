namespace Cnr.NavGen.Voxel;

/// <summary>Voxel.Rotation → transform of the unit cell, as Voxel.RotationMatrix builds them (checked against an
/// emulation of its .cctor in the research, 24/24): p' = Rz(c)·Ry(b)·Rx(a)·(p − 0.5) + 0.5 for X{a}_Y{b}_Z{c}.</summary>
public static class Rotation
{
    private static readonly (int A, int B, int C)[] Euler =
    [
        (0, 0, 0), (0, 0, 90), (0, 0, 180), (0, 0, 270),
        (0, 90, 0), (0, 90, 90), (0, 90, 180), (0, 90, 270),
        (0, 180, 0), (0, 180, 90), (0, 180, 180), (0, 180, 270),
        (0, 270, 0), (0, 270, 90), (0, 270, 180), (0, 270, 270),
        (90, 0, 0), (90, 0, 90), (90, 0, 180), (90, 0, 270),
        (90, 180, 0), (90, 180, 90), (90, 180, 180), (90, 180, 270),
    ];

    public const int Count = 24;

    private static readonly int[][] Matrices = Euler.Select(e => Mul(Mul(Axis('z', e.C), Axis('y', e.B)), Axis('x', e.A))).ToArray();

    private static (int C, int S) CosSin(int deg) => (deg % 360) switch { 0 => (1, 0), 90 => (0, 1), 180 => (-1, 0), _ => (0, -1) };

    private static int[] Axis(char axis, int deg)
    {
        var (c, s) = CosSin(deg);
        return axis switch
        {
            'x' => [1, 0, 0, 0, c, -s, 0, s, c],
            'y' => [c, 0, s, 0, 1, 0, -s, 0, c],
            _ => [c, -s, 0, s, c, 0, 0, 0, 1],
        };
    }

    private static int[] Mul(int[] a, int[] b)
    {
        var r = new int[9];
        for (var i = 0; i < 3; i++)
            for (var j = 0; j < 3; j++)
                for (var k = 0; k < 3; k++) r[3 * i + j] += a[3 * i + k] * b[3 * k + j];
        return r;
    }

    /// <summary>The 3×3 integer rotation (row-major) of a rotation value; identity for 0 and unknown values.</summary>
    public static int[] Matrix(int rotation) => rotation > 0 && rotation < Count ? Matrices[rotation] : Matrices[0];

    /// <summary>Rotates cell-space points in place (xyz triples).</summary>
    public static void Apply(Span<double> pts, int rotation)
    {
        if (rotation <= 0 || rotation >= Count) return;
        var m = Matrices[rotation];
        for (var i = 0; i + 2 < pts.Length; i += 3)
        {
            double x = pts[i] - 0.5, y = pts[i + 1] - 0.5, z = pts[i + 2] - 0.5;
            pts[i] = m[0] * x + m[1] * y + m[2] * z + 0.5;
            pts[i + 1] = m[3] * x + m[4] * y + m[5] * z + 0.5;
            pts[i + 2] = m[6] * x + m[7] * y + m[8] * z + 0.5;
        }
    }
}

/// <summary>BlockDirection (byte 3 of a cell) → Rotation / state, as VE_Block_Extension::SetDirection (0x3D818F0) →
/// GetRotation (0x3D83F1C) / GetState (0x3D84418) compute them per descriptor class (tables re-decoded in the
/// research: packed constants and jump tables 0x12AE196 / 0x12AE1A0).</summary>
public static class BlockRules
{
    private static readonly Dictionary<int, int> Generic = new() { [0] = 12, [1] = 4, [2] = 8, [3] = 0 };
    private static readonly Dictionary<int, int> Stair = new() { [0] = 6, [1] = 14, [2] = 10, [3] = 2, [4] = 12, [5] = 4, [6] = 8 };
    private static readonly Dictionary<int, int> Door = new() { [0] = 4, [1] = 12, [2] = 0, [3] = 8, [4] = 0, [5] = 8, [6] = 12, [7] = 4 };
    private static readonly Dictionary<int, int> Sign = new() { [0] = 4, [1] = 12, [2] = 0, [3] = 8 };
    private static readonly Dictionary<int, int> Carpet = new() { [0] = 15, [1] = 5, [2] = 18, [3] = 22, [9] = 10 };
    private static readonly Dictionary<int, int> WallQuad = new() { [0] = 12, [1] = 4, [2] = 8, [8] = 16, [9] = 22 };
    private static readonly Dictionary<int, int> Rail = new() { [0] = 13, [1] = 7, [2] = 20, [3] = 16 };

    private static readonly HashSet<int> WallQuadIds =
    [
        0x6A, 0x1005, 0x100B, 0x100C, 0x100F, 0x1010, 0x1011, 0x1012, 0x1013, 0x1014, 0x1015,
        0x37, 0x137, 0x237, 0x75, 0x76, 0x77, 0x176, 0x177, 0x78, 0x178, 0x278, 0x4003,
    ];
    private static readonly HashSet<int> RailIds = [0x102A, 0x102B, 0x4002];

    public static int RotationOf(BlockDescriptor d, int direction)
    {
        static int Get(Dictionary<int, int> t, int dir) => t.GetValueOrDefault(dir, 0);
        return d.Shape switch
        {
            VoxelShape.Cube or VoxelShape.Terracotta or VoxelShape.Empty => Get(Generic, direction),
            VoxelShape.Slab => (d.Id | 0x100) == 0x111B ? Get(Carpet, direction) : Get(Generic, direction),
            VoxelShape.Door => Get(Door, direction),
            VoxelShape.Mesh => d.Id == 0x1043 ? Get(Stair, direction) : Get(Generic, direction),
            VoxelShape.Sign => Get(Sign, direction),
            VoxelShape.Quad => WallQuadIds.Contains(d.Id) ? Get(WallQuad, direction) : RailIds.Contains(d.Id) ? Get(Rail, direction) : 0,
            VoxelShape.Stair => Get(Stair, direction),
            _ => 0, // HalfCube, Cross, fences: no rotation from the direction byte
        };
    }

    /// <summary>HalfCube: direction 3 = upper half; Door: direction &gt; 3 = open.</summary>
    public static int StateOf(BlockDescriptor d, int direction) => d.Shape switch
    {
        VoxelShape.HalfCube => direction == 3 ? 1 : 0,
        VoxelShape.Door => direction > 3 ? 1 : 0,
        _ => 0,
    };
}
