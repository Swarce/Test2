using System.Text;
using Cnr.NavGen;
using Cnr.NavGen.Nav;
using Cnr.NavGen.Unity;
using Cnr.NavGen.Voxel;

namespace Cnr.Tests;

/// <summary>Synthetic tests of the nav output side (design §10 steps 4-5): type-tree writer, bundle writer, catalog
/// append, poly graph and NavPoints. No game data: every input is built here.</summary>
public class NavGenOutTests
{
    private static NavBundleTemplate Template() => NavBundleTemplate.From(NavGenSynth.TemplateBundle().Bundle);

    // ---------------------------------------------------------------- type-tree writer

    [Fact]
    public void Type_tree_writer_reproduces_every_template_object_byte_for_byte()
    {
        var (bundle, raw) = NavGenSynth.TemplateBundle();
        var sf = UnityFs.Read(bundle).SerializedFiles().Single();
        foreach (var o in sf.Objects)
        {
            var tree = sf.Types[o.TypeIndex].Tree!;
            Assert.Equal(raw[o.PathId], TypeTreeWriter.WriteObject(tree, sf.ReadObject(o)));
        }
        // the older reduced NavMeshData tree (aligned u8 field) too
        var nav = NavGenSynth.NavMeshObject("x", [[1, 2, 3, 4, 5]], 0.5f, (1, 2, 3, 4, 5, 6));
        var sf2 = SerializedFile.Read(NavGenSynth.SerializedFile(SerializedFile.ClassNavMeshData, NavGenSynth.NavMeshTree(), [(7, nav)]));
        Assert.Equal(nav, TypeTreeWriter.WriteObject(sf2.Types[0].Tree!, sf2.ReadObject(sf2.Objects[0])));
    }

    [Fact]
    public void Type_tree_writer_refuses_missing_fields_and_wrong_kinds()
    {
        var sf = UnityFs.Read(NavGenSynth.TemplateBundle().Bundle).SerializedFiles().Single();
        var go = sf.Objects.Single(o => o.ClassId == SerializedFile.ClassGameObject);
        var tree = sf.Types[go.TypeIndex].Tree!;
        var v = sf.ReadObject(go);
        var missing = new UObject();
        foreach (var (k, x) in v.Fields.Where(f => f.Key != "m_Tag")) missing.Add(k, x);
        Assert.Contains("m_Tag", Assert.Throws<InvalidDataException>(() => TypeTreeWriter.WriteObject(tree, missing)).Message);
        var wrong = v.Clone();
        wrong.Set("m_Name", 5L);
        Assert.Throws<InvalidDataException>(() => TypeTreeWriter.WriteObject(tree, wrong));
        Assert.Throws<KeyNotFoundException>(() => v.Clone().Set("m_Nope", 1L));
    }

    [Fact]
    public void Template_without_a_required_field_is_refused()
    {
        var ex = Assert.Throws<InvalidDataException>(() => NavBundleTemplate.From(NavGenSynth.TemplateBundle(transformHasFather: false).Bundle));
        Assert.Contains("m_Father", ex.Message);
    }

    // ---------------------------------------------------------------- bundle writer

    private static List<NavBundleAsset> Assets(int id, int points = 3)
    {
        var k = NavAssetBuilder.Keys(id);
        var s = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return
        [
            new NavMeshBundleAsset(k[0].Key, s, [NavGenTests.SyntheticTileBlob()], new SourceBounds(0, 1, 0, 4, 2, 4)),
            new PrefabBundleAsset(k[1].Key, "NavPoints", Enumerable.Range(0, points).Select(i => (i == 0 ? "NavPoint" : $"NavPoint ({i})", ((float)i, 1.5f, 2f))).ToList()),
            new PrefabBundleAsset(k[2].Key, $"BlueNavInstruction_{s}", []),
            new PrefabBundleAsset(k[3].Key, $"RedNavInstruction_{s}", []),
        ];
    }

