using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Cnr.Core;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Config;

namespace Cnr.Tests;

/// <summary>
/// The game-config reader (online-full.md §2): LZ4, ZIP, UnityFS, SerializedFile and the table decoders, all on SYNTHETIC
/// bytes built here; plus one real-game test that reads <c>CNR_XAPK</c> and prints table sizes only (skips without it).
/// </summary>
public class GameConfigReaderTests(ITestOutputHelper output)
{
    // ---- LZ4 ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void Lz4_round_trips_literals_matches_and_overlapping_matches()
    {
        var text = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("ab", 300)) + "the quick brown fox " + new string('z', 1000) + "end of data.....");
        var c = ConfigSynth.Lz4(text);
        Assert.True(c.Length < text.Length / 4);       // the encoder really emitted matches
        Assert.Equal(text, Lz4.Decode(c, text.Length));
        var rnd = new Random(7);
        var noise = new byte[5000];
        rnd.NextBytes(noise);
        Assert.Equal(noise, Lz4.Decode(ConfigSynth.Lz4(noise), noise.Length));
    }

    [Fact]
    public void Lz4_rejects_malformed_blocks()
    {
        Assert.Throws<InvalidDataException>(() => Lz4.Decode([0x10], 1));                     // literal run past the end
        Assert.Throws<InvalidDataException>(() => Lz4.Decode([0x10, 0x41, 0x05, 0x00], 10));  // offset beyond output
        Assert.Throws<InvalidDataException>(() => Lz4.Decode([0x20, 0x41, 0x42], 3));          // size mismatch
    }

    // ---- UnityFS + SerializedFile ------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Reads_both_text_assets_from_a_synthetic_bundle(bool infoAtEnd)
    {
        var bundle = ConfigSynth.Bundle([("alpha", [1, 2, 3]), ("beta_table", Encoding.UTF8.GetBytes("hello config"))], infoAtEnd);
        var assets = BundleConfigSource.Parse(bundle);
        Assert.Equal(2, assets.Count);
        Assert.Equal(new byte[] { 1, 2, 3 }, assets["alpha"]);
        Assert.Equal("hello config", Encoding.UTF8.GetString(assets["beta_table"]));

        var src = BundleConfigSource.FromBytes(bundle);
        Assert.Equal(["alpha", "beta_table"], src.Names.OrderBy(n => n, StringComparer.Ordinal));
        Assert.Null(src.Read("missing"));
    }

    [Fact]
    public void Lzma_bundles_and_garbage_are_refused_and_the_source_turns_empty()
    {
        var lzma = ConfigSynth.Bundle([("alpha", [1])], infoAtEnd: false, infoCompression: 1);
        Assert.Throws<NotSupportedException>(() => BundleConfigSource.Parse(lzma));
        Assert.Throws<InvalidDataException>(() => BundleConfigSource.Parse("UnityFS\0garbage"u8.ToArray()));
        var src = BundleConfigSource.FromBytes(lzma);
        Assert.Empty(src.Names);
        Assert.Null(src.Read("alpha"));
        // and the facade: no exception, empty table, other accessors still fine
        var cfg = new GameConfig(src);
        Assert.Empty(cfg.SystemWeapons);
        Assert.Equal(ConstRow.Defaults, cfg.Const);
    }

    [Fact]
    public void A_truncated_bundle_throws_invalid_data()
    {
        var bundle = ConfigSynth.Bundle([("alpha", new byte[300])], infoAtEnd: false);
        Assert.ThrowsAny<InvalidDataException>(() => UnityFs.Read(bundle[..^40]));
    }

    // ---- ZIP and locating the package --------------------------------------------------------------------------------

    [Theory]
    [InlineData(CompressionLevel.NoCompression)]
    [InlineData(CompressionLevel.Optimal)]
    public void Finds_the_config_bundle_in_an_apk_and_inside_an_xapk(CompressionLevel innerLevel)
    {
        var dir = TestData.TempDir();
        var bundle = ConfigSynth.Bundle([("const", new byte[] { 0x30, 0x07 })], infoAtEnd: false);
        var apk = ConfigSynth.Zip([("AndroidManifest.xml", new byte[64], CompressionLevel.Optimal),
            ("assets/aa/Android/other_assets_all_00.bundle", new byte[10], CompressionLevel.NoCompression),
            ("assets/aa/Android/configs_assets_all_0123abcd.bundle", bundle, CompressionLevel.NoCompression)]);
        var apkPath = Path.Combine(dir, "base.apk");
        File.WriteAllBytes(apkPath, apk);
        Assert.Equal(bundle, ApkLocator.ReadConfigBundle(apkPath));

        var xapk = ConfigSynth.Zip([("manifest.json", "{}"u8.ToArray(), CompressionLevel.Optimal),
            ("config.arm64_v8a.apk", ConfigSynth.Zip([("lib/arm64-v8a/x.txt", new byte[8], CompressionLevel.Optimal)]), innerLevel),
            ("com.example.game.apk", apk, innerLevel)]);
        var xapkPath = Path.Combine(dir, "game.xapk");
        File.WriteAllBytes(xapkPath, xapk);
        Assert.Equal(bundle, ApkLocator.ReadConfigBundle(xapkPath));

        var cfg = new GameConfig(ApkLocator.ForPackage(xapkPath));
        Assert.Equal(7, cfg.Const.FriendCap);
    }

    [Fact]
    public void Zip_reads_deflated_entries_and_rejects_a_package_without_the_bundle()
    {
        var payload = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("config ", 500)));
        var zip = ConfigSynth.Zip([("a.txt", payload, CompressionLevel.Optimal)]);
        var z = ZipDir.Open(new MemoryStream(zip));
        var e = Assert.Single(z.Entries);
        Assert.Equal(8, e.Method);
        Assert.Equal(payload, z.Read(e));

        var path = Path.Combine(TestData.TempDir(), "nobundle.apk");
        File.WriteAllBytes(path, zip);
        Assert.Throws<FileNotFoundException>(() => ApkLocator.ReadConfigBundle(path));
        Assert.Throws<InvalidDataException>(() => ZipDir.Open(new MemoryStream(new byte[100])));
        var cfg = new GameConfig(ApkLocator.ForPackage(path));
        Assert.Empty(cfg.Badges);
    }

    [Fact]
    public void Maps_parsing_accepts_only_this_package_base_apk()
    {
        string[] lines =
        [
            "7a00000000-7a00100000 r--p 00000000 fe:2e 123  /data/app/~~x==/com.google.android.webview-ab==/base.apk",
            "7b00000000-7b00100000 r--p 00000000 fe:2e 124  /data/app/~~q1==/com.joydo.minestrikenewer-zz==/base.apk",
            "7c00000000-7c00100000 r--p 00000000 fe:2e 125  /data/app/~~q1==/com.joydo.minestrikenew-Xy7==/split_config.arm64_v8a.apk",
            "7d00000000-7d00100000 r--p 00000000 fe:2e 126  /data/app/~~q1==/com.joydo.minestrikenew-Xy7==/base.apk",
        ];
        static string? Base(IEnumerable<string> l) => ApkLocator.FindInstalledApks(l).FirstOrDefault(p => p.EndsWith("/base.apk", StringComparison.Ordinal));
        Assert.Equal("/data/app/~~q1==/com.joydo.minestrikenew-Xy7==/base.apk", Base(lines));
        Assert.Null(Base(lines[..3]));
        Assert.Equal("/data/app/com.joydo.minestrikenew-1/base.apk",
            Base(["7e00000000-7e10000000 r--p 00000000 fe:2e 1 /data/app/com.joydo.minestrikenew-1/base.apk\n"]));
    }

    [Fact]
    public void Maps_parsing_lists_every_apk_of_this_package_base_first()
    {
        string[] lines =
        [
            "7a00000000-7a00100000 r--p 00000000 fe:2e 123  /data/app/~~x==/com.google.android.webview-ab==/base.apk",
            "7c00000000-7c00100000 r--p 00000000 fe:2e 125  /data/app/~~q1==/com.joydo.minestrikenew-Xy7==/split_config.arm64_v8a.apk",
            "7c10000000-7c10100000 r--p 00100000 fe:2e 125  /data/app/~~q1==/com.joydo.minestrikenew-Xy7==/split_config.arm64_v8a.apk",
            "7d00000000-7d00100000 r--p 00000000 fe:2e 126  /data/app/~~q1==/com.joydo.minestrikenew-Xy7==/base.apk",
            "7e00000000-7e00100000 r--p 00000000 fe:2e 127  /data/app/~~q1==/com.joydo.minestrikenew-Old==/base.apk (deleted)",
            "7f00000000-7f00100000 r--p 00000000 fe:2e 128  /x.apk",
            "7f10000000-7f10100000 r--p 00000000 00:00 0    [anon:dalvik]",
        ];
        Assert.Equal(["/data/app/~~q1==/com.joydo.minestrikenew-Xy7==/base.apk",
            "/data/app/~~q1==/com.joydo.minestrikenew-Xy7==/split_config.arm64_v8a.apk"], ApkLocator.FindInstalledApks(lines));
        Assert.Equal(["/data/app/~~q1==/com.joydo.minestrikenew-Xy7==/split_config.arm64_v8a.apk"], ApkLocator.FindInstalledApks(lines[..3]));
        Assert.Empty(ApkLocator.FindInstalledApks(lines[..1]));
    }

    [Fact]
    public void The_bundle_is_taken_from_the_first_package_that_has_it()
    {
        var dir = TestData.TempDir();
        var bundle = ConfigSynth.Bundle([("const", new byte[] { 0x30, 0x05 })], infoAtEnd: false);
        var without = Path.Combine(dir, "base.apk");
        File.WriteAllBytes(without, ConfigSynth.Zip([("AndroidManifest.xml", new byte[64], CompressionLevel.Optimal)]));
        var with = Path.Combine(dir, "split_UnityDataAssetPack.apk");
        File.WriteAllBytes(with, ConfigSynth.Zip([("assets/aa/Android/configs_assets_all_77.bundle", bundle, CompressionLevel.NoCompression)]));
        var missing = Path.Combine(dir, "missing.apk");

        Assert.Equal(bundle, ApkLocator.ReadConfigBundle([missing, without, with]));
        Assert.Equal(5, new GameConfig(ApkLocator.ForPackages([without, with])).Const.FriendCap);
        var e = Assert.Throws<FileNotFoundException>(() => ApkLocator.ReadConfigBundle([missing, without]));
        Assert.Contains("2 package(s)", e.Message);
        Assert.Empty(new GameConfig(ApkLocator.ForPackages([without])).SystemArmors);     // warning, empty, no exception
    }

    [Fact]
    public void Warm_up_decodes_every_table_and_counts_rows()
    {
        var dir = TestData.TempDir();
        File.WriteAllBytes(Path.Combine(dir, "const.bytes"), [0x30, 0x09]);
        var counts = new GameConfig(new DirectoryConfigSource(dir)).WarmUp();
        Assert.Equal(1, counts["const"]);
        Assert.Equal(0, counts["system_armor"]);
        Assert.Equal(GameConfig.TableNames.Count, counts.Count);
        Assert.All(GameConfig.TableNames, n => Assert.True(counts.ContainsKey(n), n));
        Assert.Equal(0, GameConfig.Empty.WarmUp()["const"]);        // no source: everything on its fallback
    }

    [Fact]
    public void Resolve_prefers_the_test_folder_then_the_configured_package()
    {
        var dir = TestData.TempDir();
        File.WriteAllBytes(Path.Combine(dir, "const.bytes"), [0x30, 0x09]);
        var s = new ServerSettings { GameConfigDir = dir, GameApk = Path.Combine(dir, "missing.apk") };
        var src = ApkLocator.Resolve(s);
        Assert.IsType<DirectoryConfigSource>(src);
        Assert.Equal(9, new GameConfig(src).Const.FriendCap);
        Assert.Null(src!.Read("../const"));

        var pkg = ApkLocator.Resolve(new ServerSettings { GameApk = Path.Combine(dir, "missing.apk") });
        Assert.IsType<BundleConfigSource>(pkg);
        Assert.Empty(new GameConfig(pkg).Tasks);            // a missing package: warning, empty tables, no exception
        if (ApkLocator.FindInstalledApks().Count == 0) Assert.Null(ApkLocator.Resolve(new ServerSettings()));
    }

    // ---- decoders (synthetic protobuf) -------------------------------------------------------------------------------

    [Fact]
    public void Decodes_system_weapon_with_levels_and_relations()
    {
        var reward = Msg(w => { w.OptVarint(1, 2); w.OptVarint(2, 50); });
        var weapon = Msg(w =>
        {
            w.OptVarint(1, 512); w.OptVarint(3, 17);
            w.LenField(4, Entry(5, [])); w.LenField(4, Entry(3, []));
            w.OptBool(13, true); w.OptVarint(15, 4); w.OptVarint(16, 5); w.OptVarint(18, 30);
            w.LenField(20, Entry(2, Msg(r => { r.OptVarint(1, 300); r.LenField(2, Msg(l => l.LenField(1, reward))); })));
            w.LenField(20, Entry(1, Msg(r => r.OptVarint(1, 100))));
        });
        var plain = Msg(w => { w.OptVarint(3, 2); w.OptVarint(15, 1); });   // id 0 -> the map key
        var t = ConfigTables.SystemWeapons(Table(Entry(512, weapon), Entry(45, plain)))!;
        var r = t[512];
        Assert.Equal((17u, 3u, 4u, 5u, 30u, true), (r.WeaponType, r.MinLv, r.DefaultGrade, r.MaxGrade, r.Debris, r.IsShowStore));
        Assert.Equal([1u, 2u], r.Relations.Select(x => x.Level));
        Assert.Equal(300u, r.MaxRelationValue);
        Assert.Equal((2u, 50u), (r.Relations[1].Rewards[0].Type, r.Relations[1].Rewards[0].Num));
        Assert.Equal((45u, 1u, 1u), (t[45].Id, t[45].MinLv, t[45].DefaultGrade));
    }

    [Fact]
    public void Decodes_inventory_tables()
    {
        var skins = ConfigTables.WeaponSkins(Table(Entry(552, Msg(w =>
        {
            w.OptVarint(1, 552); w.OptVarint(2, 55); w.OptBool(5, true); w.OptVarint(40, 3); w.OptVarint(41, 12); w.OptString(50, "ChestOnly#1");
        }))))!;
        Assert.Equal(new WeaponSkinRow(552, 55, 3, "ChestOnly#1", true, 12), skins[552]);

        var inlay = ConfigTables.WeaponInlays(Table(Entry(9, Msg(w => { w.OptVarint(4, 2); w.OptBool(12, true); }))))!;
        Assert.Equal(new WeaponInlayRow(9, 2, true), inlay[9]);
        var armor = ConfigTables.SystemArmors(Table(Entry(3, Msg(w => { w.OptVarint(1, 3); w.OptVarint(3, 2); w.OptBool(10, true); w.OptVarint(21, 4); }))))!;
        Assert.Equal(new SystemArmorRow(3, 2, true, 4), armor[3]);
        var card = ConfigTables.ArmorInlays(Table(Entry(7, Msg(w => { w.OptVarint(4, 2); w.OptVarint(13, 3); }))))!;
        Assert.Equal(new ArmorInlayRow(7, 3, 2), card[7]);
        var dm = ConfigTables.DefenseModules(Table(Entry(4, Msg(w => { w.OptVarint(2, 1); w.OptVarint(7, 100); w.OptVarint(8, 5); w.OptVarint(9, 10); }))))!;
        Assert.Equal(new DefenseModuleRow(4, 1, 10, 100, 5), dm[4]);
        var badge = ConfigTables.Badges(Table(Entry(7, Msg(w =>
        {
            w.LenField(1, Entry(2, Msg(g => { g.OptString(3, "Human"); g.OptVarint(7, 50); g.OptVarint(8, 10); g.OptVarint(9, 3); g.OptVarint(10, 4); })));
            w.LenField(1, Entry(3, Msg(g => { g.OptVarint(7, 80); })));
        }))))!;
        Assert.Equal(new BadgeGradeRow(50, 10, 3, 4, "Human"), badge[7].Grades[2]);
        Assert.Equal(80u, badge[7].Grades[3].Durability);
        var phiz = ConfigTables.ChatPhizs(Table(Entry(55, Msg(w => { w.OptBool(8, true); w.OptString(9, "Pack_A"); }))))!;
        Assert.Equal(new ChatPhizRow(55, "Pack_A", true), phiz[55]);
        var tool = ConfigTables.SurvivalToolSkins(Table(Entry(6, Msg(w => w.OptVarint(2, 2)))))!;
        Assert.Equal(2u, tool[6]);
    }

    [Theory]
    [InlineData(CosmeticTable.Sprays, 7)]
    [InlineData(CosmeticTable.KillIcons, 5)]
    [InlineData(CosmeticTable.BackgroundFrames, 8)]
    [InlineData(CosmeticTable.UserIconFrames, 8)]
    [InlineData(CosmeticTable.ChatBubbles, 9)]
    [InlineData(CosmeticTable.HunterItems, 4)]
    [InlineData(CosmeticTable.MonsterSkins, 3)]
    [InlineData(CosmeticTable.SystemMoulds, 9)]
    [InlineData(CosmeticTable.HonorMedals, 0)]
    [InlineData(CosmeticTable.EntranceEffects, 0)]
    public void Decodes_cosmetic_id_lists_with_their_free_flag(CosmeticTable table, int freeField)
    {
        var b = Table(Entry(2, Msg(w => { w.OptVarint(1, 2); if (freeField != 0) w.OptBool(freeField, true); })),
                      Entry(1, Msg(w => w.OptVarint(1, 1))));
        var ids = ConfigTables.Ids(table, b)!;
        Assert.Equal([new IdRow(1, false), new IdRow(2, freeField != 0)], ids);
    }

    [Fact]
    public void Decodes_progress_and_event_tables()
    {
        var bp = ConfigTables.BattlePassTasks(Table(Entry(11, Msg(w =>
        {
            w.OptVarint(3, 1); w.OptVarint(4, 6); w.OptVarint(5, 1); w.OptVarint(6, 2); w.OptVarint(7, 3); w.OptVarint(8, 4);
        }))))!;
        Assert.Equal([1u, 2u, 3u, 4u], bp[11].Targets);
        Assert.Equal((6u, 1u), (bp[11].TaskType, bp[11].RefreshCondition));

        byte[] R(uint type, uint num, uint item = 0) => Msg(w => { w.OptVarint(1, type); w.OptVarint(2, num); w.OptVarint(3, item); });
        var tasks = ConfigTables.Tasks(Table(Entry(101, Msg(w =>
        {
            w.OptVarint(1, 101); w.OptVarint(2, 3); w.OptInt32(5, 20);
            w.LenField(7, Msg(g => { g.LenField(1, R(4, 1, 45)); g.LenField(1, R(1, 500)); }));
            w.LenField(7, Msg(g => g.LenField(1, R(2, 5))));
            w.OptString(8, "evt"); w.OptString(9, "procTestCounter"); w.OptVarint(10, 1); w.OptBool(11, true);
        }))))!;
        var t = tasks[101];
        Assert.Equal((3u, 20u, "procTestCounter", "evt", 1u, true), (t.Type, t.TargetNum, t.ProcessName, t.EventName, t.RefreshType, t.CanAds));
        Assert.Equal(2, t.RewardGroups!.Count);
        Assert.Equal([4u, 2u], t.Rewards.Select(r => r.Type));     // first reward of each priority group

        var coupons = ConfigTables.CouponItems(Msg(w =>
            w.LenField(1, StrEntry("TestGroup/Synthetic", Msg(g =>
            {
                g.LenField(1, StrEntry("1", Msg(i => { i.OptVarint(1, 60); i.OptVarint(2, 1); i.OptVarint(3, 2); i.LenField(4, R(86, 100, 2)); i.OptBool(5, true); })));
                g.LenField(1, StrEntry("2", Msg(i => i.OptVarint(1, 180))));
            })))))!;
        Assert.Equal(2, coupons.Count);
        var c = coupons[0];
        Assert.Equal(("TestGroup/Synthetic", "1", 60u, 1u, 2u, true), (c.Group, c.Name, c.CostCount, c.LimitType, c.LimitValue, c.AllowGift));
        Assert.Equal((86u, 100u, 2u), (c.Rewards[0].Type, c.Rewards[0].Num, c.Rewards[0].ItemId));

        var offers = ConfigTables.SpecialOffers(SpecialOfferKind.Resupply, Table(Entry(5, Msg(w =>
        {
            w.OptVarint(4, 30); w.OptVarint(5, 10); w.OptVarint(6, 60); w.OptVarint(7, 999); w.OptVarint(8, 499);
            w.LenField(10, Msg(l => l.LenField(1, R(2, 100)))); w.OptString(12, "pack_5");
        }))))!;
        Assert.Equal(new SpecialOfferRow(2, 5, offers[0].Rewards, 30, 10, 60, "pack_5", 499, 999), offers[0]);
        Assert.Single(offers[0].Rewards);
    }

    [Fact]
    public void Decodes_homeland_guild_and_const_tables()
    {
        var fish = ConfigTables.HomelandFish(Table(Entry(3, Msg(w =>
        {
            w.OptVarint(5, 2); w.OptVarint(6, 4); w.OptVarint(7, 20); w.OptFloat(8, 0.5f); w.OptFloat(9, 2.5f);
            w.OptVarint(10, 30); w.OptVarint(11, 1); w.OptBool(12, true);
        }))))!;
        Assert.Equal(new FishRow(3, 4, 20, 0.5f, 2.5f, 2, true, 30, 1), fish[3]);
        var bait = ConfigTables.HomelandBaits(Table(Entry(2, Msg(w => { w.OptVarint(5, 1); w.OptVarint(6, 60); w.OptVarint(7, 25); w.OptFloat(8, 0.9f); w.OptFloat(9, 0.2f); }))))!;
        Assert.Equal(new BaitRow(2, 0.9f, 0.2f, 25, 60, 1), bait[2]);
        var rod = ConfigTables.HomelandRods(Table(Entry(1, Msg(w => { w.OptVarint(5, 1); w.OptVarint(6, 60); w.OptVarint(7, 100); w.OptVarint(8, 20); }))))!;
        Assert.Equal(new RodRow(1, 20, 100, 60, 1), rod[1]);
        var props = ConfigTables.HomelandProps(Table(Entry(9, Msg(w =>
        {
            w.OptVarint(7, 500); w.OptBool(10, true); w.OptBool(11, true); w.OptVarint(12, 1); w.OptVarint(14, 2); w.OptString(16, "Spring");
        }))))!;
        Assert.Equal(new HomelandPropRow(9, 2, 500, 1, true, "Spring", true), props[9]);
        var store = ConfigTables.GuildStore(Table(Entry(1, Msg(w =>
        {
            w.OptVarint(3, 7); w.OptVarint(4, 100); w.OptVarint(5, 2); w.OptVarint(6, 50);
            w.LenField(8, Msg(l => l.LenField(1, Msg(r => { r.OptVarint(1, 4); r.OptVarint(2, 1); r.OptVarint(3, 74); }))));
        }))))!;
        Assert.Equal((2, 50, 7u, 100u, 74u), (store[1].GuildLevel, store[1].Atp, store[1].PurchasedType, store[1].Price, store[1].Rewards[0].ItemId));

        var k = ConfigTables.Const(Msg(w => { w.OptVarint(1, 9); w.PackedUInt32(2, [1, 2]); w.OptVarint(6, 60); w.OptVarint(15, 2); w.OptVarint(18, 900); }))!;
        Assert.Equal(new ConstRow(2, 3, 10, 900, 60), k);    // absent 16/17 keep the defaults
    }

    [Fact]
    public void Facade_reads_tables_lazily_once_and_falls_back_per_table()
    {
        var dir = TestData.TempDir();
        var src = new CountingSource(new DirectoryConfigSource(dir));
        File.WriteAllBytes(Path.Combine(dir, "chat_phiz"), Table(Entry(1, Msg(w => w.OptString(9, "Pack_A")))));
        File.WriteAllBytes(Path.Combine(dir, "badge"), [0x0A, 0x05, 0x01]);              // truncated: warning + empty
        File.WriteAllBytes(Path.Combine(dir, "AllSpecialOfferOfLimitedPacks"), Table(Entry(3, Msg(w => w.OptVarint(4, 1)))));
        File.WriteAllBytes(Path.Combine(dir, "AllSpecialOfferOfRegularPacks"), Table(Entry(8, Msg(w => w.OptVarint(4, 1)))));
        var cfg = new GameConfig(src);
        Assert.Equal(0, src.Reads);
        Assert.Equal("Pack_A", cfg.ChatPhizs[1].PackageName);
        Assert.Same(cfg.ChatPhizs, cfg.ChatPhizs);
        Assert.Empty(cfg.Badges);
        Assert.Empty(cfg.Badges);
        Assert.Empty(cfg.WeaponInlays);                                              // missing asset
        Assert.Equal([(1u, 8u), (3u, 3u)], cfg.SpecialOffers.Select(o => (o.Kind, o.Id)));
        Assert.Same(cfg.SpecialOffers, cfg.SpecialOffers);
        Assert.Equal(6, src.Reads);                                                  // chat_phiz, badge, weapon_inlay, 3 offers
        Assert.Contains("AllSpecialOfferOfResupplyPacks", GameConfig.TableNames);
        Assert.Equal(31, GameConfig.TableNames.Count);
    }

    // ---- client-baked partials (generated, git-ignored) ---------------------------------------------------------------

    [Fact]
    public void Baked_tables_answer_with_copies_or_empty()
    {
        // whether or not the generated partials exist in this checkout, the accessors are safe
        Assert.Empty(BattlePassTiers.Rewards(uint.MaxValue, 1, 1));
        Assert.Empty(NewbieRewards.Rewards(uint.MaxValue, 1));
        Assert.Empty(WeeklyRetain.Day("no such stage", 0));
        Assert.Equal(BasicChest.IsAvailable, BasicChest.Items.Count > 0);
        foreach (var (id, season) in BattlePassTiers.Seasons)
        {
            var (type, level) = season.Tiers.Keys.First();
            var a = BattlePassTiers.Rewards(id, type, level);
            Assert.NotEmpty(a);
            a[0].Num = 123456789;                                                   // a copy: the table is unchanged
            Assert.NotEqual(123456789u, BattlePassTiers.Rewards(id, type, level)[0].Num);
        }
    }

    [Fact]
    public void Baked_generator_writes_partials_from_synthetic_inputs_and_skips_missing_ones()
    {
        var root = RepoRoot();
        var python = FindOnPath("python3");
        if (root == null || python == null) Assert.Skip("python3 or the repo checkout not available");
        var input = TestData.TempDir();
        var outDir = TestData.TempDir();
        File.WriteAllText(Path.Combine(input, "_bp_tables.json"),
            """{"7": {"maxLevel": 3, "tiers": {"1": {"1": [{"type": 2, "num": 10, "itemId": 0, "limit": 0, "level": 0}]}, "2": {"2": [{"type": 4, "num": 1, "itemId": 9, "limit": 60, "level": 1}]}}}}""");
        Directory.CreateDirectory(Path.Combine(input, "sub"));
        File.WriteAllText(Path.Combine(input, "sub", "weekly_by_stage.json"), """{"firstStage[0]": [[[[1, 100, 0, 0, 0]], [[2, 5, 0, 0, 0], [4, 1, 3, 0, 1]]]]}""");
        File.WriteAllText(Path.Combine(input, "basicbox_rewards.txt"), "1 type=1 num=None id=None\n0 type=4 num=1 id=7 level=1\nnoise\n");
        File.WriteAllText(Path.Combine(outDir, "CocGacha.g.cs"), "stale partial of a retired table");   // removed: no class left
        var psi = new System.Diagnostics.ProcessStartInfo(python, ["-I", Path.Combine(root, "tools", "gen_baked_tables.py"), input, outDir])
        { RedirectStandardOutput = true, RedirectStandardError = true };
        using var p = System.Diagnostics.Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
        Assert.Contains("newbie.json not found", stdout);
        Assert.False(File.Exists(Path.Combine(outDir, "NewbieRewards.g.cs")));
        Assert.False(File.Exists(Path.Combine(outDir, "CocGacha.g.cs")));
        Assert.Contains("removed stale", stdout);
        var bp = File.ReadAllText(Path.Combine(outDir, "BattlePassTiers.g.cs"));
        Assert.Contains("static partial void Load(Builder b)", bp);
        Assert.Contains("b.Season(7, 3);", bp);
        Assert.Contains("b.Tier(7, 1, 1, 2, 10, 0, 0, 0);", bp);
        Assert.Contains("b.Tier(7, 2, 2, 4, 1, 9, 60, 1);", bp);
        var wk = File.ReadAllText(Path.Combine(outDir, "WeeklyRetain.g.cs"));
        Assert.Contains("b.Add(\"firstStage[0]\", 0, 1, 4, 1, 3, 0, 1);", wk);
        var chest = File.ReadAllText(Path.Combine(outDir, "BasicChest.g.cs")).Split('\n').Where(l => l.Contains("Add(l,")).Select(l => l.Trim()).ToList();
        Assert.Equal(["Add(l, 4, 1, 7, 0, 1);", "Add(l, 1, 0, 0, 0, 0);"], chest);   // index order, None -> 0
    }

    [Fact]
    public void Armor_type_generator_writes_an_empty_partial_without_a_game_copy()
    {
        var root = RepoRoot();
        var python = FindOnPath("python3");
        if (root == null || python == null) Assert.Skip("python3 or the repo checkout not available");
        var outFile = Path.Combine(TestData.TempDir(), "SystemArmorTypes.g.cs");
        var psi = new System.Diagnostics.ProcessStartInfo(python, ["-I", Path.Combine(root, "tools", "gen_armor_types.py"), TestData.TempDir(), outFile])
        { RedirectStandardOutput = true, RedirectStandardError = true };
        using var p = System.Diagnostics.Process.Start(psi)!;
        p.WaitForExit(60_000);
        Assert.Equal(0, p.ExitCode);
        var text = File.ReadAllText(outFile);
        Assert.Contains("public static partial class SystemArmorTypes", text);
        Assert.Contains("static partial void Load(Dictionary<uint, uint> t)", text);
        Assert.DoesNotContain("t[", text);
    }

    private static (int Exit, string Stdout, string Stderr) RunPython(string python, params string[] args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(python, ["-I", .. args]) { RedirectStandardOutput = true, RedirectStandardError = true };
        using var p = System.Diagnostics.Process.Start(psi)!;
        var stderr = p.StandardError.ReadToEndAsync();
        var stdout = p.StandardOutput.ReadToEnd();
        p.WaitForExit(60_000);
        return (p.ExitCode, stdout, stderr.Result);
    }

    [Theory]
    [InlineData("gen_armor_types.py", "SystemArmorTypes.g.cs")]
    [InlineData("gen_weapon_grades.py", "WeaponGrades.g.cs")]
    public void Snapshot_generators_keep_an_existing_partial_when_they_read_nothing(string tool, string file)
    {
        var root = RepoRoot();
        var python = FindOnPath("python3");
        if (root == null || python == null) Assert.Skip("python3 or the repo checkout not available");
        var outFile = Path.Combine(TestData.TempDir(), file);
        const string Good = "// a good snapshot from an earlier run\n        t[1] = 2;\n";
        File.WriteAllText(outFile, Good);
        var r = RunPython(python, Path.Combine(root, "tools", tool), TestData.TempDir(), outFile);   // empty folder: no bundle
        Assert.Equal(0, r.Exit);
        Assert.Equal(Good, File.ReadAllText(outFile));
        Assert.Contains("kept existing", r.Stderr);
        File.Delete(outFile);
        Assert.Equal(0, RunPython(python, Path.Combine(root, "tools", tool), TestData.TempDir(), outFile).Exit);
        Assert.DoesNotContain("t[", File.ReadAllText(outFile));                      // none yet: the empty fallback
    }

    [Fact]
    public void Snapshot_generators_parse_synthetic_config_tables()
    {
        var root = RepoRoot();
        var python = FindOnPath("python3");
        if (root == null || python == null) Assert.Skip("python3 or the repo checkout not available");
        // system_weapon: map<u32, SystemWeaponProps{1 id, 4 lvInfos map entry {1 level}, 15 defaultGrade}>; weapon 7
        // has grade 3 and levels 5 and 2, weapon 9 neither (defaults 1, 1). system_armor: {1 id, 3 armorType}.
        const string Code = """
            import sys; sys.path.insert(0, sys.argv[1])
            import gen_weapon_grades as w, gen_armor_types as a
            weapons = bytes.fromhex("0a10" "0807" "120c" "0807" "7803" "22020805" "22020802" "0a06" "0809" "1202" "0809")
            armors = bytes.fromhex("0a08" "0805" "1204" "0805" "1802" "0a06" "0806" "1202" "0806")
            print(sorted(w.parse_table(weapons).items()), sorted(a.parse_table(armors).items()))
            """;
        var r = RunPython(python, "-c", Code, Path.Combine(root, "tools"));
        Assert.True(r.Exit == 0, r.Stderr);
        Assert.Equal("[(7, (3, 2)), (9, (1, 1))] [(5, 2)]", r.Stdout.Trim());     // armor 6 has no type: left out
    }

    private static string? RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "Cnr.slnx"))) return d.FullName;
        return null;
    }

    private static string? FindOnPath(string exe) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(d => Path.Combine(d, exe)).FirstOrDefault(File.Exists);

    // ---- the real game (CNR_XAPK; prints counts only, never content) -------------------------------------------------

    [Fact]
    public void Real_game_config_bundle_decodes_every_table()
    {
        var xapk = Environment.GetEnvironmentVariable(ApkLocator.EnvXapk);
        if (string.IsNullOrEmpty(xapk) || !File.Exists(xapk)) Assert.Skip("CNR_XAPK not set");
        var src = ApkLocator.ForPackage(xapk);
        output.WriteLine($"TextAssets: {src.Names.Count}");
        Assert.True(src.Names.Count >= 40, $"only {src.Names.Count} TextAssets");
        foreach (var name in GameConfig.TableNames) Assert.True(src.Names.Contains(name), $"TextAsset {name} missing");

        var cfg = new GameConfig(src);
        var counts = new List<(string, int)>
        {
            ("system_weapon", cfg.SystemWeapons.Count), ("system_weapon_skin", cfg.WeaponSkins.Count), ("weapon_inlay", cfg.WeaponInlays.Count),
            ("system_armor", cfg.SystemArmors.Count), ("armor_inlay", cfg.ArmorInlays.Count), ("AllDefenseModules", cfg.DefenseModules.Count),
            ("badge", cfg.Badges.Count), ("chat_phiz", cfg.ChatPhizs.Count), ("AllSurvivalModeStrategyToolSkin", cfg.SurvivalToolSkins.Count),
            ("AllBattlePassTaskConfigs", cfg.BattlePassTasks.Count), ("task", cfg.Tasks.Count), ("AllCouponItemGroups", cfg.CouponItems.Count),
            ("special offers (3 tables)", cfg.SpecialOffers.Count), ("AllHomelandFishAttribute", cfg.HomelandFish.Count),
            ("AllHomelandFishingBaitAttribute", cfg.HomelandBaits.Count), ("AllHomelandFishingRodAttribute", cfg.HomelandRods.Count),
            ("homeland_props", cfg.HomelandProps.Count), ("guild_store", cfg.GuildStore.Count),
        };
        counts.AddRange(Enum.GetValues<CosmeticTable>().Select(t => (GameConfig.CosmeticTableName(t), cfg.Ids(t).Count)));
        foreach (var (name, n) in counts)
        {
            output.WriteLine($"{name}: {n}");
            Assert.True(n > 0, $"{name} decoded empty");
        }
        foreach (var k in Enum.GetValues<SpecialOfferKind>()) Assert.NotEmpty(cfg.SpecialOffersOf(k));
        // plausibility of the decoded shapes: boolean checks only, so a failure never prints table content
        void Check(bool ok, string what) => Assert.True(ok, what);
        Check(cfg.SystemWeapons.Values.All(w => w.DefaultGrade <= 6 && w.MinLv >= 1), "system_weapon grades/levels");   // GradeType ends at SS = 6
        Check(cfg.SystemWeapons.Values.Any(w => w.Relations.Count > 0), "system_weapon relations");
        Check(cfg.WeaponSkins.Values.Any(s => s.Source.StartsWith("ChestOnly#", StringComparison.Ordinal)), "system_weapon_skin chest sources");
        Check(cfg.Badges.Values.All(b => b.Grades.Count > 0), "badge grades");
        Check(cfg.Badges.Values.SelectMany(b => b.Grades.Values).Any(g => g.Durability > 0), "badge durability");
        Check(cfg.DefenseModules.Values.All(d => d.GapLevel > 0), "AllDefenseModules gapLevel");
        Check(cfg.ChatPhizs.Values.Any(p => p.PackageName.Length > 0), "chat_phiz packages");
        Check(cfg.Tasks.Values.Any(t => t.Rewards.Count > 0 && t.ProcessName.Length > 0), "task rewards/processName");
        Check(cfg.BattlePassTasks.Values.All(t => t.Targets.Count == 4) && cfg.BattlePassTasks.Values.Any(t => t.TaskType > 0 && t.Targets[0] > 0), "AllBattlePassTaskConfigs");
        Check(cfg.CouponItems.All(c => c.CostCount > 0 && c.Rewards.Count > 0), "AllCouponItemGroups items");
        Check(cfg.SpecialOffers.All(o => o.Rewards.Count > 0), "special offer rewards");
        Check(cfg.HomelandFish.Values.Any(f => f.MaxWeight > f.MinWeight && f.MaxDistance > 0), "fish attributes");
        Check(cfg.HomelandBaits.Values.All(b => b.SuccessRate > 0 && b.SuccessRate <= 1), "bait success rates");
        Check(cfg.HomelandRods.Values.All(r => r.Persistance > 0), "rod persistance");
        Check(cfg.GuildStore.Values.All(g => g.Rewards.Count > 0), "guild_store rewards");
        Check(cfg.Ids(CosmeticTable.UserIconFrames).Any(r => r.IsDefault), "user_icon_frame free ids");
        Check(cfg.Ids(CosmeticTable.MonsterSkins).Any(r => r.IsDefault), "MonsterSkins default ids");
        Check(cfg.Const.FriendCap > 0 && cfg.Const.GuildDailySignLimit > 0, "const caps");
        // 107 needs exchangeType 29 or 33 on the weapons it spends debris for
        Check(cfg.SystemWeapons.Values.Any(w => w.ExchangeType is 29 or 33 && w.Debris > 0), "system_weapon exchangeType + debris");
        // the build-time armor-type snapshot (when generated) agrees with the run-time table
        if (SystemArmorTypes.IsAvailable)
            Check(cfg.SystemArmors.Count == SystemArmorTypes.Table.Count
                  && cfg.SystemArmors.All(kv => SystemArmorTypes.Table.GetValueOrDefault(kv.Key) == kv.Value.ArmorType), "armor-type snapshot");
        // the warm-up summary covers every table and none comes out empty
        Check(new GameConfig(src).WarmUp().Values.All(n => n > 0), "warm-up counts");
    }

    // ---- helpers -----------------------------------------------------------------------------------------------------

    private static byte[] Msg(Action<ProtoWriter> build) { var w = new ProtoWriter(); build(w); return w.ToArray(); }
    private static byte[] Entry(uint key, byte[] value) => Msg(w => { w.VarintField(1, key); w.LenField(2, value); });
    private static byte[] StrEntry(string key, byte[] value) => Msg(w => { w.OptString(1, key); w.LenField(2, value); });
    private static byte[] Table(params byte[][] entries) => Msg(w => { foreach (var e in entries) w.LenField(1, e); });

    private sealed class CountingSource(IConfigSource inner) : IConfigSource
    {
        public int Reads;
        public byte[]? Read(string textAssetName) { Reads++; return inner.Read(textAssetName); }
    }
}

