using System.Collections.Concurrent;
using System.Globalization;
using Cnr.NavGen;
using Cnr.NavGen.Nav;
using Cnr.NavGen.Unity;
using Cnr.NavGen.Voxel;

namespace Cnr.Tests;

/// <summary>
/// Navgen against the player's own copy (design §9.1, tests 1-7). They read CNR_XAPK in memory, write nothing, and
/// skip without it. Every comparison is against the stock assets of that same copy: no game data, tile, block table,
/// password or golden hash is stored in the repo.
/// </summary>
public class NavGenRealGameTests
{
    private sealed class Game
    {
        public required NavInputs Inputs { get; init; }
        public required Dictionary<string, NavMeshDataAsset> Stock { get; init; }
        public required UnityFs Guide { get; init; }
        public required byte[] GuideBytes { get; init; }
        public required byte[] Catalog { get; init; }
        public readonly ConcurrentDictionary<(int, string), MapNav> Cache = new();
        public readonly ConcurrentDictionary<bool, NavAssetResult> Assets = new();
        public readonly ConcurrentDictionary<int, MapAssets> MapAssets = new();

        public MapNav Map(int id, string variant = "default", NavGenOptions? o = null) =>
            Cache.GetOrAdd((id, variant), _ => NavGenerator.Generate(Inputs, id, o));
    }

    private static readonly Lock Gate = new();
    private static Game? _game;
    private static string? _gamePath;

    private static Game Load()
    {
        var path = Environment.GetEnvironmentVariable("CNR_XAPK");
        if (string.IsNullOrEmpty(path) || !(File.Exists(path) || Directory.Exists(path))) Assert.Skip("CNR_XAPK not set");
        lock (Gate)
        {
            if (_game is not null && _gamePath == path) return _game;
            using var src = GameSource.Open(path!);
            var guideBytes = src.Read(src.Find(GameAssets.GuideBundle()));
            var guide = UnityFs.Read(guideBytes);
            _game = new Game
            {
                Inputs = NavInputs.Load(src), Stock = NavMeshDataAsset.ReadAll(guide), Guide = guide, GuideBytes = guideBytes,
                Catalog = src.Read(GameAssets.CatalogJson),
            };
            _gamePath = path;
            return _game;
        }
    }

    private static string PolyKey(VandTile t, VandPoly p)
    {
        var vs = Enumerable.Range(0, p.VertCount).Select(j => t.Vert(p.Verts[j]))
            .Select(v => string.Create(CultureInfo.InvariantCulture, $"{Math.Round(v.X * 12)},{Math.Round(v.Y * 12)},{Math.Round(v.Z * 12)}")).ToList();
        var m = vs.IndexOf(vs.Min(StringComparer.Ordinal)!);
        return string.Join(";", vs.Skip(m).Concat(vs.Take(m)));
    }

    private static List<VandTile> StockTiles(Game g, int id) => g.Stock[id.ToString(CultureInfo.InvariantCulture)].Tiles.Select(b => Vand.Decode(b)).ToList();

    // 9.1.1
    [Fact]
    public void Stock_tiles_round_trip_and_rebuild_byte_identically()
    {
        var g = Load();
        Assert.True(g.Stock.ContainsKey("1") && g.Stock.ContainsKey("33"));
        var n = 0;
        foreach (var a in new[] { g.Stock["1"], g.Stock["33"] })
        {
            Assert.All(a.TileHashes, h => Assert.All(h, b => Assert.Equal(0, b)));
            foreach (var blob in a.Tiles)
            {
                var t = Vand.Decode(blob);
                Assert.Equal(blob, Vand.Encode(t));
                Assert.Empty(VandValidate.Validate(t));
                var rebuilt = Vand.Decode(blob);
                VandRebuild.Rebuild(rebuilt);
                Assert.Equal(blob, Vand.Encode(rebuilt));
                n++;
            }
            Assert.Empty(VandValidate.ValidateSet(a.Tiles.Select(b => Vand.Decode(b)).ToList()));
        }
        Assert.Equal(8, n);
        // the stock build settings the generator reproduces
        var s = g.Stock["1"].BuildSettings;
        Assert.Equal(0, s.I("agentTypeID"));
        Assert.Equal(0.5f, s.F("agentRadius"));
        Assert.Equal(2f, s.F("agentHeight"));
        Assert.Equal(45f, s.F("agentSlope"));
        Assert.Equal(256, s.I("tileSize"));
        Assert.Equal(RecastSettings.Stock.CellSize, s.F("cellSize"));
        Assert.Equal(RecastSettings.Stock.WalkableClimb, (int)Math.Floor(s.F("agentClimb") / RecastSettings.Stock.CellHeight));
    }

