using System.Text;
using System.Text.Json;
using Cnr.Official;
using Cnr.Official.Guest;
using Cnr.Official.Kbe;
using Cnr.Official.Platform;
using Cnr.Tests.Workshop.Fakes;
using Cnr.WorkshopArchive.Guest;
using static Cnr.Tests.Workshop.Fakes.SyntheticUgc;

namespace Cnr.Tests.Workshop;

/// <summary>
/// Design §6A / §17.13 / §L.5(a): the completed guest login end to end, through the PC tool's <c>login</c> /
/// <c>guest-check</c> runner and the shared library, against fakes BELOW both gates: <see cref="FakeOfficial"/> (router,
/// account /api, ugc reads) and <see cref="FakeKbe"/> (loginapp + baseapp, frames built with our own server's KBE
/// encoders). Synthetic recorded-SHAPE answers only; nothing leaves the test (no socket is opened).
/// </summary>
public sealed class GuestLoginTests : IDisposable
{
    private static readonly DateTimeOffset Today = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cnr-guest-test-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTime _time = new(Today);
    private string GuestDir => Path.Combine(_dir, GuestConstants.GuestFolder);

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    internal sealed record Run(GuestRunOutcome O, FakeOfficial Http, FakeKbe Kbe, string Console, string Json);

    private async Task<Run> Guest(GuestCommand cmd = GuestCommand.Check, Action<FakeOfficial>? http = null, Action<FakeKbe>? kbe = null,
        string? businessId = SyntheticGuest.BusinessId, IRandomSource? random = null)
    {
        var fake = new FakeOfficial();
        http?.Invoke(fake);
        var k = new FakeKbe();
        kbe?.Invoke(k);
        var sw = new StringWriter();
        var o = await new GuestCheckRunner(new GuestOptions(cmd, _dir, null, false, businessId), fake, k, _time.Clock, sw, _time.Delay,
            random ?? new CountingRandom()).RunAsync(CancellationToken.None);
        string json = o.JsonPath != null && File.Exists(o.JsonPath) ? File.ReadAllText(o.JsonPath) : "";
        var run = new Run(o, fake, k, sw.ToString(), json);
        AssertNoGuestValueLeaks(run);
        return run;
    }

    /// <summary>R, the tokens and the 502 account name never reach the console or the decision file (design §6A.4).</summary>
    private void AssertNoGuestValueLeaks(Run r)
    {
        GuestIdentity? g = null;
        try { g = GuestIdentity.Load(GuestDir); } catch (GuestFileInvalid) { }
        var secrets = new List<string> { SyntheticGuest.AccountToken, SyntheticGuest.ApiToken, SyntheticGuest.KbeAccountName, SyntheticGuest.BusinessId };
        if (g != null) secrets.Add(g.Id);
        foreach (var s in secrets)
        {
            Assert.DoesNotContain(s, r.Console);
            Assert.DoesNotContain(s, r.Json);
        }
    }

    private static string[] Paths(FakeOfficial f) => f.Requests.Select(q => q.Verb + " " + new Uri(q.Url).AbsolutePath).ToArray();

    private static byte[]? TokenField(OutboundRequest q)
    {
        var r = new Cnr.Services.Kbe.ProtoReader(q.Body!);
        while (r.ReadTag(out int f, out int w))
        {
            if (w == 2) { var b = r.Bytes(); if (f == 1) return b; }
            else r.Skip(w);
        }
        return null;
    }

    // ------------------------------------------------------------------ the happy path

