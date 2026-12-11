using System.Text;
using Cnr.Core;
using Cnr.Core.Http;
using Cnr.Official;
using Cnr.Official.Guest;
using Cnr.Official.Kbe;
using Cnr.Official.Platform;
using Cnr.Services.Account;
using Cnr.Services.Frontend;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Ugc;
using Cnr.Tests.Workshop.Fakes;
using Cnr.WorkshopLive;

namespace Cnr.Tests.Workshop;

/// <summary>
/// Design §L.3 / §L.4.5 / §L.5(c) with the §L checker corrections: the live gallery proxy end to end, through the local
/// /api and GET routes, the shared gate and the one guest login, against fakes BELOW the gates only
/// (<see cref="FakeCatalogue"/>: a synthetic official catalogue in the recorded shape; <see cref="FakeKbePool"/>: the
/// game-session handshake). No socket is opened, nothing leaves the test, no real data is used.
/// </summary>
public sealed class LiveGalleryTests : IDisposable
{
    private static readonly DateTimeOffset Today = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private const ulong B = OfficialIds.Base;
    private readonly List<LiveEnv> _envs = new();

    public void Dispose() { foreach (var e in _envs) e.Dispose(); }

    private LiveEnv Env(Action<LiveWorkshopSettings>? settings = null, DateTimeOffset? now = null, LiveBudgets? budgets = null, LiveEnv? reuse = null)
    {
        var e = new LiveEnv(now ?? Today, settings, budgets, reuse);
        _envs.Add(e);
        return e;
    }

    // ------------------------------------------------------------------ start-up and the session

    [Fact]
    public async Task Nothing_is_sent_at_start_and_the_first_gallery_call_logs_in_once()
    {
        var e = Env();
        Assert.Empty(e.Http.Requests);
        Assert.Empty(e.Kbe.Logins);
        Assert.True(e.Live.IsActive);

        var files = await e.Rank(type: 1, rank: 1, cursor: 0, count: 12);
        Assert.Equal(12, files.Count);
        Assert.Equal(["POST /router/ServerCheck", "POST /api/account/ReqLogin", "POST /api/ugc/GetShareFileRank"], e.Http.Paths);
        // the game session: exactly the handshake; the loginapp is closed, the baseapp connection is HELD (D6)
        var k = Assert.Single(e.Kbe.Logins);
        Assert.Equal(new ushort[] { 4, 3, 200, 202 }, k.Received.Select(x => x.Id).ToArray());
        Assert.True(k.Streams[0].Disposed);
        Assert.False(k.Streams[1].Disposed);
        Assert.Equal(GuestSessionState.Open, e.Live.Session.Guest.State);
        // the read carries the token from the handshake, and the one guest is on disk with a random R
        Assert.Equal(FakeKbePool.TokenOf(1), LiveEnv.TokenOf(e.Http.Requests[2]));
        var guest = GuestIdentity.Load(e.LiveDir)!;
        Assert.True(guest.KbeLoginCompleted);
        Assert.Single(guest.LoginUtc);

        // a second list uses the session: no second login
        await e.Rank(type: 2, rank: 1, cursor: 0, count: 12);
        Assert.Equal(1, e.Http.Count(GuestConstants.ReqLoginPath));
        Assert.Single(e.Kbe.Logins);
    }

    [Fact]
    public async Task A_restart_logs_in_afresh_with_the_same_guest_and_no_token_on_disk()
    {
        var e = Env();
        await e.Rank(1, 1, 0, 12);
        var first = GuestIdentity.Load(e.LiveDir)!;
        Assert.False(File.Exists(Path.Combine(e.LiveDir, SessionStore.FileName)));      // the token is memory only
        var e2 = Env(reuse: e, now: Today + TimeSpan.FromMinutes(2));
        Assert.Empty(e2.Http.Requests);
        await e2.Rank(1, 1, 0, 12);
        Assert.Equal(["POST /router/ServerCheck", "POST /api/account/ReqLogin", "POST /api/ugc/GetShareFileRank"], e2.Http.Paths);
        Assert.Single(e2.Kbe.Logins);
        Assert.Equal(2, GuestIdentity.Load(e2.LiveDir)!.LoginUtc.Count);
        Assert.Equal(first.CreatedUtc, GuestIdentity.Load(e2.LiveDir)!.CreatedUtc);   // one guest per install
        Assert.Equal(first.Id, GuestIdentity.Load(e2.LiveDir)!.Id);
    }

    [Fact]
    public async Task An_old_stored_token_file_is_deleted_unread_and_never_presented()
    {
        var e = Env();
        Directory.CreateDirectory(e.LiveDir);
        // the shape an older build wrote (synthetic token)
        File.WriteAllText(Path.Combine(e.LiveDir, SessionStore.FileName),
            "{\"format\":\"cnr-workshop-session\",\"formatVersion\":1,\"token\":\"tok-from-an-older-build\",\"obtainedUtc\":\"2026-12-10T12:00:00Z\",\"frontendOrigin\":\"https://frontend.example:8443\"}");
        Assert.True(File.Exists(Path.Combine(e.LiveDir, SessionStore.FileName)));
        Assert.Equal(12, (await e.Rank(1, 1, 0, 12)).Count);
        Assert.False(File.Exists(Path.Combine(e.LiveDir, SessionStore.FileName)));
        Assert.DoesNotContain(e.Http.Requests.Where(q => q.Url.Contains("/api/ugc/", StringComparison.Ordinal)), q => LiveEnv.TokenOf(q) == "tok-from-an-older-build");
        Assert.Equal(1, e.Http.Count(GuestConstants.ReqLoginPath));
    }

    [Fact]
    public async Task A_first_read_refusal_gets_one_fresh_login_and_only_two_in_a_row_switch_live_off()
    {
        // checker C3: (a) once -> one more login (after the 60 s spacing; until then local-only); its first read OK -> on
        var ok = Env();
        ok.Http.Accepted = ["tok-live-2"];
        Assert.Empty(await ok.Rank(1, 1, 0, 12));
        Assert.True(ok.Live.IsActive);
        Assert.Equal(1, ok.Http.Count(GuestConstants.ReqLoginPath));               // the re-login waits for the spacing
        ok.Run(TimeSpan.FromSeconds(61));
        Assert.Equal(12, (await ok.Rank(1, 1, 0, 12)).Count);
        Assert.Equal(2, ok.Http.Count(GuestConstants.ReqLoginPath));
        Assert.True(ok.Live.IsActive);
        Assert.Null(ok.Live.State.ProcessOff);

        // both first reads refused -> off for the process, the connection closed, zero traffic from then on
        var e = Env();
        e.Http.Accepted = [];
        Assert.Empty(await e.Rank(1, 1, 0, 12));
        Assert.True(e.Live.IsActive);
        e.Run(TimeSpan.FromSeconds(61));
        Assert.Empty(await e.Rank(1, 1, 0, 12));
        Assert.False(e.Live.IsActive);
        Assert.Contains("TOKEN_REFUSED_FIRST_READ", e.Live.Status().State);
        Assert.Equal(2, e.Http.Count(GuestConstants.ReqLoginPath));
        Assert.All(e.Kbe.Logins.SelectMany(k => k.Streams), st => Assert.True(st.Disposed));
        int before = e.Http.Requests.Count;
        await e.Rank(1, 1, 0, 12);
        await e.Get($"/Share/Preview/UserFileWeapon/{B + 10001}");
        Assert.Equal(before, e.Http.Requests.Count);
    }

    [Fact]
    public async Task No_business_id_means_live_off_and_nothing_sent()
    {
        var e = Env();
        File.Delete(e.MetadataFile);
        Assert.Empty(await e.Rank(1, 1, 0, 12));
        Assert.Empty(e.Http.Requests);
        Assert.Contains("NO_BUSINESS_ID", e.Live.Status().State);
        Assert.False(File.Exists(GuestIdentity.PathIn(e.LiveDir)));
    }

