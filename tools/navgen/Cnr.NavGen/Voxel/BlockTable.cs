using Cnr.NavGen.Unity;

namespace Cnr.NavGen.Voxel;

/// <summary>Voxel.VoxelShape.</summary>
public enum VoxelShape
{
    Cube = 0, Cross = 1, HalfCube = 2, Slab = 3, Quad = 4, Mesh = 5, Stair = 6, Fence1 = 7, Fence2 = 8, Fence3 = 9,
    Sign = 10, Terracotta = 11, Door = 12, Empty = 13,
}

/// <summary>One VoxelConfig of the game's block table. <see cref="MeshTriangles"/> holds the collision sub-meshes of a
/// Mesh-shape block (mesh space, 9 floats per triangle), or null when it has none.</summary>
public sealed record BlockDescriptor(int Id, VoxelShape Shape, bool Collision, int AlphaMode, int RenderStyle,
    (float X, float Y, float Z) SlabMin, (float X, float Y, float Z) SlabMax, (float X, float Y, float Z) Offset)
{
    public const int RenderLiquid = 1; // renderStyle 1: water/lava-like, never collidable in the table
    public float[]? MeshTriangles { get; init; }
    public string? MeshName { get; init; }

    public bool IsLiquid => !Collision && RenderStyle == RenderLiquid;

    /// <summary>Has a collider in game: collision on and the shape builds geometry (Cross and Empty never do).</summary>
    public bool IsCollidable => Collision && Shape is not (VoxelShape.Cross or VoxelShape.Empty);
}

/// <summary>The block property table: MonoBehaviour "VEFPS_GAME_1" (Voxel.Descriptor.SimpleVoxelDescriptorAsset) in
/// the ve_assets bundle of the player's copy. Read at run time; never stored in the repo.</summary>
public sealed class BlockTable
{
    public const string AssetName = "VEFPS_GAME_1";
    public const int AirWall = 0x1040; // VE_Block_Extension::IsAirWall: invisible collidable cube

    public IReadOnlyDictionary<int, BlockDescriptor> Blocks { get; }

    public BlockTable(IReadOnlyDictionary<int, BlockDescriptor> blocks) => Blocks = blocks;

    /// <summary>MapUtil::IsDisplayInGame (0x2D1E964): marker ids above 0x8000 that still resolve in a match.</summary>
    public static bool IsDisplayInGame(int id)
    {
        if (id == 0x8107) return false;
        var main = id & 0xF0FF;
        var k = (main - 0x8007) & 0xFFFF;
        if (k < 14 && ((0x3801 >> k) & 1) != 0) return true; // 0x8007, 0x8012, 0x8013, 0x8014
        return (id & 0xF0EF) == 0x8006;
    }

    /// <summary>What a raw block id is in a played match (VoxelDescriptorCollection::GetVoxel): null = air. Ids above
    /// 0x8000 are markers and resolve to nothing unless shown in game; unknown ids are a dictionary miss.</summary>
    public BlockDescriptor? Resolve(int id)
    {
        if (id == 0) return null;
        if (id > 0x8000 && !IsDisplayInGame(id)) return null;
        return Blocks.GetValueOrDefault(id);
    }

    public static BlockTable Read(byte[] veBundle)
    {
        var bundle = UnityFs.Read(veBundle);
        foreach (var sf in bundle.SerializedFiles())
            foreach (var o in sf.OfClass(SerializedFile.ClassMonoBehaviour))
            {
                UObject t;
                try { t = sf.ReadObject(o); }
                catch (Exception e) when (e is InvalidDataException or NotSupportedException) { continue; }
                if (!t.Has("m_Name") || t["m_Name"] as string != AssetName || !t.Has("voxels")) continue;
                return FromAsset(t, sf);
            }
        throw new InvalidDataException($"{AssetName} not found in the ve bundle");
    }

    private static (float, float, float) V3(UObject o, string name) => o.Has(name) ? o.V3(name) : (0, 0, 0);

    private static BlockTable FromAsset(UObject asset, SerializedFile sf)
    {
        var d = new Dictionary<int, BlockDescriptor>();
        foreach (var v in asset.Objs("voxels"))
        {
            var shape = (VoxelShape)(int)v.I("shape");
            var desc = new BlockDescriptor((int)v.I("id"), shape, v.B("collision"), (int)v.I("alphaMode"), (int)v.I("renderStyle"),
                V3(v, "slabMin"), V3(v, "slabMax"), V3(v, "offset"));
            if (shape == VoxelShape.Mesh)
            {
                var mesh = v.Obj("mesh");
                var pid = mesh.I("m_PathID");
                var obj = pid != 0 && mesh.I("m_FileID") == 0 ? sf.Find(pid) : null;
                // SimpleVoxelDescriptorCollection skips a Mesh config without a mesh: the id is air in game.
                if (obj is null || obj.ClassId != SerializedFile.ClassMesh) continue;
                var configs = v.Has("meshConfigs") ? v.Objs("meshConfigs").ToList() : [];
                var m = UnityMesh.Read(sf, obj);
                var tris = new List<float>();
                for (var i = 0; i < m.SubMeshes.Count; i++)
                {
                    var collides = i >= configs.Count || configs[i].B("collision");
                    if (collides) tris.AddRange(m.SubMeshes[i]);
                }
                desc = desc with { MeshTriangles = tris.Count > 0 ? tris.ToArray() : null, MeshName = m.Name };
            }
            d[desc.Id] = desc; // keyed by the exact config id, like the collection's dictionary
        }
        return new BlockTable(d);
    }
}