    [Fact]
    public async Task First_run_creates_one_guest_logs_in_once_and_reads_one_page_with_the_token()
    {
        var r = await Guest();
        Assert.Equal(GuestOutcome.ACCEPTED, r.O.Outcome);
        Assert.Equal(0, r.O.ExitCode);
        Assert.True(r.O.GuestCreated);
        Assert.Equal("first-launch", r.O.Shape);
        Assert.Equal(["POST /router/ServerCheck", "POST /api/account/ReqLogin", "POST /api/ugc/GetShareFileRank"], Paths(r.Http));

        // L1: the 223-byte first-launch shape, with R as account name, password and device id
        var l1 = r.Http.Requests[1];
        Assert.Equal(GuestRequests.FirstLaunchLength, l1.Body!.Length);
        var guest = GuestIdentity.Load(GuestDir)!;
        Assert.Matches("^[0-9a-f]{32}$", guest.Id);
        Assert.Equal(guest.Id, SyntheticGuest.RequestAccountName(l1));
        Assert.Null(TokenField(l1)); // APIRequest.token is never on the account login

        // the game-session handshake: exactly hello, login, hello, loginBaseapp; nothing else; both closed
        Assert.Equal(new ushort[] { 4, 3, 200, 202 }, r.Kbe.Received.Select(x => x.Id).ToArray());
        Assert.Empty(r.Kbe.Unexpected);
        Assert.Equal(["kbe.example:20013", "kbe-proxy.example:20013"], r.Kbe.Connects);
        Assert.All(r.Kbe.Streams, s => Assert.True(s.Disposed));
        Assert.Equal(new ushort[] { 4, 3, 200, 202 }, r.O.KbeFramesSent);

        // the read carries exactly the token from alias 23 (not the account token)
        Assert.Equal(Encoding.ASCII.GetBytes(SyntheticGuest.ApiToken), TokenField(r.Http.Requests[2]));

        // guest.json and session.json
        Assert.True(guest.KbeLoginCompleted);
        Assert.Single(guest.LoginUtc);
        Assert.Equal("ACCEPTED", guest.LastOutcome);
        var session = new SessionStore(GuestDir, _time.Clock);
        Assert.True(session.HasFreshStoredToken);
        var json = JsonDocument.Parse(r.Json).RootElement;
        Assert.Equal("present", json.GetProperty("token").GetString());
        Assert.Equal(1, json.GetProperty("loginsThisRun").GetInt32());
        Assert.Contains("token: present", r.Console);
    }

    [Fact]
    public async Task The_login_frame_carries_the_account_token_R_and_the_stored_device_strings()
    {
        var r = await Guest(GuestCommand.Login);
        Assert.Equal(GuestOutcome.OK, r.O.Outcome);
        var guest = GuestIdentity.Load(GuestDir)!;
        var login = r.Kbe.Received.Single(x => x.Id == 3).Frame;
        var rd = new Cnr.Services.Kbe.KbeReader(login, 4, login.Length);
        Assert.Equal(GuestConstants.KbeClientType, rd.I8());
        var datas = rd.Blob();
        Assert.Equal("Riovox", rd.Str());
        Assert.Equal("Riovox", rd.Str());
        var fields = new Dictionary<int, object>();
        var pr = new Cnr.Services.Kbe.ProtoReader(datas);
        var order = new List<int>();
        while (pr.ReadTag(out int f, out int w))
        {
            order.Add(f);
            fields[f] = w == 2 ? Encoding.ASCII.GetString(pr.Bytes()) : pr.Varint();
        }
        Assert.Equal([1, 2, 3, 4, 7, 8, 9, 10, 11, 12], order);
        Assert.Equal(SyntheticGuest.AccountToken, fields[1]);
        Assert.Equal("v18.6.0", fields[2]);
        Assert.Equal(SyntheticGuest.CreateTime, fields[3]);
        Assert.Equal(2UL, fields[4]);
        Assert.Equal(guest.OperatingSystem, fields[7]);
        Assert.Equal(guest.DeviceModel, fields[8]);
        Assert.Equal(guest.Id, fields[9]);
        Assert.Equal("GOOGLEPLAY", fields[12]);
        // loginBaseapp carries the 502 account name and the fixed password only
        var lb = r.Kbe.Received.Single(x => x.Id == 202).Frame;
        var lbr = new Cnr.Services.Kbe.KbeReader(lb, 4, lb.Length);
        Assert.Equal(SyntheticGuest.KbeAccountName, lbr.Str());
        Assert.Equal("Riovox", lbr.Str());
        // login: no read at all
        Assert.Equal(["POST /router/ServerCheck", "POST /api/account/ReqLogin"], Paths(r.Http));
    }