    // 9.1.2
    [Theory]
    [InlineData("default")]
    [InlineData("prototype")]
    public void Map_1_regenerates_the_stock_tiles(string variant)
    {
        var g = Load();
        var o = variant == "prototype" ? new NavGenOptions { Collision = CollisionOptions.Prototype } : null;
        var nav = g.Map(1, variant, o);
        Assert.True(nav.Ok, string.Join("; ", nav.Errors));
        var stock = g.Stock["1"];
        var identical = new List<(int, int)>();
        foreach (var blob in stock.Tiles)
        {
            var s = Vand.Decode(blob);
            var i = nav.Tiles.ToList().FindIndex(t => t.X == s.X && t.Y == s.Y);
            Assert.True(i >= 0, $"tile ({s.X},{s.Y}) not generated");
            if (nav.Blobs[i].AsSpan().SequenceEqual(blob)) { identical.Add((s.X, s.Y)); continue; }
            var gen = nav.Tiles[i].Polys.Select(p => PolyKey(nav.Tiles[i], p)).ToHashSet();
            var same = s.Polys.Count(p => gen.Contains(PolyKey(s, p)));
            Assert.True(same >= 58, $"tile ({s.X},{s.Y}): {same} of {s.Polys.Count} stock polys identical");
        }
        Assert.Equal([(0, 1), (1, 0), (1, 1)], identical.Order());
        var cov = Coverage.Compare(Coverage.Raster(StockTiles(g, 1)), Coverage.Raster(nav.Tiles));
        Assert.True(cov.IoU >= 0.999, $"map 1 IoU {cov.IoU:F4}");
    }

    // 9.1.3
    [Fact]
    public void Map_33_covers_the_stock_navmesh()
    {
        var g = Load();
        var nav = g.Map(33);
        Assert.True(nav.Ok, string.Join("; ", nav.Errors));
        var cov = Coverage.Compare(Coverage.Raster(StockTiles(g, 33)), Coverage.Raster(nav.Tiles));
        Assert.True(cov.IoU >= 0.88, $"map 33 IoU {cov.IoU:F4} (recall {cov.Recall:F3}, precision {cov.Precision:F3})");
    }

    // 9.1.4
    [Theory]
    [InlineData(1)]
    [InlineData(33)]
    public void Source_bounds_equal_stock(int id)
    {
        var g = Load();
        var stock = g.Stock[id.ToString(CultureInfo.InvariantCulture)];
        var nav = g.Map(id);
        Assert.Equal(stock.SourceBounds, nav.Bounds);
        Assert.Equal(stock.SourceBoundsRaw, nav.Bounds.CenterExtent);
        // header bounds rule (bit-exact on the stock tiles): rect ∩ source bounds, y = src.min.y .. src.max.y + 4.1
        var tw = 256 / 6.0;
        foreach (var t in StockTiles(g, id))
        {
            Assert.Equal((float)Math.Max(t.X * tw, nav.Bounds.MinX), t.BMin[0]);
            Assert.Equal((float)nav.Bounds.MinY, t.BMin[1]);
            Assert.Equal((float)Math.Min((t.Y + 1) * tw, nav.Bounds.MaxZ), t.BMax[2]);
            Assert.Equal((float)(nav.Bounds.MaxY + 4.1), t.BMax[1]);
        }
    }

