using Cnr.Core;
using Cnr.Core.Http;
using Cnr.Official;
using Cnr.Official.Guest;
using Cnr.Official.Kbe;
using Cnr.Tests.Workshop.Fakes;
using Cnr.Services.Online.Ugc;
using Cnr.WorkshopLive;

namespace Cnr.Tests.Workshop;

/// <summary>
/// Design §K / §K checker (user decision D6) end to end through the live gallery: the guest's game session is held open
/// while the workshop is in use (keep-alive only), closed 2 minutes after the last workshop request, reopened only by a
/// fresh login when a tokened read needs it; the token lifecycle and the three refusal classes; the login caps; the
/// switches. Fakes below the gates only (<see cref="FakeCatalogue"/>, <see cref="FakeKbePool"/>), a virtual monotonic
/// clock for the pump, recorded-SHAPE synthetic frames; nothing leaves the test.
/// </summary>
public sealed class KeepAliveSessionTests : IDisposable
{
    private static readonly DateTimeOffset Today = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private const ulong B = OfficialIds.Base;
    private readonly List<LiveEnv> _envs = new();
    private readonly List<string> _lines = new();
    private readonly Action<LogLevel, string, string>? _oldSink;
    private int _list;

    public KeepAliveSessionTests()
    {
        _oldSink = Log.Sink;
        Log.Sink = (_, tag, msg) => { lock (_lines) _lines.Add(tag + " " + msg); };
    }

    public void Dispose()
    {
        foreach (var e in _envs) e.Dispose();
        Log.Sink = _oldSink;
    }

    private LiveEnv Env(DateTimeOffset? now = null, LiveEnv? reuse = null)
    {
        var e = New(now ?? Today, reuse);
        _envs.Add(e);
        return e;
    }

    /// <summary>A phone whose synthetic official boards hold 40 items of every type (each browse fills a page).</summary>
    private static LiveEnv New(DateTimeOffset now, LiveEnv? reuse = null)
    {
        var e = new LiveEnv(now, null, null, reuse);
        for (int t = 1; t <= 12; t++) e.Http.SharesPerType[t] = 40;
        return e;
    }

    private string Logs { get { lock (_lines) return string.Join("\n", _lines); } }

    /// <summary>A list request on a list not asked before (so it needs one tokened official read).</summary>
    private async Task<int> Browse(LiveEnv e)
    {
        int n = _list++;
        return (await e.Rank((uint)(1 + n % 12), 1 + n / 12 % 3, 0, 12)).Count;
    }

    private static GuestSession G(LiveEnv e) => e.Live.Session.Guest;

    private static string LastToken(LiveEnv e) => LiveEnv.TokenOf(e.Http.Requests.Last(q => q.Url.Contains("/api/ugc/", StringComparison.Ordinal)));