    [Fact]
    public async Task A_second_run_reuses_the_stored_token_and_sends_no_login()
    {
        await Guest();
        _time.Advance(TimeSpan.FromHours(1));
        var r = await Guest();
        Assert.Equal(GuestOutcome.ACCEPTED, r.O.Outcome);
        Assert.False(r.O.GuestCreated);
        Assert.Equal(["POST /router/ServerCheck", "POST /api/ugc/GetShareFileRank"], Paths(r.Http));
        Assert.Empty(r.Kbe.Connects);
        Assert.Equal(0, r.O.LoginsThisRun);
    }

    [Fact]
    public async Task After_24_hours_the_token_is_not_presented_and_the_sign_in_shape_is_used()
    {
        await Guest();
        var firstId = GuestIdentity.Load(GuestDir)!.Id;
        _time.Advance(TimeSpan.FromHours(25));
        var r = await Guest();
        Assert.Equal(GuestOutcome.ACCEPTED, r.O.Outcome);
        Assert.Equal("signin", r.O.Shape);
        var l1 = r.Http.Requests[1];
        Assert.Equal(GuestRequests.SignInLength, l1.Body!.Length);
        // one guest, ever: the same R
        Assert.Equal(firstId, SyntheticGuest.RequestAccountName(l1));
        Assert.Equal(firstId, GuestIdentity.Load(GuestDir)!.Id);
    }

    [Fact]
    public async Task A_rejected_stored_token_is_deleted_replaced_by_one_login_and_the_read_is_resent_once()
    {
        await Guest();
        _time.Advance(TimeSpan.FromHours(2));
        int reads = 0;
        var r = await Guest(http: f => f.Api = _ => ++reads == 1 ? new RawHttpResponse(401, []) : new RawHttpResponse(200, DefaultRankAnswer()));
        Assert.Equal(GuestOutcome.ACCEPTED, r.O.Outcome);
        Assert.Equal(["POST /router/ServerCheck", "POST /api/ugc/GetShareFileRank", "POST /api/account/ReqLogin", "POST /api/ugc/GetShareFileRank"], Paths(r.Http));
        Assert.Equal(1, r.O.LoginsThisRun);
    }

    [Fact]
    public async Task This_runs_own_new_token_rejected_ends_with_TOKEN_REJECTED_and_no_second_login()
    {
        var r = await Guest(http: f => f.Api = _ => new RawHttpResponse(401, []));
        Assert.Equal(GuestOutcome.TOKEN_REJECTED, r.O.Outcome);
        Assert.Equal(19, r.O.ExitCode);
        Assert.True(r.O.TokenRejectedAfterDisconnect);
        Assert.Single(r.Http.Requests, q => q.Url.EndsWith(GuestConstants.ReqLoginPath, StringComparison.Ordinal));
        Assert.False(new SessionStore(GuestDir, _time.Clock).HasFreshStoredToken); // deleted
    }

    [Fact]
    public async Task TOKEN_INVALID_and_permission_denied_also_count_as_a_rejected_token()
    {
        var invalid = ApiResponse(1, Endpoints.UgcWebResponseTypeUrl, [0x08, 0x05]);
        var r = await Guest(http: f => f.Api = _ => new RawHttpResponse(200, invalid));
        Assert.Equal(GuestOutcome.TOKEN_REJECTED, r.O.Outcome);
    }

    // ------------------------------------------------------------------ budgets and unusable guests

    [Fact]
    public async Task The_daily_cap_of_three_logins_stops_before_anything_is_sent()
    {
        for (int i = 0; i < 3; i++)
        {
            var ok = await Guest(GuestCommand.Login);
            Assert.Equal(GuestOutcome.OK, ok.O.Outcome);
            new SessionStore(GuestDir, _time.Clock).Invalidate(); // force a login next time
            _time.Advance(TimeSpan.FromHours(1));
        }
        var r = await Guest(GuestCommand.Login);
        Assert.Equal(GuestOutcome.LOGIN_BUDGET, r.O.Outcome);
        Assert.Equal(21, r.O.ExitCode);
        Assert.Empty(r.Http.Requests);
        Assert.Empty(r.Kbe.Connects);
        _time.Advance(TimeSpan.FromHours(22));
        Assert.Equal(GuestOutcome.OK, (await Guest(GuestCommand.Login)).O.Outcome);
    }