    // 9.1.5
    [Fact]
    public void Stock_map_1_navpoints_lie_on_the_stock_mesh_with_the_half_cell_offset()
    {
        var g = Load();
        var tiles = StockTiles(g, 1);
        double? DyOnMesh((double X, double Y, double Z) p)
        {
            double? best = null;
            foreach (var t in tiles)
                foreach (var poly in t.Polys)
                {
                    var vs = Enumerable.Range(0, poly.VertCount).Select(j => t.Vert(poly.Verts[j])).ToArray();
                    if (!Coverage.Inside(vs, p.X, p.Z)) continue;
                    var dy = p.Y - vs[0].Y;
                    if (best is null || Math.Abs(dy) < Math.Abs(best.Value)) best = dy;
                }
            return best;
        }
        var roots = g.Guide.SerializedFiles().SelectMany(HierarchyNode.Roots).Where(r => r.Name == "NavPoints").ToList();
        Assert.NotEmpty(roots);
        // the NavPoints prefab of map 1 is the one whose points all lie on the map-1 mesh once offset by 0.5
        var fits = roots.Where(r =>
        {
            var pts = r.Descendants().ToList();
            return pts.Count > 0 && pts.All(p => DyOnMesh((p.World.X + 0.5, p.World.Y + 0.5, p.World.Z + 0.5)) is >= -1e-3 and <= 0.1);
        }).ToList();
        var root = Assert.Single(fits);
        Assert.True(root.IdentityRotationScale && root.Descendants().All(d => d.IdentityRotationScale));
        // without the offset the same points sit about half a cell below the mesh
        var raw = root.Descendants().Select(p => DyOnMesh(p.World)).Where(d => d is not null).Select(d => d!.Value).ToList();
        Assert.True(raw.Count == 0 || raw.Max() < -0.3, "points match without the offset");
    }

    // 9.1.6 (navmesh part; the NavPoints checks come with the NavPoints step)
    [Fact]
    public void All_system_maps_generate_valid_tiles()
    {
        var g = Load();
        var ids = g.Inputs.SystemMaps.ToList();
        Assert.Equal(Enumerable.Range(1, NavInputs.SystemMapMaxIndex), ids);
        var results = new ConcurrentBag<MapNav>();
        Parallel.ForEach(ids, id => results.Add(g.Map(id)));
        var bad = results.Where(r => !r.Ok).OrderBy(r => r.MapId).Select(r => $"map {r.MapId}: {string.Join("; ", r.Errors.Take(3))}").ToList();
        Assert.True(bad.Count == 0, string.Join("\n", bad));
        foreach (var r in results)
        {
            Assert.NotEmpty(r.Tiles);
            Assert.Equal(r.Tiles.Count, r.Tiles.Select(t => (t.X, t.Y)).Distinct().Count());
            Assert.All(r.Blobs, b => Assert.Empty(VandValidate.Validate(b)));
            Assert.All(r.Tiles, t => Assert.True(t.Polys.Count <= 0xffff && t.VertCount <= 0xffff));
            // all tiles inside the loaded world
            Assert.True(r.Bounds.MaxX <= r.World!.Value.X && r.Bounds.MaxZ <= r.World.Value.Z && r.Bounds.MaxY <= WorldSize.Height, $"map {r.MapId} bounds {r.Bounds}");
        }
    }

