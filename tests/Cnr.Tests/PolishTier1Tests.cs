using System.Text;
using Cnr.Core;
using Cnr.Core.Http;
using Cnr.Core.Wire;
using Cnr.Services;
using Cnr.Services.Online.Ugc;

namespace Cnr.Tests;

/// <summary>
/// Polish tier 1 (docs/STATUS.md, embROOM1 work in progress): log hygiene and the status-page diagnostics switch.
/// The gameplay fixes have their tests next to their features (recharge tiers in BenefitEventsTests, task 7001 in
/// BattlePassTests, version history and suit configs in UgcTests / LiveGalleryTests / SendGateTableTests). Synthetic data
/// only.
/// </summary>
public sealed class PolishTier1Tests
{
    // ---- request dumper ------------------------------------------------------------------------------------------

    [Fact]
    public void Request_dump_never_prints_raw_control_bytes()
    {
        // L3: rank/GetRankList { 1="\n\tAbyssRank" 3=100 } split over two logcat lines; field 1 is a nested message
        var nested = new WireWriter().String(1, "AbyssRank").ToArray();
        var req = new WireWriter().Bytes(1, nested).Varint(3, 100).ToArray();
        Assert.Equal("{ 1={ 1=\"AbyssRank\" } 3=100 }", WireMessage.Describe(req));
        // text with a newline that is not a message: escaped
        var text = new WireWriter().String(2, "line one\nline\ttwo").ToArray();
        string d = WireMessage.Describe(text);
        Assert.Equal("{ 2=\"line one\\nline\\ttwo\" }", d);
        Assert.DoesNotContain('\n', d);
        Assert.DoesNotContain('\t', d);
        // plain text is unchanged
        Assert.Equal("{ 2=\"Weapon\" }", WireMessage.Describe(new WireWriter().String(2, "Weapon").ToArray()));
        Assert.Equal("a\\x01b\\r", WireMessage.Escape("a\u0001b\r"));
    }

    [Fact]
    public void Status_counters_are_logged_only_when_they_change()
    {
        string? last = null;
        Assert.Equal("http.req=1", GameServer.StatusLineToLog(ref last, "http.req=1"));
        Assert.Null(GameServer.StatusLineToLog(ref last, "http.req=1"));        // idle: nothing
        Assert.Null(GameServer.StatusLineToLog(ref last, "http.req=1"));
        Assert.Equal("http.req=2", GameServer.StatusLineToLog(ref last, "http.req=2"));
    }

    // ---- small answers -------------------------------------------------------------------------------------------

    [Fact]
    public async Task Banned_battle_season_weapons_is_an_explicit_empty_answer()
    {
        await using var f = new ServerFixture();
        Assert.Contains("rank/GetBannedBattleSeasonWeapons", f.Server.Api.Registered);
        var resp = WireMessage.Parse(f.Post("/api/rank/GetBannedBattleSeasonWeapons",
            ServerFixture.ApiRequest("t", "riovox.protocol.rank.client.GetBannedBattleSeasonWeaponsRequest", [])).Body);
        Assert.Equal(1UL, resp.Varint(1));
        var any = AnyWire.Unpack(resp.Bytes(2));
        Assert.Equal("riovox.protocol.rank.client.GetBannedBattleSeasonWeaponsResponse", any.FullName);
    }

    [Fact]
    public void Ugc_gets_carry_their_note_on_the_one_request_line_and_a_missing_icon_is_quiet()
    {
        var k = new OnlineKit();
        var router = new UgcGetRouter(k.Store, new UgcStore(k.Dir));
        HttpResponse Get(string path) => router.TryHandleAsync(new HttpRequest { Method = "GET", Path = path, Headers = new() }).Result!;
        var icon = Get($"/Show/UserFileUserIcon/{k.Acc.AvatarId}");          // the avatar has a system icon
        Assert.Equal(404, icon.Status);
        Assert.True(icon.Quiet);
        Assert.Contains("has no custom icon", icon.LogNote);
        var share = Get("/Share/Data/UserFileWeapon/12345");
        Assert.Equal(404, share.Status);
        Assert.False(share.Quiet);
        Assert.Equal("share Data 12345", share.LogNote);
        // an official item without a gallery: 404 with the family as the note
        var official = Get($"/Share/Preview/UserFileWeapon/{OfficialIds.Base + 5}");
        Assert.Equal(404, official.Status);
        Assert.Equal("official SharePreview", official.LogNote);
    }

    // ---- diagnostics switch --------------------------------------------------------------------------------------

    private static HttpRequest Req(string method, string path) => new() { Method = method, Path = path, Headers = new() };

    [Fact]
    public async Task Status_page_switches_the_loader_diagnostics_marker()
    {
        string files = TestData.TempDir();
        var settings = new ServerSettings { DataDir = Path.Combine(files, "cnr-data"), LoaderFilesDir = files };
        await using var server = new GameServer(settings, new OnlineKit.Clock(OnlineKit.T0));
        string marker = Path.Combine(files, LoaderSwitches.DiagMarker);
        Assert.False(File.Exists(marker));                                     // default: quiet for players
        var page = Encoding.UTF8.GetString((await server.Handle(Req("GET", "/cnr/status"))).Body);
        Assert.Contains("Diagnostics", page);
        Assert.Contains("<b>off</b>", page);
        Assert.Contains("/cnr/diagnostics/on", page);
        // hide and seek W3: the "restart before a team match" caveat is on the page (user decision 2026-12-10)
        Assert.Contains(GameServer.HideAndSeekNote, page);
        Assert.Contains("Restart the game before a team match", page);

        page = Encoding.UTF8.GetString((await server.Handle(Req("POST", "/cnr/diagnostics/on"))).Body);
        Assert.True(File.Exists(marker));
        Assert.Contains("next start", page);
        Assert.Contains("<b>on</b>", page);
        Assert.Contains("/cnr/diagnostics/off", page);
        Assert.True(server.Loader.DiagOn);

        await server.Handle(Req("POST", "/cnr/diagnostics/off"));
        Assert.False(File.Exists(marker));
        await server.Handle(Req("POST", "/cnr/diagnostics/off"));              // idempotent
        Assert.False(server.Loader.DiagOn);
        // a GET does not switch anything
        Assert.Equal(404, (await server.Handle(Req("GET", "/cnr/diagnostics/on"))).Status);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task Without_a_loader_files_dir_the_page_has_no_diagnostics_switch()
    {
        await using var plain = new GameServer(new ServerSettings { DataDir = TestData.TempDir() }, new OnlineKit.Clock(OnlineKit.T0));
        Assert.False(plain.Loader.Available);
        Assert.DoesNotContain("/cnr/diagnostics/", Encoding.UTF8.GetString((await plain.Handle(Req("GET", "/cnr/status"))).Body));
        Assert.DoesNotContain("Hide and Seek", Encoding.UTF8.GetString((await plain.Handle(Req("GET", "/cnr/status"))).Body));
        Assert.Contains("no loader", Encoding.UTF8.GetString((await plain.Handle(Req("POST", "/cnr/diagnostics/on"))).Body));
        Assert.False(plain.Loader.SetDiag(true));
    }
}