    [Theory]
    [InlineData(5, "Account_Lock")]
    [InlineData(18, "Device_Lock")]
    [InlineData(3, "UserName_Password_Error")]
    public async Task A_lock_code_marks_the_guest_unusable_for_good(int code, string name)
    {
        var r = await Guest(http: f => f.Account = q => new RawHttpResponse(200, SyntheticGuest.LoginAnswer(code, SyntheticGuest.RequestAccountName(q))));
        Assert.Equal(GuestOutcome.GUEST_REFUSED, r.O.Outcome);
        Assert.Equal(16, r.O.ExitCode);
        Assert.Empty(r.Kbe.Connects);
        Assert.Equal(name, GuestIdentity.Load(GuestDir)!.Unusable!.StateCode);
        _time.Advance(TimeSpan.FromDays(3));
        var again = await Guest();
        Assert.Equal(GuestOutcome.GUEST_UNUSABLE, again.O.Outcome);
        Assert.Empty(again.Http.Requests);
        Assert.Empty(again.Kbe.Connects);
    }

    [Fact]
    public async Task An_account_name_that_is_not_R_stops_with_ACCOUNT_NAME_MISMATCH()
    {
        var r = await Guest(http: f => f.Account = _ => new RawHttpResponse(200, SyntheticGuest.LoginAnswer(1, "0123456789abcdef0123456789abcdef")));
        Assert.Equal(GuestOutcome.ACCOUNT_NAME_MISMATCH, r.O.Outcome);
        Assert.Empty(r.Kbe.Connects);
        Assert.Null(GuestIdentity.Load(GuestDir)!.Unusable);
    }

    [Fact]
    public async Task An_http_error_on_L1_is_GUEST_REFUSED_and_not_retried()
    {
        var r = await Guest(http: f => f.Account = _ => new RawHttpResponse(500, []));
        Assert.Equal(GuestOutcome.GUEST_REFUSED, r.O.Outcome);
        Assert.Single(r.Http.Requests, q => q.Url.EndsWith(GuestConstants.ReqLoginPath, StringComparison.Ordinal));
        Assert.Contains("http=500", r.O.Detail);
    }

    [Fact]
    public async Task No_guest_and_no_business_id_is_SETUP_NEEDED_with_nothing_sent()
    {
        var saved = Environment.GetEnvironmentVariable(GuestCheckRunner.GameFileVariable);
        Environment.SetEnvironmentVariable(GuestCheckRunner.GameFileVariable, null);
        try
        {
            var r = await Guest(businessId: null);
            Assert.Equal(GuestOutcome.SETUP_NEEDED, r.O.Outcome);
            Assert.Empty(r.Http.Requests);
            Assert.False(File.Exists(GuestIdentity.PathIn(GuestDir)));
        }
        finally { Environment.SetEnvironmentVariable(GuestCheckRunner.GameFileVariable, saved); }
    }

    [Fact]
    public async Task R_is_on_disk_before_the_account_login_leaves()
    {
        bool existedAtSend = false;
        await Guest(http: f => f.Account = q =>
        {
            var g = GuestIdentity.Load(GuestDir);
            existedAtSend = g != null && g.Id == SyntheticGuest.RequestAccountName(q) && g.LoginUtc.Count == 1;
            return new RawHttpResponse(200, SyntheticGuest.LoginAnswerFor(q));
        });
        Assert.True(existedAtSend);
    }

    [Fact]
    public async Task An_unreadable_guest_file_is_never_replaced_and_nothing_is_sent()
    {
        Directory.CreateDirectory(GuestDir);
        File.WriteAllText(GuestIdentity.PathIn(GuestDir), "{ not json");
        var r = await Guest();
        Assert.Equal(Cnr.WorkshopArchive.Probe.ExitCodes.RefusedLocally, r.O.ExitCode);
        Assert.Empty(r.Http.Requests);
        Assert.Equal("{ not json", File.ReadAllText(GuestIdentity.PathIn(GuestDir)));
    }

