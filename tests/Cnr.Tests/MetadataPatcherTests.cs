using Cnr.Patcher.Steps;

namespace Cnr.Tests;

public class MetadataPatcherTests
{
    private const string Url = "http://127.0.0.1:15030";

    [Fact]
    public void Rewrites_each_router_literal_in_place()
    {
        var meta = TestData.Metadata(["a", .. MetadataPatcher.RouterUrls, "z"]);
        var before = (byte[])meta.Clone();
        var results = MetadataPatcher.Rewrite(meta, MetadataPatcher.RouterUrls, Url);
        Assert.Equal(3, results.Count);
        Assert.Equal(before.Length, meta.Length);
        for (var i = 1; i <= 3; i++) Assert.Equal(Url, MetadataPatcher.ReadLiteral(meta, i));
        Assert.Equal("a", MetadataPatcher.ReadLiteral(meta, 0));
        Assert.Equal("z", MetadataPatcher.ReadLiteral(meta, 4));
    }

    [Fact]
    public void Refuses_when_a_literal_is_missing_which_also_catches_double_patching()
    {
        var meta = TestData.Metadata(["a", .. MetadataPatcher.RouterUrls]);
        MetadataPatcher.Rewrite(meta, MetadataPatcher.RouterUrls, Url);
        var ex = Assert.Throws<MetadataPatchException>(() => MetadataPatcher.Rewrite(meta, MetadataPatcher.RouterUrls, Url));
        Assert.Contains("not found", ex.Message);
    }

    [Fact]
    public void Refuses_duplicates_overlaps_long_replacements_and_bad_files()
    {
        var url = MetadataPatcher.RouterUrls[0];
        Assert.Throws<MetadataPatchException>(() => MetadataPatcher.Rewrite(TestData.Metadata([url, url]), [url], Url));
        // A second entry pointing into the middle of the URL bytes.
        Assert.Throws<MetadataPatchException>(() => MetadataPatcher.Rewrite(TestData.Metadata([url], rawEntries: [(8, 5)]), [url], Url));
        Assert.Throws<MetadataPatchException>(() => MetadataPatcher.Rewrite(TestData.Metadata([url]), [url], "http://" + new string('x', 40)));
        var bad = TestData.Metadata([url]);
        bad[0] = 0;
        Assert.Throws<MetadataPatchException>(() => MetadataPatcher.Rewrite(bad, [url], Url));
        Assert.Throws<MetadataPatchException>(() => MetadataPatcher.Rewrite(TestData.Metadata([url], version: 99), [url], Url));
    }

    [Fact]
    public void Leaves_every_byte_outside_the_literal_and_its_length_unchanged()
    {
        var meta = TestData.Metadata(["before", MetadataPatcher.RouterUrls[0], "after"]);
        var orig = (byte[])meta.Clone();
        MetadataPatcher.Rewrite(meta, [MetadataPatcher.RouterUrls[0]], Url);
        var changed = Enumerable.Range(0, meta.Length).Where(i => meta[i] != orig[i]).ToList();
        var tableLen1 = 256 + 8; // length field of literal #1
        var dataStart = 256 + 3 * 8 + "before".Length;
        Assert.All(changed, i => Assert.True(i == tableLen1 || (i >= dataStart && i < dataStart + MetadataPatcher.RouterUrls[0].Length), $"byte {i} changed"));
    }
}