    [Fact]
    public async Task An_unreadable_guest_file_is_never_replaced_live_goes_off_and_nothing_is_sent()
    {
        var e = Env();
        Directory.CreateDirectory(e.LiveDir);
        File.WriteAllText(GuestIdentity.PathIn(e.LiveDir), "{ not json");
        Assert.Empty(await e.Rank(1, 1, 0, 12));
        Assert.Empty(e.Http.Requests);
        Assert.Empty(e.Kbe.Logins);
        Assert.Contains("GUEST_FILE_INVALID", e.Live.Status().State);
        Assert.Equal("{ not json", File.ReadAllText(GuestIdentity.PathIn(e.LiveDir)));   // one guest per install, never a second
    }

    // ------------------------------------------------------------------ merge, cursors, page sizes

    [Fact]
    public async Task Own_shares_come_first_then_the_official_board_with_offsets_over_both()
    {
        var e = Env();
        e.AddOwnShares(type: 1, n: 5);
        var p1 = await e.RankPage(1, 1, cursor: 0, count: 12);
        Assert.Equal(12, p1.Files.Count);
        Assert.Equal(12, p1.Next);                                 // checker C4: cursor + returned
        Assert.All(p1.Files.Take(5), f => Assert.False(OfficialIds.IsOfficial(f.Id)));
        Assert.Equal(Enumerable.Range(1, 7).Select(i => B + FakeCatalogue.ShareId(1, i)), p1.Files.Skip(5).Select(f => f.Id));
        var p2 = await e.RankPage(1, 1, cursor: 12, count: 12);
        Assert.Equal(Enumerable.Range(8, 12).Select(i => B + FakeCatalogue.ShareId(1, i)), p2.Files.Select(f => f.Id));
        Assert.Equal(24, p2.Next);
        // pages: own 5 + official 1..7 (one official page of 12), then 8..19 needs the second official page
        Assert.Equal(2, e.Http.Count("/GetShareFileRank"));
        // the end: 5 own + 40 official = 45 -> the 4th page is short (9) and the 5th empty; never a 0 cursor with a full page
        var p4 = await e.RankPage(1, 1, cursor: 36, count: 12);
        Assert.Equal(9, p4.Files.Count);
        Assert.Equal(45, p4.Next);
        Assert.Empty((await e.RankPage(1, 1, cursor: 45, count: 12)).Files);
    }

    [Fact]
    public async Task At_most_ceil_count_over_page_plus_one_official_calls_per_client_request()
    {
        var e = Env();
        await e.Rank(1, 1, 0, 12);
        e.Http.Clear();
        // a far offset (the client never jumps; a restart could): this request may fetch only 2 more official pages
        // (ceil(12 / 12) + 1), which reach item 36, so the page comes back empty instead of hammering the official side
        var far = await e.RankPage(1, 1, cursor: 36, count: 12);
        Assert.Equal(2, e.Http.Count("/GetShareFileRank"));
        Assert.Empty(far.Files);
        var next = await e.RankPage(1, 1, cursor: 36, count: 12);         // the following request continues the list
        Assert.Equal(4, next.Files.Count);
    }

    [Fact]
    public async Task The_list_TTL_never_cuts_a_deeper_page_short_while_the_player_scrolls()
    {
        // F1: the 10-minute TTL ends a list only when the client starts it again (offset 0); a deeper page after the TTL
        // continues the list the player is on, so it comes back full instead of empty (which the client reads as the end)
        var e = Env();
        Assert.Equal(12, (await e.RankPage(1, 1, cursor: 0, count: 12)).Files.Count);
        Assert.Equal(12, (await e.RankPage(1, 1, cursor: 12, count: 12)).Files.Count);
        e.Clock.Advance(TimeSpan.FromMinutes(11));
        e.Run(GuestConstants.ReloginSettle);                              // the jump closed the session (Stalled): settle
        e.Http.Clear();
        var deep = await e.RankPage(1, 1, cursor: 24, count: 12);
        Assert.Equal(12, deep.Files.Count);
        Assert.Equal(Enumerable.Range(25, 12).Select(i => B + FakeCatalogue.ShareId(1, i)), deep.Files.Select(f => f.Id));
        Assert.Equal(1, e.Http.Count("/GetShareFileRank"));                // one more official page, from the same list
        // page 1 again starts a fresh list
        e.Http.Clear();
        Assert.Equal(12, (await e.RankPage(1, 1, cursor: 0, count: 12)).Files.Count);
        Assert.Equal(1, e.Http.Count("/GetShareFileRank"));
        Assert.Equal(12, (await e.RankPage(1, 1, cursor: 12, count: 12)).Files.Count);
        Assert.Equal(2, e.Http.Count("/GetShareFileRank"));
    }

    [Fact]
    public async Task A_page_of_30_asks_the_official_side_for_30_and_count_5_stays_local()
    {
        var e = Env();
        var p = await e.RankPage(1, 1, 0, 30);
        Assert.Equal(30, p.Files.Count);
        var a1 = e.Http.Requests.Single(r => r.Url.EndsWith("/GetShareFileRank", StringComparison.Ordinal));
        Assert.Equal(30, LiveEnv.InnerVarint(a1, 6));
        e.Http.Clear();
        Assert.Empty((await e.RankPage(1, 1, 0, 5)).Files);          // the rookie tip's top five (checker C7): local only
        Assert.Empty(e.Http.Requests);
    }

    [Fact]
    public async Task A_shifting_board_is_deduplicated_and_pages_stay_full()
    {
        var e = Env();
        e.Http.Shifting = true;
        var p1 = await e.RankPage(1, 1, 0, 12);
        var p2 = await e.RankPage(1, 1, 12, 12);
        var ids = p1.Files.Concat(p2.Files).Select(f => f.Id).ToList();
        Assert.Equal(24, ids.Count);
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.True(e.Http.Count("/GetShareFileRank") >= 3);         // the +1 call absorbed the duplicate (checker C3/C4)
    }

    [Fact]
    public async Task Official_only_boards_tags_recommends_and_custom_maps_are_live()
    {
        var e = Env();
        Assert.Equal(12, (await e.RankPage(1, 10, 0, 12)).Files.Count);         // GodWorks (official-only board)
        var tag = await e.Dispatch("GetShareFileBySystemTags", w => { w.VarintField(1, 1); w.VarintField(3, 777); w.VarintField(4, 1); w.VarintField(6, 12); });
        Assert.Equal(12, LiveEnv.Items(tag, 2).Count);
        var rec = await e.Dispatch("GetRecommends", w => { w.VarintField(2, 1); w.VarintField(5, 12); });
        Assert.Equal(12, LiveEnv.Items(rec, 1).Count);
        var maps = await e.Dispatch("GetSystemRecommends", w => { w.VarintField(1, 3); w.VarintField(3, 10); });
        var shadows = LiveEnv.Items(maps, 1);
        Assert.Equal(10, shadows.Count);
        var s0 = CommonCodec.Varints(shadows[0]);
        Assert.Equal(B + FakeCatalogue.ShadowId(1), s0[1]);
        Assert.Equal(B + FakeCatalogue.Creator(1), s0[3]);
        var highlight = await e.Dispatch("GetShadowRank", w => { w.VarintField(1, 1); w.VarintField(3, 10); });
        Assert.Equal(10, LiveEnv.Items(highlight, 1).Count);
    }

    [Fact]
    public async Task Served_items_are_rewritten_ids_mapped_coupon_price_dropped()
    {
        var e = Env();
        var f = (await e.Rank(1, 1, 0, 12))[0];
        var v = CommonCodec.Varints(f);
        Assert.Equal(B + FakeCatalogue.ShareId(1, 1), v[1]);
        var creator = OnlineKit.Field(OnlineKit.Field(f, 2), 9);
        Assert.Equal(B + FakeCatalogue.Creator(1), CommonCodec.Varints(creator)[1]);
        var extra = OnlineKit.Field(f, 28);
        Assert.False(CommonCodec.Varints(extra).ContainsKey(2));          // couponPrice gone, systemTags kept
        Assert.True(extra.Length > 0);
    }