    // 9.1.7
    [Fact]
    public void World_clip_and_heightfield_top_fixes_stay_fixed()
    {
        var g = Load();
        // world clip: map 17 has geometry outside the loaded world (9 tiles unclipped, 8 clipped); map 29 to x 96
        var m17 = g.Map(17);
        Assert.Equal(8, m17.Tiles.Count);
        Assert.Equal(9, g.Map(17, "noclip", new NavGenOptions { WorldClip = false }).Tiles.Count);
        Assert.Equal(96, g.Map(29).Bounds.MaxX);
        Assert.True(g.Map(29, "noclip", new NavGenOptions { WorldClip = false }).Bounds.MaxX > 96);
        // heightfield top = src.max.y + 2.1 keeps the roof layer of map 50
        var m50 = Coverage.AreaM2(g.Map(50).Tiles);
        Assert.True(m50 > 8000, $"map 50 walkable {m50:F0} m²");
        var clippedTop = Coverage.AreaM2(g.Map(50, "hftop0", new NavGenOptions { Recast = RecastSettings.Stock with { HeightfieldTopMargin = 0 } }).Tiles);
        Assert.True(clippedTop < m50 - 2000, $"map 50 without the fix {clippedTop:F0} m² vs {m50:F0} m²");
        // map 1 keeps its 3 identical tiles with the fix (asserted in Map_1_regenerates_the_stock_tiles)
    }

    [Fact]
    public void Block_table_and_descriptions_come_from_the_players_copy()
    {
        var g = Load();
        var t = g.Inputs.Blocks;
        Assert.True(t.Blocks.TryGetValue(BlockTable.AirWall, out var air) && air.Shape == VoxelShape.Cube && air.IsCollidable);
        var meshes = t.Blocks.Values.Where(b => b.Shape == VoxelShape.Mesh).ToList();
        Assert.NotEmpty(meshes);
        Assert.All(meshes.Where(b => b.MeshTriangles is not null), b => Assert.True(b.MeshTriangles!.Length % 9 == 0));
        Assert.Contains(t.Blocks.Values, b => b.IsLiquid);
        Assert.Equal(NavInputs.SystemMapMaxIndex, g.Inputs.WorldSizes!.Count);
        Assert.All(g.Inputs.WorldSizes.Values, w => Assert.True(w.X >= 32 && w.Z >= 32 && w.X % 16 == 0 && w.Z % 16 == 0));
    }

    // ---------------------------------------------------------------- 9.1.6 (NavPoints) and 9.1.8 (delivery)

    private static NavAssetResult Assets(Game g, bool regenStock) =>
        g.Assets.GetOrAdd(regenStock, r => NavAssetBuilder.Build(g.Inputs, g.GuideBytes, g.Catalog,
            new NavAssetOptions { RegenerateStockMaps = r }, cached: id => g.Map(id)));

    private static MapAssets Points(Game g, int id) =>
        g.MapAssets.GetOrAdd(id, i => NavAssetBuilder.GenerateMap(g.Inputs, i, new NavAssetOptions(), g.Map(i)));

    /// <summary>World positions of the stock NavPoints of a map, found through the catalog (address → container key).</summary>
    private static List<(double X, double Y, double Z)> StockPoints(Game g, int id)
    {
        var cat = ContentCatalog.Parse(g.Catalog);
        var bucket = cat.KeyIndex()["s:" + NavAssetBuilder.Keys(id)[1].Address];
        var key = cat.InternalIds[cat.Entries[cat.Buckets[bucket].Entries.Single()].InternalId];
        var sf = g.Guide.SerializedFiles().Single();
        var ab = sf.ReadObject(sf.OfClass(SerializedFile.ClassAssetBundle).Single());
        var goId = ab.Objs("m_Container").Single(p => p.Str("first") == key).Obj("second").Obj("asset").I("m_PathID");
        var trId = sf.ReadObject(sf.Find(goId)!).Objs("m_Component").First().Obj("component").I("m_PathID");
        var root = HierarchyNode.Roots(sf).Single(r => r.TransformId == trId);
        return root.Descendants().Select(d => (d.World.X + NavPoints.EngineOffset, d.World.Y + NavPoints.EngineOffset, d.World.Z + NavPoints.EngineOffset)).ToList();
    }

