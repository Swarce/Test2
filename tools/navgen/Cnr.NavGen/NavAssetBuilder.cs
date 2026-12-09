using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Cnr.NavGen.Nav;
using Cnr.NavGen.Unity;

namespace Cnr.NavGen;

/// <summary>The generator refused: a map failed generation or validation, or the written assets did not verify.
/// Nothing may be written when this is thrown (design §5.3: all or nothing).</summary>
public sealed class NavGenException(string message) : Exception(message);

public sealed record NavAssetOptions
{
    /// <summary>Re-point the stock nav keys (maps 1 and 33) to the generated assets (<c>--nav-regen-stock</c>).
    /// Off by default until device test (i-b).</summary>
    public bool RegenerateStockMaps { get; init; }
    /// <summary>Dev/device-test option: deliver only these maps (all 1..64 are still generated and validated).</summary>
    public IReadOnlySet<int>? DeliverOnly { get; init; }
    public NavGenOptions Generation { get; init; } = new();
    public NavPointsOptions Points { get; init; } = NavPointsOptions.Default;
    /// <summary>Maps generated at once. Peak memory grows with it (about 1.2 GB measured at 4), so it is capped at 4
    /// whatever the core count.</summary>
    public int MaxParallelism { get; init; } = Math.Min(Environment.ProcessorCount, 4);
}

/// <summary>One birth list of a map: how many births, how many lie off the mesh, and the navmesh islands (graph
/// components) the others lie on.</summary>
public sealed record BirthListReport(string List, int Births, int OffMesh, IReadOnlySet<int> Components);

/// <summary>Per-map facts for the patch report (design §5.3). Connectivity, kept area and off-mesh births are
/// report-only: they never fail the patch.</summary>
/// <param name="CopRobberConnected">Every cop and robber birth on the mesh lies on ONE island (null: the map lacks cop or
/// robber births).</param>
public sealed record MapReport(int MapId, string? Name, int Tiles, int Polys, double WalkableM2, double KeptM2, int Islands, int Points, int CoverPoints,
    double MaxNearest, double Within10, bool? CopRobberConnected, IReadOnlyList<BirthListReport> Births, int UnmatchedPortals,
    string Delivery)
{
    /// <summary>Number of islands the on-mesh births of <paramref name="lists"/> span together (1 = every bot that spawns
    /// on them can reach every other one; 0 = no birth on the mesh).</summary>
    public int SpawnIslands(IEnumerable<string> lists)
    {
        var want = lists.ToHashSet(StringComparer.Ordinal);
        return Births.Where(b => want.Contains(b.List)).SelectMany(b => b.Components).Distinct().Count();
    }

    public string Line()
    {
        var ci = CultureInfo.InvariantCulture;
        var births = string.Join(" ", Births.Where(b => b.Births > 0).Select(b =>
            string.Create(ci, $"{b.List} {b.OffMesh}/{b.Births} on {b.Components.Count}")));
        var conn = CopRobberConnected switch { true => "yes", false => "NO", null => "n/a" };
        var all = SpawnIslands(Births.Select(b => b.List));
        return string.Create(ci, $"nav map {MapId,2}: tiles {Tiles}, polys {Polys}, walkable {WalkableM2:0} m², kept {KeptM2:0} m² ({Islands} island(s)), " +
            $"points {Points} ({CoverPoints} cover), max gap {MaxNearest:0.0} m, within 10 m {Within10:P0}, cop/robber on one island {conn}, " +
            $"births [list off/total on islands: {(births.Length == 0 ? "-" : births)}; all lists on {all} island(s)], unmatched portals {UnmatchedPortals}" +
            $"{(Delivery.Length == 0 ? "" : ", " + Delivery)}");
    }
}

/// <summary>Generated per-map assets before writing.</summary>
public sealed record MapAssets(MapNav Nav, NavPointsResult Points, MapReport Report);

/// <param name="Ready">Maps whose four nav keys all resolve in the patched catalog (delivered plus kept stock maps): the
/// list the loader may pick from (<see cref="NavReadyMarker"/>).</param>
public sealed record NavAssetResult(string FileName, string BundleHash, byte[] Bundle, byte[] Catalog, IReadOnlyList<int> Delivered,
    IReadOnlyList<MapReport> Maps, IReadOnlyList<string> Report, IReadOnlyList<int> Ready)
{
    public string BundlePath => GameAssets.BundleDir + FileName;
}

