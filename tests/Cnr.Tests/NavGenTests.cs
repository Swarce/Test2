using System.Text;
using Cnr.NavGen;
using Cnr.NavGen.Nav;
using Cnr.NavGen.Unity;
using Cnr.NavGen.Voxel;

namespace Cnr.Tests;

/// <summary>Navgen on synthetic data only; these always run.</summary>
public class NavGenTests
{
    // ---------------------------------------------------------------- LZ4 / UnityFS / SerializedFile

    [Fact]
    public void Lz4_decodes_literals_and_overlapping_matches()
    {
        // "abc" literal, then a match of 9 at offset 3 (overlapping), then literal "Z"
        byte[] block = [0x35, (byte)'a', (byte)'b', (byte)'c', 3, 0, 0x10, (byte)'Z'];
        Assert.Equal("abcabcabcabcZ", Encoding.ASCII.GetString(Lz4Block.Decode(block, 13)));
        var big = Enumerable.Range(0, 1000).Select(i => (byte)i).ToArray();
        Assert.Equal(big, Lz4Block.Decode(NavGenSynth.Lz4Literals(big), big.Length));
    }

    [Theory]
    [InlineData(new byte[] { 0x35, 1, 2, 3, 9, 0, 0x10, 0 })]  // offset beyond the output
    [InlineData(new byte[] { 0x35, 1, 2, 3, 0, 0 })]           // offset 0
    [InlineData(new byte[] { 0xF0, 255 })]                      // truncated length
    [InlineData(new byte[] { 0x50, 1, 2 })]                     // literals past the end
    public void Lz4_rejects_malformed_blocks(byte[] block) =>
        Assert.Throws<InvalidDataException>(() => Lz4Block.Decode(block, 64));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Bundle_reader_round_trips_a_synthetic_navmesh_object(bool lz4)
    {
        var tile = SyntheticTileBlob();
        var obj = NavGenSynth.NavMeshObject("7", [tile, tile], 0.5f, (10, 2, 20, 10, 1, 20));
        var sf = NavGenSynth.SerializedFile(SerializedFile.ClassNavMeshData, NavGenSynth.NavMeshTree(), [(-5, obj), (42, obj)]);
        var bundle = UnityFs.Read(NavGenSynth.Bundle("CAB-synthetic", sf, lz4));
        Assert.Equal(lz4 ? 0x243u : 0x240u, bundle.Flags);
        var file = Assert.Single(bundle.SerializedFiles());
        Assert.Equal(22u, file.Version);
        Assert.Equal("2022.3.62f2c1", file.UnityVersion);
        Assert.Equal([-5L, 42L], file.Objects.Select(o => o.PathId));
        Assert.Contains("m_SourceBounds:AABB", file.Types[0].Tree!.Fields().Select(f => f[(f.LastIndexOf('.') + 1)..]));
        var a = NavMeshDataAsset.From(42, file.ReadObject(file.Objects[1]));
        Assert.Equal("7", a.Name);
        Assert.Equal(2, a.Tiles.Count);
        Assert.Equal(tile, a.Tiles[0]);
        Assert.Equal(Enumerable.Range(0, 16).Select(i => (byte)i), a.TileHashes[1]);
        Assert.Equal(new SourceBounds(0, 1, 0, 20, 3, 40), a.SourceBounds);
        Assert.Equal(0.5f, a.BuildSettings.F("agentRadius"));
        Assert.Equal(7, a.BuildSettings.I("debugFlag"));
        Assert.True(file.Types[0].RawEnd > file.Types[0].RawStart);
    }

    [Fact]
    public void Bundle_reader_refuses_truncated_or_foreign_data()
    {
        var sf = NavGenSynth.SerializedFile(SerializedFile.ClassNavMeshData, NavGenSynth.NavMeshTree(), [(1, NavGenSynth.NavMeshObject("x", [], 1, (0, 0, 0, 0, 0, 0)))]);
        var b = NavGenSynth.Bundle("CAB-x", sf, true);
        Assert.Throws<InvalidDataException>(() => UnityFs.Read(b[..^3]));
        Assert.Throws<InvalidDataException>(() => UnityFs.Read([.. "UnityWeb\0"u8, .. new byte[40]]));
        Assert.Throws<InvalidDataException>(() => SerializedFile.Read(sf[..^8]));
    }

    // ---------------------------------------------------------------- VAND