/// <summary>Builders for synthetic config containers: an LZ4 encoder, a v22 SerializedFile with TextAssets, a format 8
/// UnityFS bundle and ZIP archives. Nothing here comes from the game.</summary>
internal static class ConfigSynth
{
    /// <summary>A greedy LZ4 block encoder (format-valid: the last 5 bytes are literals, no match starts in the last 12).</summary>
    public static byte[] Lz4(byte[] src)
    {
        var o = new List<byte>();
        var table = new Dictionary<int, int>();
        int anchor = 0, i = 0, limit = src.Length - 12;
        while (i < limit)
        {
            var key = BinaryPrimitives.ReadInt32LittleEndian(src.AsSpan(i));
            if (table.TryGetValue(key, out var cand) && i - cand <= 65535)
            {
                var ml = 4;
                while (i + ml < src.Length - 5 && src[cand + ml] == src[i + ml]) ml++;
                Sequence(o, src, anchor, i - anchor, i - cand, ml);
                table[key] = i;
                i += ml;
                anchor = i;
            }
            else { table[key] = i; i++; }
        }
        Sequence(o, src, anchor, src.Length - anchor, 0, 0);
        return [.. o];
    }

    private static void Sequence(List<byte> o, byte[] src, int start, int lit, int off, int ml)
    {
        var mlCode = ml == 0 ? 0 : ml - 4;
        o.Add((byte)((Math.Min(lit, 15) << 4) | Math.Min(mlCode, 15)));
        if (lit >= 15) Len(o, lit - 15);
        o.AddRange(src.AsSpan(start, lit).ToArray());
        if (ml == 0) return;
        o.Add((byte)off); o.Add((byte)(off >> 8));
        if (mlCode >= 15) Len(o, mlCode - 15);
    }

