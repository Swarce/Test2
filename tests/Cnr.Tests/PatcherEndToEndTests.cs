using System.IO.Compression;
using System.Text;
using Cnr.Patcher.Steps;
using Cnr.Patcher.Zip;

namespace Cnr.Tests;

public class PatcherEndToEndTests
{
    private static readonly string[] Bundles = ["scenes_lobby_assets_all_1", "maptheme_x_assets_all_2", "gameplays_y_assets_all_3"];

    private static (PatchOptions Options, string Out) Setup(Action<string>? makePack = null)
    {
        var dir = TestData.TempDir();
        TestData.FakeGame(dir, Bundles);
        var pack = Path.Combine(dir, "ff_late", "1362", "1362", "assets");
        Directory.CreateDirectory(pack);
        if (makePack is null) foreach (var b in Bundles) File.WriteAllBytes(Path.Combine(pack, b + ".bundle"), TestData.Bundle(b));
        else makePack(pack);
        var o = new PatchOptions { FastFollowSource = Path.Combine(dir, "ff_late"), OutDir = Path.Combine(dir, "deliver"), Sign = false, NavAssets = false };
        o.Inputs.Add(Path.Combine(dir, "base.apk"));
        o.Inputs.Add(Path.Combine(dir, "split_config.arm64_v8a.apk"));
        return (o, o.OutDir);
    }

    [Fact]
    public void Patches_a_fake_game_end_to_end()
    {
        var (o, outDir) = Setup();
        var outputs = new ApkPatcher(o, _ => { }).Run();
        Assert.Equal(2, outputs.Count);
        var basePath = outputs.Single(p => p.Contains("-base"));
        using var r = ZipReader.Open(basePath);
        foreach (var e in r.Entries) r.Verify(e);

        Assert.DoesNotContain(r.Entries, e => ApkSet.IsSignatureFile(e.Name));
        Assert.NotNull(r.Find("META-INF/androidx.core_core.version")); // non-signature META-INF files are kept
        var meta = r.ReadAll(r.Find(TestData.GameMetadataPath)!);
        Assert.Equal((ushort)ZipMethod.Deflated, r.Find(TestData.GameMetadataPath)!.Method);
        for (var i = 1; i <= 3; i++) Assert.Equal("http://127.0.0.1:15030", MetadataPatcher.ReadLiteral(meta, i));

        // Play Asset Delivery off: empty pack config, no PAD init in settings.json; the bundles are inside the APK
        Assert.Equal("{\"Entries\":[]}", Encoding.UTF8.GetString(r.ReadAll(r.Find(FastFollowMerger.PackConfigPath)!)));
        Assert.Empty(PadOff.Problems(r));
        foreach (var b in Bundles)
        {
            var e = r.Find($"assets/aa/Android/{b}.bundle")!;
            Assert.Equal((ushort)ZipMethod.Stored, e.Method);
            Assert.Equal(TestData.Bundle(b), r.ReadAll(e));
            Assert.Equal(0, e.DataOffset % 4);
        }
        var guid = Encoding.ASCII.GetString(r.ReadAll(r.Find(ApkPatcher.AppGuidPath)!));
        Assert.NotEqual("9fff7175-2448-48ad-a792-ca795649478e", guid);
        Assert.Equal(ApkPatcher.AppGuidFor(meta), guid);
        Assert.Equal(36, guid.Length);
        Assert.True(r.Find("resources.arsc")!.DataOffset % 4 == 0);

        using var s = ZipReader.Open(outputs.Single(p => p.Contains("config.arm64_v8a")));
        Assert.Equal(3, s.Entries.Count);
        Assert.Equal(0, s.Find("lib/arm64-v8a/libstored.so")!.DataOffset % 16384);
        Assert.True(File.Exists(Path.Combine(outDir, "patch-report-b01.txt")));
    }

    [Fact]
    public void Accepts_an_xapk_and_a_zipped_pack()
    {
        var (o, _) = Setup();
        var dir = Path.GetDirectoryName(o.Inputs[0])!;
        var xapk = Path.Combine(dir, "game.xapk");
        using (var z = ZipFile.Open(xapk, ZipArchiveMode.Create))
        {
            z.CreateEntryFromFile(o.Inputs[0], "com.example.apk");
            z.CreateEntryFromFile(o.Inputs[1], "config.arm64_v8a.apk");
            z.CreateEntry("manifest.json");
        }
        var packZip = Path.Combine(dir, "ff_late.zip");
        ZipFile.CreateFromDirectory(o.FastFollowSource!, packZip);
        o.Inputs.Clear();
        o.Inputs.Add(xapk);
        o.FastFollowSource = packZip;
        var outputs = new ApkPatcher(o, _ => { }).Run();
        Assert.Contains(outputs, p => p.EndsWith("cnr-b01-config.arm64_v8a-unsigned.apk"));
    }

    [Fact]
    public void Refuses_an_incomplete_pack_or_a_missing_pack()
    {
        var (o, outDir) = Setup(pack => File.WriteAllBytes(Path.Combine(pack, Bundles[0] + ".bundle"), TestData.Bundle("x")));
        var ex = Assert.Throws<PatchFailedException>(() => new ApkPatcher(o, _ => { }).Run());
        Assert.Contains("incomplete", ex.Message);
        Assert.False(Directory.Exists(outDir));

        o.FastFollowSource = null;
        Assert.Contains("--ff-late", Assert.Throws<PatchFailedException>(() => new ApkPatcher(o, _ => { }).Run()).Message);
        o.SkipAssetPacks = true;
        Assert.Equal(2, new ApkPatcher(o, _ => { }).Run().Count);
    }