    [Fact]
    public async Task The_creator_page_and_creator_infos_use_official_creators()
    {
        var e = Env();
        await e.Rank(1, 1, 0, 12);
        ulong creator = B + FakeCatalogue.Creator(1);
        var page = await e.Dispatch("SearchShareFile", w => { w.VarintField(1, 1); w.VarintField(4, creator); w.VarintField(6, 12); });
        var items = LiveEnv.Items(page, 2);
        Assert.Equal(10, items.Count);                          // 40 weapons over 4 creators
        Assert.All(items, i => Assert.Equal(creator, CommonCodec.Varints(OnlineKit.Field(OnlineKit.Field(i, 2), 9))[1]));
        var a9 = e.Http.Requests.Last(r => r.Url.EndsWith("/SearchShareFile", StringComparison.Ordinal));
        Assert.Equal(FakeCatalogue.Creator(1), (ulong)LiveEnv.InnerVarint(a9, 4));
        e.Http.Clear();
        var infos = await e.Dispatch("GetUserInfoByIds", w => w.LenField(1, Packed(creator, B + 999_999)));
        var info = Assert.Single(LiveEnv.Items(infos, 1));       // from the item cache: no read needed
        Assert.Equal(creator, CommonCodec.Varints(OnlineKit.Field(info, 9))[1]);
        Assert.Empty(e.Http.Requests);
    }

    [Fact]
    public async Task A_keyword_search_stays_on_the_phone_unless_live_search_is_on()
    {
        var e = Env();
        await e.Rank(1, 1, 0, 12);
        e.Http.Clear();
        var r = await e.Dispatch("SearchShareFile", w => { w.VarintField(1, 1); w.LenField(3, "Synthetic 1-1"u8.ToArray()); w.VarintField(6, 12); });
        Assert.Contains(LiveEnv.Items(r, 2), f => CommonCodec.Varints(f)[1] == B + FakeCatalogue.ShareId(1, 1));   // matched in the item cache
        Assert.Empty(e.Http.Requests);

        var on = Env(s => s.Search = true);
        await on.Rank(1, 1, 0, 12);
        await on.Dispatch("SearchShareFile", w => { w.VarintField(1, 1); w.LenField(3, "Synthetic"u8.ToArray()); w.VarintField(6, 12); });
        Assert.Equal(1, on.Http.Count("/SearchShareFile"));
    }

    [Fact]
    public async Task GetShareFile_reads_remembered_official_ids_also_after_a_restart()
    {
        var e = Env();
        await e.Rank(1, 1, 0, 12);
        var e2 = Env(reuse: e, now: Today + TimeSpan.FromMinutes(2));
        var r = await e2.Dispatch("GetShareFile", w => w.LenField(1, Packed(B + FakeCatalogue.ShareId(1, 3), B + FakeCatalogue.ShareId(1, 39))));
        // 3 was seen (seen.bin) and is read with one A6; 39 was never seen: absent, and never asked for
        var f = Assert.Single(LiveEnv.Items(r, 1));
        Assert.Equal(B + FakeCatalogue.ShareId(1, 3), CommonCodec.Varints(f)[1]);
        var a6 = e2.Http.Requests.Single(q => q.Url.EndsWith("/GetShareFile", StringComparison.Ordinal));
        Assert.DoesNotContain(FakeCatalogue.ShareId(1, 39).ToString(), Encoding.Latin1.GetString(a6.Body!));
    }

    // ------------------------------------------------------------------ S3 GETs and the disk cache

    [Fact]
    public async Task Previews_go_through_the_disk_cache_and_a_changed_md5_refetches()
    {
        var e = Env();
        await e.Rank(1, 1, 0, 12);
        string path = $"/Share/Preview/UserFileWeapon/{B + 10001}";
        var r1 = await e.Get(path);
        Assert.Equal(200, r1!.Status);
        Assert.Equal(e.Http.Preview(10001), r1.Body);
        Assert.Equal(1, e.Http.Count("Share/Preview"));
        var r2 = await e.Get(path);
        Assert.Equal(r1.Body, r2!.Body);
        Assert.Equal(1, e.Http.Count("Share/Preview"));                  // a cache hit: no request
        // the item changes (new previewMd5 in a fresh list) -> the cached object is stale
        e.Http.PreviewVersion = 1;
        e.Clock.Advance(TimeSpan.FromMinutes(11));                        // list TTL
        e.Run(GuestConstants.ReloginSettle);                              // the jump closed the session (Stalled): settle
        await e.Rank(1, 1, 0, 12);
        var r3 = await e.Get(path);
        Assert.Equal(e.Http.Preview(10001), r3!.Body);
        Assert.Equal(2, e.Http.Count("Share/Preview"));
        // the wrong type segment, an unseen id and an icon
        Assert.Equal(404, (await e.Get($"/Share/Preview/UserFileSkin/{B + 10001}"))!.Status);
        Assert.Equal(404, (await e.Get($"/Share/Preview/UserFileWeapon/{B + 10039}"))!.Status);
        Assert.Equal(200, (await e.Get($"/Show/UserFileUserIcon/{B + FakeCatalogue.Creator(1)}"))!.Status);
    }

    [Fact]
    public async Task A_temporary_blob_failure_is_not_negative_cached()
    {
        // F2: only a real absence (403/404) is remembered for two minutes; a 5xx, a transport error or a timeout is
        // retried on the very next request once the network is back
        var e = Env();
        await e.Rank(1, 1, 0, 12);
        string path = $"/Share/Preview/UserFileWeapon/{B + 10003}";
        e.Http.Override = q => q.Verb == "GET" ? new RawHttpResponse(503, []) : null;
        Assert.Equal(404, (await e.Get(path))!.Status);
        e.Http.Override = q => q.Verb == "GET" ? throw new TransportFailure(FailureKind.Timeout, "synthetic: read timed out") : null;
        Assert.Equal(404, (await e.Get(path))!.Status);
        Assert.Equal(2, e.Http.Count("Share/Preview"));
        e.Http.Override = null;
        var ok = await e.Get(path);
        Assert.Equal(200, ok!.Status);
        Assert.Equal(e.Http.Preview(10003), ok.Body);
        Assert.Equal(3, e.Http.Count("Share/Preview"));
        // a copy whose Data GET failed once works on the retry, without waiting for the negative TTL
        ulong id = B + FakeCatalogue.ShareId(1, 8);
        e.Http.Override = q => q.Verb == "GET" ? new RawHttpResponse(502, []) : null;
        var failed = await e.Dispatch("CopyShareFile", w => w.VarintField(1, id));
        Assert.Equal((ulong)UgcApi.CopyTargetInvalid, CommonCodec.Varints(failed)[1]);
        e.Http.Override = null;
        var copied = await e.Dispatch("CopyShareFile", w => w.VarintField(1, id));
        Assert.False(CommonCodec.Varints(copied).ContainsKey(1));
    }

    [Fact]
    public async Task Failures_are_404_with_a_short_negative_cache()
    {
        var e = Env();
        await e.Rank(1, 1, 0, 12);
        e.Http.Override = q => q.Verb == "GET" ? new RawHttpResponse(404, []) : null;
        string path = $"/Share/Preview/UserFileWeapon/{B + 10002}";
        Assert.Equal(404, (await e.Get(path))!.Status);
        Assert.Equal(404, (await e.Get(path))!.Status);
        Assert.Equal(1, e.Http.Count("Share/Preview"));
        e.Clock.Advance(TimeSpan.FromMinutes(3));
        e.Http.Override = null;
        Assert.Equal(200, (await e.Get(path))!.Status);
    }