    // 9.1.6 (NavPoints)
    [Fact]
    public void NavPoints_cover_every_map_and_the_stock_points()
    {
        var g = Load();
        var all = new ConcurrentBag<MapAssets>();
        Parallel.ForEach(g.Inputs.SystemMaps, id => all.Add(Points(g, id)));
        foreach (var m in all.OrderBy(m => m.Report.MapId))
        {
            var p = m.Points;
            Assert.InRange(p.Points.Count, 1, 180);
            Assert.True(p.FractionWithin10 == 1.0, $"map {m.Report.MapId}: {p.FractionWithin10:P2} of the reachable samples within 10 m (max {p.MaxNearest:F2})");
            Assert.True(p.MaxNearest < 10, $"map {m.Report.MapId} max gap {p.MaxNearest:F2}");
            Assert.Equal(p.Points.Count, p.Points.Distinct().Count());
        }
        foreach (var id in new[] { 1, 33 })
        {
            var gen = Points(g, id).Points.Points;
            var worst = StockPoints(g, id).Max(s => gen.Min(q => Math.Sqrt((s.X - q.X) * (s.X - q.X) + (s.Y - (q.Y - NavPoints.NavAboveTop)) * (s.Y - (q.Y - NavPoints.NavAboveTop)) + (s.Z - q.Z) * (s.Z - q.Z))));
            Assert.True(worst <= 6.0, $"map {id}: a stock NavPoint is {worst:F2} m from the nearest generated point");
        }
        // connectivity is report-only, but the research verdict is a good regression signal
        var disconnected = all.Where(m => m.Report.CopRobberConnected == false).Select(m => m.Report.MapId).Order().ToList();
        // "connected" = every cop and robber birth on one island (17, 20, 27: cops on islands the robbers do not share)
        Assert.Equal([2, 4, 6, 7, 12, 14, 17, 19, 20, 26, 27, 30, 31, 36, 37, 51, 54, 60, 61], disconnected);
    }

    // 9.1.8: catalog codec and type-tree writer on the player's own files
    [Fact]
    public void Catalog_and_guide_objects_round_trip_byte_identically()
    {
        var g = Load();
        var cat = ContentCatalog.Parse(g.Catalog);
        Assert.Equal(g.Catalog, cat.Write());
        Assert.Empty(cat.DuplicateKeys());
        Assert.Equal(cat.Buckets.Count, cat.KeyIndex().Count);
        var sf = g.Guide.SerializedFiles().Single();
        var n = 0;
        foreach (var o in sf.Objects.Where(o => NavBundleTemplate.Classes.Contains(o.ClassId)))
        {
            Assert.Equal(sf.ObjectBytes(o).ToArray(), TypeTreeWriter.WriteObject(sf.Types[o.TypeIndex].Tree!, sf.ReadObject(o)));
            n++;
        }
        Assert.True(n > 100, $"{n} objects");
        NavBundleTemplate.From(g.GuideBytes); // the template has every field the writer sets
    }