    // ------------------------------------------------------------------ game-session failures (all sealed, no retry)

    [Fact]
    public async Task Loginapp_login_failed_is_KBE_LOGIN_FAILED_with_the_code_only()
    {
        var r = await Guest(kbe: k => k.LoginReply = [FakeKbe.Var(503, FakeKbe.U16Body(9))]);
        Assert.Equal(GuestOutcome.KBE_LOGIN_FAILED, r.O.Outcome);
        Assert.Equal(17, r.O.ExitCode);
        Assert.Equal(9, r.O.KbeCode);
        Assert.Equal(new ushort[] { 4, 3 }, r.Kbe.Received.Select(x => x.Id).ToArray());
        Assert.Single(r.Kbe.Connects);
        Assert.DoesNotContain(r.Http.Requests, q => q.Url.Contains("/api/ugc/", StringComparison.Ordinal));
        Assert.True(GuestIdentity.Load(GuestDir)!.KbeLoginCompleted == false);
    }

    [Fact]
    public async Task Baseapp_failed_kicked_and_version_mismatch_map_to_their_outcomes()
    {
        Assert.Equal(GuestOutcome.KBE_BASEAPP_FAILED,
            (await Guest(GuestCommand.Login, kbe: k => k.BaseappBurst = [FakeKbe.Fixed(505, FakeKbe.U16Body(4))])).O.Outcome);
        Dispose();
        Assert.Equal(GuestOutcome.KBE_KICKED,
            (await Guest(GuestCommand.Login, kbe: k => k.BaseappBurst = [FakeKbe.Fixed(517, FakeKbe.U16Body(2))])).O.Outcome);
        Dispose();
        Assert.Equal(GuestOutcome.KBE_VERSION,
            (await Guest(GuestCommand.Login, kbe: k => k.HelloReply = [FakeKbe.Var(523, [])])).O.Outcome);
    }

    [Fact]
    public async Task No_alias_23_within_30_seconds_is_KBE_TIMEOUT_after_at_most_one_tick_per_connection()
    {
        var r = await Guest(GuestCommand.Login, kbe: k => k.BaseappBurst = DefaultBurstWithout23());
        Assert.Equal(GuestOutcome.KBE_TIMEOUT, r.O.Outcome);
        var ids = r.Kbe.Received.Select(x => x.Id).ToArray();
        Assert.Equal(new ushort[] { 4, 3, 200, 202, 206 }, ids);
        Assert.All(r.Kbe.Streams, s => Assert.True(s.Disposed));
        Assert.False(new SessionStore(GuestDir, _time.Clock).HasFreshStoredToken);
    }

    private static List<byte[]> DefaultBurstWithout23()
    {
        var b = FakeKbe.DefaultBurst(SyntheticGuest.ApiToken);
        b.RemoveAt(b.Count - 1);
        return b;
    }

    [Fact]
    public async Task Alias_23_without_field_3_is_NO_TOKEN()
    {
        var r = await Guest(GuestCommand.Login, kbe: k => k.BaseappBurst = FakeKbe.DefaultBurst(null));
        Assert.Equal(GuestOutcome.NO_TOKEN, r.O.Outcome);
        Assert.Equal(18, r.O.ExitCode);
    }

    [Fact]
    public async Task Byte_by_byte_reads_and_an_extended_length_alias_23_still_give_the_token()
    {
        var r = await Guest(kbe: k => { k.Chunk = 1; k.BaseappBurst = FakeKbe.DefaultBurst(SyntheticGuest.ApiToken, extended23: true); });
        Assert.Equal(GuestOutcome.ACCEPTED, r.O.Outcome);
    }

    [Fact]
    public async Task An_unknown_server_message_id_is_KBE_PROTOCOL()
    {
        var r = await Guest(GuestCommand.Login, kbe: k => k.BaseappBurst = [FakeKbe.Bare(600)]);
        Assert.Equal(GuestOutcome.KBE_PROTOCOL, r.O.Outcome);
    }