    [Fact]
    public void Bundle_writer_output_reparses_and_passes_the_structural_checks()
    {
        const string hash = "0123456789abcdef0123456789abcdef";
        var assets = Assets(7).Concat(Assets(12, 5)).ToList();
        var bundle = NavBundle.Build(Template(), hash, assets);
        Assert.Equal(bundle, NavBundle.Build(Template(), hash, assets)); // deterministic

        var errors = new List<string>();
        var container = NavAssetCheck.Bundle(bundle, $"cnrnav_assets_all_{hash}.bundle", [7, 12], errors);
        Assert.Empty(errors);
        Assert.Equal(8, container.Count);

        var fs = UnityFs.Read(bundle);
        Assert.Equal(0x40u, fs.Flags);
        Assert.Equal(NavBundle.CabName(hash), Assert.Single(fs.Nodes).Path);
        var sf = fs.SerializedFiles().Single();
        Assert.Equal(NavBundleTemplate.Classes, sf.Types.Select(t => t.ClassId));
        Assert.Equal(sf.Objects.Select(o => o.PathId).Order(), sf.Objects.Select(o => o.PathId));
        Assert.All(sf.Objects, o => Assert.Equal(0, o.ByteStart % 8));
        Assert.Equal(sf.FileSize, sf.DataOffset + sf.Objects.Max(o => o.ByteStart + o.ByteSize));
        // 2 navmeshes + 2 × (root + 3 or 5 points) GameObject/Transform pairs + 4 empty instruction roots + AssetBundle
        Assert.Equal(2 + 2 * (1 + 3) + 2 * (1 + 5) + 2 * 4 + 1, sf.Objects.Count);

        var ab = sf.ReadObject(sf.Find(1)!);
        Assert.Equal(hash + ".bundle", ab.Str("m_Name"));
        Assert.Equal(["n12b", "n12m", "n12p", "n12r", "n7b", "n7m", "n7p", "n7r"], ab.Objs("m_Container").Select(p => p.Str("first")));
        Assert.Empty(ab.List("m_Dependencies"));

        var nav = NavMeshDataAsset.From(0, sf.ReadObject(sf.Objects.Single(o => o.ClassId == SerializedFile.ClassNavMeshData && sf.ReadObject(o).Str("m_Name") == "7")));
        Assert.Equal(NavGenTests.SyntheticTileBlob(), Assert.Single(nav.Tiles));
        Assert.Equal(new SourceBounds(0, 1, 0, 4, 2, 4), nav.SourceBounds);
        Assert.Equal(0.5f, nav.BuildSettings.F("agentRadius")); // copied from the template
        var rot = nav.Raw.Obj("m_Rotation");
        Assert.Equal(1f, rot.F("w"));

        var roots = HierarchyNode.Roots(sf);
        var points = roots.Where(r => r.Name == "NavPoints").OrderBy(r => r.Children.Count).ToList();
        Assert.Equal([3, 5], points.Select(p => p.Children.Count));
        Assert.Equal(["NavPoint", "NavPoint (1)", "NavPoint (2)"], points[0].Children.Select(c => c.Name));
        Assert.All(points[0].Children, c => Assert.True(c.IdentityRotationScale));
        Assert.Equal((2.0, 1.5, 2.0), points[0].Children[2].Local);
        Assert.Contains(roots, r => r.Name == "RedNavInstruction_12" && r.Children.Count == 0);
    }

    [Fact]
    public void Structural_checks_catch_a_tampered_bundle()
    {
        const string hash = "0123456789abcdef0123456789abcdef";
        var bundle = NavBundle.Build(Template(), hash, Assets(7));
        var errors = new List<string>();
        NavAssetCheck.Bundle(bundle, $"cnrnav_assets_all_{hash}.bundle", [7, 8], errors); // map 8 is not in it
        Assert.Contains(errors, e => e.Contains("container keys"));
        errors.Clear();
        NavAssetCheck.Bundle(bundle, "cnrnav_assets_all_ffffffffffffffffffffffffffffffff.bundle", [7], errors);
        Assert.Contains(errors, e => e.Contains("CAB name"));
        errors.Clear();
        NavAssetCheck.Bundle(bundle[..^4], $"cnrnav_assets_all_{hash}.bundle", [7], errors);
        Assert.Contains(errors, e => e.Contains("does not parse"));
        Assert.Throws<InvalidDataException>(() => NavBundle.Build(Template(), hash, [.. Assets(7), .. Assets(7)]));
    }

    // ---------------------------------------------------------------- catalog