    // 9.1.8
    [Fact]
    public void Generated_bundle_and_catalog_verify_against_the_stock_catalog()
    {
        var g = Load();
        var r = Assets(g, regenStock: false);
        Assert.Equal(Enumerable.Range(1, 64).Except([1, 33]), r.Delivered);
        Assert.Empty(NavAssetBuilder.Verify(r.Bundle, r.Catalog, g.Catalog, r.FileName, r.Delivered));
        Assert.Matches("^cnrnav_assets_all_[0-9a-f]{32}\\.bundle$", r.FileName);

        var stock = ContentCatalog.Parse(g.Catalog);
        var patched = ContentCatalog.Parse(r.Catalog);
        Assert.Equal(stock.Buckets.Count + 2 + 4 * 62, patched.Buckets.Count);
        Assert.Equal(stock.Entries.Count + 1 + 4 * 62, patched.Entries.Count);
        Assert.Equal(stock.Buckets.Select(b => b.Entries), patched.Buckets.Take(stock.Buckets.Count).Select(b => b.Entries)); // nothing re-pointed
        Assert.Empty(patched.DuplicateKeys());

        // NavMeshData objects: stock build settings, position, rotation and agent; prefabs within the scan limit
        var sf = UnityFs.Read(r.Bundle).SerializedFiles().Single();
        var stockNav = g.Stock["33"].Raw;
        var navTree = sf.Types.Single(t => t.ClassId == SerializedFile.ClassNavMeshData).Tree!;
        byte[] Field(UObject o, string name)
        {
            var w = new EndianWriter();
            TypeTreeWriter.WriteValue(navTree.Children.Single(c => c.Name == name), o[name], w, name);
            return w.ToArray();
        }
        var navs = sf.OfClass(SerializedFile.ClassNavMeshData).Select(o => sf.ReadObject(o)).ToList();
        Assert.Equal(62, navs.Count);
        foreach (var n in navs)
            foreach (var f in new[] { "m_NavMeshBuildSettings", "m_Position", "m_Rotation", "m_AgentTypeID", "m_Heightmaps", "m_HeightMeshes", "m_OffMeshLinks" })
                Assert.Equal(Field(stockNav, f), Field(n, f));
        var roots = HierarchyNode.Roots(sf);
        Assert.Equal(62, roots.Count(x => x.Name == "NavPoints"));
        Assert.All(roots.Where(x => x.Name == "NavPoints"), x => Assert.InRange(x.Children.Count, 1, 192));
        Assert.Equal(124, roots.Count(x => x.Name.Contains("NavInstruction_", StringComparison.Ordinal) && x.Children.Count == 0));
    }

    // 9.1.8 with --nav-regen-stock: the 8 stock keys of maps 1 and 33 are re-pointed, nothing else changes
    [Fact]
    public void Regenerated_stock_maps_re_point_exactly_their_keys()
    {
        var g = Load();
        var r = Assets(g, regenStock: true);
        Assert.Equal(Enumerable.Range(1, 64), r.Delivered);
        Assert.Empty(NavAssetBuilder.Verify(r.Bundle, r.Catalog, g.Catalog, r.FileName, r.Delivered));
        var stock = ContentCatalog.Parse(g.Catalog);
        var patched = ContentCatalog.Parse(r.Catalog);
        var changed = Enumerable.Range(0, stock.Buckets.Count).Where(i => !stock.Buckets[i].Entries.SequenceEqual(patched.Buckets[i].Entries))
            .Select(i => (string)stock.Key(i)).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(new[] { 1, 33 }.SelectMany(NavAssetBuilder.Keys).Select(k => k.Address).Order(StringComparer.Ordinal), changed);
        Assert.Equal(stock.Buckets.Count + 2 + 4 * 62, patched.Buckets.Count);
        Assert.Equal(stock.Entries.Count + 1 + 4 * 64, patched.Entries.Count);
        Assert.Contains(r.Maps, m => m.MapId == 33 && m.Delivery == "delivered, replaces stock");
    }

    // review R5: an unexpected exception of one map (a generator bug) fails the build naming that map and the type,
    // not as an anonymous AggregateException
    [Fact]
    public void An_unexpected_map_failure_names_the_map()
    {
        var g = Load();
        Assets(g, false);   // fills the navmesh cache
        var e = Assert.Throws<NavGenException>(() => NavAssetBuilder.GenerateAll(g.Inputs, new NavAssetOptions(),
            id => id == 12 ? throw new IndexOutOfRangeException("synthetic") : g.Map(id)));
        Assert.Equal("nav: map 12: IndexOutOfRangeException: synthetic", e.Message);
    }