/// <summary>Orchestration (design §5): all system maps → navmesh + NavPoints → one new bundle + catalog append, then
/// a structural re-read of both. Throws <see cref="NavGenException"/> unless every map 1..64 generates and validates.</summary>
public static class NavAssetBuilder
{
    public const string GeneratorVersion = "cnrnav/1";
    public const string AddressPrefix = "Gameplays/Guide/";
    public const string NavMeshType = "UnityEngine.AI.NavMeshData";
    public const string GameObjectType = "UnityEngine.GameObject";

    /// <summary>The four Addressables keys LoadNavMeshScenes asks for (design §5.2), with the bundle container key and
    /// resource type of each.</summary>
    public static IReadOnlyList<(string Address, string Key, string Type)> Keys(int id)
    {
        var s = id.ToString(CultureInfo.InvariantCulture);
        return
        [
            ($"{AddressPrefix}NavMesh/{s}.asset", $"n{s}m", NavMeshType),
            ($"{AddressPrefix}Prefabs/Nav/Nav_{s}/NavPoints.prefab", $"n{s}p", GameObjectType),
            ($"{AddressPrefix}Prefabs/Nav/Nav_{s}/BlueNavInstruction_{s}.prefab", $"n{s}b", GameObjectType),
            ($"{AddressPrefix}Prefabs/Nav/Nav_{s}/RedNavInstruction_{s}.prefab", $"n{s}r", GameObjectType),
        ];
    }

    public static NavAssetResult Build(IGameFiles files, NavAssetOptions? options = null, Action<string>? log = null)
    {
        var inputs = NavInputs.Load(files);
        return Build(inputs, files.Read(files.Find(GameAssets.GuideBundle())), files.Read(GameAssets.CatalogJson), options, log);
    }