    [Fact]
    public void The_disk_cache_is_bounded_and_evicts_the_least_recently_used()
    {
        var dir = TestData.TempDir();
        var c = new LiveBlobCache(dir, 16);                               // the minimum: 16 MiB
        var big = new byte[3 << 20];
        for (int i = 0; i < 5; i++) c.Put($"k{i}", "t", big, image: false);   // 15 MiB
        Assert.NotNull(c.Get("k0", "t"));                                 // touched: now the most recent
        c.Put("k5", "t", big, image: false);                              // 18 MiB > 16: one goes
        Assert.True(c.TotalBytes <= c.CapBytes);
        Assert.NotNull(c.Get("k0", "t"));
        Assert.Null(c.Get("k1", "t"));                                    // the oldest untouched entry went
        Assert.Null(c.Get("k5", "other"));                                // a different tag invalidates
        c.Put("img", "t", new byte[(4 << 20) + 1], image: true);          // over the per-image cap: not stored
        Assert.Null(c.Get("img", ""));
        var again = new LiveBlobCache(dir, 16);                           // the index is rebuilt from the folder
        Assert.NotNull(again.Get("k0", "t"));
    }

    // ------------------------------------------------------------------ use = local copy

    [Fact]
    public async Task Using_an_official_weapon_is_a_local_copy_with_only_the_Data_GET()
    {
        var e = Env();
        await e.Rank(1, 1, 0, 12);
        e.Http.Clear();
        ulong id = B + FakeCatalogue.ShareId(1, 4);
        var resp = await e.Dispatch("CopyShareFile", w => w.VarintField(1, id));
        Assert.False(CommonCodec.Varints(resp).ContainsKey(1));         // errorCode SUCCESS
        Assert.Equal(["GET /ugc/Share/Data/UserFileWeapon/10004"], e.Http.Paths);
        var file = OnlineKit.Field(resp, 2);
        var fv = CommonCodec.Varints(file);
        Assert.Equal(1UL, fv[1]);
        var data = FakeCatalogue.DataBytes(10004);
        Assert.Equal(UgcHash.ContentMd5(data), Encoding.UTF8.GetString(OnlineKit.Field(file, 4)));   // md5 of the gunzipped bytes
        var acc = e.K.Acc;
        var made = acc.Online.Ugc.Files.Single(f => f.CopiedFrom == id);
        Assert.Equal(data, e.Blobs.Read(UgcStore.FilePath(acc.AvatarId, 1, made.Index)));
        Assert.Equal(FakeCatalogue.Property(1), made.Property);
        Assert.Equal(1u, acc.Online.Ugc.OfficialDownloads[id]);
        // the served downloads include the local copy; the copy keeps working with live switched off
        var again = (await e.Rank(1, 1, 0, 12)).Single(f => CommonCodec.Varints(f)[1] == id);
        Assert.Equal(105UL, CommonCodec.Varints(again)[15]);
        e.Live.SetPlayerSwitch(false);
        Assert.Equal(data, (await e.Get($"/User//{acc.AvatarId}/UserFileWeapon/{made.Index}"))!.Body);
        Assert.Equal(0, e.Http.Count("/CopyShareFile"));
    }

    [Fact]
    public async Task Copy_rules_per_type_skin_level_model_and_maps()
    {
        var e = Env();
        await e.Rank(2, 1, 0, 6);
        await e.Rank(3, 1, 0, 12);
        await e.Rank(1, 1, 0, 12);
        var skin = await e.Dispatch("CopyShareFile", w => w.VarintField(1, B + FakeCatalogue.ShareId(2, 1)));
        Assert.Equal(1UL, CommonCodec.Varints(OnlineKit.Field(skin, 3))[1]);            // level forced >= 1
        var model = await e.Dispatch("CopyShareFile", w => { w.VarintField(1, B + FakeCatalogue.ShareId(1, 2)); w.VarintField(2, 1); });
        Assert.Equal(4UL, CommonCodec.Varints(OnlineKit.Field(model, 2))[1]);           // COPY_MODEL on a weapon -> WeaponModel
        var map = await e.Dispatch("CopyShareFile", w => w.VarintField(1, B + FakeCatalogue.ShareId(3, 1)));
        Assert.Empty(FieldOrEmpty(map, 3));                                               // maps: empty MapProperty
        var badOption = await e.Dispatch("CopyShareFile", w => { w.VarintField(1, B + FakeCatalogue.ShareId(3, 2)); w.VarintField(2, 1); });
        Assert.Equal((ulong)UgcApi.CopyInvalidType, CommonCodec.Varints(badOption)[1]);
        // a custom-mode map (shadow) and a suit made of official items
        await e.Dispatch("GetSystemRecommends", w => { w.VarintField(1, 3); w.VarintField(3, 10); });
        var shadow = await e.Dispatch("CopyShadowFile", w => w.VarintField(1, B + FakeCatalogue.ShadowId(2)));
        Assert.Equal(3UL, CommonCodec.Varints(OnlineKit.Field(shadow, 2))[1]);
        var suit = await e.Dispatch("BuySuit", w => w.LenField(4, Packed(B + FakeCatalogue.ShareId(1, 5), B + FakeCatalogue.ShareId(1, 6), 12345)));
        Assert.Equal(2, LiveEnv.Items(suit, 2).Count);
        Assert.Equal(0, e.Http.Count("Copy") + e.Http.Count("BuySuit"));
    }

    [Fact]
    public async Task Official_suits_are_served_with_mapped_item_ids_and_raw_ids_still_resolve()
    {
        // polish tier 1, A1 (L3: "BatchDownloadShareFiles -> 0 of 5 snapshot(s)" and a KeyNotFound per raw id)
        var e = Env();
        await e.Rank(1, 1, 0, 12);                                            // weapons 1-12 seen
        var suits = await e.Rank(8, 1, 0, 12);
        Assert.Equal(2, suits.Count);
        var config = OnlineKit.Field(suits[0], 23);
        var items = LiveEnv.Items(config, 1);
        Assert.Equal([B + FakeCatalogue.ShareId(1, 5), B + FakeCatalogue.ShareId(1, 6)], items.Select(i => CommonCodec.Varints(i)[1]));
        Assert.Equal([1ul, 1ul], items.Select(i => CommonCodec.Varints(i)[2]));          // type kept
        Assert.Equal(2ul, CommonCodec.Varints(items[0])[3]);                              // subType kept

        ulong raw5 = FakeCatalogue.ShareId(1, 5), raw6 = FakeCatalogue.ShareId(1, 6);
        // preview with the mapped ids (what a fresh client sends) and with raw ids (a suit cached before the fix):
        // each entry comes back under the id that was sent
        var mapped = await e.Dispatch("BatchDownloadShareFiles", w => w.LenField(1, Packed(B + raw5, B + raw6)));
        Assert.Equal([B + raw5, B + raw6], LiveEnv.Items(mapped, 1).Select(x => CommonCodec.Varints(x)[1]));
        var rawBatch = await e.Dispatch("BatchDownloadShareFiles", w => w.LenField(1, Packed(raw5, raw6)));
        Assert.Equal([raw5, raw6], LiveEnv.Items(rawBatch, 1).Select(x => CommonCodec.Varints(x)[1]));
        // a raw id nobody handed out is not looked up: absent, and nothing is sent for it
        int before = e.Http.Requests.Count;
        Assert.Empty(LiveEnv.Items(await e.Dispatch("BatchDownloadShareFiles", w => w.LenField(1, Packed(FakeCatalogue.ShareId(1, 30)))), 1));
        Assert.Equal(before, e.Http.Requests.Count);

        // use: mapped ids copy, keyed by the sent id; raw ids too; an unknown raw id alone is TARGET_FILE_INVALID
        var use = await e.Dispatch("BuySuit", w => w.LenField(4, Packed(B + raw5, B + raw6)));
        Assert.Equal([B + raw5, B + raw6], LiveEnv.Items(use, 2).Select(x => CommonCodec.Varints(x)[1]));
        var useRaw = await e.Dispatch("BuySuit", w => w.LenField(4, Packed(raw5)));
        Assert.Equal([raw5], LiveEnv.Items(useRaw, 2).Select(x => CommonCodec.Varints(x)[1]));
        Assert.Equal(2u, e.K.Acc.Online.Ugc.OfficialDownloads[B + raw5]);              // bookkeeping under the mapped id
        Assert.Contains(e.K.Acc.Online.Ugc.Files, f => f.CopiedFrom == B + raw5);
        var unknown = await e.Dispatch("BuySuit", w => w.LenField(4, Packed(FakeCatalogue.ShareId(1, 30))));
        Assert.Equal((ulong)UgcApi.BuySuitTargetInvalid, CommonCodec.Varints(unknown)[1]);
        Assert.Equal(0, e.Http.Count("Copy") + e.Http.Count("BuySuit"));
    }

