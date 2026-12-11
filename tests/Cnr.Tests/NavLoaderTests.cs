using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Cnr.NavGen;
using Cnr.NavGen.Unity;

namespace Cnr.Tests;

/// <summary>The loader side of the nav assets (navmesh loader step): the per-mode pools in
/// hosts/embedded/native/mapsel_pure.h, read as text so the C table and the C# checks cannot drift.</summary>
public static partial class LoaderPools
{
    public static string RepoFile(params string[] parts)
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "Cnr.slnx"))) return Path.Combine([d.FullName, .. parts]);
        throw new FileNotFoundException("repo root (Cnr.slnx) not found above " + AppContext.BaseDirectory);
    }

    public static string Header() => File.ReadAllText(RepoFile("hosts", "embedded", "native", "mapsel_pure.h"));

    public sealed record Mode(int Id, bool Pool, IReadOnlyList<int> Maps, string Name, bool WarnNoObjective);

    /// <summary>MS_MODES rows: <c>{ mode, MS_POOL|MS_KEEP, MS_BIT(a) | MS_BIT(b) | MS_POOL_X | 0, "name", warn },</c></summary>
    public static List<Mode> Modes()
    {
        var h = Header();
        var defines = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        foreach (Match d in DefineRx().Matches(h)) defines[d.Groups[1].Value] = Bits(d.Groups[2].Value, defines);
        var table = h[h.IndexOf("static const ms_mode_t MS_MODES[] = {", StringComparison.Ordinal)..];
        table = table[..table.IndexOf("};", StringComparison.Ordinal)];
        var modes = new List<Mode>();
        foreach (Match m in RowRx().Matches(table))
            modes.Add(new Mode(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), m.Groups[2].Value == "MS_POOL",
                Bits(m.Groups[3].Value, defines), m.Groups[4].Value, m.Groups[5].Value == "1"));
        return modes;
    }

    private static List<int> Bits(string expr, Dictionary<string, List<int>> defines)
    {
        var maps = new SortedSet<int>();
        foreach (var raw in expr.Split('|'))
        {
            var t = raw.Trim();
            if (t == "0") continue;
            var b = BitRx().Match(t);
            if (b.Success) maps.Add(int.Parse(b.Groups[1].Value, CultureInfo.InvariantCulture));
            else if (defines.TryGetValue(t, out var d)) maps.UnionWith(d);
            else throw new FormatException($"mapsel_pure.h: cannot read pool term '{t}'");
        }
        return [.. maps];
    }

    /// <summary>A <c>#define MS_POOL_X (...)</c> set, e.g. MS_POOL_SESSION_SAFE.</summary>
    public static List<int> Define(string name)
    {
        var defines = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        foreach (Match d in DefineRx().Matches(Header())) defines[d.Groups[1].Value] = Bits(d.Groups[2].Value, defines);
        return defines.TryGetValue(name, out var v) ? v : throw new KeyNotFoundException(name + " is not defined in mapsel_pure.h");
    }

    [GeneratedRegex(@"#define (MS_POOL_\w+) \(([^\n]*)\)")]
    private static partial Regex DefineRx();
    [GeneratedRegex(@"\{\s*(\d+),\s*(MS_POOL|MS_KEEP),\s*([^,]+),\s*""(\w+)"",\s*([01])\s*\}")]
    private static partial Regex RowRx();
    [GeneratedRegex(@"^MS_BIT\((\d+)\)$")]
    private static partial Regex BitRx();
}