    /// <summary>Generates every system map (in parallel, results in map order). <paramref name="cached"/> may supply
    /// navmeshes already generated with the same options (tests).</summary>
    public static List<MapAssets> GenerateAll(NavInputs inputs, NavAssetOptions o, Func<int, MapNav?>? cached = null)
    {
        var ids = inputs.SystemMaps.ToList();
        var expected = Enumerable.Range(1, NavInputs.SystemMapMaxIndex).ToList();
        if (!ids.SequenceEqual(expected))
            throw new NavGenException($"the game copy has system maps {Describe(ids)}; expected 1..{NavInputs.SystemMapMaxIndex}");
        var results = new ConcurrentDictionary<int, MapAssets>();
        var failures = new ConcurrentDictionary<int, string>();
        Parallel.ForEach(ids, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, o.MaxParallelism) }, id =>
        {
            // every exception is a failure of that map (a bug in the voxel or DotRecast code included), so the patch
            // reports which map failed instead of an anonymous AggregateException
            try { results[id] = GenerateMap(inputs, id, o, cached?.Invoke(id)); }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                failures[id] = e is InvalidDataException or InvalidOperationException or NotSupportedException or KeyNotFoundException
                    ? e.Message : $"{e.GetType().Name}: {e.Message}";
            }
        });
        foreach (var (id, r) in results)
        {
            if (!r.Nav.Ok) failures.TryAdd(id, string.Join("; ", r.Nav.Errors.Take(3)));
            else if (r.Points.Points.Count == 0) failures.TryAdd(id, "no NavPoints");
            else if (r.Points.Points.Count > 192) failures.TryAdd(id, $"{r.Points.Points.Count} NavPoints (> 192)");
        }
        if (!failures.IsEmpty)
            throw new NavGenException("nav: " + string.Join("; ", failures.OrderBy(f => f.Key).Take(8).Select(f => $"map {f.Key}: {f.Value}"))
                + (failures.Count > 8 ? $" (+{failures.Count - 8} more)" : ""));
        return ids.Select(i => results[i]).ToList();
    }

    public static MapAssets GenerateMap(NavInputs inputs, int id, NavAssetOptions o, MapNav? nav = null)
    {
        var grid = inputs.Grid(id, o.Generation.WorldClip);
        nav ??= NavGenerator.Generate(id, grid, inputs.Blocks, o.Generation, o.Generation.WorldClip ? inputs.WorldSizes![id] : null);
        var graph = NavGraph.Build(nav.Tiles, o.Points.Climb);
        var points = NavPoints.Generate(graph, grid, inputs.Blocks, seed: id, o.Points);
        var births = BirthBlocks.Find(grid, BirthBlocks.Lists.Select(l => l.Id).ToHashSet());
        var lists = new List<BirthListReport>();
        var compsOf = new Dictionary<int, HashSet<int>>();
        foreach (var (name, bid) in BirthBlocks.Lists)
        {
            var cells = births.Where(b => b.Id == bid).ToList();
            var comps = new HashSet<int>();
            var off = 0;
            foreach (var (_, x, y, z) in cells)
            {
                if (graph.ComponentAt(x, y, z) is { } c) comps.Add(c);
                else off++;
            }
            compsOf[bid] = comps;
            lists.Add(new BirthListReport(name, cells.Count, off, comps));
        }
        // connected = all cop and robber births share one island (overlap alone would accept cops split over A and B)
        bool? connected = births.Any(b => b.Id == 0x8001) && births.Any(b => b.Id == 0x8002) ? compsOf[0x8001].Union(compsOf[0x8002]).Count() == 1 : null;
        var report = new MapReport(id, inputs.MapNames.GetValueOrDefault(id), nav.Tiles.Count, nav.PolyCount, points.TotalM2, points.KeptM2, points.ComponentsKept,
            points.Points.Count, points.CoverPoints, points.MaxNearest, points.FractionWithin10, connected, lists, nav.Warnings.Count, "");
        return new MapAssets(nav, points, report);
    }

    public static NavAssetResult Build(NavInputs inputs, byte[] guideBundle, byte[] stockCatalog, NavAssetOptions? options = null, Action<string>? log = null,
        Func<int, MapNav?>? cached = null)
    {
        var o = options ?? new NavAssetOptions();
        var template = NavBundleTemplate.From(guideBundle);
        var catalog = ContentCatalog.Parse(stockCatalog);
        if (!catalog.Write().AsSpan().SequenceEqual(stockCatalog)) throw new NavGenException("nav: the catalog does not round-trip byte-identically; refusing to edit it");
        var keyIndex = catalog.KeyIndex();
        var maps = GenerateAll(inputs, o, cached);

        // which maps go into the bundle: stock maps (keys already present) only with RegenerateStockMaps
        var delivered = new List<int>();
        var repoint = new HashSet<string>(StringComparer.Ordinal);
        var reports = new List<MapReport>();
        foreach (var m in maps)
        {
            var id = m.Report.MapId;
            var existing = Keys(id).Where(k => keyIndex.ContainsKey("s:" + k.Address)).Select(k => k.Address).ToList();
            string delivery;
            if (o.DeliverOnly is not null && !o.DeliverOnly.Contains(id)) delivery = "not delivered (--nav-maps)";
            else if (existing.Count > 0 && !o.RegenerateStockMaps) delivery = "stock assets kept";
            else
            {
                delivered.Add(id);
                repoint.UnionWith(existing);
                delivery = existing.Count > 0 ? "delivered, replaces stock" : "delivered";
            }
            reports.Add(m.Report with { Delivery = delivery });
        }
        if (delivered.Count == 0) throw new NavGenException("nav: no map to deliver");

        var hash = BundleHash(maps.Where(m => delivered.Contains(m.Report.MapId)));
        var fileName = $"cnrnav_assets_all_{hash}.bundle";
        var assets = new List<NavBundleAsset>();
        var catAssets = new List<CatalogAsset>();
        foreach (var m in maps.Where(m => delivered.Contains(m.Report.MapId)))
        {
            var id = m.Report.MapId;
            var s = id.ToString(CultureInfo.InvariantCulture);
            var k = Keys(id);
            assets.Add(new NavMeshBundleAsset(k[0].Key, s, m.Nav.Blobs, m.Nav.Bounds));
            assets.Add(new PrefabBundleAsset(k[1].Key, "NavPoints",
                m.Points.Points.Select((p, i) => (i == 0 ? "NavPoint" : $"NavPoint ({i})", NavPoints.ToLocal(p))).ToList()));
            assets.Add(new PrefabBundleAsset(k[2].Key, $"BlueNavInstruction_{s}", []));
            assets.Add(new PrefabBundleAsset(k[3].Key, $"RedNavInstruction_{s}", []));
            catAssets.AddRange(k.Select(x => new CatalogAsset(x.Address, x.Key, x.Type)));
        }
        var bundle = NavBundle.Build(template, hash, assets);
        var append = catalog.AppendBundle(fileName, hash, bundle.Length, catAssets, repoint);
        var patched = catalog.Write();
        var errors = Verify(bundle, patched, stockCatalog, fileName, delivered);
        if (errors.Count > 0) throw new NavGenException("nav: the written assets do not verify: " + string.Join("; ", errors.Take(8)));

        var ready = ReadyMaps(ContentCatalog.Parse(patched));
        if (!delivered.All(ready.Contains)) throw new NavGenException("nav: a delivered map does not resolve in the patched catalog");

        var lines = new List<string>();
        lines.AddRange(reports.Select(r => r.Line()));
        var disconnected = reports.Where(r => r.CopRobberConnected == false).Select(r => r.MapId).ToList();
        var small = reports.Where(r => r.KeptM2 < 350).Select(r => r.MapId).ToList();
        lines.Add($"nav: {maps.Count} maps generated and validated; {delivered.Count} delivered ({Describe(delivered)}); " +
                  $"{reports.Count(r => r.Delivery.StartsWith("stock", StringComparison.Ordinal))} stock kept");
        lines.Add($"nav: cop/robber not on one island (report only): {Describe(disconnected)}; kept area < 350 m²: {Describe(small)}");
        lines.Add($"nav: bundle {GameAssets.BundleDir}{fileName}: {bundle.Length} bytes sha256={Convert.ToHexString(SHA256.HashData(bundle)).ToLowerInvariant()}");
        lines.Add($"nav: catalog.json {stockCatalog.Length} -> {patched.Length} bytes; buckets {catalog.Buckets.Count}, entries {catalog.Entries.Count} " +
                  $"(+{catAssets.Count + 1}); {append.Assets.Count(a => a.Replaced)} stock key(s) re-pointed; dependency hash {append.DependencyHash}");
        lines.Add($"nav: nav-ready for the loader ({ready.Count}): {Describe(ready)}");
        foreach (var l in lines) log?.Invoke(l);
        return new NavAssetResult(fileName, hash, bundle, patched, delivered, reports, lines, ready);
    }

    /// <summary>System maps whose four LoadNavMeshScenes keys all resolve in <paramref name="catalog"/>.</summary>
    public static List<int> ReadyMaps(ContentCatalog catalog)
    {
        var keys = catalog.KeyIndex();
        return Enumerable.Range(1, NavInputs.SystemMapMaxIndex).Where(id => Keys(id).All(k => keys.ContainsKey("s:" + k.Address))).ToList();
    }

    /// <summary>md5 over the generator version and the delivered content, so the file name changes with the content.</summary>
    public static string BundleHash(IEnumerable<MapAssets> maps)
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        h.AppendData(Encoding.ASCII.GetBytes(GeneratorVersion));
        Span<byte> b = stackalloc byte[8];
        foreach (var m in maps)
        {
            BitConverter.TryWriteBytes(b, (long)m.Report.MapId);
            h.AppendData(b);
            foreach (var t in m.Nav.Blobs) { BitConverter.TryWriteBytes(b, (long)t.Length); h.AppendData(b); h.AppendData(t); }
            foreach (var p in m.Points.Points)
            {
                var (x, y, z) = NavPoints.ToLocal(p);
                BitConverter.TryWriteBytes(b, x); h.AppendData(b[..4]);
                BitConverter.TryWriteBytes(b, y); h.AppendData(b[..4]);
                BitConverter.TryWriteBytes(b, z); h.AppendData(b[..4]);
            }
        }
        return Convert.ToHexString(h.GetHashAndReset()).ToLowerInvariant();
    }

    public static string Describe(IReadOnlyCollection<int> ids) => ids.Count == 0 ? "none" : string.Join(",", ids);

    /// <summary>Structural checks of a written bundle and patched catalog (design §9.1.8), against the stock catalog.
    /// Used before anything is written and again on the bytes re-read from the output APK. Empty = all good.</summary>
    public static List<string> Verify(byte[] bundle, byte[] catalog, byte[] stockCatalog, string fileName, IReadOnlyCollection<int> delivered)
    {
        var errors = new List<string>();
        var container = NavAssetCheck.Bundle(bundle, fileName, delivered, errors);
        NavAssetCheck.Catalog(catalog, stockCatalog, fileName, bundle.Length, delivered, container, errors);
        return errors;
    }
}