    [Fact]
    public async Task A_suit_opened_directly_previews_and_copies_its_items_without_browsing_them_first()
    {
        // A1 review: the player opens the Suit tab first; the item ids exist only in the suits' field 23 and are
        // evidence through that official answer (no weapon list was browsed)
        var e = Env();
        var suits = await e.Rank(8, 1, 0, 12);
        Assert.Equal(2, suits.Count);
        var mapped = LiveEnv.Items(OnlineKit.Field(suits[0], 23), 1).Select(i => CommonCodec.Varints(i)[1]).ToArray();
        Assert.Equal([B + FakeCatalogue.ShareId(1, 5), B + FakeCatalogue.ShareId(1, 6)], mapped);
        int getShareFile = e.Http.Count("GetShareFile");
        var preview = await e.Dispatch("BatchDownloadShareFiles", w => w.LenField(1, Packed(mapped)));
        Assert.Equal(mapped, LiveEnv.Items(preview, 1).Select(x => CommonCodec.Varints(x)[1]));     // n of n snapshots
        Assert.True(e.Http.Count("GetShareFile") > getShareFile);                                   // fetched by id
        var use = await e.Dispatch("BuySuit", w => w.LenField(4, Packed(mapped)));
        Assert.Equal(mapped, LiveEnv.Items(use, 2).Select(x => CommonCodec.Varints(x)[1]));
        Assert.All(mapped, m => Assert.Contains(e.K.Acc.Online.Ugc.Files, f => f.CopiedFrom == m));
    }

    [Fact]
    public async Task A_suit_naming_one_item_in_both_forms_makes_one_copy_answered_under_each_id()
    {
        // A1 review: raw X (a suit cached before the fix) next to the mapped 2^52+X is ONE item: one fetch, one copy,
        // one download counted; the reply carries that copy under both ids the client sent
        var e = Env();
        await e.Rank(8, 1, 0, 12);
        ulong raw5 = FakeCatalogue.ShareId(1, 5), raw6 = FakeCatalogue.ShareId(1, 6);
        int filesBefore = e.K.Acc.Online.Ugc.Files.Count;
        var use = await e.Dispatch("BuySuit", w => w.LenField(4, Packed(raw5, B + raw5, B + raw6)));
        var entries = LiveEnv.Items(use, 2);
        Assert.Equal([raw5, B + raw5, B + raw6], entries.Select(x => CommonCodec.Varints(x)[1]));
        Assert.Equal(OnlineKit.Field(entries[0], 2), OnlineKit.Field(entries[1], 2));          // the same copy
        Assert.Equal(filesBefore + 2, e.K.Acc.Online.Ugc.Files.Count);
        Assert.Equal(1u, e.K.Acc.Online.Ugc.OfficialDownloads[B + raw5]);
        Assert.Equal(1u, e.K.Acc.Online.Ugc.OfficialDownloads[B + raw6]);
    }

