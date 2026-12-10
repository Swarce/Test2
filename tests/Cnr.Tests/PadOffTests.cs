using System.IO.Compression;
using System.Text;
using Cnr.Patcher.Steps;
using Cnr.Patcher.Zip;

namespace Cnr.Tests;

/// <summary>Play Asset Delivery off in every patched base (research/05 "PAD off"). Synthetic data only.</summary>
public class PadOffTests
{
    private const string PadEntry =
        "{\"m_Id\":\"PlayAssetDeliveryInitialization\",\"m_ObjectType\":{\"m_AssemblyName\":\"A\",\"m_ClassName\":\"AddressablesPlayAssetDelivery.PlayAssetDeliveryInitialization\"},\"m_Data\":\"{}\"}";
    private const string OtherEntry = "{\"m_Id\":\"OtherInit\",\"m_ObjectType\":{\"m_AssemblyName\":\"B\",\"m_ClassName\":\"X.OtherInit\"},\"m_Data\":\"[1, 2]\"}";

    private static string Settings(string array) => "{\"m_buildTarget\":\"Android\",\"m_ExtraInitializationData\":" + array + ",\"m_Tail\":{\"a\":[1,2.50]}}";

    [Fact]
    public void Strips_only_the_pad_init_and_keeps_every_other_byte()
    {
        var stripped = PadOff.StripSettings(Encoding.UTF8.GetBytes(Settings("[" + PadEntry + "]")), out var removed);
        Assert.Equal(1, removed);
        Assert.Equal(Settings("[]"), Encoding.UTF8.GetString(stripped)); // same shape as the working no-PAD base

        stripped = PadOff.StripSettings(Encoding.UTF8.GetBytes(Settings("[ " + OtherEntry + " ,\n " + PadEntry + " ]")), out removed);
        Assert.Equal(1, removed);
        Assert.Equal(Settings("[" + OtherEntry + "]"), Encoding.UTF8.GetString(stripped));

        // already off: unchanged, nothing removed
        var off = Encoding.UTF8.GetBytes(Settings("[]"));
        Assert.Same(off, PadOff.StripSettings(off, out removed));
        Assert.Equal(0, removed);
    }

    [Fact]
    public void Refuses_settings_it_cannot_strip_safely()
    {
        Assert.Throws<AssetPackException>(() => PadOff.StripSettings(Encoding.UTF8.GetBytes("{\"m_Other\":\"PlayAssetDelivery\"}"), out _));
        Assert.Throws<AssetPackException>(() => PadOff.StripSettings(Encoding.UTF8.GetBytes(Settings("{}")), out _));
        Assert.Throws<AssetPackException>(() => PadOff.StripSettings(Encoding.UTF8.GetBytes(
            "{\"m_ExtraInitializationData\":[],\"m_ExtraInitializationData\":[" + PadEntry + "]}"), out _));
        Assert.Throws<AssetPackException>(() => PadOff.StripSettings("not json"u8.ToArray(), out _));
    }

    private static string Apk(string dir, string? packConfig, string? settings)
    {
        var path = Path.Combine(dir, $"t{Guid.NewGuid():N}.apk");
        using var z = ZipFile.Open(path, ZipArchiveMode.Create);
        void Add(string name, string text) { using var w = new StreamWriter(z.CreateEntry(name).Open()); w.Write(text); }
        if (packConfig is not null) Add(FastFollowMerger.PackConfigPath, packConfig);
        if (settings is not null) Add(PadOff.SettingsPath, settings);
        return path;
    }

    [Fact]
    public void Verify_check_names_each_way_pad_is_still_on()
    {
        var dir = TestData.TempDir();
        var listed = "{\"Entries\":[{\"AssetPackName\":\"ff_late\",\"DeliveryType\":1,\"AssetBundles\":[\"b\"]}]}";
        using (var r = ZipReader.Open(Apk(dir, listed, Settings("[" + PadEntry + "]"))))
            Assert.Equal(2, PadOff.Problems(r).Count);
        using (var r = ZipReader.Open(Apk(dir, "{\"Entries\":[]}", Settings("[" + PadEntry + "]"))))
            Assert.Contains("settings.json", Assert.Single(PadOff.Problems(r)));
        using (var r = ZipReader.Open(Apk(dir, listed, Settings("[]"))))
            Assert.Contains("ff_late", Assert.Single(PadOff.Problems(r)));
        using (var r = ZipReader.Open(Apk(dir, "{\"Entries\":[]}", Settings("[" + OtherEntry + "]"))))
            Assert.Empty(PadOff.Problems(r));
        using (var r = ZipReader.Open(Apk(dir, null, null)))
            Assert.Empty(PadOff.Problems(r));
    }

