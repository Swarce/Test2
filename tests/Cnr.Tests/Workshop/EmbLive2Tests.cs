using System.Reflection;
using System.Runtime.InteropServices;
using Cnr.Core;
using Cnr.Official;
using Cnr.Official.Guest;
using Cnr.Official.Kbe;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Ugc;
using Cnr.Tests.Workshop.Fakes;
using Cnr.WorkshopLive;

namespace Cnr.Tests.Workshop;

/// <summary>
/// The embLIVE2 device findings (all synthetic data, fakes below the gates, a virtual monotonic clock; no live call):
/// (C) every ShareFileData the server sends carries what the stock client dereferences without a null check
/// (id, extraData, creator.details; a weapon's WeaponProperty.extraData); (A) the held game session follows the
/// workshop-presence signal and every workshop request; (B) KBE code 8 / 10 after a close is "previous session still
/// held" (settle window, bounded backoff, no breaker failure) and lists are served stale instead of empty meanwhile.
/// Expected; to be confirmed on a device.
/// </summary>
public sealed class EmbLive2Tests : IDisposable
{
    private static readonly DateTimeOffset Today = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private const ulong B = OfficialIds.Base;
    private readonly List<LiveEnv> _envs = new();
    private readonly List<string> _lines = new();
    private readonly Action<LogLevel, string, string>? _oldSink;
    private int _list;

    public EmbLive2Tests()
    {
        _oldSink = Log.Sink;
        Log.Sink = (_, tag, msg) => { lock (_lines) _lines.Add(tag + " " + msg); };
    }

    public void Dispose()
    {
        foreach (var e in _envs) e.Dispose();
        Log.Sink = _oldSink;
    }

    private LiveEnv Env(bool mixed = false)
    {
        var e = new LiveEnv(Today, null, null, null);
        for (int t = 1; t <= 12; t++) e.Http.SharesPerType[t] = 40;
        e.Http.MixedExtra = mixed;
        _envs.Add(e);
        return e;
    }

    private string Logs { get { lock (_lines) return string.Join("\n", _lines); } }
    private int LogCount(string part) { lock (_lines) return _lines.Count(l => l.Contains(part, StringComparison.Ordinal)); }

    private static GuestSession G(LiveEnv e) => e.Live.Session.Guest;

    /// <summary>A list request on a list not asked before (one tokened official read).</summary>
    private async Task<int> Browse(LiveEnv e)
    {
        int n = _list++;
        return (await e.Rank((uint)(1 + n % 12), 1 + n / 12 % 3, 0, 12)).Count;
    }