/// <summary>Synthetic tests of the nav-ready marker and the loader pool table (no game data).</summary>
public class NavLoaderTests
{
    [Fact]
    public void Marker_is_written_in_the_format_the_loader_parses()
    {
        var c = new NavReadyMarker.Content("assets/aa/Android/cnrnav_assets_all_0123456789abcdef0123456789abcdef.bundle", 1234567,
            "assets/aa/catalog.json", 0x0A1B2C3Du, [33, 1, 3]);
        var bytes = NavReadyMarker.Write(c);
        Assert.Equal("cnrnav-ready 1\nbundle assets/aa/Android/cnrnav_assets_all_0123456789abcdef0123456789abcdef.bundle 1234567\n" +
                     "catalog assets/aa/catalog.json 0a1b2c3d\nmaps 1,3,33\n", Encoding.ASCII.GetString(bytes));
        var back = NavReadyMarker.Parse(bytes);
        Assert.NotNull(back);
        Assert.Equal((c.BundlePath, c.BundleSize, c.CatalogPath, c.CatalogCrc), (back.BundlePath, back.BundleSize, back.CatalogPath, back.CatalogCrc));
        Assert.Equal([1, 3, 33], back.Maps);
        Assert.Equal(Enumerable.Range(1, 64), NavReadyMarker.Parse(NavReadyMarker.Write(c with { Maps = Enumerable.Range(1, 64).ToList() }))!.Maps);

        Assert.Throws<ArgumentException>(() => NavReadyMarker.Write(c with { Maps = [] }));
        Assert.Throws<ArgumentException>(() => NavReadyMarker.Write(c with { Maps = [0] }));
        Assert.Throws<ArgumentException>(() => NavReadyMarker.Write(c with { Maps = [65] }));
        Assert.Throws<ArgumentException>(() => NavReadyMarker.Write(c with { Maps = [3, 3] }));
        Assert.Throws<ArgumentException>(() => NavReadyMarker.Write(c with { BundlePath = "lib/x.bundle" }));
        Assert.Throws<ArgumentException>(() => NavReadyMarker.Write(c with { BundlePath = "assets/a b" }));
        Assert.Throws<ArgumentException>(() => NavReadyMarker.Write(c with { BundleSize = 0 }));

        // the same malformed inputs the C self-test refuses
        string[] bad =
        [
            "bundle assets/b 5\ncatalog assets/c 00000000\nmaps 7\n",
            "cnrnav-ready 2\nbundle assets/b 5\ncatalog assets/c 00000000\nmaps 7\n",
            "cnrnav-ready 1\nbundle assets/b 5\ncatalog assets/c 00000000\nmaps 0\n",
            "cnrnav-ready 1\nbundle assets/b 5\ncatalog assets/c 00000000\nmaps 65\n",
            "cnrnav-ready 1\nbundle assets/b 5\ncatalog assets/c 00000000\nmaps 3,3\n",
            "cnrnav-ready 1\nbundle assets/b 5\ncatalog assets/c 0000000g\nmaps 3\n",
            "cnrnav-ready 1\nbundle lib/b 5\ncatalog assets/c 00000000\nmaps 3\n",
            "cnrnav-ready 1\nbundle assets/b 0\ncatalog assets/c 00000000\nmaps 3\n",
        ];
        foreach (var b in bad) Assert.Null(NavReadyMarker.Parse(Encoding.ASCII.GetBytes(b)));
        Assert.NotNull(NavReadyMarker.Parse("cnrnav-ready 1\r\nbundle assets/b 5\r\ncatalog assets/c 00000000\r\nfuture x\r\nmaps 7\r\n"u8));

        // random pools: "pools 1" = on (cnr-patch's default); absent (--no-nav-pools) = off
        Assert.False(back.Pools);
        var on = NavReadyMarker.Write(c with { Pools = true });
        Assert.EndsWith("maps 1,3,33\npools 1\n", Encoding.ASCII.GetString(on), StringComparison.Ordinal);
        Assert.True(NavReadyMarker.Parse(on)!.Pools);
        Assert.False(NavReadyMarker.Parse("cnrnav-ready 1\npools 0\nbundle assets/b 5\ncatalog assets/c 00000000\nmaps 7\n"u8)!.Pools);
        foreach (var b in new[] { "pools 2\n", "pools 1\npools 1\n", "pools\n" })
            Assert.Null(NavReadyMarker.Parse(Encoding.ASCII.GetBytes("cnrnav-ready 1\nbundle assets/b 5\ncatalog assets/c 00000000\nmaps 7\n" + b)));
    }

    [Fact]
    public void Marker_constants_match_the_loader_header()
    {
        var h = LoaderPools.Header();
        Assert.Contains($"#define MS_MARKER_PATH \"{NavReadyMarker.Path}\"", h, StringComparison.Ordinal);
        Assert.Contains($"#define MS_MARKER_MAX {NavReadyMarker.MaxBytes}", h, StringComparison.Ordinal);
        Assert.Contains($"#define MS_MAX_MAP {NavInputs.SystemMapMaxIndex}", h, StringComparison.Ordinal);
    }

    [Fact]
    public void Loader_pool_table_is_the_designed_v1_policy()
    {
        var modes = LoaderPools.Modes().ToDictionary(m => m.Id);
        Assert.Equal([1, 2, 3, 5, 7, 14, 20], modes.Keys.Order());
        Assert.All(modes.Values, m => Assert.True(m.Pool));
        Assert.Equal([1, 3, 5, 28, 33, 55], modes[2].Maps);
        Assert.Equal([33], modes[5].Maps);
        Assert.Empty(modes[3].Maps);   // every FFA/ArmRace map has its births on several islands
        Assert.Equal(modes[3].Maps, modes[14].Maps);
        Assert.Equal([1, 15, 59], modes[20].Maps);
        Assert.Empty(modes[1].Maps);
        Assert.True(modes[1].WarnNoObjective);
        Assert.Equal([32], modes[7].Maps);   // hide and seek W3: the real HnS map 32 (user decision 2026-12-10)
        Assert.Equal([32], LoaderPools.Define("MS_POOL_HNS"));
        Assert.All(modes.Values.SelectMany(m => m.Maps), id => Assert.InRange(id, 1, NavInputs.SystemMapMaxIndex));
        Assert.Equal([1, 3, 5, 28, 33, 55, 59], LoaderPools.Define("MS_POOL_SESSION_SAFE"));
    }

    [Fact]
    public void Ready_maps_are_those_whose_four_keys_resolve()
    {
        var stock = NavGenSynth.Catalog();      // has only the 33 navmesh key: no map is complete
        var c = ContentCatalog.Parse(stock);
        Assert.Empty(NavAssetBuilder.ReadyMaps(c));
        c.AppendBundle("cnrnav_assets_all_x.bundle", "x", 10,
            NavAssetBuilder.Keys(3).Concat(NavAssetBuilder.Keys(7)).Select(k => new CatalogAsset(k.Address, k.Key, k.Type)).ToList());
        Assert.Equal([3, 7], NavAssetBuilder.ReadyMaps(ContentCatalog.Parse(c.Write())));
    }
}
