using DotRecast.Core;
using DotRecast.Core.Numerics;
using DotRecast.Recast;

namespace Cnr.NavGen.Nav;

/// <summary>The stock Unity bake settings (NavMeshData m_NavMeshBuildSettings of the game's own assets) expressed as
/// Recast parameters. The values are discriminating: one-factor changes break the map-1 byte identity (design §1.5).</summary>
public sealed record RecastSettings
{
    public float CellSize { get; init; } = 1f / 6f;          // cellSize 0.16666667
    public float CellHeight { get; init; } = 1f / 6f / 2f;   // Unity uses cellSize / 2 (1/12)
    public float WalkableSlopeAngle { get; init; } = 45f;
    public int WalkableHeight { get; init; } = 24;           // ceil(2.0 / ch)
    public int WalkableClimb { get; init; } = 4;             // floor(0.4 / ch)
    public int WalkableRadius { get; init; } = 3;            // ceil(0.5 / cs)
    public int TileSize { get; init; } = 256;
    public int BorderSize { get; init; } = 6;                // radius + 3
    public int MinRegionArea { get; init; } = 72;            // 2 m² / cs²
    public int MergeRegionArea { get; init; } = 20;
    public float MaxSimplificationError { get; init; } = 1.3f;
    public int MaxEdgeLen { get; init; }                     // 0 = off
    public int MaxVertsPerPoly { get; init; } = 6;
    /// <summary>Heightfield top above the source bounds. Unity's own heightfield is taller than the source bounds
    /// (stock header bmax.y = src.max.y + 4.1 = hf top + walkableHeight·ch); with the top at src.max.y the topmost
    /// walkable layer is dropped (design §1.5, the "+2.1 fix").</summary>
    public float HeightfieldTopMargin { get; init; } = 2.1f;
    /// <summary>All input triangles are lifted by this much (prototype parity; harmless, Recast's rasterizer lands flat
    /// tops one ch above either way).</summary>
    public float Lift { get; init; } = 0.01f;

    public static RecastSettings Stock { get; } = new();

    /// <summary>Tile edge in world units, f32 like Unity (42.66666794).</summary>
    public float TileWorld => TileSize * CellSize;
}

/// <summary>One Recast polymesh tile (rcPolyMesh) before conversion to the Unity tile format.</summary>
public sealed class PolyMeshTile
{
    public required int TileX { get; init; }
    public required int TileZ { get; init; }
    public required float BMinX { get; init; }
    public required float BMinY { get; init; }
    public required float BMinZ { get; init; }
    public required float Cs { get; init; }
    public required float Ch { get; init; }
    public required int Nvp { get; init; }
    /// <summary>nverts × 3 quantized coordinates.</summary>
    public required ushort[] Verts { get; init; }
    /// <summary>npolys × nvp × 2 (vertex indices, then neighbour/portal codes; 0xffff = unused).</summary>
    public required ushort[] Polys { get; init; }
    public int VertCount => Verts.Length / 3;
    public int PolyCount => Polys.Length / (2 * Nvp);
}

/// <summary>Runs Recast (DotRecast) per tile on a collision triangle soup, exactly as the stock bake is reproduced in
/// the research prototype: monotone regions, no detail mesh, tile grid anchored at world 0.</summary>
public static class RecastBuild
{
    public const byte WalkableCandidate = 63; // RC_WALKABLE_AREA
    public const byte Unwalkable = 0;         // RC_NULL_AREA

