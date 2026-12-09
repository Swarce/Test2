using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using Cnr.NavGen.Nav;
using Cnr.NavGen.Voxel;

namespace Cnr.NavGen;

public sealed record NavGenOptions
{
    public RecastSettings Recast { get; init; } = RecastSettings.Stock;
    public CollisionOptions Collision { get; init; } = CollisionOptions.Default;
    /// <summary>Clip to the world the game loads (needs the map descriptions). Off only for research comparisons.</summary>
    public bool WorldClip { get; init; } = true;
}

/// <summary>Navmesh of one map: tiles in x-fastest, then z order, already rebuilt and validated.</summary>
public sealed record MapNav(int MapId, WorldSize? World, SourceBounds Bounds, IReadOnlyList<VandTile> Tiles, IReadOnlyList<byte[]> Blobs,
    IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings, int CollisionTriangles)
{
    public bool Ok => Errors.Count == 0;
    public int PolyCount => Tiles.Sum(t => t.Polys.Count);
}

/// <summary>The generator inputs read from the player's copy (design §1.1): map.zip (voxels + descriptions), the
/// description password recovered from global-metadata.dat, and the block table from the ve bundle.</summary>
public sealed class NavInputs
{
    /// <summary>MapInterface.SystemMapMaxIndex: system maps are 1..64 (1000/1001 are not system maps).</summary>
    public const int SystemMapMaxIndex = 64;

    public required IReadOnlyDictionary<int, IReadOnlyDictionary<string, byte[]>> Regions { get; init; }
    public required IReadOnlyDictionary<int, byte[]> Descriptions { get; init; }
    public required BlockTable Blocks { get; init; }
    /// <summary>The decrypted MapInfoStruct world sizes (null when descriptions were not decrypted).</summary>
    public IReadOnlyDictionary<int, WorldSize>? WorldSizes { get; init; }
    public IReadOnlyDictionary<int, string> MapNames { get; init; } = new Dictionary<int, string>();
    /// <summary>Per system map, the description's GameMode bit mask (bit n = mode n offered); empty when the
    /// descriptions were not decrypted. Report/test use only (the loader's pools are checked against it).</summary>
    public IReadOnlyDictionary<int, long> GameModes { get; init; } = new Dictionary<int, long>();

    public IEnumerable<int> SystemMaps => Regions.Keys.Where(k => k >= 1 && k <= SystemMapMaxIndex).Order();

    /// <summary>Reads everything from the game copy. <paramref name="decryptDescriptions"/> searches the password in the
    /// metadata literals (a few seconds) and decrypts every description; the world clip needs it.</summary>
    public static NavInputs Load(IGameFiles files, bool decryptDescriptions = true)
    {
        var regions = new Dictionary<int, IReadOnlyDictionary<string, byte[]>>();
        var descs = new Dictionary<int, byte[]>();
        using (var zip = new ZipArchive(new MemoryStream(files.Read(GameAssets.MapZip)), ZipArchiveMode.Read))
        {
            var ids = zip.Entries.Select(e => e.FullName.Split('/')[0])
                .Select(s => int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var i) ? i : -1)
                .Where(i => i > 0).Distinct().Order().ToList();
            foreach (var id in ids)
            {
                var prefix = $"{id.ToString(CultureInfo.InvariantCulture)}/TerrainData/";
                if (!zip.Entries.Any(e => e.FullName.StartsWith(prefix, StringComparison.Ordinal))) continue;
                regions[id] = VoxelGrid.RegionFiles(zip, id);
                var de = zip.GetEntry($"{id.ToString(CultureInfo.InvariantCulture)}/Info/description");
                if (de is null) continue;
                using var s = de.Open();
                var ms = new MemoryStream();
                s.CopyTo(ms);
                descs[id] = ms.ToArray();
            }
        }
        var blocks = BlockTable.Read(files.Read(files.Find(GameAssets.VeBundle())));
        Dictionary<int, WorldSize>? sizes = null;
        var names = new Dictionary<int, string>();
        var modes = new Dictionary<int, long>();
        if (decryptDescriptions)
        {
            var system = regions.Keys.Where(k => k <= SystemMapMaxIndex).Order().ToList();
            var sample = system.Where(descs.ContainsKey).Select(k => descs[k]).FirstOrDefault()
                ?? throw new InvalidDataException("no map description to recover the password from");
            var password = Description.FindPassword(files.Read(GameAssets.Metadata), sample);
            sizes = [];
            foreach (var id in system)
            {
                if (!descs.TryGetValue(id, out var blob)) throw new InvalidDataException($"map {id} has no description");
                using var doc = Description.Decrypt(blob, password) ?? throw new InvalidDataException($"map {id}: description does not decrypt");
                sizes[id] = Description.WorldSizeOf(doc.RootElement);
                if (Description.Name(doc.RootElement) is { } n) names[id] = n;
                if (doc.RootElement.TryGetProperty("GameMode", out var gm) && gm.ValueKind == JsonValueKind.Number && gm.TryGetInt64(out var g)) modes[id] = g;
            }
        }
        return new NavInputs { Regions = regions, Descriptions = descs, Blocks = blocks, WorldSizes = sizes, MapNames = names, GameModes = modes };
    }

    public VoxelGrid Grid(int mapId, bool worldClip = true)
    {
        WorldSize? w = null;
        if (worldClip)
        {
            if (WorldSizes is null || !WorldSizes.TryGetValue(mapId, out var ws)) throw new InvalidOperationException($"no world size for map {mapId}");
            w = ws;
        }
        return VoxelGrid.Load(Regions[mapId], w);
    }
}

/// <summary>Per-map pipeline: voxels → collision mesh → DotRecast per tile → Unity tiles → rebuild → validate.</summary>
public static class NavGenerator
{
    public static MapNav Generate(NavInputs inputs, int mapId, NavGenOptions? options = null)
    {
        var o = options ?? new NavGenOptions();
        var grid = inputs.Grid(mapId, o.WorldClip);
        return Generate(mapId, grid, inputs.Blocks, o, o.WorldClip ? inputs.WorldSizes![mapId] : null);
    }

    public static MapNav Generate(int mapId, VoxelGrid grid, BlockTable blocks, NavGenOptions o, WorldSize? world = null)
    {
        var mesh = CollisionMesh.Build(grid, blocks, o.Collision);
        var pm = RecastBuild.Build(mesh.Verts, mesh.Tris, mesh.Areas, mesh.Bounds, o.Recast);
        var tiles = pm.Select(t => TileConverter.Convert(t, mesh.Bounds, o.Recast))
            .OrderBy(t => t.Y).ThenBy(t => t.X).ToList();
        var blobs = tiles.Select(Vand.Encode).ToList();
        var errors = new List<string>();
        if (tiles.Count == 0) errors.Add("no walkable tile");
        // validate what will be written: the encoded blobs, decoded again
        var decoded = new List<VandTile>();
        foreach (var b in blobs)
        {
            try { decoded.Add(Vand.Decode(b)); }
            catch (InvalidDataException e) { errors.Add($"tile does not decode: {e.Message}"); }
        }
        errors.AddRange(VandValidate.ValidateSet(decoded));
        var warnings = VandValidate.ValidateMesh(decoded, 0.4); // agentClimb of the stock build settings
        return new MapNav(mapId, world, mesh.Bounds, tiles, blobs, errors, warnings, mesh.TriangleCount);
    }
}