    /// <summary>Two triangles sharing an edge in tile (0,0), y = 1.</summary>
    internal static VandTile SyntheticTile()
    {
        var t = new VandTile { X = 0, Y = 0, BMin = [0, 1, 0], BMax = [42.666668f, 5.1f, 42.666668f], BvQuantFactor = 6 };
        t.Verts = [1, 1, 1, 1, 1, 3, 3, 1, 1, 3, 1, 3];
        var a = new VandPoly { Flags = 1, VertCount = 3 };
        a.Verts[0] = 0; a.Verts[1] = 1; a.Verts[2] = 2; a.Neis[1] = 2;
        var b = new VandPoly { Flags = 1, VertCount = 3 };
        b.Verts[0] = 1; b.Verts[1] = 3; b.Verts[2] = 2; b.Neis[2] = 1;
        t.Polys = [a, b];
        return VandRebuild.Rebuild(t);
    }

    internal static byte[] SyntheticTileBlob() => Vand.Encode(SyntheticTile());

    [Fact]
    public void Vand_codec_round_trips_and_matches_the_size_formula()
    {
        var blob = SyntheticTileBlob();
        Assert.Equal(Vand.Size(4, 2, 2, 0, 2, 4), blob.Length);
        Assert.Equal("VAND"u8.ToArray(), blob[..4]);
        var t = Vand.Decode(blob);
        Assert.Equal(16, t.Version);
        Assert.Equal(blob, Vand.Encode(t));
        Assert.Empty(VandValidate.Validate(blob));
        // detail: one triangle per poly, cumulative triBase; BV: 3 nodes + 1 zero node
        Assert.Equal([new VandDetailMesh(0, 0, 0, 1), new VandDetailMesh(0, 1, 0, 1)], t.DetailMeshes);
        Assert.Equal(4, t.BvTree.Count);
        Assert.Equal(-3, t.BvTree[0].I);
        Assert.Equal(0, t.BvTree[3].I);
        Assert.Equal([0, 1], new[] { t.BvTree[1].I, t.BvTree[2].I }.Order());
        // leaf x/z are exact cells of (v − bmin)·6, y is the whole-unit slab 6·floor(y − bmin.y) .. +6
        var leaf = t.BvTree.Take(3).Single(n => n.I == 0);
        Assert.Equal([6, 0, 6], leaf.BMin.Select(x => (int)x));
        Assert.Equal([18, 6, 18], leaf.BMax.Select(x => (int)x));
    }

    [Fact]
    public void Vand_decode_applies_the_libunity_load_checks()
    {
        var blob = SyntheticTileBlob();
        Assert.Contains("addTile reject", VandValidate.Validate([.. blob, 0, 0, 0, 0]).Single());
        var bad = (byte[])blob.Clone();
        bad[4] = 7; // version
        Assert.Throws<InvalidDataException>(() => Vand.Decode(bad));
        bad = (byte[])blob.Clone();
        bad[0] = (byte)'X';
        Assert.Throws<InvalidDataException>(() => Vand.Decode(bad));
    }

    [Fact]
    public void Vand_validation_catches_structural_errors()
    {
        var t = SyntheticTile();
        t.Polys[0].Neis[4] = 9; // unused slot
        Assert.Contains(VandValidate.Validate(t), e => e.Contains("unused slot"));

        t = SyntheticTile();
        t.Polys[1].Neis[2] = 0; // one-sided neighbour
        Assert.Contains(VandValidate.Validate(t), e => e.Contains("not symmetric"));

        t = SyntheticTile();
        t.Polys[0].Neis[0] = Vand.ExtLink | 4; // portal edge at x = 1, not on the tile border
        Assert.Contains(VandValidate.Validate(t), e => e.Contains("not on tile border"));

        t = SyntheticTile();
        (t.Polys[0].Verts[1], t.Polys[0].Verts[2]) = (t.Polys[0].Verts[2], t.Polys[0].Verts[1]); // reversed winding
        Assert.Contains(VandValidate.Validate(t), e => e.Contains("winding"));

        t = SyntheticTile();
        t.Verts[1] = 9; // above the header bounds
        Assert.Contains(VandValidate.Validate(t), e => e.Contains("outside header bounds"));

        t = SyntheticTile();
        t.BvTree.Take(3).Single(n => n.I == 0).I = 1; // poly 1 covered twice, poly 0 not at all
        Assert.Contains(VandValidate.Validate(t), e => e.Contains("bv leaves"));

        Assert.Contains(VandValidate.ValidateSet([SyntheticTile(), SyntheticTile()]), e => e.Contains("duplicate tile"));
    }