    private static void Closed(LiveEnv e, HeldCloseReason reason)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (G(e).State != GuestSessionState.Closed || G(e).Pump != null)
        {
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), "the session did not close");
            Thread.Sleep(1);
        }
        Assert.Equal(reason, G(e).LastCloseReason);
    }

    // ------------------------------------------------------------------ held while browsing

    [Fact]
    public async Task Ten_minutes_of_browsing_use_one_login_and_the_game_session_sends_only_ticks()
    {
        var e = Env();
        for (int i = 0; i < 40; i++)
        {
            Assert.Equal(12, await Browse(e));
            e.Run(TimeSpan.FromSeconds(15));
        }
        Assert.Equal(1, e.Http.Count(GuestConstants.ReqLoginPath));
        var k = Assert.Single(e.Kbe.Logins);
        Assert.Equal(GuestSessionState.Open, G(e).State);
        Assert.True(k.TickTimes.Count >= 36, $"{k.TickTimes.Count} ticks");
        for (int i = 1; i < k.TickTimes.Count; i++) Assert.Equal(GuestConstants.KbeKeepAliveInterval, k.TickTimes[i] - k.TickTimes[i - 1]);
        Assert.All(k.Received.Skip(4), x => Assert.Equal(KbeGate.BaseappTick, x.Id));
        Assert.Empty(k.Unexpected);
        Assert.All(e.Http.Requests.Where(q => q.Url.Contains("/api/ugc/", StringComparison.Ordinal)), q => Assert.Equal("tok-live-1", LiveEnv.TokenOf(q)));
        var status = string.Join("\n", e.Live.Status().Lines);
        Assert.Contains("game session: open 10 min", status);
        Assert.Contains("guest logins: this run 1 of 8, last 24 h 1 of 16", status);
        Assert.Contains("game session held open for the workshop: only the stock keep-alive", Logs);
        Assert.Contains("game session: tick 1 sent", Logs);
        Assert.DoesNotContain("token refused", Logs);
    }

    [Fact]
    public async Task After_two_minutes_idle_the_session_closes_and_only_a_tokened_read_logs_in_again()
    {
        var e = Env();
        Assert.Equal(12, await Browse(e));
        e.Run(TimeSpan.FromSeconds(119));
        Assert.Equal(GuestSessionState.Open, G(e).State);
        e.Run(TimeSpan.FromSeconds(2));
        Closed(e, HeldCloseReason.Idle);
        Assert.Null(e.Live.Session.Token);                                   // our close: the token is dropped
        Assert.True(e.Kbe.HeldStream!.Disposed);
        Assert.Contains("game session closed: Idle after", Logs);
        Assert.Contains("token dropped (good reads 1", Logs);
        Assert.Contains("game session: closed", string.Join("\n", e.Live.Status().Lines));
        // an S3 GET (cache miss) after the idle close does not log in; neither does time passing
        Assert.NotNull(await e.Get($"/Share/Preview/UserFileWeapon/{B + 10007}"));
        e.Run(TimeSpan.FromHours(1), TimeSpan.FromMinutes(1));
        Assert.Equal(1, e.Http.Count(GuestConstants.ReqLoginPath));
        // the next list request: a fresh login (new generation, new token)
        Assert.Equal(12, await Browse(e));
        Assert.Equal(2, e.Http.Count(GuestConstants.ReqLoginPath));
        Assert.Equal(2, e.Kbe.Logins.Count);
        Assert.Equal("tok-live-2", LastToken(e));
        Assert.Equal(2, G(e).Generation);
    }

    [Fact]
    public async Task A_transport_failure_after_an_idle_close_makes_an_S3_GET_check_the_router_but_never_log_in()
    {
        var e = Env();
        Assert.Equal(12, await Browse(e));
        e.Run(TimeSpan.FromSeconds(125));
        Closed(e, HeldCloseReason.Idle);
        e.Http.Override = q => q.Verb == "GET" ? throw new TransportFailure(FailureKind.Connect, "synthetic: no route") : null;
        await e.Get($"/Share/Preview/UserFileWeapon/{B + 10008}");
        e.Http.Override = null;
        int routers = e.Http.Count(Endpoints.RouterPath);
        Assert.NotNull(await e.Get($"/Share/Preview/UserFileWeapon/{B + 10009}"));
        Assert.Equal(routers + 1, e.Http.Count(Endpoints.RouterPath));       // the router is checked again ...
        Assert.Equal(1, e.Http.Count(GuestConstants.ReqLoginPath));          // ... but nobody logs in
    }

    [Fact]
    public async Task After_a_network_failure_the_status_page_shows_a_stale_router_with_its_last_good_time()
    {
        // polish ugc-live-01: the failure used to set the router time to MinValue, and the page read "OK at 0001-..."
        var e = Env();
        Assert.Equal(12, await Browse(e));
        string Router() => Assert.Single(e.Live.Status().Lines, l => l.StartsWith("router: ", StringComparison.Ordinal));
        string ok = Router();
        Assert.StartsWith("router: OK at 2026-", ok);
        e.Http.Override = q => q.Verb == "GET" ? throw new TransportFailure(FailureKind.Connect, "synthetic: no route") : null;
        await e.Get($"/Share/Preview/UserFileWeapon/{B + 10008}");
        e.Http.Override = null;
        string stale = Router();
        Assert.DoesNotContain("0001", stale);
        Assert.Equal("router: stale since a network failure (last OK at " + ok["router: OK at ".Length..] + ")", stale);
        Assert.True(e.Live.Session.RouterStale);
        // the next read checks the router again and the page reads OK once more
        int routers = e.Http.Count(Endpoints.RouterPath);
        Assert.NotNull(await e.Get($"/Share/Preview/UserFileWeapon/{B + 10009}"));
        Assert.Equal(routers + 1, e.Http.Count(Endpoints.RouterPath));
        Assert.False(e.Live.Session.RouterStale);
        Assert.StartsWith("router: OK at 2026-", Router());
    }

    [Fact]
    public async Task A_wall_clock_jump_neither_closes_the_session_nor_stops_the_ticks()
    {
        var e = Env();
        Assert.Equal(12, await Browse(e));
        e.Clock.JumpWall(TimeSpan.FromHours(2));
        e.Run(TimeSpan.FromSeconds(40));
        Assert.Equal(GuestSessionState.Open, G(e).State);
        Assert.Equal(2, e.Kbe.Logins[0].TickTimes.Count);
        e.Clock.JumpWall(-TimeSpan.FromHours(3));
        e.Run(TimeSpan.FromSeconds(40));
        Assert.Equal(GuestSessionState.Open, G(e).State);
        Assert.Equal(5, e.Kbe.Logins[0].TickTimes.Count);
    }

    [Fact]
    public async Task A_frozen_app_closes_as_Stalled_drops_the_token_and_does_not_count_as_a_server_drop()
    {
        var e = Env();
        Assert.Equal(12, await Browse(e));
        e.Clock.Advance(TimeSpan.FromMinutes(3));
        Closed(e, HeldCloseReason.Stalled);
        Assert.Null(e.Live.Session.Token);
        Assert.Null(G(e).DroppedRepeat);
        // review R2: the socket was silent for 3 minutes, longer than the settle window: the official server has had
        // that time to release the session, so the next request logs in at once (no 60 s of local-only answers)
        Assert.Equal(12, await Browse(e));
        Assert.Equal(2, e.Http.Count(GuestConstants.ReqLoginPath));
        Assert.DoesNotContain("SETTLE:", Logs);
    }

    [Fact]
    public async Task A_short_stall_keeps_the_settle_window_from_the_close()
    {
        var e = Env();
        Assert.Equal(12, await Browse(e));
        e.Clock.Advance(TimeSpan.FromSeconds(30));                            // silent for about 30 s: the server may still hold it
        Closed(e, HeldCloseReason.Stalled);
        // embLIVE2 F4: no login while the official server releases the previous session; then one login
        Assert.Equal(0, await Browse(e));
        Assert.Contains("SETTLE: the official server is still releasing the previous game session", Logs);
        Assert.Equal(1, e.Http.Count(GuestConstants.ReqLoginPath));
        e.Run(GuestConstants.ReloginSettle);
        Assert.Equal(12, await Browse(e));
        Assert.Equal(2, e.Http.Count(GuestConstants.ReqLoginPath));
    }

    [Fact]
    public async Task A_refused_orphaned_token_inside_the_settle_window_logs_the_settle_wait_not_the_spacing()
    {
        // review R5: a server-ended close starts the settle window; the orphaned token is refused inside it, so the
        // re-login is denied by SETTLE although the 60 s spacing is long over: the local-only line says so
        var e = Env();
        Assert.Equal(12, await Browse(e));
        e.Run(TimeSpan.FromSeconds(70));
        e.Kbe.HeldStream!.Push(FakeKbe.Fixed(517, FakeKbe.U16Body(1)));
        e.Settle();
        Closed(e, HeldCloseReason.Kicked);
        e.Http.Accepted = ["tok-live-2"];                                   // the orphaned token is refused from now on
        e.Run(TimeSpan.FromSeconds(10));
        Assert.Equal(0, await Browse(e));
        Assert.Contains("class EXPIRED", Logs);
        Assert.Equal(1, e.Http.Count(GuestConstants.ReqLoginPath));
        Assert.Matches(@"answered local-only \(next login allowed in (4\d|50) s; SETTLE\)", Logs);
        Assert.DoesNotContain("answered local-only (next login allowed in 0 s", Logs);
    }

    // ------------------------------------------------------------------ server-ended closes and the orphaned token (checker C4)

    [Fact]
    public async Task After_a_kick_the_token_is_used_until_it_is_refused_then_one_login_and_one_resend()
    {
        var e = Env();
        Assert.Equal(12, await Browse(e));
        e.Kbe.HeldStream!.Push(FakeKbe.Fixed(517, FakeKbe.U16Body(1)));
        e.Settle();
        Closed(e, HeldCloseReason.Kicked);
        Assert.NotNull(e.Live.Session.Token);                                // server-ended: kept
        Assert.Contains("token kept until it is refused", Logs);
        // H2 shape: the orphaned token still works -> no login
        Assert.Equal(12, await Browse(e));
        Assert.Equal(1, e.Http.Count(GuestConstants.ReqLoginPath));
        Assert.Equal("tok-live-1", LastToken(e));
        Assert.Contains("token used after the game session ended (Kicked", Logs);
        Assert.Contains("): OK", Logs);
        Assert.Contains("its token is still used until it is refused", string.Join("\n", e.Live.Status().Lines));
        // H1 shape: it is refused -> class EXPIRED, exactly one login and one resend
        e.Http.Accepted = ["tok-live-2"];
        e.Run(TimeSpan.FromSeconds(61));
        Assert.Equal(12, await Browse(e));
        Assert.Equal(2, e.Http.Count(GuestConstants.ReqLoginPath));
        Assert.Equal("tok-live-2", LastToken(e));
        Assert.Contains("class EXPIRED", Logs);
        Assert.Contains("refused; token refused (HTTP 401)", Logs);
        Assert.True(e.Live.IsActive);
        Assert.DoesNotContain("refused on its first read", Logs, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_server_that_drops_every_session_costs_at_most_one_login_a_minute_and_never_switches_live_off()
    {
        // checker C1/C2: the fake ends each session 70 s after it opened and revokes its token
        var e = Env();
        int dropped = 0;
        for (int round = 0; round < 20; round++)
        {
            await Browse(e);
            if (G(e).State == GuestSessionState.Open)
            {
                e.Run(TimeSpan.FromSeconds(70));
                e.Kbe.HeldStream!.CloseFromServer();
                e.Settle();
                Closed(e, HeldCloseReason.EOF);
                dropped++;
                e.Http.Accepted = [$"tok-live-{dropped + 1}"];
            }
            else e.Run(TimeSpan.FromSeconds(70));
        }
        Assert.Equal(GuestConstants.LoginsPerProcess, e.Http.Count(GuestConstants.ReqLoginPath));
        Assert.Null(e.Live.State.ProcessOff);
        Assert.True(e.Live.IsActive);
        Assert.NotNull(G(e).DroppedRepeat);
        Assert.Contains("SESSION_DROPPED_REPEAT", Logs);
        Assert.Contains("LOGIN_CAP: all 8 logins of this run are used", Logs);
        var stamps = GuestIdentity.Load(e.LiveDir)!.LoginUtc;
        for (int i = 1; i < stamps.Count; i++) Assert.True(stamps[i] - stamps[i - 1] >= GuestConstants.MinLoginSpacing);
    }

    // ------------------------------------------------------------------ refusals while connected (design §K.4.3)

    [Fact]
    public async Task A_token_that_dies_while_its_session_is_open_gets_one_login_and_twice_in_ten_minutes_switches_off()
    {
        var e = Env();
        for (int i = 0; i < 3; i++) { Assert.Equal(12, await Browse(e)); e.Run(TimeSpan.FromSeconds(25)); }
        e.Http.Accepted = ["tok-live-2"];
        Assert.Equal(12, await Browse(e));                                   // 401 -> class (c) -> one login -> resent
        Assert.Contains("class DIED_WHILE_OPEN", Logs);
        Assert.Contains("good reads 3", Logs);
        Assert.Contains("game session open", Logs);
        Assert.Equal(2, e.Http.Count(GuestConstants.ReqLoginPath));
        Assert.Equal("tok-live-2", LastToken(e));
        Assert.True(e.Live.IsActive);
        Assert.Contains("game session closed: TokenDied", Logs);
        // a second (c) within 10 minutes -> off
        e.Run(TimeSpan.FromSeconds(61));
        e.Http.Accepted = ["tok-live-3"];
        await Browse(e);
        Assert.False(e.Live.IsActive);
        Assert.Contains("TOKEN_DIES_WHILE_CONNECTED", e.Live.Status().State);
        Assert.Equal(2, e.Http.Count(GuestConstants.ReqLoginPath));
        Assert.DoesNotContain("refused on its first read", Logs, StringComparison.OrdinalIgnoreCase);
        Assert.All(e.Kbe.Logins.SelectMany(k => k.Streams), s => Assert.True(s.Disposed));
    }

    [Fact]
    public async Task Four_parallel_reads_refused_at_once_cause_exactly_one_login()
    {
        var e = Env();
        Assert.Equal(12, await Browse(e));
        e.Run(TimeSpan.FromSeconds(61));
        e.Http.Accepted = ["tok-live-2"];
        int before = e.Http.Requests.Count(q => q.Url.Contains("/api/ugc/", StringComparison.Ordinal));
        var counts = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Browse(e)));
        Assert.Equal(2, e.Http.Count(GuestConstants.ReqLoginPath));
        int reads = e.Http.Requests.Count(q => q.Url.Contains("/api/ugc/", StringComparison.Ordinal)) - before;
        Assert.InRange(reads, 4, 8);                                         // each read resent at most once
        Assert.True(e.Live.IsActive);
        Assert.All(counts, c => Assert.Equal(12, c));
    }

    [Fact]
    public async Task A_read_in_flight_across_an_idle_close_is_EXPIRED_and_resent_once()
    {
        var e = Env();
        Assert.Equal(12, await Browse(e));
        e.Run(TimeSpan.FromSeconds(61));
        var g = G(e);
        e.Http.Override = q =>
        {
            if (!q.Url.Contains("/api/ugc/", StringComparison.Ordinal) || LiveEnv.TokenOf(q) != "tok-live-1") return null;
            g.Close(HeldCloseReason.Idle, "synthetic idle close while the read is in flight");
            return new RawHttpResponse(401, []);
        };
        // the refusal is EXPIRED; the idle close starts the settle window (embLIVE2 F4), so the resend waits for it
        Assert.Equal(0, await Browse(e));
        Assert.Contains("class EXPIRED", Logs);
        Assert.Contains("SETTLE:", Logs);
        Assert.Equal(1, e.Http.Count(GuestConstants.ReqLoginPath));
        e.Http.Override = null;
        e.Run(GuestConstants.ReloginSettle);
        Assert.Equal(12, await Browse(e));
        Assert.Equal(2, e.Http.Count(GuestConstants.ReqLoginPath));
        Assert.Equal("tok-live-2", LastToken(e));
    }

    [Fact]
    public async Task A_token_dropped_between_building_and_sending_a_read_is_no_internal_warning_and_logs_in_once()
    {
        // checker C8
        var e = Env();
        Assert.Equal(12, await Browse(e));
        e.Run(TimeSpan.FromSeconds(61));
        var s = e.Live.Session;
        bool closed = false;
        var read = await s.ApiAsync(ApiMethod.GetShareFileRank, (fe, tok) =>
        {
            if (!closed) { closed = true; s.Guest.Close(HeldCloseReason.Idle, "synthetic close before the send"); }
            return OfficialRequests.GetShareFileRank(fe, UserFileType.Weapon, RankType.Hot, SubRankType.All, 0, 0, 12, token: tok);
        }, CancellationToken.None);
        // embLIVE2 F4: after our close the next login waits for the settle window; the read is answered local-only
        Assert.Null(read);
        Assert.DoesNotContain("internal: the send gate refused", Logs);
        Assert.Contains("the token was dropped while this read was being sent", Logs);
        Assert.Contains("SETTLE:", Logs);
        Assert.Equal(1, e.Http.Count(GuestConstants.ReqLoginPath));
        e.Run(GuestConstants.ReloginSettle);
        Assert.Equal(12, await Browse(e));
        Assert.Equal(2, e.Http.Count(GuestConstants.ReqLoginPath));
    }

    [Fact]
    public async Task HTTP_403_is_an_ordinary_failure_and_errorCode_4_on_a_by_id_read_means_absent()
    {
        var e = Env();
        Assert.Equal(12, await Browse(e));
        e.Http.Override = q => q.Url.Contains("/api/ugc/GetShareFileRank", StringComparison.Ordinal) ? new RawHttpResponse(403, []) : null;
        for (int i = 0; i < 3; i++) await Browse(e);
        Assert.Contains("paused", e.Live.Status().State);                    // the breaker, not a token class
        Assert.Null(e.Live.State.ProcessOff);
        Assert.DoesNotContain("token refused", Logs);
        Assert.Equal(1, e.Http.Count(GuestConstants.ReqLoginPath));

        var first = Env();
        _list = 0;
        Assert.Equal(12, await Browse(first));
        var f = Env(Today + TimeSpan.FromMinutes(2), first);                        // seen ids survive, the item cache does not
        f.Http.Override = q => q.Url.EndsWith("/api/ugc/GetShareFile", StringComparison.Ordinal)
            ? new RawHttpResponse(200, SyntheticUgc.ApiResponse(ApiAnswer.PermissionDenied, null, null)) : null;
        var r = await f.Dispatch("GetShareFile", w => w.LenField(1, FakeCatalogue.Msg(p => p.Varint(B + FakeCatalogue.ShareId(1, 3)))));
        Assert.Empty(LiveEnv.Items(r, 1));
        Assert.Equal(1, f.Http.Count("/api/ugc/GetShareFile"));
        Assert.Equal(1, f.Http.Count(GuestConstants.ReqLoginPath));
        Assert.Equal(GuestSessionState.Open, G(f).State);
        Assert.DoesNotContain("token refused", Logs);
    }

    // ------------------------------------------------------------------ review fixes (SW-1, B1, B2, B3)

    [Fact]
    public async Task A_storage_failure_after_the_handshake_handed_its_connection_over_closes_it_and_starts_no_pump()
    {
        // SW-1: guest.json cannot be written after a successful held handshake (the guest file path is blocked)
        var e = Env();
        var guestFile = GuestIdentity.PathIn(e.LiveDir);
        var mono = e.Kbe.Configure;
        e.Kbe.Configure = k =>
        {
            mono?.Invoke(k);
            k.OnClientFrame = (role, id) =>
            {
                if (role != KbeRole.Baseapp || id != 202) return;
                File.Delete(guestFile);
                Directory.CreateDirectory(guestFile);
                File.WriteAllText(Path.Combine(guestFile, "blocker"), "x");
            };
        };
        Assert.Equal(0, await Browse(e));
        var held = e.Kbe.HeldStream!;
        Assert.True(held.Disposed, "the handed-over baseapp connection was left open");
        Assert.All(e.Kbe.Logins.SelectMany(k => k.Streams), st => Assert.True(st.Disposed));
        Assert.Equal(GuestSessionState.Closed, G(e).State);
        Assert.Null(G(e).Pump);
        Assert.Null(e.Live.Session.Token);
        Assert.Contains("session setup failed", Logs);
    }

    [Fact]
    public async Task An_L1_transport_failure_does_not_block_every_later_login()
    {
        // B1: L1 consumed its slot, got no answer, the handshake never ran
        var e = Env();
        e.Http.Override = q => q.Url.Contains(GuestConstants.ReqLoginPath, StringComparison.Ordinal)
            ? throw new TransportFailure(FailureKind.Connect, "synthetic: no route") : null;
        Assert.Equal(0, await Browse(e));
        Assert.Equal(1, e.Http.Count(GuestConstants.ReqLoginPath));
        Assert.Empty(e.Kbe.Logins);
        e.Http.Override = null;
        e.Run(TimeSpan.FromSeconds(61));
        Assert.Equal(12, await Browse(e));
        Assert.Equal(2, e.Http.Count(GuestConstants.ReqLoginPath));
        Assert.Single(e.Kbe.Logins);
        Assert.Equal(GuestSessionState.Open, G(e).State);
        Assert.DoesNotContain("game-session step has not run", Logs);
        Assert.Contains("guest logins: this run 2 of 8", e.Live.Session.LoginsLine());
    }

    [Fact]
    public async Task A_login_cancelled_during_L1_does_not_block_every_later_login()
    {
        // B1: the session is closed while L1 is in flight (cancel, then the sealed gate refuses the loginapp)
        var e = Env();
        var g = G(e);
        bool once = false;
        e.Http.Override = q =>
        {
            if (!once && q.Url.Contains(GuestConstants.ReqLoginPath, StringComparison.Ordinal))
            {
                once = true;
                g.Close(HeldCloseReason.Idle, "synthetic close during L1");
            }
            return null;
        };
        Assert.Equal(0, await Browse(e));
        Assert.Empty(e.Kbe.AllIds);                                          // nothing reached the game server
        Assert.Equal(GuestSessionState.Closed, g.State);
        e.Run(TimeSpan.FromSeconds(61));
        Assert.Equal(12, await Browse(e));
        Assert.Equal(2, e.Http.Count(GuestConstants.ReqLoginPath));
        Assert.Equal(GuestSessionState.Open, g.State);
        Assert.DoesNotContain("game-session step has not run", Logs);
    }

    [Fact]
    public async Task A_cached_page_is_served_after_an_idle_close_without_a_login_even_when_no_login_is_possible()
    {
        // B2
        var e = Env();
        var first = await e.Rank(3, 2, 0, 12);
        Assert.Equal(12, first.Count);
        e.Run(TimeSpan.FromSeconds(125));
        Closed(e, HeldCloseReason.Idle);
        e.Http.Override = q => q.Url.Contains(GuestConstants.ReqLoginPath, StringComparison.Ordinal)
            ? throw new TransportFailure(FailureKind.Connect, "synthetic: no route") : null;
        int reads = e.Http.Requests.Count(q => q.Url.Contains("/api/ugc/", StringComparison.Ordinal));
        var again = await e.Rank(3, 2, 0, 12);
        Assert.Equal(first.Select(Convert.ToBase64String), again.Select(Convert.ToBase64String));
        Assert.Equal(1, e.Http.Count(GuestConstants.ReqLoginPath));         // no login for a cached page
        Assert.Equal(reads, e.Http.Requests.Count(q => q.Url.Contains("/api/ugc/", StringComparison.Ordinal)));
        Assert.Equal(GuestSessionState.Closed, G(e).State);
    }

    [Fact]
    public async Task A_read_that_starts_while_a_sibling_refusal_is_logging_in_again_joins_that_login()
    {
        // B3: read A's 401 closes the session and starts the fresh login; read B starts during that login's handshake
        var e = Env();
        Assert.Equal(12, await Browse(e));
        e.Run(TimeSpan.FromSeconds(61));
        e.Http.Accepted = ["tok-live-2"];
        var s = e.Live.Session;
        Task<LiveRead?>? b = null;
        GuestSessionState? stateAtB = null;
        var mono = e.Kbe.Configure;
        e.Kbe.Configure = k =>
        {
            mono?.Invoke(k);
            k.OnClientFrame = (role, id) =>
            {
                if (b != null || role != KbeRole.Loginapp || id != 4) return;
                stateAtB = s.Guest.State;
                b = s.ApiAsync(ApiMethod.GetShareFileRank,
                    (fe, tok) => OfficialRequests.GetShareFileRank(fe, UserFileType.Weapon, RankType.Hot, SubRankType.All, 0, 0, 12, token: tok),
                    CancellationToken.None);
            };
        };
        Assert.Equal(12, await Browse(e));                                   // read A: 401 -> one login -> resent
        Assert.NotNull(b);
        Assert.Equal(GuestSessionState.Opening, stateAtB);
        var rb = await b!.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotNull(rb);
        Assert.Equal(2, e.Http.Count(GuestConstants.ReqLoginPath));
        Assert.Equal(2, e.Kbe.Logins.Count);
        Assert.Equal("tok-live-2", LastToken(e));
        Assert.True(e.Live.IsActive);
    }

    // ------------------------------------------------------------------ switches

    [Fact]
    public async Task The_status_switch_closes_the_session_before_it_returns_and_nothing_reopens()
    {
        var e = Env();
        Assert.Equal(12, await Browse(e));
        var held = e.Kbe.HeldStream!;
        e.Live.SetPlayerSwitch(false);
        Assert.True(held.Disposed);                                          // FIN before the call returned
        Closed(e, HeldCloseReason.LiveOff);
        int ticks = e.Kbe.Logins[0].TickTimes.Count;
        e.Run(TimeSpan.FromMinutes(2));
        await Browse(e);
        Assert.Equal(ticks, e.Kbe.Logins[0].TickTimes.Count);
        Assert.Single(e.Kbe.Logins);
        Assert.Equal(1, e.Http.Count(GuestConstants.ReqLoginPath));
    }

    public static TheoryData<string> OffSwitches => new() { "marker", "settings", "process off", "pause", "refuse date" };

    [Theory]
    [MemberData(nameof(OffSwitches))]
    public async Task Every_off_switch_closes_the_held_session(string how)
    {
        var e = Env(how == "refuse date" ? Endpoints.RefuseFrom - TimeSpan.FromMinutes(1) : null);
        Assert.Equal(12, await Browse(e));
        switch (how)
        {
            case "marker":
                File.WriteAllText(Path.Combine(e.Files, LiveState.MarkerName), "off");
                e.Run(LiveState.MarkerCache + GuestConstants.KbePumpPoll + TimeSpan.FromSeconds(1));
                break;
            case "settings":
                e.Settings.Enabled = false;
                e.Run(GuestConstants.KbePumpPoll + TimeSpan.FromSeconds(1));
                break;
            case "process off": e.Live.State.SetProcessOff("synthetic reason"); break;
            case "pause": e.Live.State.Pause(TimeSpan.FromMinutes(5), "synthetic pause"); break;
            case "refuse date": e.Run(TimeSpan.FromSeconds(70)); break;
        }
        Closed(e, HeldCloseReason.LiveOff);
        Assert.True(e.Kbe.HeldStream!.Disposed);
        Assert.False(e.Live.IsActive);
    }

    [Fact]
    public async Task Switching_off_during_the_handshake_stops_it_before_the_next_frame()
    {
        // checker C9: off between the loginapp hello and the login -> no login frame
        var e = Env();
        e.Kbe.Configure = k => k.OnClientFrame = (role, id) => { if (role == KbeRole.Loginapp && id == 4) e.Live.SetPlayerSwitch(false); };
        Assert.Equal(0, await Browse(e));
        var k = Assert.Single(e.Kbe.Logins);
        Assert.Equal(new ushort[] { 4 }, k.Received.Select(x => x.Id).ToArray());
        Assert.All(k.Streams, s => Assert.True(s.Disposed));
        Assert.Equal(GuestSessionState.Closed, G(e).State);
        Assert.Null(e.Live.Session.Token);
        Assert.DoesNotContain("internal:", Logs);
    }

    [Fact]
    public async Task Parallel_switch_offs_while_ticking_and_reading_never_deadlock()
    {
        // checker C7 (200 iterations; each returns quickly and the fake sees the connection closed)
        for (int it = 0; it < 200; it++)
        {
            var e = New(Today);
            try
            {
                Assert.Equal(12, await Browse(e));
                e.Clock.Run(TimeSpan.FromSeconds(15.9), TimeSpan.FromSeconds(15.9));
                var held = e.Kbe.HeldStream!;
                var reads = Enumerable.Range(0, 4).Select(_ => Task.Run(() => Browse(e))).ToArray();
                var tick = Task.Run(() => e.Clock.Advance(TimeSpan.FromSeconds(0.2)));
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var offs = Enumerable.Range(0, 8).Select(_ => Task.Run(() => e.Live.SetPlayerSwitch(false))).ToArray();
                await Task.WhenAll(offs).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"switch-off took {sw.Elapsed}");
                Assert.True(held.Disposed);
                await Task.WhenAll([.. reads, tick]).WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally { e.Dispose(); }
        }
    }

    [Fact]
    public async Task GameServer_dispose_closes_the_held_session()
    {
        var e = Env();
        var settings = new ServerSettings { DataDir = Path.Combine(e.Files, "cnr-data") };
        var server = new Cnr.Services.GameServer(settings, new OnlineKit.Clock(OnlineKit.T0), _ => e.Live);
        Assert.Equal(12, await Browse(e));
        var held = e.Kbe.HeldStream!;
        await server.DisposeAsync();
        Assert.True(held.Disposed);
        Closed(e, HeldCloseReason.Stopped);
        Assert.Null(e.Live.Session.Token);
    }

    // ------------------------------------------------------------------ caps

    [Fact]
    public async Task Logins_never_start_from_a_timer_and_the_daily_cap_survives_a_restart()
    {
        var e = Env();
        Assert.Equal(12, await Browse(e));
        e.Run(TimeSpan.FromHours(1), TimeSpan.FromSeconds(5));
        Assert.Equal(1, e.Http.Count(GuestConstants.ReqLoginPath));
        Closed(e, HeldCloseReason.Idle);

        // 15 more logins across restarts within 24 h, then the 17th is refused; the window slides
        var at = Today + TimeSpan.FromHours(1);
        for (int i = 0; i < GuestConstants.LoginsPer24h - 1; i++)
        {
            at += TimeSpan.FromMinutes(5);
            var r = Env(at, e);
            Assert.Equal(12, await Browse(r));
            Assert.Equal(1, r.Http.Count(GuestConstants.ReqLoginPath));
        }
        var last = Env(at + TimeSpan.FromMinutes(5), e);
        Assert.Equal(0, await Browse(last));
        Assert.Equal(0, last.Http.Count(GuestConstants.ReqLoginPath));
        Assert.Contains($"LOGIN_CAP: {GuestConstants.LoginsPer24h} logins in the last 24 hours", Logs);
        var later = Env(Today + TimeSpan.FromHours(24.1), e);
        Assert.Equal(12, await Browse(later));
    }

    [Fact]
    public async Task Logs_and_status_never_show_a_token_the_guest_id_the_account_name_or_a_game_session_address()
    {
        var e = Env();
        Assert.Equal(12, await Browse(e));
        e.Run(TimeSpan.FromSeconds(40));
        e.Kbe.HeldStream!.Push(FakeKbe.Var(511, new byte[20]));
        e.Run(TimeSpan.FromSeconds(130));
        e.Http.Accepted = ["tok-live-2"];
        await Browse(e);
        var status = string.Join("\n", e.Live.Status().Lines) + e.Live.Status().State;
        var guest = GuestIdentity.Load(e.LiveDir)!;
        var all = Logs + status;
        Assert.Contains("game session closed", all);
        foreach (var secret in new[] { "tok-live-1", "tok-live-2", SyntheticGuest.AccountToken, SyntheticGuest.KbeAccountName, SyntheticGuest.BusinessId,
                     guest.Id, "kbe.example", "kbe-proxy.example", FakeKbe.BaseappHost, "20013", "20014" })
            Assert.DoesNotContain(secret, all);
    }
}