    [Fact]
    public void Catalog_round_trips_and_appends_without_touching_old_data()
    {
        var stock = NavGenSynth.Catalog();
        var c = ContentCatalog.Parse(stock);
        Assert.Equal(stock, c.Write()); // no-op round trip is byte-identical
        Assert.Equal(4, c.Buckets.Count);
        Assert.Equal(12345, c.Key(3));
        Assert.Empty(c.DuplicateKeys());

        const string hash = "0123456789abcdef0123456789abcdef";
        var file = $"cnrnav_assets_all_{hash}.bundle";
        var bundle = NavBundle.Build(Template(), hash, Assets(3));
        var assets = NavAssetBuilder.Keys(3).Select(k => new CatalogAsset(k.Address, k.Key, k.Type)).ToList();
        var r = c.AppendBundle(file, hash, bundle.Length, assets);
        Assert.All(r.Assets, a => Assert.False(a.Replaced));
        var patched = c.Write();
        var text = Encoding.UTF8.GetString(patched);
        Assert.StartsWith("{\"m_LocatorId\":\"AddressablesMainContentCatalog\",\"m_InternalIds\":[", text);
        Assert.EndsWith(",\"m_InternalIdPrefixes\":[]}", text);

        var errors = new List<string>();
        var container = NavAssetCheck.Bundle(bundle, file, [3], errors);
        NavAssetCheck.Catalog(patched, stock, file, bundle.Length, [3], container, errors);
        Assert.Empty(errors);

        var p = ContentCatalog.Parse(patched);
        Assert.Equal(4 + 2 + 4, p.Buckets.Count);
        Assert.Equal(2 + 1 + 4, p.Entries.Count);
        var opts = p.Extra(p.Entries[2].ExtraData)!.Value;
        Assert.Contains($"\"m_Hash\":\"{hash}\",\"m_Crc\":0,", opts.Json);
        Assert.Contains($"\"m_BundleSize\":{bundle.Length},", opts.Json);
        Assert.Equal(r.DependencyHash.ToString(System.Globalization.CultureInfo.InvariantCulture), p.Key(r.DependencyKeyBucket));
        Assert.NotEqual(777001, r.DependencyHash);

        // a wrong bundle size, or a changed old bucket, is caught
        errors.Clear();
        NavAssetCheck.Catalog(patched, stock, file, bundle.Length + 1, [3], container, errors);
        Assert.Contains(errors, e => e.Contains("m_BundleSize"));
    }

    [Fact]
    public void Catalog_never_adds_a_key_twice_and_re_points_only_on_request()
    {
        var stock = NavGenSynth.Catalog();
        var assets = NavAssetBuilder.Keys(33).Select(k => new CatalogAsset(k.Address, k.Key, k.Type)).ToList();
        Assert.Contains("already in the catalog", Assert.Throws<InvalidDataException>(() =>
            ContentCatalog.Parse(stock).AppendBundle("cnrnav_assets_all_x.bundle", "x", 10, assets)).Message);
        Assert.Throws<InvalidDataException>(() => ContentCatalog.Parse(stock).AppendBundle("guide.bundle", "x", 10, []));

        const string hash = "0123456789abcdef0123456789abcdef";
        var file = $"cnrnav_assets_all_{hash}.bundle";
        var bundle = NavBundle.Build(Template(), hash, Assets(33));
        var c = ContentCatalog.Parse(stock);
        var r = c.AppendBundle(file, hash, bundle.Length, assets, new HashSet<string> { assets[0].Address });
        Assert.Equal([true, false, false, false], r.Assets.Select(a => a.Replaced));
        var patched = c.Write();
        var errors = new List<string>();
        var container = NavAssetCheck.Bundle(bundle, file, [33], errors);
        NavAssetCheck.Catalog(patched, stock, file, bundle.Length, [33], container, errors);
        Assert.Empty(errors);
        var p = ContentCatalog.Parse(patched);
        Assert.Equal(4 + 2 + 3, p.Buckets.Count); // file key, dependency key, 3 new addresses (1 re-pointed)
        Assert.Equal([3], p.Buckets[1].Entries); // the stock 33 navmesh key now resolves to the new entry
        Assert.Empty(p.DuplicateKeys());
        Assert.Throws<ArgumentException>(() => ContentCatalog.Parse(stock).AppendBundle(file, hash, 1, [new CatalogAsset("a", "q\"x", NavAssetBuilder.GameObjectType)]));
    }

    // ---------------------------------------------------------------- graph + NavPoints

    [Fact]
    public void Poly_graph_joins_tiles_through_portals_within_the_climb_only()
    {
        // 60 × 20 floor across the tile border: one component spanning both tiles
        var nav = NavGenerator.Generate(1, NavGenTests.Floor(60, 20), NavGenTests.SyntheticBlocks(), new NavGenOptions { WorldClip = false });
        var g = NavGraph.Build(nav.Tiles);
        Assert.Single(g.Component.Distinct());
        Assert.InRange(g.ComponentArea.Values.Single(), 59 * 19 * 0.95, 60 * 20);
        // the same floor with the right half one block higher (a 1 m step): two islands
        var step = NavGenerator.Generate(1, NavGenTests.Floor(60, 20, gr =>
        {
            for (var x = 30; x < 60; x++)
                for (var z = 0; z < 20; z++) gr.Ids[gr.Index(x, 2, z)] = 1;
        }), NavGenTests.SyntheticBlocks(), new NavGenOptions { WorldClip = false });
        Assert.Equal(2, NavGraph.Build(step.Tiles).Component.Distinct().Count());
        Assert.Null(g.ComponentAt(-5, 2, -5));
        Assert.NotNull(g.ComponentAt(10, 2, 10));
    }

