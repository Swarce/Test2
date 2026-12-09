namespace Cnr.NavGen.Nav;

/// <summary>NavMeshData m_SourceBounds in world units: the AABB of the collidable non-marker voxels after the y=0 drop
/// and the world clip, max = last cell + 1 (design §1.4). Cell coordinates are whole numbers.</summary>
public readonly record struct SourceBounds(int MinX, int MinY, int MinZ, int MaxX, int MaxY, int MaxZ)
{
    /// <summary>The stored form: AABB centre and extent (f32).</summary>
    public (float Cx, float Cy, float Cz, float Ex, float Ey, float Ez) CenterExtent =>
        ((MinX + MaxX) / 2f, (MinY + MaxY) / 2f, (MinZ + MaxZ) / 2f, (MaxX - MinX) / 2f, (MaxY - MinY) / 2f, (MaxZ - MinZ) / 2f);

    /// <summary>From a stored centre/extent pair; null when the values are not whole cell coordinates.</summary>
    public static SourceBounds? FromCenterExtent(float cx, float cy, float cz, float ex, float ey, float ez)
    {
        static int? I(double v) => Math.Abs(v - Math.Round(v)) < 1e-4 ? (int)Math.Round(v) : null;
        var v = new[] { I(cx - ex), I(cy - ey), I(cz - ez), I(cx + ex), I(cy + ey), I(cz + ez) };
        if (v.Any(x => x is null)) return null;
        return new SourceBounds(v[0]!.Value, v[1]!.Value, v[2]!.Value, v[3]!.Value, v[4]!.Value, v[5]!.Value);
    }

    public override string ToString() => $"({MinX},{MinY},{MinZ})-({MaxX},{MaxY},{MaxZ})";
}