    private static void Len(List<byte> o, int n)
    {
        while (n >= 255) { o.Add(255); n -= 255; }
        o.Add((byte)n);
    }

    /// <summary>A SerializedFile v22 (little-endian data) holding the TextAssets plus one non-TextAsset object, with
    /// type trees enabled so the reader has to skip them.</summary>
    public static byte[] SerializedFile(IReadOnlyList<(string Name, byte[] Script)> assets)
    {
        var objects = new List<(long PathId, int Type, byte[] Data)>();
        long pid = 1;
        foreach (var (name, script) in assets)
        {
            var w = new Bin(false);
            var nb = Encoding.UTF8.GetBytes(name);
            w.I32(nb.Length); w.Raw(nb); w.Align(4);
            w.I32(script.Length); w.Raw(script); w.Align(4);
            objects.Add((pid++, 0, w.ToArray()));
        }
        objects.Insert(1, (100, 1, new byte[24]));                   // a MonoBehaviour between the two TextAssets

        var m = new Bin(false);
        m.CStr("2022.3.62f2c1"); m.I32(13); m.U8(1);
        m.I32(2);
        // type 0: TextAsset with a 1-node tree and 4 bytes of strings
        m.I32(49); m.U8(0); m.I16(-1); m.Raw(new byte[16]);
        m.I32(1); m.I32(4); m.Raw(new byte[32]); m.Raw("abc\0"u8.ToArray()); m.I32(0);
        // type 1: MonoBehaviour (script id), 2 nodes, one dependency
        m.I32(114); m.U8(0); m.I16(0); m.Raw(new byte[16]); m.Raw(new byte[16]);
        m.I32(2); m.I32(0); m.Raw(new byte[64]); m.I32(1); m.I32(0);
        var starts = new long[objects.Count];
        long pos = 0;
        for (var k = 0; k < objects.Count; k++) { pos = (pos + 7) & ~7L; starts[k] = pos; pos += objects[k].Data.Length; }
        m.I32(objects.Count);
        for (var k = 0; k < objects.Count; k++)
        {
            m.AlignAbs(4, 48);
            m.I64(objects[k].PathId); m.I64(starts[k]); m.U32((uint)objects[k].Data.Length); m.I32(objects[k].Type);
        }
        m.I32(0); m.I32(0); m.I32(0); m.CStr("");
        var meta = m.ToArray();
        long dataOffset = (48 + meta.Length + 15) & ~15L;
        var fileSize = dataOffset + pos;
        var h = new Bin(true);
        h.U32(0); h.U32(0); h.U32(22); h.U32(0); h.U8(0); h.U8(0); h.U8(0); h.U8(0);
        h.U32((uint)meta.Length); h.I64(fileSize); h.I64(dataOffset); h.I64(0);
        var file = new byte[fileSize];
        h.ToArray().CopyTo(file, 0);
        meta.CopyTo(file, 48);
        for (var k = 0; k < objects.Count; k++) objects[k].Data.CopyTo(file, dataOffset + starts[k]);
        return file;
    }