    [Fact]
    public async Task Batch_downloads_and_suits_of_official_items_keep_one_overall_deadline()
    {
        // F3: one request that fetches several official items has ONE deadline (not 25 s per item); items fetched in
        // parallel within the bridge's limit; what has not arrived is left out, and no copy is written after it
        var e = Env(budgets: new LiveBudgets
        {
            FirstSessionWait = TimeSpan.FromSeconds(10), List = TimeSpan.FromSeconds(10), ApiRead = TimeSpan.FromSeconds(5),
            Data = TimeSpan.FromSeconds(3), Copy = TimeSpan.FromSeconds(3),
        });
        await e.Rank(1, 1, 0, 12);
        await e.Rank(1, 1, 12, 12);                                         // items 13-24 known, their Data not fetched yet
        // the happy path: every item arrives (in parallel) and comes back
        var all = Enumerable.Range(1, 12).Select(i => B + FakeCatalogue.ShareId(1, i)).ToArray();
        var batch = await e.Dispatch("BatchDownloadShareFiles", w => w.LenField(1, Packed(all)));
        Assert.Equal(12, LiveEnv.Items(batch, 1).Count);
        // a slow official side: every Data GET hangs until its own 3 s budget; 12 items one after another would take 36 s
        e.Ugc.OfficialBatchBudget = TimeSpan.FromMilliseconds(800);
        e.Http.Hang = true;
        var fresh = Enumerable.Range(13, 12).Select(i => B + FakeCatalogue.ShareId(1, i)).ToArray();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var slow = await e.Dispatch("BatchDownloadShareFiles", w => w.LenField(1, Packed(fresh)));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"batch took {sw.Elapsed}");
        Assert.Empty(LiveEnv.Items(slow, 1));
        sw.Restart();
        int filesBefore = e.K.Acc.Online.Ugc.Files.Count;
        var suit = await e.Dispatch("BuySuit", w => w.LenField(4, Packed(all.Take(6).ToArray())));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"suit took {sw.Elapsed}");
        // items 1-6 have cached Data from the batch above, so they are copied; nothing hung past the deadline
        Assert.Equal(6, LiveEnv.Items(suit, 2).Count);
        Assert.Equal(filesBefore + 6, e.K.Acc.Online.Ugc.Files.Count);
        var none = await e.Dispatch("BuySuit", w => w.LenField(4, Packed(fresh.Take(6).ToArray())));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"second suit took {sw.Elapsed}");
        Assert.Equal((ulong)UgcApi.BuySuitTargetInvalid, CommonCodec.Varints(none)[1]);
        Assert.Equal(filesBefore + 6, e.K.Acc.Online.Ugc.Files.Count);
    }

    [Fact]
    public async Task The_version_history_of_a_seen_official_share_passes_through_and_nothing_else_is_sent()
    {
        var e = Env();
        await e.Rank(1, 1, 0, 12);
        e.Http.Clear();
        ulong seen = B + FakeCatalogue.ShareId(1, 1);
        Task<byte[]> History(ulong id) => e.Dispatch("GetShareFileVersionInfo", w => { w.VarintField(1, id); w.VarintField(4, 10); });
        // a share the gate saw in a list: one A8 read, its answer served unchanged
        var passed = await History(seen);
        var version = Assert.Single(LiveEnv.Items(passed, 2));
        Assert.Equal("synthetic first version", Encoding.UTF8.GetString(OnlineKit.Field(version, 2)));
        Assert.Equal(1, e.Http.Count("/GetShareFileVersionInfo"));
        Assert.Equal(seen - B, (ulong)LiveEnv.InnerVarint(e.Http.Requests.Last(), 1));
        // an official id never seen: nothing is sent, the local (empty) answer
        Assert.Empty(await History(B + 999_999));
        Assert.Equal(1, e.Http.Count("/GetShareFileVersionInfo"));
        // live off: nothing is sent, also for the seen share
        e.Live.SetPlayerSwitch(false);
        int before = e.Http.Requests.Count;
        Assert.Empty(await History(seen));
        Assert.Equal(before, e.Http.Requests.Count);
    }

    [Fact]
    public async Task Cached_official_creators_are_served_while_live_is_off_and_nothing_is_sent()
    {
        // polish ugc-live-09: GetShareFile served cached official shares while live was off, GetUserInfoByIds hid their
        // creators
        var e = Env();
        await e.Rank(1, 1, 0, 12);
        ulong creator = B + FakeCatalogue.Creator(1);
        e.Live.SetPlayerSwitch(false);
        e.Http.Clear();
        var infos = await e.Dispatch("GetUserInfoByIds", w => w.LenField(1, Packed(creator, B + 999_999)));
        var info = Assert.Single(LiveEnv.Items(infos, 1));
        Assert.Equal(creator, CommonCodec.Varints(OnlineKit.Field(info, 9))[1]);
        Assert.Empty(e.Http.Requests);
    }

    [Fact]
    public async Task Data_that_is_not_a_creation_and_an_unknown_item_are_TARGET_FILE_INVALID()
    {
        var e = Env();
        await e.Rank(1, 1, 0, 12);
        e.Http.BadData = true;
        var bad = await e.Dispatch("CopyShareFile", w => w.VarintField(1, B + FakeCatalogue.ShareId(1, 7)));
        Assert.Equal((ulong)UgcApi.CopyTargetInvalid, CommonCodec.Varints(bad)[1]);
        var unknown = await e.Dispatch("CopyShareFile", w => w.VarintField(1, B + 999_999));
        Assert.Equal((ulong)UgcApi.CopyTargetInvalid, CommonCodec.Varints(unknown)[1]);
        Assert.DoesNotContain(e.K.Acc.Online.Ugc.Files, f => f.CopiedFrom != 0);
    }

    // ------------------------------------------------------------------ writes stay local

    [Fact]
    public async Task Rate_follow_view_recommend_and_report_on_official_items_are_local_and_overlaid()
    {
        var e = Env();
        await e.Rank(1, 1, 0, 12);
        e.Http.Clear();
        ulong share = B + FakeCatalogue.ShareId(1, 1), creator = B + FakeCatalogue.Creator(1);
        Assert.True(CommonCodec.Varints(await e.Dispatch("RateShareFile", w => { w.VarintField(1, share); w.VarintField(2, 5); })).ContainsKey(1));
        Assert.True(CommonCodec.Varints(await e.Dispatch("ViewShareFile", w => w.LenField(1, Packed(share)))).ContainsKey(1));
        Assert.False(CommonCodec.Varints(await e.Dispatch("AddUserFollow", w => { w.VarintField(1, 2); w.VarintField(2, creator); })).ContainsKey(1));
        Assert.False(CommonCodec.Varints(await e.Dispatch("AddUserFollow", w => { w.VarintField(1, 1); w.VarintField(2, share); })).ContainsKey(1));
        Assert.Equal(1UL, CommonCodec.Varints(await e.Dispatch("AddRecommend", w => w.VarintField(1, share)))[2]);
        await e.Dispatch("Complaint", w => w.VarintField(1, share));
        Assert.Empty(e.Http.Requests);                                                   // nothing left the phone
        var served = (await e.Rank(1, 1, 0, 12)).Single(f => CommonCodec.Varints(f)[1] == share);
        var v = CommonCodec.Varints(served);
        Assert.Equal(11UL, v[16]);                                                       // reviews + the local rating
        Assert.Equal(45UL, v[17]);
        Assert.Equal(3UL, v[29]);                                                        // recommends + 1
        Assert.Equal(1UL, CommonCodec.Varints(OnlineKit.Field(served, 2))[7]);           // the author follow
        var follows = await e.Dispatch("GetUserFollow", w => { });
        Assert.Equal(2, LiveEnv.Items(follows, 2).Count);
    }

    [Fact]
    public async Task Every_client_method_sends_only_allowed_reads_and_never_a_client_value()
    {
        var e = Env();
        await e.Rank(1, 1, 0, 12);
        await e.Dispatch("GetSystemRecommends", w => { w.VarintField(1, 3); w.VarintField(3, 10); });
        string[] markers = ["client-token-SYNTH", "device-SYNTH-0001", "Model-SYNTH-X", "nick-SYNTH"];
        foreach (var name in e.Fe.Registered.Where(n => n.StartsWith("ugc/", StringComparison.Ordinal)).Order())
        {
            string method = name[4..];
            foreach (var body in SyntheticBodies(markers))
            {
                var r = await e.Fe.DispatchAsync(new ApiCall("ugc", method, markers[0], method + "Request", body));
                Assert.Equal(ApiErrorCode.Success, r.Code);
            }
        }
        // only the router, the guest login and the reads A1-A9, G1-G3 ever reached the official side
        string[] allowed = ["/router/ServerCheck", "/api/account/ReqLogin", .. Enum.GetNames<ApiMethod>().Select(m => "/api/ugc/" + m)];
        foreach (var q in e.Http.Requests)
        {
            var path = new Uri(q.Url).AbsolutePath;
            Assert.True(q.Verb == "GET" ? path.StartsWith("/ugc/Share/", StringComparison.Ordinal) || path.StartsWith("/ugc/Shadow/", StringComparison.Ordinal)
                || path.StartsWith("/ugc/Show/UserFileUserIcon/", StringComparison.Ordinal) : allowed.Contains(path), path);
            foreach (var w in WorkshopNames.Writes) Assert.False(path.EndsWith("/" + w, StringComparison.Ordinal), path);
            string bytes = q.Url + string.Concat(q.Headers.Select(h => h.Key + h.Value)) + (q.Body == null ? "" : Encoding.Latin1.GetString(q.Body));
            foreach (var m in markers) Assert.DoesNotContain(m, bytes);
        }
        Assert.Equal(1, e.Http.Count(GuestConstants.ReqLoginPath));
        Assert.All(e.Kbe.AllIds, id => Assert.Contains(id, KbeGate.AllowedIds));
        foreach (var k in e.Kbe.Logins)
            foreach (var (_, _, frame) in k.Received)
                foreach (var m in markers) Assert.DoesNotContain(m, Encoding.Latin1.GetString(frame));
    }

    /// <summary>Request bodies with the marker strings in every string field and official-range ids in the id fields.</summary>
    private static IEnumerable<byte[]> SyntheticBodies(string[] markers)
    {
        yield return [];
        yield return FakeCatalogue.Msg(w =>
        {
            w.VarintField(1, B + FakeCatalogue.ShareId(1, 1)); w.VarintField(2, 1); w.LenField(3, Encoding.UTF8.GetBytes(markers[1]));
            w.VarintField(4, B + FakeCatalogue.Creator(1)); w.VarintField(5, 0); w.VarintField(6, 12);
            w.LenField(7, Encoding.UTF8.GetBytes(markers[2])); w.LenField(8, Encoding.UTF8.GetBytes(markers[3]));
        });
        yield return FakeCatalogue.Msg(w =>
        {
            w.VarintField(1, 1); w.VarintField(2, 1); w.VarintField(3, 0); w.VarintField(4, 0); w.VarintField(5, 0); w.VarintField(6, 12);
        });
        yield return FakeCatalogue.Msg(w => { w.LenField(1, Packed(B + FakeCatalogue.ShareId(1, 2), B + FakeCatalogue.Creator(2))); w.LenField(4, Packed(B + FakeCatalogue.ShareId(1, 3))); });
    }

    // ------------------------------------------------------------------ switches, breaker, end of life

    [Fact]
    public async Task The_kill_switch_settings_and_status_toggle_stop_all_traffic_with_byte_identical_local_answers()
    {
        foreach (var setup in new Action<LiveEnv>[]
                 {
                     x => { File.WriteAllText(Path.Combine(x.Files, LiveState.MarkerName), "off"); x.Clock.Advance(LiveState.MarkerCache + TimeSpan.FromSeconds(1)); },
                     x => x.Settings.Enabled = false,
                     x => x.Live.SetPlayerSwitch(false),
                 })
        {
            var e = Env();
            e.AddOwnShares(1, 3);
            setup(e);
            Assert.False(e.Live.IsActive);
            Assert.Equal(await e.RankRaw(1, 1, 0, 12, withGallery: false), await e.RankRaw(1, 1, 0, 12));
            Assert.Empty(e.Http.Requests);
        }
        var t = Env();
        t.Live.SetPlayerSwitch(false);
        Assert.True(File.Exists(Path.Combine(t.Files, LiveState.MarkerName)));
        t.Live.SetPlayerSwitch(true);
        Assert.True(t.Live.IsActive);
    }

    [Fact]
    public async Task Three_failures_pause_live_and_a_429_pauses_it_too()
    {
        var e = Env();
        await e.Rank(1, 1, 0, 12);
        e.Http.Override = q => q.Url.Contains("/api/ugc/", StringComparison.Ordinal) ? new RawHttpResponse(503, []) : null;
        for (int i = 0; i < 3; i++) await e.Rank(2, 1, 0, 12);
        Assert.False(e.Live.IsActive);
        Assert.Contains("paused", e.Live.Status().State);
        int before = e.Http.Requests.Count;
        await e.Rank(2, 1, 0, 12);
        Assert.Equal(before, e.Http.Requests.Count);
        e.Clock.Advance(TimeSpan.FromMinutes(11));
        e.Http.Override = q => q.Url.Contains("/api/ugc/", StringComparison.Ordinal) ? new RawHttpResponse(429, []) : null;
        Assert.True(e.Live.IsActive);
        await e.Rank(2, 1, 0, 12);
        Assert.False(e.Live.IsActive);
        e.Clock.Advance(TimeSpan.FromMinutes(6));
        Assert.True(e.Live.IsActive);
    }

    [Fact]
    public async Task A_slow_official_side_is_answered_local_only_within_the_budget()
    {
        var e = Env(budgets: new LiveBudgets { FirstSessionWait = TimeSpan.FromMilliseconds(300), List = TimeSpan.FromMilliseconds(400), ApiRead = TimeSpan.FromMilliseconds(300), Router = TimeSpan.FromMilliseconds(300), Preview = TimeSpan.FromMilliseconds(300) });
        e.AddOwnShares(1, 2);
        e.Http.Hang = true;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var files = await e.Rank(1, 1, 0, 12);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"took {sw.Elapsed}");
        Assert.Equal(2, files.Count);                                      // only the own shares
    }

    [Fact]
    public async Task After_the_shutdown_the_first_unreachable_failure_ends_live_for_good()
    {
        var e = Env(now: new DateTimeOffset(2027, 1, 20, 9, 0, 0, TimeSpan.Zero));
        e.Http.Override = _ => throw new TransportFailure(FailureKind.Connect, "synthetic: no route");
        await e.Rank(1, 1, 0, 12);
        Assert.True(File.Exists(Path.Combine(e.LiveDir, LiveState.EndedFile)));
        Assert.False(e.Live.IsActive);
        var e2 = Env(reuse: e, now: new DateTimeOffset(2027, 1, 21, 9, 0, 0, TimeSpan.Zero));
        await e2.Rank(1, 1, 0, 12);
        Assert.Empty(e2.Http.Requests);

        var late = Env(now: new DateTimeOffset(2027, 2, 1, 0, 0, 1, TimeSpan.Zero));
        await late.Rank(1, 1, 0, 12);
        Assert.Empty(late.Http.Requests);
        Assert.Contains("1 February 2027", late.Live.Status().State);
    }

    [Fact]
    public async Task Without_a_gallery_or_with_live_off_the_answers_are_exactly_the_local_ones()
    {
        var e = Env();
        e.AddOwnShares(1, 13);
        e.Settings.Enabled = false;
        foreach (int cursor in new[] { 0, 12, 13 })
            Assert.Equal(await e.RankRaw(1, 1, cursor, 12, withGallery: false), await e.RankRaw(1, 1, cursor, 12));
        Assert.Empty(e.Http.Requests);
    }

    [Fact]
    public async Task A_local_board_of_exactly_twelve_ends_with_an_empty_page_not_a_repeat()
    {
        var e = Env(s => s.Enabled = false);
        e.AddOwnShares(1, 12);
        var p1 = await e.RankPage(1, 1, 0, 12);
        Assert.Equal(12, p1.Files.Count);
        Assert.Equal(12, p1.Next);                                         // never 0 with a full page (checker C4)
        var p2 = await e.RankPage(1, 1, 12, 12);
        Assert.Empty(p2.Files);
    }

    [Fact]
    public async Task Logs_never_show_the_guest_id_the_tokens_or_the_account_name()
    {
        var lines = new List<string>();
        var old = Log.Sink;
        Log.Sink = (_, tag, msg) => { lock (lines) lines.Add(tag + " " + msg); };
        try
        {
            var e = Env();
            await e.Rank(1, 1, 0, 12);
            await e.Get($"/Share/Preview/UserFileWeapon/{B + 10001}");
            var status = string.Join("\n", e.Live.Status().Lines) + e.Live.Status().State;
            var guest = GuestIdentity.Load(e.LiveDir)!;
            string all;
            lock (lines) all = string.Join("\n", lines) + status;
            Assert.Contains("guest login OK", all);
            Assert.Contains("token: present", all);
            foreach (var secret in new[] { FakeKbePool.TokenOf(1), SyntheticGuest.AccountToken, SyntheticGuest.KbeAccountName, SyntheticGuest.BusinessId, guest.Id })
                Assert.DoesNotContain(secret, all);
        }
        finally { Log.Sink = old; }
    }

    [Fact]
    public void Official_and_local_id_ranges_never_meet()
    {
        ulong maxLocal = UgcRules.ShadowId(45_000_000_000UL, 99_999);
        Assert.True(maxLocal < B);
        Assert.Equal(0UL, OfficialIds.ToLocal(B));            // an official id at or above 2^52 is not listed
        Assert.Equal(B + 1, OfficialIds.ToLocal(1));
        Assert.True(OfficialIds.ToLocal(B - 1) < 1UL << 53);
        Assert.Equal(7UL, OfficialIds.ToOfficial(B + 7));
        Assert.Equal(0UL, OfficialIds.ToOfficial(123));
    }

    [Fact]
    public async Task GameServer_wires_the_gallery_shows_its_state_and_the_status_page_switches_it_off()
    {
        var e = Env();
        var settings = new Cnr.Core.ServerSettings { DataDir = Path.Combine(e.Files, "cnr-data") };
        IOfficialGallery? built = null;
        await using var server = new Cnr.Services.GameServer(settings, new OnlineKit.Clock(OnlineKit.T0), ctx =>
        {
            Assert.Equal(settings.DataDir, ctx.Settings.DataDir);
            return built = e.Live;
        });
        Assert.Same(built, server.OfficialGallery);
        Assert.Empty(e.Http.Requests);                                        // building it sent nothing
        var page = Encoding.UTF8.GetString((await server.Handle(Req("GET", "/cnr/status"))).Body);
        Assert.Contains("Official workshop (live, read-only)", page);
        Assert.Contains("guest: not created yet", page);
        Assert.DoesNotContain("Check the HTTPS bridge", page);                // no bridge in the desktop host
        await server.Handle(Req("POST", "/cnr/live-workshop/off"));
        Assert.True(File.Exists(Path.Combine(e.Files, LiveState.MarkerName)));
        Assert.False(e.Live.IsActive);
        await server.Handle(Req("POST", "/cnr/live-workshop/on"));
        Assert.True(e.Live.IsActive);
        Assert.Equal("bridge-echo", Encoding.UTF8.GetString((await server.Handle(Req("GET", "/cnr/bridge-echo"))).Body));
        Assert.Empty(e.Http.Requests);

        // without a factory (the desktop host) there is no gallery and the page says so
        await using var plain = new Cnr.Services.GameServer(new Cnr.Core.ServerSettings { DataDir = TestData.TempDir() }, new OnlineKit.Clock(OnlineKit.T0));
        Assert.Null(plain.OfficialGallery);
        Assert.Contains("Not available in this build", Encoding.UTF8.GetString((await plain.Handle(Req("GET", "/cnr/status"))).Body));
    }

    private static HttpRequest Req(string method, string path) => new() { Method = method, Path = path, Headers = new() };

    private static byte[] FieldOrEmpty(byte[] msg, int field) =>
        FieldChunks.Split(msg).Items.Where(c => c.Field == field).Select(c => FieldChunks.Payload(c.Raw)).LastOrDefault() ?? [];

    private static byte[] Packed(params ulong[] ids) => FakeCatalogue.Msg(w => { foreach (var id in ids) w.Varint(id); });
}