    [Fact]
    public void Triangulation_is_the_old_recast_hull_fan()
    {
        // a regular hexagon: hull = [5,0,1,2,3,4], start at vertex 5
        var vs = Enumerable.Range(0, 6).Select(i => (Math.Cos(i * Math.PI / 3), 0.0, -Math.Sin(i * Math.PI / 3))).ToList();
        var tris = VandRebuild.TriangulatePoly(vs);
        Assert.Equal(4, tris.Count);
        Assert.Equal((5, 0, 4), ((int)tris[0].V0, (int)tris[0].V1, (int)tris[0].V2));
        // every poly edge is flagged exactly once across the triangles
        var boundary = tris.Sum(t => (t.EdgeFlags & 1) + (t.EdgeFlags >> 2 & 1) + (t.EdgeFlags >> 4 & 1));
        Assert.Equal(6, boundary);
    }

    [Fact]
    public void Msvc_qsort_reproduces_the_reference_tie_order()
    {
        // keys and the order produced by the research's reference emulation (scratch vand.py) on the same input
        int[] keys = [0, 2, 4, 1, 3, 0, 2, 4, 1, 3, 0, 2, 4, 1, 3, 0, 2, 4, 1, 3, 0, 2, 4, 3, 3, 1, 0, 4, 4, 2, 2, 2, 1];
        int[] expected = [0, 26, 15, 5, 20, 10, 32, 8, 25, 18, 3, 13, 16, 11, 30, 29, 1, 31, 6, 21, 4, 19, 9, 23, 24, 14, 27, 28, 17, 2, 7, 22, 12];
        var items = keys.Select((k, i) => (Index: i, Key: k)).ToArray();
        MsvcQsort.Sort(items.AsSpan(), x => x.Key);
        Assert.Equal(expected, items.Select(x => x.Index));
        var rnd = new Random(5);
        var r = Enumerable.Range(0, 500).Select(_ => rnd.Next(40)).ToArray();
        MsvcQsort.Sort(r.AsSpan(), x => x);
        Assert.Equal(r.Order(), r);
    }

    // ---------------------------------------------------------------- voxels

    [Fact]
    public void Region_decode_is_z_fastest_drops_y0_and_clips_to_the_loaded_world()
    {
        var s0 = NavGenSynth.Section((2, 3, 5, 0x0102, 3), (4, 0, 4, 1, 0), (15, 15, 15, 7, 1));
        var region = NavGenSynth.Region(new Dictionary<string, byte[]>
        {
            ["0_0_0"] = s0,
            ["1_0_0"] = NavGenSynth.Section((0, 1, 0, 9, 0)),
            ["0_4_0"] = NavGenSynth.Section((0, 1, 0, 9, 0)), // y >= 64: never loaded
        });
        var files = new Dictionary<string, byte[]> { ["r.0.0.nbt"] = region };
        var g = VoxelGrid.Load(files, null);
        Assert.Equal((32, 16, 16), (g.SizeX, g.SizeY, g.SizeZ));
        Assert.Equal(0x0102, g.Id(2, 3, 5));
        Assert.Equal(3, g.Dirs[g.Index(2, 3, 5)]);
        Assert.Equal(0, g.Id(4, 0, 4)); // world y 0 is air
        Assert.Equal(7, g.Id(15, 15, 15));
        Assert.Equal(9, g.Id(16, 1, 0));
        var clipped = VoxelGrid.Load(files, new WorldSize(16, 16)); // only chunk 0 is loaded
        Assert.Equal(16, clipped.SizeX);
        Assert.Equal(0x0102, clipped.Id(2, 3, 5));
    }

    [Fact]
    public void Nbt_reader_handles_all_tags_and_compressions()
    {
        var w = new NavGenSynth.BeWriter();
        w.U8(10); w.NbtStr("r");
        w.U8(1); w.NbtStr("b"); w.U8(0xFF);
        w.U8(3); w.NbtStr("i"); w.I32(-7);
        w.U8(9); w.NbtStr("l"); w.U8(8); w.I32(2); w.NbtStr("x"); w.NbtStr("y");
        w.U8(11); w.NbtStr("ia"); w.I32(2); w.I32(1); w.I32(2);
        w.U8(0);
        var raw = w.ToArray();
        var (name, root) = Nbt.Parse(raw);
        var d = Assert.IsType<Dictionary<string, object>>(root);
        Assert.Equal("r", name);
        Assert.Equal(-1L, d["b"]);
        Assert.Equal(-7L, d["i"]);
        Assert.Equal(["x", "y"], (List<object>)d["l"]);
        Assert.Equal([1, 2], (int[])d["ia"]);
        var z = new MemoryStream();
        using (var zs = new System.IO.Compression.ZLibStream(z, System.IO.Compression.CompressionLevel.Fastest, true)) zs.Write(raw);
        Assert.Equal(-7L, ((Dictionary<string, object>)Nbt.Parse(z.ToArray()).Value)["i"]);
        Assert.Throws<InvalidDataException>(() => Nbt.Parse(raw[..^4]));
    }