    /// <summary>Builds every non-empty tile that overlaps the source bounds, in z-major, x-minor order.</summary>
    /// <param name="verts">triangle soup vertices (x, y, z per vertex)</param>
    /// <param name="tris">3 vertex indices per triangle</param>
    /// <param name="areaMask">per triangle: 0 forces the triangle unwalkable, anything else lets the slope test decide</param>
    public static List<PolyMeshTile> Build(float[] verts, int[] tris, byte[] areaMask, SourceBounds src, RecastSettings s)
    {
        var nt = tris.Length / 3;
        if (areaMask.Length != nt) throw new ArgumentException("one area per triangle", nameof(areaMask));
        var lifted = verts;
        if (s.Lift != 0)
        {
            lifted = (float[])verts.Clone();
            for (var i = 1; i < lifted.Length; i += 3) lifted[i] += s.Lift;
        }
        var ctx = new RcContext();
        var allAreas = RcRecast.MarkWalkableTriangles(ctx, s.WalkableSlopeAngle, lifted, tris, nt, new RcAreaModification(RcRecast.RC_WALKABLE_AREA));
        for (var i = 0; i < nt; i++) if (areaMask[i] == Unwalkable) allAreas[i] = RcRecast.RC_NULL_AREA;

        // Per-triangle xz extents, to hand each tile only the triangles that can touch it. Triangles outside a tile's
        // heightfield are clipped away by the rasterizer anyway, so the result is the same.
        var tminx = new float[nt]; var tmaxx = new float[nt]; var tminz = new float[nt]; var tmaxz = new float[nt];
        for (var i = 0; i < nt; i++)
        {
            float a = lifted[tris[3 * i] * 3], b = lifted[tris[3 * i + 1] * 3], c = lifted[tris[3 * i + 2] * 3];
            tminx[i] = MathF.Min(a, MathF.Min(b, c)); tmaxx[i] = MathF.Max(a, MathF.Max(b, c));
            a = lifted[tris[3 * i] * 3 + 2]; b = lifted[tris[3 * i + 1] * 3 + 2]; c = lifted[tris[3 * i + 2] * 3 + 2];
            tminz[i] = MathF.Min(a, MathF.Min(b, c)); tmaxz[i] = MathF.Max(a, MathF.Max(b, c));
        }

        var tw = s.TileWorld;
        var (tx0, tx1, tz0, tz1) = TileRange(src, s);
        var result = new List<PolyMeshTile>();
        for (var tz = tz0; tz <= tz1; tz++)
            for (var tx = tx0; tx <= tx1; tx++)
            {
                var w = s.TileSize + 2 * s.BorderSize;
                var bmin = new RcVec3f(tx * tw - s.BorderSize * s.CellSize, src.MinY, tz * tw - s.BorderSize * s.CellSize);
                var bmax = new RcVec3f((tx + 1) * tw + s.BorderSize * s.CellSize, src.MaxY + s.HeightfieldTopMargin, (tz + 1) * tw + s.BorderSize * s.CellSize);
                var sel = new List<int>();
                for (var i = 0; i < nt; i++)
                    if (tmaxx[i] >= bmin.X - 1 && tminx[i] <= bmax.X + 1 && tmaxz[i] >= bmin.Z - 1 && tminz[i] <= bmax.Z + 1) sel.Add(i);
                var stris = new int[sel.Count * 3];
                var sareas = new int[sel.Count];
                for (var k = 0; k < sel.Count; k++)
                {
                    var i = sel[k];
                    stris[3 * k] = tris[3 * i]; stris[3 * k + 1] = tris[3 * i + 1]; stris[3 * k + 2] = tris[3 * i + 2];
                    sareas[k] = allAreas[i];
                }
                var pm = BuildTile(ctx, lifted, stris, sareas, bmin, bmax, w, s);
                if (pm is null || pm.npolys == 0) continue;
                var pv = new ushort[pm.nverts * 3];
                for (var i = 0; i < pv.Length; i++) pv[i] = (ushort)pm.verts[i];
                var pp = new ushort[pm.npolys * pm.nvp * 2];
                for (var i = 0; i < pp.Length; i++) pp[i] = (ushort)pm.polys[i];
                result.Add(new PolyMeshTile
                {
                    TileX = tx, TileZ = tz, BMinX = pm.bmin.X, BMinY = pm.bmin.Y, BMinZ = pm.bmin.Z, Cs = pm.cs, Ch = pm.ch,
                    Nvp = pm.nvp, Verts = pv, Polys = pp,
                });
            }
        return result;
    }

    /// <summary>Tiles covering the source bounds on x and z: floor(min/TS) .. floor((max - 1e-4)/TS).</summary>
    public static (int X0, int X1, int Z0, int Z1) TileRange(SourceBounds src, RecastSettings s)
    {
        var tw = s.TileWorld;
        return ((int)MathF.Floor(src.MinX / tw), (int)MathF.Floor((src.MaxX - 1e-4f) / tw),
                (int)MathF.Floor(src.MinZ / tw), (int)MathF.Floor((src.MaxZ - 1e-4f) / tw));
    }

    private static RcPolyMesh? BuildTile(RcContext ctx, float[] verts, int[] tris, int[] areas, RcVec3f bmin, RcVec3f bmax, int w, RecastSettings s)
    {
        var nt = tris.Length / 3;
        if (nt == 0) return null;
        var hf = new RcHeightfield(w, w, bmin, bmax, s.CellSize, s.CellHeight, s.BorderSize);
        RcRasterizations.RasterizeTriangles(ctx, verts, tris, areas, nt, hf, s.WalkableClimb);
        RcFilters.FilterLowHangingWalkableObstacles(ctx, s.WalkableClimb, hf);
        RcFilters.FilterLedgeSpans(ctx, s.WalkableHeight, s.WalkableClimb, hf);
        RcFilters.FilterWalkableLowHeightSpans(ctx, s.WalkableHeight, hf);
        var chf = RcCompacts.BuildCompactHeightfield(ctx, s.WalkableHeight, s.WalkableClimb, hf);
        RcAreas.ErodeWalkableArea(ctx, s.WalkableRadius, chf);
        RcRegions.BuildRegionsMonotone(ctx, chf, s.MinRegionArea, s.MergeRegionArea);
        var cset = RcContours.BuildContours(ctx, chf, s.MaxSimplificationError, s.MaxEdgeLen, RcBuildContoursFlags.RC_CONTOUR_TESS_WALL_EDGES);
        if (cset.conts.Count == 0) return null;
        return RcMeshs.BuildPolyMesh(ctx, cset, s.MaxVertsPerPoly);
    }
}