    // navmesh loader step: the C pools (mapsel_pure.h) against the player's copy, one rule for every mode. Every pool
    // map offers the mode (map description GameMode mask), keeps ≥ 350 m² around its spawns, and every birth of the
    // lists the mode uses (team modes: cop/robber; no-team modes: every list, since bots spawn on all_Spawn) lies on
    // the mesh and on ONE island. The session-safe set (first map of a session under the lock) meets the no-team rule
    // and the team rule at once. The default patch marks every map nav-ready.
    [Fact]
    public void Loader_pools_match_the_game()
    {
        var g = Load();
        Assert.Equal(64, g.Inputs.GameModes.Count);
        var r = Assets(g, false);
        Assert.Equal(Enumerable.Range(1, 64), r.Ready);
        var reports = r.Maps.ToDictionary(m => m.MapId);
        var teamModes = new HashSet<int> { 2, 5, 20 };
        var problems = new List<string>();
        foreach (var mode in LoaderPools.Modes())
            foreach (var id in mode.Maps)
            {
                var rep = reports[id];
                if ((g.Inputs.GameModes[id] >> mode.Id & 1) == 0) problems.Add($"mode {mode.Id}: map {id} does not offer it");
                if (rep.KeptM2 < 350) problems.Add($"mode {mode.Id}: map {id} kept {rep.KeptM2:0} m²");
                // hide and seek: the hider and seeker births (the wait room is excluded: all_Spawn never uses it)
                var lists = teamModes.Contains(mode.Id) ? new[] { "cop", "robber" } : mode.Id == 7 ? HnsLists : AllLists;
                problems.AddRange(SpawnProblems(rep, lists).Select(p => $"mode {mode.Id}: map {id} {p}"));
                if (teamModes.Contains(mode.Id) && rep.CopRobberConnected != true) problems.Add($"mode {mode.Id}: map {id} cop/robber not on one island");
                if (teamModes.Contains(mode.Id) && !rep.Births.Any(b => b.List == "cop" && b.Births > 0)) problems.Add($"mode {mode.Id}: map {id} has no cop spawns");
            }
        foreach (var id in LoaderPools.Define("MS_POOL_SESSION_SAFE"))
        {
            var rep = reports[id];
            problems.AddRange(SpawnProblems(rep, AllLists).Select(p => $"session-safe: map {id} {p}"));
            if (rep.KeptM2 < 350) problems.Add($"session-safe: map {id} kept {rep.KeptM2:0} m²");
            if (rep.CopRobberConnected != true) problems.Add($"session-safe: map {id} cop/robber not on one island");
        }
        // hide and seek W3: of the maps offering mode 7, exactly the HnS pool passes the HnS rule (17/35/60 split over islands)
        var hnsOk = Enumerable.Range(1, 64).Where(id => (g.Inputs.GameModes[id] >> 7 & 1) != 0 && reports[id].KeptM2 >= 350 &&
            SpawnProblems(reports[id], HnsLists).Count == 0).ToList();
        Assert.Equal(LoaderPools.Modes().Single(m => m.Id == 7).Maps, hnsOk);
        // FFA/ArmRace: the maps offering them must still all fail the rule; if one passes, it belongs in MS_POOL_FFA
        var ffaOk = Enumerable.Range(1, 64).Where(id => (g.Inputs.GameModes[id] >> 3 & 1) != 0 && reports[id].KeptM2 >= 350 &&
            SpawnProblems(reports[id], AllLists).Count == 0).ToList();
        Assert.Equal(LoaderPools.Modes().Single(m => m.Id == 3).Maps, ffaOk);
        Assert.Empty(problems);
    }

    private static readonly string[] AllLists = ["cop", "robber", "solo", "hider", "seeker"];
    private static readonly string[] HnsLists = ["hider", "seeker"];

    /// <summary>Births of <paramref name="lists"/> off the mesh, or on more than one island.</summary>
    private static List<string> SpawnProblems(MapReport rep, IReadOnlyCollection<string> lists)
    {
        var p = new List<string>();
        foreach (var b in rep.Births.Where(b => lists.Contains(b.List) && b.OffMesh > 0)) p.Add($"{b.List} {b.OffMesh}/{b.Births} births off the mesh");
        if (rep.SpawnIslands(lists) > 1) p.Add($"births of {string.Join("/", lists.Where(l => rep.Births.Any(b => b.List == l && b.Births > 0)))} on {rep.SpawnIslands(lists)} islands");
        if (!rep.Births.Any(b => lists.Contains(b.List) && b.Births > 0)) p.Add("no births of the lists the mode uses");
        return p;
    }
}
