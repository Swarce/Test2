using Cnr.Core;
using Cnr.Services.Online.Common;

namespace Cnr.Tests;

/// <summary>
/// The user-edited <c>&lt;DataDir&gt;/online.json</c> loader (online-full.md §1.6): absent and partial files, comments and
/// trailing commas, explicit nulls for whole sections, and a malformed file (fallback with the live workshop off).
/// Synthetic data only.
/// </summary>
public sealed class OnlineSettingsFileTests
{
    private static OnlineSettings Load(string? json, OnlineSettings? fallback = null)
    {
        var dir = TestData.TempDir();
        if (json != null) File.WriteAllText(Path.Combine(dir, OnlineSettingsFile.FileName), json);
        return OnlineSettingsFile.LoadOrDefault(dir, fallback ?? new OnlineSettings());
    }

    [Fact]
    public void Absent_file_returns_the_fallback_unchanged()
    {
        var fallback = new OnlineSettings { Handbook = true };
        var s = Load(null, fallback);
        Assert.Same(fallback, s);
        Assert.True(s.LiveWorkshop.Enabled);
    }

    [Fact]
    public void Partial_file_with_comments_and_trailing_commas_keeps_the_other_defaults()
    {
        var s = Load("""
            {
              // only these two
              "Handbook": true,
              "LiveWorkshop": { "Search": true, },
            }
            """);
        Assert.True(s.Handbook);
        Assert.True(s.LiveWorkshop.Search);
        Assert.True(s.LiveWorkshop.Enabled);                                              // member default kept
        Assert.True(s.PushServerSwitches);
        Assert.Equal(new OnlineSettings().StartingCoupons, s.StartingCoupons);
    }

    [Fact]
    public void Explicit_null_sections_read_as_their_defaults()
    {
        var s = Load("""{ "LiveWorkshop": null, "RedemptionCodes": null }""");
        Assert.NotNull(s.LiveWorkshop);
        Assert.True(s.LiveWorkshop.Enabled);
        Assert.NotNull(s.RedemptionCodes);
        Assert.Empty(s.RedemptionCodes);
    }

    [Fact]
    public void Malformed_file_falls_back_with_the_live_workshop_off()
    {
        var s = Load("""{ "LiveWorkshop": { "Enabled": false """);
        Assert.False(s.LiveWorkshop.Enabled);
        Assert.True(s.PushServerSwitches);                                                // the rest are the defaults
        Assert.Equal(new OnlineSettings().StartingCoupons, s.StartingCoupons);
    }
}