    private static PatchOptions Options(string dir) =>
        new() { OutDir = Path.Combine(dir, "deliver"), Sign = false, NavAssets = false, Inputs = { Path.Combine(dir, "base.apk"), Path.Combine(dir, "split_config.arm64_v8a.apk") } };

    private static void AssertPadOff(string basePath)
    {
        using var r = ZipReader.Open(basePath);
        Assert.Empty(PadOff.Problems(r));
        Assert.Equal("{\"Entries\":[]}", Encoding.UTF8.GetString(r.ReadAll(r.Find(FastFollowMerger.PackConfigPath)!)));
        var settings = Encoding.UTF8.GetString(r.ReadAll(r.Find(PadOff.SettingsPath)!));
        Assert.Equal(TestData.FakeSettingsJson[..TestData.FakeSettingsJson.IndexOf("[{", StringComparison.Ordinal)] + "[]" +
                     TestData.FakeSettingsJson[(TestData.FakeSettingsJson.IndexOf("}],", StringComparison.Ordinal) + 2)..], settings);
    }

    [Fact]
    public void A_base_whose_pack_bundles_are_already_inside_needs_no_pack_and_comes_out_pad_off()
    {
        // the embNAV1 situation: a base that already holds the ff_late bundles but keeps PAD on (pack listed InstallTime)
        var dir = TestData.TempDir();
        string[] bundles = ["p1", "p2"];
        TestData.FakeGame(dir, bundles);
        var withBundles = Path.Combine(dir, "base2.apk");
        using (var src = ZipFile.OpenRead(Path.Combine(dir, "base.apk")))
        using (var dst = ZipFile.Open(withBundles, ZipArchiveMode.Create))
        {
            foreach (var e in src.Entries)
            {
                using var i = e.Open();
                using var o = dst.CreateEntry(e.FullName, CompressionLevel.NoCompression).Open();
                if (e.FullName == FastFollowMerger.PackConfigPath)
                    o.Write(FastFollowMerger.WriteConfig([new FastFollowMerger.PackEntry("ff_late", 1, bundles)]));
                else i.CopyTo(o);
            }
            foreach (var b in bundles)
            {
                using var o = dst.CreateEntry(FastFollowMerger.BundleDir + b + ".bundle", CompressionLevel.NoCompression).Open();
                o.Write(TestData.Bundle(b));
            }
        }
        File.Move(withBundles, Path.Combine(dir, "base.apk"), overwrite: true);
        var log = new List<string>();
        var outputs = new ApkPatcher(Options(dir), log.Add).Run();
        Assert.Contains(log, l => l.Contains("already inside the APK; nothing to merge"));
        AssertPadOff(outputs.Single(p => p.Contains("-base")));
    }

    [Fact]
    public void Pad_is_off_with_the_pack_merged_and_with_the_pack_skipped()
    {
        var dir = TestData.TempDir();
        string[] bundles = ["q1"];
        TestData.FakeGame(dir, bundles);
        var pack = Path.Combine(dir, "pack");
        Directory.CreateDirectory(pack);
        File.WriteAllBytes(Path.Combine(pack, "q1.bundle"), TestData.Bundle("q1"));

        var merged = Options(dir);
        merged.FastFollowSource = pack;
        var log = new List<string>();
        AssertPadOff(new ApkPatcher(merged, log.Add).Run().Single(p => p.Contains("-base")));
        Assert.Contains(log, l => l.StartsWith("pad: removed 1 PlayAssetDelivery entry", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("to be confirmed on a device"));

        var skipped = Options(dir);
        skipped.OutDir += "-skip";
        skipped.SkipAssetPacks = true;
        AssertPadOff(new ApkPatcher(skipped, _ => { }).Run().Single(p => p.Contains("-base")));
    }
}