    [Fact]
    public void Description_password_is_recovered_from_metadata_literals()
    {
        const string pw = "Synth3tic-Pass"; // synthetic: the game's own password is never stored anywhere in the repo
        var blob = NavGenSynth.Description(pw, """{"Name":"t","Size":4,"SizeX":5}""");
        var meta = TestData.Metadata(["short", "decoy-literal-1", "with space no", "another_decoy", pw, "later-literal"]);
        var found = Description.FindPassword(meta, blob);
        Assert.Equal(pw, Encoding.ASCII.GetString(found));
        using var doc = Description.Decrypt(blob, found)!;
        Assert.Equal(new WorldSize(5 * 16 + 16, 4 * 16 + 16), Description.WorldSizeOf(doc.RootElement));
        Assert.Equal("t", Description.Name(doc.RootElement));
        Assert.Null(Description.Decrypt(blob, "decoy-literal-1"u8));
        Assert.Throws<InvalidDataException>(() => Description.FindPassword(TestData.Metadata(["nothing-here"]), blob));
    }

    internal static BlockTable SyntheticBlocks() => new(new Dictionary<int, BlockDescriptor>
    {
        [1] = new(1, VoxelShape.Cube, true, 0, 0, default, default, default),
        [2] = new(2, VoxelShape.HalfCube, true, 0, 0, default, default, default),
        [3] = new(3, VoxelShape.Cross, true, 0, 0, default, default, default),
        [8] = new(8, VoxelShape.Cube, false, 0, BlockDescriptor.RenderLiquid, default, default, default),
        [0x8001] = new(0x8001, VoxelShape.Cube, true, 0, 0, default, default, default),
        [0x8007] = new(0x8007, VoxelShape.Empty, false, 0, 0, default, default, default),
        [BlockTable.AirWall] = new(BlockTable.AirWall, VoxelShape.Cube, true, 2, 0, default, default, default),
    });

    [Fact]
    public void Block_ids_resolve_like_the_game()
    {
        var t = SyntheticBlocks();
        Assert.NotNull(t.Resolve(1));
        Assert.Null(t.Resolve(0));
        Assert.Null(t.Resolve(0x8001));  // spawn marker: air in a match
        Assert.NotNull(t.Resolve(0x8007)); // teleport: shown in game
        Assert.Null(t.Resolve(299));     // unknown id: dictionary miss
        Assert.True(BlockTable.IsDisplayInGame(0x8016));
        Assert.False(BlockTable.IsDisplayInGame(0x8107));
        Assert.False(t.Resolve(3)!.IsCollidable);
        Assert.True(t.Resolve(8)!.IsLiquid);
    }

    [Fact]
    public void Rotations_map_the_unit_cell_onto_itself()
    {
        for (var r = 0; r < Rotation.Count; r++)
        {
            double[] corners = [0, 0, 0, 1, 1, 1];
            Rotation.Apply(corners, r);
            Assert.All(corners, c => Assert.True(Math.Abs(c) < 1e-9 || Math.Abs(c - 1) < 1e-9));
        }
        double[] p = [0.5, 0.5, 1]; // +z face centre
        Rotation.Apply(p, 4);         // X0_Y90_Z0 sends +z to +x
        Assert.Equal([1, 0.5, 0.5], p.Select(v => Math.Round(v, 9)));
    }

    /// <summary>A grid of <paramref name="sx"/> × <paramref name="sz"/> floor cubes at y = 1 (top at y 2).</summary>
    internal static VoxelGrid Floor(int sx, int sz, Action<VoxelGrid>? edit = null)
    {
        var g = new VoxelGrid(0, 0, sx, 16, sz);
        for (var x = 0; x < sx; x++)
            for (var z = 0; z < sz; z++) g.Ids[g.Index(x, 1, z)] = 1;
        edit?.Invoke(g);
        return g;
    }