    [Fact]
    public async Task A_loginapp_connect_failure_counts_as_KBE_TIMEOUT()
    {
        var r = await Guest(GuestCommand.Login, kbe: k => k.ConnectFails = _ => new KbeConnectFailed("synthetic refusal"));
        Assert.Equal(GuestOutcome.KBE_TIMEOUT, r.O.Outcome);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.0.0.5")]
    [InlineData("192.168.1.20")]
    public async Task A_baseapp_in_private_or_loopback_space_is_refused_before_any_connect(string host)
    {
        // checker C9: a 502 (or KBE_PROXY) pointing at loopback / private space would reach the game's OWN local KBE
        // server on the phone; HostPolicy refuses it and only the loginapp was ever connected.
        var router = RouterReplyBytes(1, Group(0, "1", "product",
        [
            new("FRONTEND", 2, FrontendHost, FrontendPort), new("S3", 2, S3Address, 443), new("KBE", 3, "kbe.example", 20013),
        ]));
        var r = await Guest(GuestCommand.Login, http: f => f.Router = _ => new RawHttpResponse(200, router),
            kbe: k => k.LoginReply = [FakeKbe.Var(502, Cnr.Services.Kbe.KbeMsg.LoginSuccess(SyntheticGuest.KbeAccountName, host, 20013))]);
        Assert.Equal(GuestOutcome.KBE_PROTOCOL, r.O.Outcome);
        Assert.Equal(["kbe.example:20013"], r.Kbe.Connects);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.1.2.3")]
    public async Task A_router_game_session_entry_in_private_space_ends_the_run_before_L1(string host)
    {
        var router = RouterReplyBytes(1, Group(0, "1", "product",
        [
            new("FRONTEND", 2, FrontendHost, FrontendPort), new("S3", 2, S3Address, 443), new("KBE", 3, host, 20013),
        ]));
        var r = await Guest(GuestCommand.Login, http: f => f.Router = _ => new RawHttpResponse(200, router));
        Assert.Equal(GuestOutcome.KBE_PROTOCOL, r.O.Outcome);
        Assert.Equal(["POST /router/ServerCheck"], Paths(r.Http));
        Assert.Empty(r.Kbe.Connects);
    }

    // ------------------------------------------------------------------ the library on its own (the phone's path)

    [Fact]
    public async Task GuestLogin_against_a_fake_account_api_built_on_our_own_server_code()
    {
        // The account answer comes from OUR server's FrontendService + AccountHandlers (its LoginRes has the recorded
        // shape: code, Account{id, idp, accountName, createTime, ...}, token), wrapped in its APIResponse/Any. The
        // echo check and token extraction must accept it unchanged.
        var saveDir = Path.Combine(_dir, "local-server");
        Directory.CreateDirectory(saveDir);
        var store = new Cnr.Services.Account.AccountStore(saveDir, new FixedClock(Today));
        var api = new Cnr.Services.Frontend.FrontendService();
        Cnr.Services.Account.AccountHandlers.Register(api, store);
        var fake = new FakeOfficial
        {
            Account = q =>
            {
                var resp = api.Handle(new Cnr.Core.Http.HttpRequest { Method = "POST", Path = new Uri(q.Url).AbsolutePath, Headers = new(), Body = q.Body! });
                return new RawHttpResponse(resp.Status, resp.Body);
            },
        };
        var (result, kbe) = await LibraryLogin(fake);
        Assert.Null(result.Outcome);
        Assert.Equal("OK", result.AccountStep);
        Assert.NotNull(result.Token);
        Assert.Equal(new ushort[] { 4, 3, 200, 202 }, kbe.Received.Select(x => x.Id).ToArray());
    }

    [Fact]
    public async Task A_phone_budget_allows_one_login_plus_one_re_login_and_never_a_third()
    {
        var fake = new FakeOfficial();
        var kbe = new FakeKbe();
        Directory.CreateDirectory(GuestDir);
        var guest = GuestIdentity.Create(SyntheticGuest.BusinessId, Today, new CountingRandom());
        var session = new SessionStore(GuestDir, _time.Clock);
        var budget = new RunBudget(guest, session, _time.Clock, () => guest.Save(GuestDir), loginSlots: 5);
        Assert.Equal(RunBudget.MaxLoginsPerBudget, budget.LoginSlots);
        var (gate, transport, router) = LiveGate(fake, guest, budget, session);
        var login = new GuestLogin(GuestDir, guest, session, budget, transport, kbe, _time.Clock, TextWriter.Null, _time.Delay);

        Assert.Null((await login.RunAsync(router, [], CancellationToken.None)).Outcome);
        session.Invalidate();                   // the stored token went stale
        Assert.Null((await login.RunAsync(router, [], CancellationToken.None)).Outcome);
        session.Invalidate();
        var third = await login.RunAsync(router, [], CancellationToken.None);
        Assert.Equal(GuestOutcome.LOGIN_BUDGET, third.Outcome);
        Assert.Equal(2, fake.Requests.Count(q => q.Url.EndsWith(GuestConstants.ReqLoginPath, StringComparison.Ordinal)));
        Assert.Equal(2, budget.LoginsThisRun);
        // and the L1 rule itself refuses a third login even if a caller bypassed GuestLogin
        Assert.False(gate.Allows(GuestRequests.ReqLogin(router.Targets!.Frontend, guest), out var why));
        Assert.Contains("not permitted", why);
    }

    private async Task<(GuestLoginResult, FakeKbe)> LibraryLogin(FakeOfficial fake)
    {
        var kbe = new FakeKbe();
        var guest = GuestIdentity.Create(SyntheticGuest.BusinessId, Today, new CountingRandom());
        var session = new SessionStore(GuestDir, _time.Clock);
        var budget = new RunBudget(guest, session, _time.Clock, () => guest.Save(GuestDir));
        var (_, transport, router) = LiveGate(fake, guest, budget, session);
        var result = await new GuestLogin(GuestDir, guest, session, budget, transport, kbe, _time.Clock, TextWriter.Null, _time.Delay)
            .RunAsync(router, [], CancellationToken.None);
        return (result, kbe);
    }

    private (SendGate, GatedTransport, RouterResult) LiveGate(FakeOfficial fake, GuestIdentity guest, RunBudget budget, SessionStore session)
    {
        var gate = new SendGate(GatePolicy.Live(), Front);
        gate.UseSession(() => session.Current, new GuestLoginRule(guest, budget));
        var router = DefaultRouter();
        gate.AcceptRouter(router);
        session.Bind(router.Targets!.Frontend.Origin);
        return (gate, new GatedTransport(gate, fake, new RateLimiter(_time.Clock, _time.Delay)), router);
    }

    // ------------------------------------------------------------------ dry run

    [Fact]
    public async Task Dry_run_prints_every_frame_and_sends_nothing()
    {
        var fake = new FakeOfficial();
        var k = new FakeKbe();
        var sw = new StringWriter();
        var o = await new GuestCheckRunner(new GuestOptions(GuestCommand.Check, _dir, null, true, SyntheticGuest.BusinessId), fake, k,
            _time.Clock, sw, _time.Delay).RunAsync(CancellationToken.None);
        Assert.Equal(0, o.ExitCode);
        Assert.Empty(fake.Requests);
        Assert.Empty(k.Connects);
        Assert.False(Directory.Exists(_dir));
        var text = sw.ToString();
        Assert.Contains("send gate rule L1: allowed", text);
        Assert.Contains("hello (4)", text);
        Assert.Contains("loginBaseapp (202)", text);
        Assert.DoesNotContain(SyntheticGuest.BusinessId, text.Replace(" ", ""), StringComparison.Ordinal);
    }
}

/// <summary>A deterministic random source for tests: distinct bytes per call (never 16 equal bytes).</summary>
internal sealed class CountingRandom : IRandomSource
{
    private byte _next = 0x11;
    public void Fill(Span<byte> buffer) { for (int i = 0; i < buffer.Length; i++) buffer[i] = _next += 0x07; }
}

internal sealed class FixedClock(DateTimeOffset now) : Cnr.Core.IClock
{
    public DateTimeOffset Now => now;
}
