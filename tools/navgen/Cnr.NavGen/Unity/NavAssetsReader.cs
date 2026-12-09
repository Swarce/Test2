using Cnr.NavGen.Nav;

namespace Cnr.NavGen.Unity;

/// <summary>A NavMeshData object as read from a bundle (the stock assets of maps 1 and 33 in the guide bundle are
/// the template and the regression oracle; they are read from the player's copy at run time only).</summary>
public sealed class NavMeshDataAsset
{
    public required long PathId { get; init; }
    public required string Name { get; init; }
    public required IReadOnlyList<byte[]> Tiles { get; init; }
    public required IReadOnlyList<byte[]> TileHashes { get; init; }
    public required (float Cx, float Cy, float Cz, float Ex, float Ey, float Ez) SourceBoundsRaw { get; init; }
    public SourceBounds? SourceBounds => Nav.SourceBounds.FromCenterExtent(SourceBoundsRaw.Cx, SourceBoundsRaw.Cy, SourceBoundsRaw.Cz,
        SourceBoundsRaw.Ex, SourceBoundsRaw.Ey, SourceBoundsRaw.Ez);
    public required UObject BuildSettings { get; init; }
    public required UObject Raw { get; init; }

    public static NavMeshDataAsset From(long pathId, UObject o)
    {
        var tiles = o.Objs("m_NavMeshTiles").ToList();
        var sb = o.Obj("m_SourceBounds");
        var (cx, cy, cz) = sb.V3("m_Center");
        var (ex, ey, ez) = sb.V3("m_Extent");
        return new NavMeshDataAsset
        {
            PathId = pathId,
            Name = o.Str("m_Name"),
            Tiles = tiles.Select(t => t.Bytes("m_MeshData")).ToList(),
            TileHashes = tiles.Select(t => HashBytes(t.Obj("m_Hash"))).ToList(),
            SourceBoundsRaw = (cx, cy, cz, ex, ey, ez),
            BuildSettings = o.Obj("m_NavMeshBuildSettings"),
            Raw = o,
        };
    }

    private static byte[] HashBytes(UObject h) => h.Fields.Select(f => (byte)UObject.ToLong(f.Value)).ToArray();

    /// <summary>Every NavMeshData object of a bundle, by m_Name.</summary>
    public static Dictionary<string, NavMeshDataAsset> ReadAll(UnityFs bundle)
    {
        var d = new Dictionary<string, NavMeshDataAsset>(StringComparer.Ordinal);
        foreach (var sf in bundle.SerializedFiles())
            foreach (var o in sf.OfClass(SerializedFile.ClassNavMeshData))
            {
                var a = From(o.PathId, sf.ReadObject(o));
                d[a.Name] = a;
            }
        return d;
    }
}

/// <summary>A GameObject/Transform hierarchy node (prefab contents) with world positions accumulated from local
/// positions (rotation and scale are identity in the prefabs this is used for; that is checked).</summary>
public sealed record HierarchyNode(string Name, long TransformId, (double X, double Y, double Z) Local, (double X, double Y, double Z) World,
    bool IdentityRotationScale, IReadOnlyList<HierarchyNode> Children)
{
    public IEnumerable<HierarchyNode> Descendants() => Children.SelectMany(c => c.Descendants().Prepend(c));

    /// <summary>Root transforms (no father) of a SerializedFile with their subtrees.</summary>
    public static List<HierarchyNode> Roots(SerializedFile sf)
    {
        var gos = sf.OfClass(SerializedFile.ClassGameObject).ToDictionary(o => o.PathId, o => sf.ReadObject(o));
        var trs = sf.OfClass(SerializedFile.ClassTransform).ToDictionary(o => o.PathId, o => sf.ReadObject(o));
        HierarchyNode Build(long id, (double, double, double) parent, int depth)
        {
            if (depth > 64) throw new InvalidDataException("transform hierarchy too deep");
            var t = trs[id];
            var go = gos.TryGetValue(t.Obj("m_GameObject").I("m_PathID"), out var g) ? g.Str("m_Name") : "";
            var (x, y, z) = t.V3("m_LocalPosition");
            var r = t.Obj("m_LocalRotation");
            var (sx, sy, sz) = t.V3("m_LocalScale");
            var ident = r.F("x") == 0 && r.F("y") == 0 && r.F("z") == 0 && r.F("w") == 1 && sx == 1 && sy == 1 && sz == 1;
            var w = (parent.Item1 + x, parent.Item2 + y, parent.Item3 + z);
            var kids = t.Objs("m_Children").Select(c => c.I("m_PathID")).Where(trs.ContainsKey).Select(c => Build(c, w, depth + 1)).ToList();
            return new HierarchyNode(go, id, (x, y, z), w, ident, kids);
        }
        return trs.Where(kv => kv.Value.Obj("m_Father").I("m_PathID") == 0).Select(kv => Build(kv.Key, (0, 0, 0), 0)).ToList();
    }
}