    private static void WaitClosed(LiveEnv e, HeldCloseReason reason)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (G(e).State != GuestSessionState.Closed || G(e).Pump != null)
        {
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), "the session did not close");
            Thread.Sleep(1);
        }
        Assert.Equal(reason, G(e).LastCloseReason);
    }

    private static int Logins(LiveEnv e) => e.Http.Count(GuestConstants.ReqLoginPath);

    // ================================================================== (C) what the client dereferences

    private static byte[]? LastLen(byte[] msg, int field)
    {
        byte[]? v = null;
        foreach (var f in CommonCodec.ReadFields(msg)) if (f.Field == field && f.Wire == 2) v = f.Bytes;
        return v;
    }

    /// <summary>The four unchecked reads of live_nre §2: id (1), extraData (28, never with a couponPrice), creator (2)
    /// with details (9).</summary>
    internal static void AssertClientSafe(byte[] share)
    {
        var fields = CommonCodec.ReadFields(share);
        Assert.Contains(fields, f => f.Field == 1 && f.Wire == 0 && f.Varint != 0);
        var extra = LastLen(share, 28);
        Assert.NotNull(extra);                                              // present (possibly empty): never null in the client
        Assert.DoesNotContain(CommonCodec.ReadFields(extra!), f => f.Field == 2);   // no couponPrice: no coupon dialog
        var creator = LastLen(share, 2);
        Assert.NotNull(creator);
        Assert.NotNull(LastLen(creator!, 9));
        if (CommonCodec.Varints(share).GetValueOrDefault(6) == UgcRules.Weapon)
            Assert.NotNull(LastLen(LastLen(share, 22) ?? [], 16));         // WeaponProperty.extraData (ShowDetailPanel)
    }

    private static byte[] Official(Action<ProtoWriter>? extra)
    {
        var creator = FakeCatalogue.Msg(w => w.LenField(9, FakeCatalogue.Msg(a => { a.OptVarint(1, 7001); a.OptString(2, "Synthetic"); })));
        return FakeCatalogue.Msg(w =>
        {
            w.OptVarint(1, 12345);
            w.LenField(2, creator);
            w.OptString(5, "Synthetic item");
            w.OptVarint(6, 2);
            extra?.Invoke(w);
        });
    }

    [Fact]
    public void Official_rewrite_always_writes_extraData_and_never_a_coupon_price()
    {
        foreach (var (name, extra) in new (string, Action<ProtoWriter>?)[]
                 {
                     ("couponPrice only", w => w.LenField(28, FakeCatalogue.Msg(e => e.OptVarint(2, 300)))),
                     ("empty", w => w.LenField(28, [])),
                     ("absent", null),
                 })
        {
            var served = OfficialRewrite.Share(Official(extra), null);
            Assert.NotNull(served);
            var e28 = LastLen(served!, 28);
            Assert.True(e28 is { Length: 0 }, name);
            AssertClientSafe(served!);
            // the bytes on the wire: E2 01 00
            Assert.Contains("E20100", Convert.ToHexString(served!), StringComparison.Ordinal);
        }
        var tagged = OfficialRewrite.Share(Official(w => w.LenField(28, FakeCatalogue.Msg(e => { e.PackedUInt32(1, [3, 7]); e.OptVarint(2, 9); }))), null);
        Assert.Equal(FakeCatalogue.Msg(e => e.PackedUInt32(1, [3, 7])), LastLen(tagged!, 28));
        Assert.Single(CommonCodec.ReadFields(tagged!), f => f.Field == 28);
    }

    [Fact]
    public void Own_shares_carry_extraData_with_their_tags_and_no_coupon_price()
    {
        var k = new OnlineKit();
        var acc = k.Acc;
        var plain = new UgcShare { ShareId = 1, Type = UgcRules.Skin, Name = "own", CouponPrice = 50 };
        var e0 = LastLen(UgcCodec.ShareFileData(acc, plain), 28);
        Assert.True(e0 is { Length: 0 });
        var tagged = new UgcShare { ShareId = 2, Type = UgcRules.Map, SystemTags = [4], CouponPrice = 50 };
        Assert.Equal(new byte[] { 0x0A, 0x01, 0x04 }, LastLen(UgcCodec.ShareFileData(acc, tagged), 28));
        AssertClientSafe(UgcCodec.ShareFileData(acc, plain));
        AssertClientSafe(UgcCodec.ShareFileData(acc, tagged));
    }

    [Fact]
    public void A_weapon_share_is_served_with_WeaponProperty_extraData_and_the_stored_property_stays_as_saved()
    {
        var k = new OnlineKit();
        var without = FakeCatalogue.Msg(w => { w.OptVarint(1, 3); w.OptVarint(2, 7); });
        var s = new UgcShare { ShareId = 3, Type = UgcRules.Weapon, Property = without };
        var served = UgcCodec.ShareFileData(k.Acc, s);
        var p = LastLen(served, 22)!;
        Assert.Equal(new byte[0], LastLen(p, 16));
        Assert.Equal(3UL, CommonCodec.Varints(p)[1]);
        Assert.Equal(without, s.Property);
        // a property that has it is unchanged; no property at all gets one; bytes that do not parse are left alone
        var with = FakeCatalogue.Msg(w => { w.OptVarint(1, 3); w.LenField(16, FakeCatalogue.Msg(x => x.OptVarint(2, 5))); });
        Assert.Equal(with, UgcCodec.WeaponPropertyForServe(with));
        Assert.Equal(new byte[] { 0x82, 0x01, 0x00 }, UgcCodec.WeaponPropertyForServe([]));
        Assert.Equal(new byte[] { 0xFF }, UgcCodec.WeaponPropertyForServe([0xFF]));
        // a skin is not touched
        var skin = new UgcShare { ShareId = 4, Type = UgcRules.Skin, Property = without };
        Assert.Equal(without, LastLen(UgcCodec.ShareFileData(k.Acc, skin), 22));
    }

    [Fact]
    public async Task Every_served_share_of_every_list_is_client_safe_official_and_own_alike()
    {
        var e = Env(mixed: true);
        // own shares through the real share path: a weapon file whose property has no extraData, untagged and tagged
        var add = await e.Dispatch("AddUserFile", w =>
        {
            w.VarintField(1, UgcRules.Weapon);
            w.LenField(2, FakeCatalogue.Gzip(FakeCatalogue.Msg(x => x.OptString(1, "synthetic weapon"))));
            w.LenField(3, FakeCatalogue.Msg(x => { x.OptVarint(1, 3); x.OptVarint(4, 2); }));
        });
        uint index = (uint)CommonCodec.Varints(LastLen(add, 2)!)[2];
        await e.Dispatch("AddOrUpdateShareFile", w => { w.VarintField(1, UgcRules.Weapon); w.VarintField(2, index); w.OptString(3, "own weapon"); w.VarintField(12, 40); });
        e.AddOwnShares(UgcRules.Weapon, 2);
        e.K.Edit(a => a.Online.Ugc.Shares[^1].SystemTags = [5]);
        Assert.Null(LastLen(e.K.Acc.Online.Ugc.Shares[0].Property, 16));      // stored as the client saved it

        var all = new List<byte[]>();
        for (int c = 0; c < 36; c += 12) all.AddRange(await e.Rank(UgcRules.Weapon, 1, c, 12));
        all.AddRange(await e.Rank(2, 6, 0, 12));
        all.AddRange(LiveEnv.Items(await e.Dispatch("GetRecommends", w => { w.VarintField(2, 1); w.VarintField(5, 12); }), 1));
        all.AddRange(LiveEnv.Items(await e.Dispatch("GetShareFileBySystemTags", w => { w.VarintField(1, 2); w.VarintField(3, 5); w.VarintField(4, 1); w.VarintField(6, 12); }), 2));
        all.AddRange(LiveEnv.Items(await e.Dispatch("SearchShareFile", w => { w.VarintField(1, 1); w.VarintField(4, B + FakeCatalogue.Creator(1)); w.VarintField(6, 12); }), 2));
        all.AddRange(LiveEnv.Items(await e.Dispatch("SearchShareFile", w => { w.VarintField(1, 1); w.OptString(3, "own"); w.VarintField(6, 12); }), 2));
        var ids = new List<ulong> { B + FakeCatalogue.ShareId(1, 1), B + FakeCatalogue.ShareId(1, 2), B + FakeCatalogue.ShareId(1, 3), B + FakeCatalogue.ShareId(1, 4) };
        ids.AddRange(e.K.Acc.Online.Ugc.Shares.Select(s => s.ShareId));
        var byId = LiveEnv.Items(await e.Dispatch("GetShareFile", w => w.LenField(1, FakeCatalogue.Msg(p => { foreach (var id in ids) p.Varint(id); }))), 1);
        Assert.Equal(ids.Count, byId.Count);
        all.AddRange(byId);
        // the local gallery without the live workshop (the own-share code path alone)
        all.AddRange(LiveEnv.Items(await e.RankRaw(UgcRules.Weapon, 1, 0, 12, withGallery: false), 2));

        Assert.True(all.Count > 80, $"{all.Count} shares");
        Assert.Contains(all, s => !OfficialIds.IsOfficial(CommonCodec.Varints(s)[1]));
        Assert.Contains(all, s => OfficialIds.IsOfficial(CommonCodec.Varints(s)[1]));
        Assert.All(all, AssertClientSafe);
        // every extraData kind of the synthetic catalogue came through: tagged, coupon only, absent, empty
        Assert.Contains(all, s => LastLen(s, 28) is { Length: > 0 });
        Assert.Contains(all, s => LastLen(s, 28) is { Length: 0 });
    }

    // ================================================================== (A) workshop presence and every request

    [Fact]
    public void Presence_classifies_the_game_states()
    {
        var t = new FakeTime(Today);
        var p = new WorkshopPresence(t.Monotonic);
        Assert.False(p.Snapshot().Known);
        foreach (int s in new[] { 9, 10, 11, 12, 13, 14, 15, 16, 19, 20, 26 }) Assert.True(WorkshopPresence.IsWorkshopState(s), $"{s}");
        foreach (int s in new[] { 0, 1, 2, 3, 4, 5, 8, 17, 18, 21, 25, 27 }) Assert.False(WorkshopPresence.IsWorkshopState(s), $"{s}");
        p.Set(2);
        Assert.False(p.Snapshot().InWorkshop);
        p.Set(18);                                                          // the shooting range from the lobby
        Assert.False(p.Snapshot().InWorkshop);
        p.Set(9);
        var entered = p.Snapshot().Since;
        t.Advance(TimeSpan.FromSeconds(5));
        p.Set(4); p.Set(18); p.Set(4); p.Set(9);                            // the workshop's weapon test
        Assert.True(p.Snapshot().InWorkshop);
        Assert.Equal(entered, p.Snapshot().Since);
        p.Set(4); p.Set(2);
        Assert.False(p.Snapshot().InWorkshop);
        Assert.Equal(t.Mono, p.Snapshot().Since);
        Assert.Equal(9, p.Reports);
    }

    [Fact]
    public async Task In_the_workshop_scene_the_session_stays_open_and_leaving_starts_the_two_minutes()
    {
        var e = Env();
        e.Presence.Set(9);
        Assert.Equal(12, await Browse(e));
        e.Run(TimeSpan.FromMinutes(10));                                    // no request at all, still in the workshop
        Assert.Equal(GuestSessionState.Open, G(e).State);
        Assert.Contains("in the workshop for", string.Join("\n", e.Live.Status().Lines));
        e.Presence.Set(4); e.Run(TimeSpan.FromSeconds(3)); e.Presence.Set(18); e.Run(TimeSpan.FromMinutes(3)); e.Presence.Set(9);
        Assert.Equal(GuestSessionState.Open, G(e).State);                   // the weapon test inherits "in the workshop"
        e.Presence.Set(2);                                                  // GS_Home
        e.Run(TimeSpan.FromSeconds(115));
        Assert.Equal(GuestSessionState.Open, G(e).State);
        e.Presence.Set(18);                                                 // the shooting range from the lobby: not the workshop
        e.Run(TimeSpan.FromSeconds(10));
        WaitClosed(e, HeldCloseReason.Idle);
        Assert.Contains("left the workshop 1", Logs);
        Assert.Equal(1, Logins(e));
        var k = Assert.Single(e.Kbe.Logins);
        Assert.All(k.Received.Skip(4), x => Assert.Equal(KbeGate.BaseappTick, x.Id));
    }

    [Fact]
    public void Presence_counts_a_paused_app_as_outside_and_restores_the_scene_on_resume()
    {
        var t = new FakeTime(Today);
        var p = new WorkshopPresence(t.Monotonic);
        p.Set(9);
        t.Advance(TimeSpan.FromSeconds(5));
        p.Set(WorkshopPresence.PausedState);
        var paused = p.Snapshot();
        Assert.False(paused.InWorkshop);
        Assert.True(paused.Paused);
        Assert.Equal(t.Mono, paused.Since);
        Assert.Equal(9, paused.State);
        t.Advance(TimeSpan.FromSeconds(30));
        p.Set(WorkshopPresence.ResumedState);
        var back = p.Snapshot();
        Assert.True(back.InWorkshop);
        Assert.False(back.Paused);
        Assert.Equal(t.Mono, back.Since);
        p.Set(2);                                                           // in the lobby, then paused and resumed
        var left = p.Snapshot().Since;
        t.Advance(TimeSpan.FromSeconds(5));
        p.Set(WorkshopPresence.PausedState);
        Assert.Equal(left, p.Snapshot().Since);
        p.Set(WorkshopPresence.ResumedState);
        Assert.False(p.Snapshot().InWorkshop);
        Assert.Equal(left, p.Snapshot().Since);
    }

    [Fact]
    public async Task Backgrounding_the_app_in_the_workshop_closes_after_two_minutes_and_a_resume_keeps_it_open()
    {
        // review R1: pausing changes no game state; libcnrboot passes OnApplicationPause as -1 / -2
        var e = Env();
        e.Presence.Set(9);
        Assert.Equal(12, await Browse(e));
        e.Presence.Set(WorkshopPresence.PausedState);
        e.Run(TimeSpan.FromSeconds(60));
        e.Presence.Set(WorkshopPresence.ResumedState);                       // back in the workshop within a minute
        e.Run(TimeSpan.FromMinutes(10));
        Assert.Equal(GuestSessionState.Open, G(e).State);
        Assert.Contains("in the workshop for", string.Join("\n", e.Live.Status().Lines));
        e.Presence.Set(WorkshopPresence.PausedState);                        // background again, for longer
        e.Run(TimeSpan.FromSeconds(110));
        Assert.Equal(GuestSessionState.Open, G(e).State);
        Assert.Contains("the app is in the background", string.Join("\n", e.Live.Status().Lines));
        e.Run(TimeSpan.FromSeconds(15));
        WaitClosed(e, HeldCloseReason.Idle);
        Assert.Contains("the app is in the background (12", Logs);
        Assert.Equal(1, Logins(e));
    }

    [Fact]
    public async Task An_idle_player_in_the_workshop_scene_is_closed_after_the_scene_cap()
    {
        var e = Env();
        e.Presence.Set(9);
        Assert.Equal(12, await Browse(e));
        e.Run(GuestConstants.WorkshopSceneIdleCap - TimeSpan.FromSeconds(10));
        Assert.Equal(GuestSessionState.Open, G(e).State);
        e.Run(TimeSpan.FromSeconds(20));
        WaitClosed(e, HeldCloseReason.Idle);
        Assert.Contains("in the workshop scene but no workshop request for 30 min", Logs);
    }

    [Fact]
    public async Task Local_workshop_requests_move_the_idle_clock_and_send_nothing()
    {
        var e = Env();
        Assert.Equal(12, await Browse(e));
        int http = e.Http.Requests.Count, frames = e.Kbe.Logins[0].Received.Count(x => x.Id != KbeGate.BaseappTick);
        e.Run(TimeSpan.FromSeconds(100));
        await e.Dispatch("ModUserFile", w => { w.VarintField(1, 1); w.VarintField(2, 99); });   // own file (unknown: isSuccess false)
        e.Run(TimeSpan.FromSeconds(100));
        Assert.Equal(GuestSessionState.Open, G(e).State);                   // 200 s after the last list request
        Assert.NotNull(await e.Get($"/User//{e.K.Acc.AvatarId}/UserFileWeapon/1"));               // an own-file GET (404 is fine)
        e.Run(TimeSpan.FromSeconds(100));
        Assert.Equal(GuestSessionState.Open, G(e).State);
        Assert.Equal(http, e.Http.Requests.Count);                          // nothing left the phone for them
        Assert.Equal(frames, e.Kbe.Logins[0].Received.Count(x => x.Id != KbeGate.BaseappTick));
        e.Run(TimeSpan.FromSeconds(25));
        WaitClosed(e, HeldCloseReason.Idle);
    }

    [Fact]
    public void Local_requests_never_open_a_session()
    {
        var e = Env();
        e.Live.NoteUse();
        e.Run(TimeSpan.FromMinutes(5));
        Assert.Empty(e.Http.Requests);
        Assert.Empty(e.Kbe.Logins);
        Assert.Equal(GuestSessionState.Closed, G(e).State);
    }

    // ================================================================== (B) code 8 / 10, settle, stale lists

    /// <summary>The fake game-session server answers onLoginBaseappFailed(code) to every login while <paramref name="busy"/>.</summary>
    private static void BusyWhile(LiveEnv e, Func<bool> busy, ushort code = 8)
    {
        e.Kbe.Configure = k =>
        {
            k.Mono = e.Clock.Monotonic;
            if (busy()) k.BaseappBurst = [FakeKbe.Fixed(KbeFrames.OnLoginBaseappFailed, FakeKbe.U16Body(code))];
        };
    }

    [Fact]
    public async Task Code_8_after_an_idle_close_is_a_still_held_session_with_a_bounded_backoff_and_no_breaker_failure()
    {
        var e = Env();
        TimeSpan? closed = null;
        var release = TimeSpan.FromMinutes(12);                              // the fake keeps the old session for 12 min
        BusyWhile(e, () => closed is { } c && e.Clock.Mono - c < release);
        var first = await e.Rank(3, 3, 0, 12);
        Assert.Equal(12, first.Count);
        e.Run(TimeSpan.FromSeconds(125));
        WaitClosed(e, HeldCloseReason.Idle);
        closed = G(e).LastHeldClose!.Value.At;

        // 27 s after the close: the cached page without a login; a new list is local-only (settle window)
        e.Run(TimeSpan.FromSeconds(27) - (e.Clock.Mono - closed.Value));
        Assert.Equal(first.Select(Convert.ToBase64String), (await e.Rank(3, 3, 0, 12)).Select(Convert.ToBase64String));
        Assert.Equal(0, await Browse(e));
        Assert.Equal(1, Logins(e));
        Assert.Contains("SETTLE: the official server is still releasing the previous game session", Logs);
        Assert.Contains("next allowed SETTLE", string.Join("\n", e.Live.Status().Lines));

        // after the settle window: one login, answered code 8 -> still held, not a failure
        e.Run(TimeSpan.FromSeconds(34));
        Assert.Equal(0, await Browse(e));
        Assert.Equal(2, Logins(e));
        Assert.Contains("re-login 61.0 s after the previous game session closed (Idle) -> KBE_SESSION_STILL_HELD code 8 (SERVER_ERR_BUSY)", Logs);
        // review R3: the 60 s backoff comes on top of the 60 s spacing of the answered login: 120 s after it
        Assert.Contains("still holds the previous game session; next login not before 120 s", Logs);
        Assert.Equal(0, e.Live.State.Failures);
        Assert.True(e.Live.IsActive);
        Assert.Contains("\"previous session still held\" answers in this episode: 1", string.Join("\n", e.Live.Status().Lines));
        Assert.Equal(first.Count, (await e.Rank(3, 3, 0, 12)).Count);       // cached pages keep being served

        // backoff 60 / 90 / 120 s on top of the 60 s spacing, then 10 min; never from a timer
        var waits = new[] { 60, 90, 120 };
        for (int i = 0; i < 3; i++)
        {
            e.Run(TimeSpan.FromSeconds(60 + waits[i] - 1));
            Assert.Equal(0, await Browse(e));
            Assert.Equal(2 + i, Logins(e));                                  // denied one second before the backoff ends
            Assert.Contains("STILL_HELD: the official server still holds the previous game session", Logs);
            e.Run(TimeSpan.FromSeconds(1));
            Assert.Equal(0, await Browse(e));
            Assert.Equal(3 + i, Logins(e));
        }
        Assert.Contains("SESSION_STILL_HELD_REPEAT", Logs);
        Assert.Equal(0, e.Live.State.Failures);
        e.Run(TimeSpan.FromMinutes(9));
        Assert.Equal(0, await Browse(e));
        Assert.Equal(5, Logins(e));
        Assert.Contains("SESSION_STILL_HELD_REPEAT: the official server answered", Logs);
        e.Run(TimeSpan.FromMinutes(20));                                     // time alone never logs in
        Assert.Equal(5, Logins(e));
        // the server has released it by now: the next request logs in and the episode is over
        Assert.Equal(12, await Browse(e));
        Assert.Equal(6, Logins(e));
        Assert.Equal(GuestSessionState.Open, G(e).State);
        Assert.Equal(0, e.Live.Session.Guest.Generation - 6);
        Assert.DoesNotContain("answers in this episode", string.Join("\n", e.Live.Status().Lines));
        Assert.Null(e.Live.State.ProcessOff);
        var stamps = GuestIdentity.Load(e.LiveDir)!.LoginUtc;
        for (int i = 1; i < stamps.Count; i++) Assert.True(stamps[i] - stamps[i - 1] >= GuestConstants.MinLoginSpacing);
    }

    [Fact]
    public async Task Code_10_is_still_held_too()
    {
        var e = Env();
        bool busy = false;
        BusyWhile(e, () => busy, code: 10);
        Assert.Equal(12, await Browse(e));
        e.Run(TimeSpan.FromSeconds(125));
        WaitClosed(e, HeldCloseReason.Idle);
        busy = true;
        e.Run(TimeSpan.FromSeconds(60));
        Assert.Equal(0, await Browse(e));
        Assert.Contains("KBE_SESSION_STILL_HELD code 10 (SERVER_ERR_ACCOUNT_IS_ONLINE)", Logs);
        Assert.Equal(0, e.Live.State.Failures);
    }

    [Fact]
    public async Task Another_baseapp_failure_code_is_still_a_failure()
    {
        var e = Env();
        BusyWhile(e, () => true, code: 3);
        Assert.Equal(0, await Browse(e));
        Assert.Contains("KBE_BASEAPP_FAILED code 3 (SERVER_ERR_ILLEGAL_LOGIN)", Logs);
        Assert.Equal(1, e.Live.State.Failures);
    }

    [Fact]
    public async Task An_expired_list_is_served_stale_while_no_login_is_possible_and_dropped_after_the_stale_max()
    {
        var e = Env();
        bool busy = false;
        BusyWhile(e, () => busy);
        var first = await e.Rank(4, 2, 0, 12);
        Assert.Equal(12, first.Count);
        Assert.Equal(12, (await e.Rank(4, 2, 12, 12)).Count);
        e.Run(TimeSpan.FromMinutes(11));                                     // idle close at 2 min; the list is past its TTL
        busy = true;
        var stale = await e.Rank(4, 2, 0, 12);                               // refresh needs a login: code 8 -> stale page
        Assert.Equal(first.Select(Convert.ToBase64String), stale.Select(Convert.ToBase64String));
        Assert.Equal(2, Logins(e));
        Assert.Contains("cached item(s) from 11 min ago are served", Logs);
        e.Run(TimeSpan.FromSeconds(10));
        Assert.Equal(12, (await e.Rank(4, 2, 0, 12)).Count);                 // STILL_HELD: no login, stale again
        Assert.Equal(2, Logins(e));
        Assert.Equal(12, (await e.Rank(4, 2, 12, 12)).Count);                // its deeper cached page too
        // past the stale cap the list is dropped: local-only
        e.Run(LiveList.StaleMax);
        Assert.Empty(await e.Rank(4, 2, 0, 12));
        Assert.Empty(await e.Rank(4, 2, 12, 12));
        Assert.True(Logins(e) >= 3);
    }

    [Fact]
    public async Task A_refresh_that_fails_keeps_the_old_page_and_a_good_refresh_replaces_it()
    {
        var e = Env();
        e.Presence.Set(9);                                                   // in the workshop: the session stays open
        var first = await e.Rank(5, 3, 0, 12);
        e.Run(TimeSpan.FromMinutes(11));
        Assert.Equal(GuestSessionState.Open, G(e).State);
        e.Http.Override = q => q.Url.EndsWith("/GetShareFileRank", StringComparison.Ordinal) ? new RawHttpResponse(500, []) : null;
        var kept = await e.Rank(5, 3, 0, 12);
        Assert.Equal(first.Select(Convert.ToBase64String), kept.Select(Convert.ToBase64String));
        e.Http.Override = null;
        e.Http.PreviewVersion = 1;                                           // the official items changed meanwhile
        var fresh = await e.Rank(5, 3, 0, 12);
        Assert.Equal(12, fresh.Count);
        Assert.NotEqual(first.Select(Convert.ToBase64String), fresh.Select(Convert.ToBase64String));
        Assert.Equal(1, Logins(e));
    }

    [Fact]
    public async Task A_denied_login_is_logged_once_per_reason_not_once_per_second()
    {
        var e = Env();
        Assert.Equal(12, await Browse(e));
        e.Run(TimeSpan.FromSeconds(125));
        WaitClosed(e, HeldCloseReason.Idle);
        int before = LogCount("a guest login is needed but not permitted now");
        for (int i = 0; i < 13; i++) { await Browse(e); e.Run(TimeSpan.FromSeconds(2)); }
        Assert.InRange(LogCount("a guest login is needed but not permitted now") - before, 1, 2);
    }

    [Fact]
    public async Task A_token_refusal_close_keeps_its_one_login_and_resend_without_a_settle_window()
    {
        var e = Env();
        for (int i = 0; i < 2; i++) { Assert.Equal(12, await Browse(e)); e.Run(TimeSpan.FromSeconds(35)); }
        e.Http.Accepted = ["tok-live-2"];
        Assert.Equal(12, await Browse(e));                                    // DIED_WHILE_OPEN -> one login -> resent
        Assert.Equal(2, Logins(e));
        Assert.Null(G(e).SettleUntil());
    }

    // ================================================================== the native export

    [Fact]
    public void The_cnr_game_state_export_exists_and_the_loader_feeds_it()
    {
        var m = typeof(Cnr.Embedded.NativeEntry).GetMethod("GameState", BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(m);
        var a = m!.GetCustomAttribute<UnmanagedCallersOnlyAttribute>();
        Assert.Equal("cnr_game_state", a?.EntryPoint);
        Assert.Equal(typeof(void), m.ReturnType);
        Assert.Equal([typeof(int)], m.GetParameters().Select(p => p.ParameterType).ToArray());
        string? root = null;
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "Cnr.slnx"))) { root = d.FullName; break; }
        Assert.NotNull(root);
        var boot = File.ReadAllText(Path.Combine(root!, "hosts", "embedded", "native", "boot.c"));
        // the trace table moved to trace_targets.h (polish tier 1); both hooks are functional (installed without cnr_diag)
        var table = File.ReadAllText(Path.Combine(root!, "hosts", "embedded", "native", "trace_targets.h"));
        Assert.Contains("dlsym(h, \"cnr_game_state\")", boot);
        Assert.Contains("{ \"GameStateManager::ChangeGameStateTo\",          0x3EA9AF4ULL, 0xF81C0FFEu, TF_FUNC, gs_h_state }", table);
        // review R1: the stock pause callback (stp x30, x21, [sp, #-0x20]!) feeds the pseudo-states -1 / -2
        Assert.Contains("{ \"clientapp::OnApplicationPause\",                0x3022E78ULL, 0xA9BE57FEu, TF_FUNC, gs_h_pause }", table);
        Assert.Contains("if (fn) fn((a1 & 0xFFu) ? -1 : -2);", boot);
        Assert.Equal(-1, WorkshopPresence.PausedState);
        Assert.Equal(-2, WorkshopPresence.ResumedState);
    }
}