    private static (NavGraph Graph, VoxelGrid Grid) Room(Action<VoxelGrid>? edit = null)
    {
        // 40 × 40 floor at y 1 with a 2-high wall ring and a pillar block in the middle, a cop and a robber birth
        var grid = NavGenTests.Floor(40, 40, gr =>
        {
            for (var i = 0; i < 40; i++)
                for (var y = 2; y <= 3; y++)
                {
                    gr.Ids[gr.Index(i, y, 0)] = 1; gr.Ids[gr.Index(i, y, 39)] = 1;
                    gr.Ids[gr.Index(0, y, i)] = 1; gr.Ids[gr.Index(39, y, i)] = 1;
                }
            for (var x = 18; x < 22; x++)
                for (var z = 18; z < 22; z++)
                    for (var y = 2; y <= 3; y++) gr.Ids[gr.Index(x, y, z)] = 1;
            gr.Ids[gr.Index(5, 2, 5)] = 0x8001;
            gr.Ids[gr.Index(34, 2, 34)] = 0x8002;
            edit?.Invoke(gr);
        });
        var nav = NavGenerator.Generate(1, grid, NavGenTests.SyntheticBlocks(), new NavGenOptions { WorldClip = false });
        Assert.True(nav.Ok, string.Join("; ", nav.Errors));
        return (NavGraph.Build(nav.Tiles), grid);
    }

    [Fact]
    public void NavPoints_cover_the_reachable_floor_hug_walls_and_are_deterministic()
    {
        var (g, grid) = Room();
        var r = NavPoints.Generate(g, grid, NavGenTests.SyntheticBlocks(), seed: 5);
        Assert.True(r.MainFromBirths);
        Assert.Equal(1, r.ComponentsKept);
        Assert.InRange(r.Points.Count, 10, 180);
        Assert.True(r.CoverPoints > 0);
        Assert.InRange(r.MaxNearest, 0, 6.5);
        Assert.Equal(1.0, r.FractionWithin10);
        // every point is on the floor (nav y = top 2 + 1/12), inside the room
        Assert.All(r.Points, p => { Assert.Equal(2 + 1 / 12.0, p.Y, 3); Assert.InRange(p.X, 1, 39); Assert.InRange(p.Z, 1, 39); });
        // cover points are within 1 m of the eroded edge, i.e. ≤ 1.5 m from a wall face
        foreach (var p in r.Points.Take(r.CoverPoints))
        {
            var dWall = new[] { p.X - 1, 39 - p.X, p.Z - 1, 39 - p.Z, Math.Max(Math.Abs(p.X - 20) - 2, Math.Abs(p.Z - 20) - 2) }.Min();
            Assert.InRange(dWall, 0, 1.6);
        }
        Assert.Equal(r.Points, NavPoints.Generate(g, grid, NavGenTests.SyntheticBlocks(), seed: 5).Points);
        // prefab local position: world − 0.5, y = block top − 0.5
        Assert.Equal((9.5f, 1.5f, 9.5f), NavPoints.ToLocal((10, 2 + 1 / 12.0, 10)));
    }

    [Fact]
    public void NavPoints_stay_on_the_birth_component_and_respect_the_cap()
    {
        // a separate raised platform (2 m up, unreachable) without births: no point may land on it
        var (g, grid) = Room(gr =>
        {
            for (var x = 25; x < 35; x++)
                for (var z = 5; z < 15; z++) gr.Ids[gr.Index(x, 3, z)] = 1;
        });
        Assert.True(g.ComponentArea.Count >= 2);
        var r = NavPoints.Generate(g, grid, NavGenTests.SyntheticBlocks(), seed: 1);
        Assert.All(r.Points, p => Assert.Equal(2 + 1 / 12.0, p.Y, 3));
        var capped = NavPoints.Generate(g, grid, NavGenTests.SyntheticBlocks(), seed: 1, new NavPointsOptions { MaxPoints = 4, FillSpacing = 1 });
        Assert.Equal(4, capped.Points.Count);
        Assert.True(capped.CoverPoints <= 2);
    }
}