    [Fact]
    public void Refuses_a_bundle_that_is_not_a_unity_bundle()
    {
        var (o, _) = Setup(pack =>
        {
            foreach (var b in Bundles) File.WriteAllBytes(Path.Combine(pack, b + ".bundle"), TestData.Bundle(b));
            File.WriteAllBytes(Path.Combine(pack, Bundles[1] + ".bundle"), "not a bundle at all"u8.ToArray());
        });
        Assert.Throws<AssetPackException>(() => new ApkPatcher(o, _ => { }).Run());
    }

    [Fact]
    public void Nav_step_refuses_a_game_without_map_data_and_writes_nothing()
    {
        // the fake game has no assets/ConfigData/map.zip or catalog: with the nav step on (the default), the patch
        // must fail as a whole and point at --no-nav
        var (o, outDir) = Setup();
        o.NavAssets = true;
        var ex = Assert.Throws<PatchFailedException>(() => new ApkPatcher(o, _ => { }).Run());
        Assert.StartsWith("nav:", ex.Message);
        Assert.Contains("--no-nav", ex.Message);
        Assert.False(Directory.Exists(outDir) && Directory.EnumerateFileSystemEntries(outDir).Any());
    }

    [Fact]
    public void Nav_step_refuses_an_apk_that_already_has_the_loader_marker()
    {
        var (o, outDir) = Setup();
        using (var z = new System.IO.Compression.ZipArchive(File.Open(o.Inputs[0], FileMode.Open), System.IO.Compression.ZipArchiveMode.Update))
        {
            using var w = z.CreateEntry(Cnr.NavGen.NavReadyMarker.Path, System.IO.Compression.CompressionLevel.NoCompression).Open();
            w.Write("cnrnav-ready 1\n"u8);
        }
        o.NavAssets = true;
        var ex = Assert.Throws<PatchFailedException>(() => new ApkPatcher(o, _ => { }).Run());
        Assert.Contains(Cnr.NavGen.NavReadyMarker.Path, ex.Message);
        Assert.Contains("already patched", ex.Message);
        Assert.False(Directory.Exists(outDir) && Directory.EnumerateFileSystemEntries(outDir).Any());
    }

    [Fact]
    public void Refuses_its_own_output()
    {
        var (o, _) = Setup();
        var outputs = new ApkPatcher(o, _ => { }).Run();
        var again = new PatchOptions { FastFollowSource = o.FastFollowSource, OutDir = o.OutDir + "2", Sign = false, NavAssets = false };
        again.Inputs.AddRange(outputs);
        Assert.Throws<PatchFailedException>(() => new ApkPatcher(again, _ => { }).Run());
    }

    [Theory]
    [InlineData("META-INF/CERT.RSA", true)]
    [InlineData("META-INF/BNDLTOOL.SF", true)]
    [InlineData("META-INF/MANIFEST.MF", true)]
    [InlineData("META-INF/x.EC", true)]
    [InlineData("stamp-cert-sha256", true)]
    [InlineData("META-INF/androidx.core_core.version", false)]
    [InlineData("META-INF/services/foo.RSA", false)]
    [InlineData("assets/META-INF/CERT.RSA", false)]
    public void Signature_files_are_recognised(string name, bool expected) => Assert.Equal(expected, ApkSet.IsSignatureFile(name));

    [Theory]
    [InlineData("/x/split_config.arm64_v8a.apk", "config.arm64_v8a")]
    [InlineData("/x/config.xxhdpi.apk", "config.xxhdpi")]
    public void Split_names_are_normalised(string path, string expected) => Assert.Equal(expected, ApkSet.SplitName(path));

    [Fact]
    public void Pack_config_round_trips()
    {
        var json = "{\"Entries\":[{\"AssetPackName\":\"a\",\"DeliveryType\":2,\"AssetBundles\":[\"x\",\"y\"]}]}"u8.ToArray();
        var packs = FastFollowMerger.ReadConfig(json);
        Assert.Equal(["x", "y"], packs[0].Bundles);
        Assert.Equal(json, FastFollowMerger.WriteConfig(packs));
        Assert.Equal("{\"Entries\":[]}"u8.ToArray(), FastFollowMerger.WriteConfig([]));
    }

    [Fact]
    public void Key_change_warning_quotes_a_short_or_edited_report_value_without_crashing()
    {
        var dir = TestData.TempDir();
        var cert = new string('a', 64);
        var notes = new List<string>();
        File.WriteAllText(Path.Combine(dir, "patch-report-b01.txt"), $"signed cnr-b01-base.apk: certificate sha256={cert}\n");
        ApkPatcher.WarnIfKeyChanged(dir, cert, notes.Add);
        Assert.Empty(notes);                                                         // same key: silent
        File.WriteAllText(Path.Combine(dir, "patch-report-b01.txt"), "signed cnr-b01-base.apk: certificate sha256=unknown\n");
        ApkPatcher.WarnIfKeyChanged(dir, cert, notes.Add);
        Assert.Contains(notes, n => n.Contains("was signed with a different key (unknown…)", StringComparison.Ordinal));
        notes.Clear();
        File.WriteAllText(Path.Combine(dir, "patch-report-b01.txt"), $"signed: certificate sha256={new string('b', 64)}\n");
        ApkPatcher.WarnIfKeyChanged(dir, cert, notes.Add);
        Assert.Contains(notes, n => n.Contains($"different key ({new string('b', 16)}…)", StringComparison.Ordinal));
    }

    [Fact]
    public void Random_map_pools_are_on_by_default_as_in_the_delivered_builds()
    {
        Assert.True(new PatchOptions().NavPools);
        Assert.True(new PatchOptions().NavAssets);
    }
}