    /// <summary>A UnityFS format 8 bundle: one SerializedFile node plus a resource node; the data split into an LZ4HC
    /// block and an uncompressed block; blocks info LZ4 (or <paramref name="infoCompression"/>), padded (0x200), at the
    /// end of the file when <paramref name="infoAtEnd"/> (0x80).</summary>
    public static byte[] Bundle(IReadOnlyList<(string Name, byte[] Script)> assets, bool infoAtEnd, uint infoCompression = 2)
    {
        var sf = SerializedFile(assets);
        var res = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("resource ", 40)));
        var data = sf.Concat(res).ToArray();
        var split = data.Length / 2;
        var b1 = data[..split];
        var b2 = data[split..];
        var c1 = Lz4(b1);

        var info = new Bin(true);
        info.Raw(new byte[16]);
        info.I32(2);
        info.U32((uint)b1.Length); info.U32((uint)c1.Length); info.U16(3);
        info.U32((uint)b2.Length); info.U32((uint)b2.Length); info.U16(0x40);
        info.I32(2);
        info.I64(0); info.I64(sf.Length); info.U32(4); info.CStr("CAB-0123456789abcdef");
        info.I64(sf.Length); info.I64(res.Length); info.U32(0); info.CStr("CAB-0123456789abcdef.resS");
        var infoRaw = info.ToArray();
        var infoStored = infoCompression == 0 ? infoRaw : Lz4(infoRaw);

        var flags = 0x40u | 0x200u | infoCompression | (infoAtEnd ? 0x80u : 0);
        var w = new Bin(true);
        w.Raw("UnityFS\0"u8.ToArray()); w.U32(8); w.CStr("5.x.x"); w.CStr("2022.3.62f2c1");
        var sizePos = w.Length;
        w.I64(0); w.U32((uint)infoStored.Length); w.U32((uint)infoRaw.Length); w.U32(flags);
        w.AlignAbs(16, 0);
        if (!infoAtEnd) { w.Raw(infoStored); w.AlignAbs(16, 0); }
        w.Raw(c1); w.Raw(b2);
        if (infoAtEnd) w.Raw(infoStored);
        var bytes = w.ToArray();
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(sizePos), bytes.Length);
        return bytes;
    }

    public static byte[] Zip(IReadOnlyList<(string Name, byte[] Data, CompressionLevel Level)> entries)
    {
        var ms = new MemoryStream();
        using (var z = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, data, level) in entries)
            {
                using var s = z.CreateEntry(name, level).Open();
                s.Write(data);
            }
        return ms.ToArray();
    }

    private sealed class Bin(bool bigEndian)
    {
        private readonly List<byte> _b = [];
        public int Length => _b.Count;
        public byte[] ToArray() => [.. _b];
        public void Raw(byte[] x) => _b.AddRange(x);
        public void U8(byte v) => _b.Add(v);
        public void I16(short v) { var t = new byte[2]; if (bigEndian) BinaryPrimitives.WriteInt16BigEndian(t, v); else BinaryPrimitives.WriteInt16LittleEndian(t, v); Raw(t); }
        public void U16(ushort v) { var t = new byte[2]; if (bigEndian) BinaryPrimitives.WriteUInt16BigEndian(t, v); else BinaryPrimitives.WriteUInt16LittleEndian(t, v); Raw(t); }
        public void I32(int v) { var t = new byte[4]; if (bigEndian) BinaryPrimitives.WriteInt32BigEndian(t, v); else BinaryPrimitives.WriteInt32LittleEndian(t, v); Raw(t); }
        public void U32(uint v) { var t = new byte[4]; if (bigEndian) BinaryPrimitives.WriteUInt32BigEndian(t, v); else BinaryPrimitives.WriteUInt32LittleEndian(t, v); Raw(t); }
        public void I64(long v) { var t = new byte[8]; if (bigEndian) BinaryPrimitives.WriteInt64BigEndian(t, v); else BinaryPrimitives.WriteInt64LittleEndian(t, v); Raw(t); }
        public void CStr(string s) { Raw(Encoding.UTF8.GetBytes(s)); U8(0); }
        public void Align(int n) { while (_b.Count % n != 0) U8(0); }
        /// <summary>Aligns as if this buffer started at <paramref name="origin"/> bytes into the file.</summary>
        public void AlignAbs(int n, int origin) { while ((_b.Count + origin) % n != 0) U8(0); }
    }
}
