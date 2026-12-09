using System.Globalization;
using System.IO.Compression;

namespace Cnr.NavGen.Voxel;

/// <summary>Dense block grid of one map, decoded exactly like VEFPS.VE_WorldProvider::LoadChunk (0x3D8A21C).
/// <para>Region file &lt;map&gt;/TerrainData/r.&lt;rx&gt;.&lt;rz&gt;.nbt: root compound with one ByteArray per 16³ section, key
/// "{cx}_{sy}_{cz}". Each holds 18×18×16 cells of 4 bytes (a 1-cell border on x and z): offset =
/// 4·((z+1) + 18·(x+1) + 324·y) (z fastest), bytes 0-1 block id (u16 LE), byte 3 direction. World y = 0 is never
/// loaded. Cell (x, y, z) is the world box [x,x+1]×[y,y+1]×[z,z+1].</para></summary>
public sealed class VoxelGrid
{
    public const int Chunk = 16;
    public const int Padded = 18;
    public const int SectionBytes = Padded * Padded * Chunk * 4; // 20736

    public int OriginX { get; }
    public int OriginZ { get; }
    public int SizeX { get; }
    public int SizeY { get; }
    public int SizeZ { get; }
    public ushort[] Ids { get; }
    public byte[] Dirs { get; }

    public VoxelGrid(int originX, int originZ, int sx, int sy, int sz)
    {
        OriginX = originX; OriginZ = originZ; SizeX = sx; SizeY = sy; SizeZ = sz;
        Ids = new ushort[sx * sy * sz];
        Dirs = new byte[sx * sy * sz];
    }

    /// <summary>Index of local cell (x, y, z); z fastest.</summary>
    public int Index(int x, int y, int z) => (x * SizeY + y) * SizeZ + z;

    public bool InRange(int x, int y, int z) => x >= 0 && y >= 0 && z >= 0 && x < SizeX && y < SizeY && z < SizeZ;

    public ushort Id(int x, int y, int z) => InRange(x, y, z) ? Ids[Index(x, y, z)] : (ushort)0;

    /// <summary>Region files of one map from map.zip: {"r.0.0.nbt": bytes, …}.</summary>
    public static Dictionary<string, byte[]> RegionFiles(ZipArchive mapZip, int mapId)
    {
        var prefix = $"{mapId.ToString(CultureInfo.InvariantCulture)}/TerrainData/";
        var d = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var e in mapZip.Entries)
        {
            if (!e.FullName.StartsWith(prefix, StringComparison.Ordinal) || !e.FullName.EndsWith(".nbt", StringComparison.Ordinal)) continue;
            using var s = e.Open();
            var ms = new MemoryStream();
            s.CopyTo(ms);
            d[e.FullName[prefix.Length..]] = ms.ToArray();
        }
        if (d.Count == 0) throw new InvalidDataException($"map {mapId} has no TerrainData in map.zip");
        return d;
    }

    /// <summary>Decodes the sections. With <paramref name="world"/>, only what the game loads is kept: chunks
    /// 0..(size−1)&gt;&gt;4 on x and z and sections below y 64 (World.Initialize; min xz = int2.zero).</summary>
    public static VoxelGrid Load(IReadOnlyDictionary<string, byte[]> regionFiles, WorldSize? world)
    {
        var secs = new List<(int Cx, int Sy, int Cz, byte[] Data)>();
        foreach (var (_, blob) in regionFiles.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var (_, root) = Nbt.Parse(blob);
            if (root is not Dictionary<string, object> comp) throw new InvalidDataException("region root is not a compound");
            foreach (var (key, value) in comp)
            {
                if (value is not byte[] data || data.Length != SectionBytes) continue;
                var parts = key.Split('_');
                if (parts.Length != 3 || !int.TryParse(parts[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var cx)
                    || !int.TryParse(parts[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var sy)
                    || !int.TryParse(parts[2], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var cz))
                    throw new InvalidDataException($"bad section key {key}");
                secs.Add((cx, sy, cz, data));
            }
        }
        if (world is { } w)
        {
            int maxCx = (w.X - 1) >> 4, maxCz = (w.Z - 1) >> 4;
            secs = secs.Where(s => s.Cx >= 0 && s.Cx <= maxCx && s.Cz >= 0 && s.Cz <= maxCz).ToList();
        }
        secs = secs.Where(s => s.Sy * Chunk < WorldSize.Height).ToList();
        if (secs.Count == 0) throw new InvalidDataException("no sections in the region data");
        if (secs.Any(s => s.Sy < 0)) throw new InvalidDataException("negative section index");
        int x0 = secs.Min(s => s.Cx) * Chunk, z0 = secs.Min(s => s.Cz) * Chunk;
        var g = new VoxelGrid(x0, z0, (secs.Max(s => s.Cx) - secs.Min(s => s.Cx) + 1) * Chunk, (secs.Max(s => s.Sy) + 1) * Chunk,
            (secs.Max(s => s.Cz) - secs.Min(s => s.Cz) + 1) * Chunk);
        foreach (var (cx, sy, cz, data) in secs)
        {
            int bx = cx * Chunk - x0, by = sy * Chunk, bz = cz * Chunk - z0;
            for (var y = 0; y < Chunk; y++)
                for (var x = 0; x < Chunk; x++)
                    for (var z = 0; z < Chunk; z++)
                    {
                        var off = 4 * ((z + 1) + Padded * (x + 1) + Padded * Padded * y);
                        var i = g.Index(bx + x, by + y, bz + z);
                        g.Ids[i] = (ushort)(data[off] | data[off + 1] << 8);
                        g.Dirs[i] = data[off + 3];
                    }
        }
        // LoadChunk skips local y 0 of section 0: world y = 0 is air in game
        for (var x = 0; x < g.SizeX; x++)
            for (var z = 0; z < g.SizeZ; z++)
            {
                var i = g.Index(x, 0, z);
                g.Ids[i] = 0; g.Dirs[i] = 0;
            }
        return g;
    }
}
