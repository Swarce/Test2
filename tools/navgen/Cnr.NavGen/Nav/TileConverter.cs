namespace Cnr.NavGen.Nav;

/// <summary>rcPolyMesh tile → Unity "VAND" tile (design §1.6), then <see cref="VandRebuild"/> fills the detail and BV
/// sections.</summary>
public static class TileConverter
{
    /// <summary>Recast portal side (0 = −x, 1 = +z, 2 = +x, 3 = −z) → Unity/Detour side code (dtCreateNavMeshData's
    /// mapping, which libunity's addTile table {0,7,2,7,4,7,6} expects).</summary>
    private static readonly ushort[] PortalDir = [4, 2, 0, 6];

    public static float TileBorder(int k) => (float)(k * 256 / 6.0);

    public static VandTile Convert(PolyMeshTile pm, SourceBounds src, RecastSettings s)
    {
        if (pm.Nvp > Vand.MaxVertsPerPoly) throw new InvalidOperationException("polys with more than 6 verts");
        var t = new VandTile { X = pm.TileX, Y = pm.TileZ, Layer = 0, BvQuantFactor = (float)(1 / (double)s.CellSize) };
        // Detour arithmetic, in f32: v = bmin + iv * cs|ch with the polymesh's own f32 cs/ch.
        var nv = pm.VertCount;
        var verts = new float[nv * 3];
        for (var i = 0; i < nv; i++)
        {
            verts[3 * i] = pm.BMinX + pm.Verts[3 * i] * pm.Cs;
            verts[3 * i + 1] = pm.BMinY + pm.Verts[3 * i + 1] * pm.Ch;
            verts[3 * i + 2] = pm.BMinZ + pm.Verts[3 * i + 2] * pm.Cs;
            foreach (var a in (ReadOnlySpan<int>)[0, 2])
            {
                double v = verts[3 * i + a];
                var k = (int)Math.Round(v / VandValidate.TileWorld, MidpointRounding.ToEven);
                var border = TileBorder(k);
                if (Math.Abs(v - border) < 1e-3) verts[3 * i + a] = border; // stock: border verts are exactly f32(k·TS)
            }
        }
        t.Verts = verts;
        var nvp = pm.Nvp;
        for (var pi = 0; pi < pm.PolyCount; pi++)
        {
            var b = pi * 2 * nvp;
            var p = new VandPoly { Flags = 1, Area = 0, Type = 0, Pad = 0 };
            var n = 0;
            for (var j = 0; j < nvp; j++)
            {
                var v = pm.Polys[b + j];
                if (v == 0xffff) break;
                p.Verts[n] = v;
                var e = pm.Polys[b + nvp + j];
                p.Neis[n] = e == 0xffff ? (ushort)0
                    : (e & 0x8000) != 0 ? ((e & 0xf) < 4 ? (ushort)(Vand.ExtLink | PortalDir[e & 0xf]) : (ushort)0)
                    : (ushort)(e + 1);
                n++;
            }
            p.VertCount = (byte)n;
            t.Polys.Add(p);
        }
        var tw = VandValidate.TileWorld;
        t.BMin = [(float)Math.Max(t.X * tw, src.MinX), src.MinY, (float)Math.Max(t.Y * tw, src.MinZ)];
        t.BMax = [(float)Math.Min((t.X + 1) * tw, src.MaxX), (float)(src.MaxY + 4.1), (float)Math.Min((t.Y + 1) * tw, src.MaxZ)];
        return VandRebuild.Rebuild(t);
    }
}