    [Fact]
    public void Collision_mesh_culls_shared_faces_and_masks_liquid_floors()
    {
        var g = Floor(4, 4, g =>
        {
            g.Ids[g.Index(0, 2, 0)] = 8;      // water over (0,0)
            g.Ids[g.Index(3, 2, 3)] = 2;      // half cube, direction 3 = upper half
            g.Dirs[g.Index(3, 2, 3)] = 3;
            g.Ids[g.Index(2, 5, 2)] = 0x8001; // marker: air
        });
        var m = CollisionMesh.Build(g, SyntheticBlocks());
        Assert.Equal(new SourceBounds(0, 1, 0, 4, 3, 4), m.Bounds);
        // 16 tops + 16 bottoms + 16 sides of the floor (shared faces culled) + 12 of the half cube
        Assert.Equal(2 * (16 + 16 + 16) + 12, m.TriangleCount);
        Assert.Equal(8, m.Areas.Count(a => a == RecastBuild.Unwalkable)); // the 4 exposed faces of the floor cell under water
        var hc = Enumerable.Range(0, m.TriangleCount).Where(i => m.Verts[m.Tris[3 * i] * 3] >= 3 && m.Verts[m.Tris[3 * i] * 3 + 1] > 2).ToList();
        Assert.Equal(3.0f, hc.Max(i => m.Verts[m.Tris[3 * i] * 3 + 1])); // upper half: top at y 3
        var proto = CollisionMesh.Build(g, SyntheticBlocks(), CollisionOptions.Prototype);
        Assert.Equal(2.5f, Enumerable.Range(0, proto.Verts.Length / 3).Max(i => proto.Verts[3 * i + 1])); // box: lower half
    }

    [Fact]
    public void Generated_tiles_follow_the_unity_conventions()
    {
        // 60 × 20 floor: crosses the tile border at x = 42.667
        var nav = NavGenerator.Generate(1, Floor(60, 20), SyntheticBlocks(), new NavGenOptions { WorldClip = false });
        Assert.True(nav.Ok, string.Join("; ", nav.Errors));
        Assert.Empty(nav.Warnings);
        Assert.Equal([(0, 0), (1, 0)], nav.Tiles.Select(t => (t.X, t.Y)));
        var tw = 256 / 6f;
        foreach (var t in nav.Tiles)
        {
            Assert.Equal(1f, t.BMin[1]);
            Assert.Equal((float)(2 + 4.1), t.BMax[1]);
            Assert.Equal(Math.Max(t.X * (256 / 6.0), 0), t.BMin[0], 5);
            Assert.Equal(Math.Min((t.X + 1) * (256 / 6.0), 60), t.BMax[0], 5);
            for (var i = 0; i < t.VertCount; i++) Assert.Equal(2 + 1 / 12.0, t.Verts[3 * i + 1], 4); // block top + 1/12
            // erosion of 0.5 m from the open floor edges
            Assert.True(Enumerable.Range(0, t.VertCount).All(i => t.Verts[3 * i + 2] >= 0.5 - 1e-4 && t.Verts[3 * i + 2] <= 19.5 + 1e-4));
        }
        // portals on both sides of the shared border, exactly on f32(256/6)
        var left = nav.Tiles[0];
        var portals = left.Polys.SelectMany(p => Enumerable.Range(0, p.VertCount).Where(j => p.Neis[j] == (Vand.ExtLink | 0)).Select(j => left.Vert(p.Verts[j]).X)).ToList();
        Assert.NotEmpty(portals);
        Assert.All(portals, x => Assert.Equal((double)tw, x));
        Assert.Contains(nav.Tiles[1].Polys, p => p.Neis.Take(p.VertCount).Contains((ushort)(Vand.ExtLink | 4)));
        var cov = Coverage.Compare(Coverage.Raster(nav.Tiles), Coverage.Raster(nav.Blobs.Select(b => Vand.Decode(b))));
        Assert.Equal(1.0, cov.IoU);
        Assert.InRange(cov.GenM2, 1050, 59 * 19 + 1);
    }

    [Fact]
    public void Two_cell_headroom_is_not_walkable()
    {
        // a roof 2 cells above part of the floor (y 4): agent height 2 m needs more than 2 free cells
        var g = Floor(20, 20, g =>
        {
            for (var x = 5; x < 15; x++)
                for (var z = 5; z < 15; z++) g.Ids[g.Index(x, 4, z)] = 1;
        });
        var nav = NavGenerator.Generate(1, g, SyntheticBlocks(), new NavGenOptions { WorldClip = false });
        Assert.True(nav.Ok);
        var cells = Coverage.Raster(nav.Tiles);
        Assert.DoesNotContain(cells, c => c.Y == 25 && c.X > 6 * 7 && c.X < 6 * 13 && c.Z > 6 * 7 && c.Z < 6 * 13);
        Assert.Contains(cells, c => c.Y == 61); // the roof top (y 5 + 1/12) is walkable
    }
}