/// <summary>One phone: an account, the local /api + GET routes, and the live gallery over the fakes.</summary>
internal sealed class LiveEnv : IDisposable
{
    public readonly OnlineKit K = new();
    public readonly FakeCatalogue Http;
    public readonly FakeKbePool Kbe = new();
    public readonly FakeTime Clock;
    /// <summary>The workshop-presence signal on the virtual clock (unknown until a test reports a game state).</summary>
    public readonly WorkshopPresence Presence;
    public readonly LiveWorkshopSettings Settings;
    public readonly FrontendService Fe = new();
    public readonly UgcStore Blobs;
    public readonly LiveWorkshop Live;
    public readonly UgcApi Ugc;
    public readonly UgcGetRouter GetRouter;
    public readonly string Files, LiveDir, MetadataFile;
    private readonly OnlineServices _online;

    public LiveEnv(DateTimeOffset now, Action<LiveWorkshopSettings>? settings, LiveBudgets? budgets, LiveEnv? reuse)
    {
        Clock = new FakeTime(now);
        Presence = new WorkshopPresence(Clock.Monotonic);
        Http = new FakeCatalogue();
        Settings = new LiveWorkshopSettings();
        settings?.Invoke(Settings);
        Files = reuse?.Files ?? Path.Combine(K.Dir, "files");
        var (dir, markers) = LiveOptions.Layout(Path.Combine(Files, "cnr-data"));
        LiveDir = dir;
        MetadataFile = Path.Combine(Files, "il2cpp", "Metadata", "global-metadata.dat");
        if (reuse == null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(MetadataFile)!);
            File.WriteAllText(MetadataFile, "synthetic metadata xyz " + SyntheticGuest.BusinessId + " end");
        }
        Live = new LiveWorkshop(new LiveOptions
        {
            Dir = dir,
            MarkerPaths = [markers[0]],
            Settings = Settings,
            Now = Clock.Clock,
            Random = new CountingRandom(),
            BusinessIdCandidates = () => [MetadataFile],
            Delay = Clock.Delay,
            Monotonic = Clock.Monotonic,
            KeepAliveDelay = Clock.Sleep,
            Presence = Presence,
            Budgets = budgets ?? new LiveBudgets
            {
                FirstSessionWait = TimeSpan.FromSeconds(10), List = TimeSpan.FromSeconds(10), ApiRead = TimeSpan.FromSeconds(5),
            },
        }, (gate, limiter) => new GatedTransport(gate, Http, limiter), Kbe);
        Kbe.Configure = k => k.Mono = Clock.Monotonic;
        Clock.AfterAdvance = Settle;
        Blobs = new UgcStore(K.Dir);
        _online = OnlineServices.Create(K.Config, K.Settings);
        Ugc = UgcApi.Register(Fe, K.Store, _online, Blobs, Live);
        GetRouter = new UgcGetRouter(K.Store, Blobs, Live);
        K.Edit(a => { for (uint t = 1; t <= 12; t++) a.UgcLimits[t] = 20; });
    }

    public void Dispose()
    {
        Clock.AfterAdvance = null;
        Assert.True(Live.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(10)), "the live workshop did not close");
    }

    /// <summary>Wait (real time, bounded) until the held session's pump has processed everything the virtual clock and
    /// the fake server gave it: parked with its timer pending and the stream quiet, or ended.</summary>
    public void Settle()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            var pump = Live.Session.Guest.Pump;
            if (pump == null || pump.Completion.IsCompleted) return;
            var st = Kbe.HeldStream;
            if (st != null && pump.IsSettled(processed => st.Pending == 0 && st.Delivered == processed)) return;
            if (sw.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("the keep-alive pump did not settle");
            Thread.Sleep(1);
        }
    }

    /// <summary>Move the virtual clock in steps (the pump wakes at every step; a single big jump would read as a stall).</summary>
    public void Run(TimeSpan total, TimeSpan? step = null) => Clock.Run(total, step);

    public void AddOwnShares(uint type, int n) => K.Edit(a =>
    {
        for (int i = 0; i < n; i++)
        {
            ulong id = UgcRules.ShareId(a.AvatarId, a.Online.Ugc.NextShareId++);
            a.Online.Ugc.Shares.Add(new UgcShare { ShareId = id, Type = type, Name = $"own {i}", CreateTime = (ulong)(1000 + i), UpdateTime = (ulong)(1000 + i) });
        }
    });

    public async Task<byte[]> Dispatch(string method, Action<ProtoWriter> body)
    {
        var w = new ProtoWriter();
        body(w);
        var r = await Fe.DispatchAsync(new ApiCall("ugc", method, "", method + "Request", w.ToArray()));
        Assert.Equal(ApiErrorCode.Success, r.Code);
        return r.Response;
    }

    public async Task<byte[]> RankRaw(uint type, int rank, int cursor, int count, bool withGallery = true)
    {
        var w = new ProtoWriter();
        w.VarintField(1, type); w.VarintField(2, (ulong)rank); w.OptInt32(5, cursor); w.OptInt32(6, count);
        var call = new ApiCall("ugc", "GetShareFileRank", "", "GetShareFileRankRequest", w.ToArray());
        if (withGallery) return (await Fe.DispatchAsync(call)).Response;
        var fe = new FrontendService();
        UgcApi.Register(fe, K.Store, _online, Blobs);
        return (await fe.DispatchAsync(call)).Response;
    }

    public async Task<List<byte[]>> Rank(uint type, int rank, int cursor, int count) => Items(await RankRaw(type, rank, cursor, count), 2);

    public async Task<(List<(ulong Id, byte[] Raw)> Files, int Next)> RankPage(uint type, int rank, int cursor, int count)
    {
        var raw = await RankRaw(type, rank, cursor, count);
        var files = Items(raw, 2).Select(f => (CommonCodec.Varints(f)[1], f)).ToList();
        int next = (int)CommonCodec.Varints(raw).GetValueOrDefault(1);
        return (files, next);
    }

    public Task<HttpResponse?> Get(string path) => GetRouter.TryHandleAsync(new HttpRequest { Method = "GET", Path = path, Headers = new() });

    public static List<byte[]> Items(byte[] msg, int field) =>
        FieldChunks.Split(msg).Items.Where(c => c.Field == field).Select(c => FieldChunks.Payload(c.Raw)).ToList();

    /// <summary>APIRequest.token of a gated /api request.</summary>
    public static string TokenOf(OutboundRequest q) =>
        CommonCodec.ReadFields(q.Body!).Where(f => f.Field == 1 && f.Wire == 2).Select(f => Encoding.ASCII.GetString(f.Bytes)).Single();

    /// <summary>A varint of the inner request message of a gated /api request.</summary>
    public static long InnerVarint(OutboundRequest q, int field)
    {
        var any = CommonCodec.ReadFields(q.Body!).Last(f => f.Field == 2).Bytes;
        var inner = CommonCodec.ReadFields(any).Where(f => f.Field == 2).Select(f => f.Bytes).LastOrDefault() ?? [];
        return (long)CommonCodec.Varints(inner).GetValueOrDefault(field);
    }
}
