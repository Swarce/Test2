using System.Text;
using Cnr.Official;
using Cnr.Official.Guest;
using Cnr.Official.Kbe;
using Cnr.Services.Kbe;
using Cnr.Tests.Workshop.Fakes;
using static Cnr.Tests.Workshop.Fakes.SyntheticUgc;

namespace Cnr.Tests.Workshop;

/// <summary>
/// Design §6A.5 (checked on the final bytes): the HTTP gate's rule L1 and token rule, and the game-session gate
/// (<see cref="KbeGate"/>): six handshake ids, order, once-only, canonical frames, sealing. Fakes only.
/// </summary>
public sealed class GuestGateTests : IDisposable
{
    private static readonly DateTimeOffset Today = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cnr-guestgate-test-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTime _time = new(Today);

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private const string R = "0123456789abcdef0123456789abcdef";

    private (GuestIdentity, TokenBox, RunBudget) Guest(bool kbeDone = false)
    {
        var g = GuestIdentity.ForTest(R, SyntheticGuest.BusinessId, Today, kbeDone);
        var s = new TokenBox();
        return (g, s, new RunBudget(g, () => s.Value != null, _time.Clock, () => { }));
    }

    private static byte[] L1Body(string id = R, bool country = true, bool autoCreate = true, string? token = null,
        string biz = SyntheticGuest.BusinessId, int extraField = 0, string typeUrl = "type.googleapis.com/riovox.protocol.account.client.LoginReq")
    {
        var greet = new ProtoWriter(); greet.OptString(3, biz);
        var l = new ProtoWriter();
        l.OptString(2, id); l.OptString(3, id); l.OptBool(5, autoCreate);
        if (country) l.OptVarint(6, 1);
        l.OptString(7, id); l.OptVarint(8, 2); l.LenField(9, greet.ToArray()); l.OptString(10, "GOOGLEPLAY");
        if (extraField != 0) l.OptVarint(extraField, 1);
        var any = new ProtoWriter(); any.OptString(1, typeUrl); any.LenField(2, l.ToArray());
        var req = new ProtoWriter(); req.OptString(1, token); req.LenField(2, any.ToArray());
        return req.ToArray();
    }

    // ------------------------------------------------------------------ rule L1

    [Fact]
    public void L1_the_canonical_bodies_are_223_and_221_bytes_and_pass()
    {
        var (g, _, b) = Guest();
        Assert.Equal(GuestRequests.FirstLaunchLength, GuestRequests.Body(g).Length);
        Assert.Equal(L1Body(), GuestRequests.Body(g));
        new GuestLoginRule(g, b).Check(GuestRequests.Body(g));
        Assert.Equal(1, b.LoginsThisRun);
        var (g2, _, b2) = Guest(kbeDone: true);
        Assert.Equal(GuestRequests.SignInLength, GuestRequests.Body(g2).Length);
        Assert.Equal(L1Body(country: false), GuestRequests.Body(g2));
        new GuestLoginRule(g2, b2).Check(GuestRequests.Body(g2));
    }

    public static TheoryData<string, byte[]> BadL1 => new()
    {
        { "a token field", L1Body(token: "tok") },
        { "autoCreate false (the ReLogin shape)", L1Body(autoCreate: false) },
        { "another R", L1Body(id: "ffffffffffffffffffffffffffffffff") },
        { "the sign-in shape before the first KBE login", L1Body(country: false) },
        { "another Greetings channel", L1Body(biz: "00000000000000000000000000000000") },
        { "an extra field (idp, mrData ...)", L1Body(extraField: 11) },
        { "another type_url", L1Body(typeUrl: "type.googleapis.com/riovox.protocol.account.client.CreateAccountReq") },
        { "garbage", [0x0a, 0x03, 0x01] },
    };

    [Theory]
    [MemberData(nameof(BadL1))]
    public void L1_refuses_every_other_body(string why, byte[] body)
    {
        var (g, _, b) = Guest();
        var e = Assert.ThrowsAny<Exception>(() => new GuestLoginRule(g, b).Check(body));
        Assert.True(e is GateRefused or FormatException, why);
        Assert.Equal(0, b.LoginsThisRun);
    }

    [Fact]
    public void L1_only_once_per_budget_slot_and_never_with_a_token_held_or_an_unusable_guest()
    {
        var (g, _, b) = Guest();
        var rule = new GuestLoginRule(g, b);
        rule.Check(GuestRequests.Body(g));
        Assert.Throws<GateRefused>(() => rule.Check(GuestRequests.Body(g)));

        var (g2, s2, b2) = Guest();
        Assert.True(SessionToken.TryCreate("stored-token", out var t));
        s2.Value = t;
        Assert.Throws<GateRefused>(() => new GuestLoginRule(g2, b2).Check(GuestRequests.Body(g2)));

        var (g3, _, b3) = Guest();
        g3.MarkUnusable("Account_Lock", Today);
        Assert.Throws<GateRefused>(() => new GuestLoginRule(g3, b3).Check(GuestRequests.Body(g3)));
    }

    [Fact]
    public void The_HTTP_gate_sends_L1_only_with_an_attached_session_and_only_to_FRONTEND()
    {
        var (g, s, b) = Guest();
        var probe = new SendGate(GatePolicy.Probe(null), Front);
        probe.AcceptRouter(DefaultRouter());
        var l1 = GuestRequests.ReqLogin(probe.Targets!.Frontend, g);
        Assert.False(probe.Allows(l1, out var why));
        Assert.Contains("L1 is not enabled", why);
        Assert.Throws<InvalidOperationException>(() => probe.UseSession(() => null, new GuestLoginRule(g, b)));

        var gate = new SendGate(GatePolicy.Live(), Front);
        gate.UseSession(() => s.Value, new GuestLoginRule(g, b));
        Assert.False(gate.Allows(l1, out why)); // no router answer yet
        gate.AcceptRouter(DefaultRouter());
        var elsewhere = l1 with { Url = "https://gateway.example:16001" + GuestConstants.ReqLoginPath };
        Assert.False(gate.Allows(elsewhere, out _));
        var otherAccount = l1 with { Url = gate.Targets!.Frontend.Origin + "/api/account/ReqCreateAccount" };
        Assert.False(gate.Allows(otherAccount, out _));
        Assert.True(gate.Allows(l1, out why), why);
        Assert.Equal(1, b.LoginsThisRun);
    }

    // ------------------------------------------------------------------ token rule

    [Fact]
    public void Reads_carry_exactly_the_session_token_under_a_session_policy_and_none_under_the_probe()
    {
        var (g, s, b) = Guest();
        var gate = new SendGate(GatePolicy.Live(), Front);
        gate.UseSession(() => s.Value, new GuestLoginRule(g, b));
        gate.AcceptRouter(DefaultRouter());
        var fe = gate.Targets!.Frontend;
        Assert.False(gate.Allows(OfficialRequests.GetShareFileRank(fe, UserFileType.Weapon, RankType.Hot, SubRankType.All, 0, 0, 12), out var why));
        Assert.Contains("no session token", why);
        Assert.True(SessionToken.TryCreate("tok-a", out var a));
        Assert.True(SessionToken.TryCreate("tok-b", out var other));
        s.Value = a;
        Assert.True(gate.Allows(OfficialRequests.GetShareFileRank(fe, UserFileType.Weapon, RankType.Hot, SubRankType.All, 0, 0, 12, token: a), out why), why);
        Assert.False(gate.Allows(OfficialRequests.GetShareFileRank(fe, UserFileType.Weapon, RankType.Hot, SubRankType.All, 0, 0, 12, token: other), out _));
        Assert.False(gate.Allows(OfficialRequests.GetShareFileRank(fe, UserFileType.Weapon, RankType.Hot, SubRankType.All, 0, 0, 12), out _));
        // never on a GET or the router body (those are pinned), and the probe refuses any token
        var probe = new SendGate(GatePolicy.Probe(null), Front);
        probe.AcceptRouter(DefaultRouter());
        Assert.False(probe.Allows(OfficialRequests.GetShareFileRank(fe, UserFileType.Weapon, RankType.Hot, SubRankType.All, 0, 0, 12, token: a), out _));
    }

    [Fact]
    public void The_daily_cap_reads_the_clock_once_so_a_wall_clock_step_back_cannot_break_it()
    {
        var g = GuestIdentity.ForTest(R, SyntheticGuest.BusinessId, Today);
        g.RecordLogin(Today - TimeSpan.FromHours(24.5));
        for (int i = 0; i < GuestConstants.LoginsPer24h - 1; i++) g.RecordLogin(Today - TimeSpan.FromHours(2));
        // the first clock read is "now"; every later one sees an NTP step back of one hour, which would pull the oldest
        // login into the window: the denial must be judged on one reading (15 logins in the 24 hours before it)
        int reads = 0;
        var b = new RunBudget(g, () => false, () => reads++ == 0 ? Today : Today - TimeSpan.FromHours(1), () => { });
        Assert.Null(b.LoginDenial);
    }

    [Fact]
    public void A_token_prints_only_its_length()
    {
        Assert.True(SessionToken.TryCreate("tok-a", out var t));
        Assert.Equal("token: present (5 chars)", t!.ToString());
    }

    [Fact]
    public void An_old_session_file_is_deleted_without_being_read()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, SessionStore.FileName);
        File.WriteAllText(path, "not even JSON");                 // an older build's file, whatever is in it
        Assert.True(SessionStore.DeleteStoredFile(_dir));
        Assert.False(File.Exists(path));
        Assert.False(SessionStore.DeleteStoredFile(_dir));        // nothing there any more
    }

    // ------------------------------------------------------------------ KbeGate

    private async Task<(KbeGate Gate, KbeChannel Loginapp, FakeKbe Fake)> OpenGate()
    {
        var (g, _, b) = Guest();
        b.ConsumeL1();
        var targets = DefaultRouter().SessionTargets!;
        var fake = new FakeKbe { HelloReply = [] }; // the server stays quiet: the test drives the frames
        var gate = new KbeGate(targets, b, g, fake, _time.Clock);
        Assert.True(AccountToken.TryCreate(SyntheticGuest.AccountToken, out var at));
        gate.BindAccountLogin(at!, SyntheticGuest.CreateTime);
        var la = await gate.OpenLoginappAsync(CancellationToken.None);
        return (gate, la, fake);
    }

    [Fact]
    public async Task KbeGate_refuses_any_id_outside_the_six_and_ids_of_the_other_server()
    {
        var (gate, la, _) = await OpenGate();
        foreach (ushort id in new ushort[] { 301, 302, 205, 55, 25, 26, 2, 6, 11, 48, 51, 204, 5, 7, 207, 208, 200, 202, 206 })
        {
            var w = new KbeWriter(); w.U16(id); w.U16(0);
            Assert.Throws<GateRefused>(() => gate.Check(la, w.ToArray()));
        }
    }

    [Fact]
    public async Task KbeGate_enforces_order_once_only_and_canonical_frames()
    {
        var (gate, la, fake) = await OpenGate();
        var hello = KbeGate.HelloFrame(KbeRole.Loginapp);
        var (g, _, _) = Guest();
        Assert.True(AccountToken.TryCreate(SyntheticGuest.AccountToken, out var at));
        var login = KbeGate.LoginFrame(g, at!, SyntheticGuest.CreateTime);
        Assert.Throws<GateRefused>(() => gate.Check(la, login));             // login before hello
        Assert.Throws<GateRefused>(() => gate.Check(la, KbeGate.TickFrame(KbeRole.Loginapp))); // tick before hello
        var tampered = (byte[])hello.Clone(); tampered[^2] ^= 1;
        Assert.Throws<GateRefused>(() => gate.Check(la, tampered));
        await gate.SendHelloAsync(la, CancellationToken.None);
        Assert.Throws<GateRefused>(() => gate.Check(la, hello));             // hello twice
        Assert.Throws<GateRefused>(() => gate.Check(la, login));             // login before onHelloCB
        Assert.True(AccountToken.TryCreate("another-account-token", out var other));
        Assert.Throws<GateRefused>(() => gate.Check(la, KbeGate.LoginFrame(g, other!, SyntheticGuest.CreateTime)));
        _time.Advance(TimeSpan.FromSeconds(10));
        Assert.Throws<GateRefused>(() => gate.Check(la, KbeGate.TickFrame(KbeRole.Loginapp))); // within 15 s
        _time.Advance(TimeSpan.FromSeconds(6));
        gate.Check(la, KbeGate.TickFrame(KbeRole.Loginapp));
        Assert.Throws<GateRefused>(() => gate.OpenLoginappAsync(CancellationToken.None).GetAwaiter().GetResult());
        await Assert.ThrowsAsync<GateRefused>(() => gate.OpenBaseappAsync(gate.BaseappEndpoint("baseapp.example", 20014), CancellationToken.None));
        Assert.Equal(new ushort[] { 4 }, fake.Received.Select(x => x.Id).ToArray());
    }

    [Fact]
    public async Task KbeGate_after_Seal_nothing_more_can_be_sent_and_the_connections_are_closed()
    {
        var (gate, la, fake) = await OpenGate();
        gate.Seal();
        Assert.True(fake.Streams.All(s => s.Disposed));
        Assert.Throws<GateRefused>(() => gate.Check(la, KbeGate.HelloFrame(KbeRole.Loginapp)));
        await Assert.ThrowsAsync<GateRefused>(() => gate.SendHelloAsync(la, CancellationToken.None));
    }

    [Fact]
    public async Task The_game_session_needs_this_runs_account_login_first()
    {
        var (g, s, b) = Guest();
        var gate = new KbeGate(DefaultRouter().SessionTargets!, b, g, new FakeKbe(), _time.Clock);
        await Assert.ThrowsAsync<GateRefused>(() => gate.OpenLoginappAsync(CancellationToken.None)); // nothing bound
        Assert.True(AccountToken.TryCreate(SyntheticGuest.AccountToken, out var at));
        gate.BindAccountLogin(at!, 0);
        await Assert.ThrowsAsync<GateRefused>(() => gate.OpenLoginappAsync(CancellationToken.None)); // no L1 in the budget
        Assert.Throws<GateRefused>(() => gate.BindAccountLogin(at!, 0));
    }

    [Fact]
    public void The_baseapp_destination_must_be_public_and_KBE_PROXY_replaces_the_502_address()
    {
        var (g, _, b) = Guest();
        var gate = new KbeGate(DefaultRouter().SessionTargets!, b, g, new FakeKbe(), _time.Clock);
        Assert.Equal("kbe-proxy.example:20013", gate.BaseappEndpoint("203.0.113.9", 20099).ToString());
        var noProxy = RouterReply.Parse(RouterReplyBytes(1, Group(0, "1", "product",
            [new("FRONTEND", 2, FrontendHost, FrontendPort), new("S3", 2, S3Address, 443), new("KBE", 3, "kbe.example", 20013)]))).SessionTargets!;
        var gate2 = new KbeGate(noProxy, b, g, new FakeKbe(), _time.Clock);
        Assert.Equal("baseapp.example:20014", gate2.BaseappEndpoint("baseapp.example", 20014).ToString());
        foreach (var bad in new[] { "127.0.0.1", "10.0.0.1", "192.168.0.2", "169.254.1.1", "localhost", "box.local" })
            Assert.Throws<GateRefused>(() => gate2.BaseappEndpoint(bad, 20014));
        Assert.Throws<GateRefused>(() => gate2.BaseappEndpoint("baseapp.example", 0));
    }

    [Fact]
    public void The_frame_reader_handles_partial_coalesced_and_extended_frames_and_refuses_unknown_ids()
    {
        var reader = new KbeFrameReader(cap: 1 << 20);
        var big = new byte[70_000];
        var bytes = FakeKbe.Var(506, big, extended: true).Concat(FakeKbe.Bare(47)).Concat(FakeKbe.Fixed(505, [1, 0])).ToArray();
        var frames = new List<KbeFrame>();
        foreach (var b in bytes)
        {
            reader.Append([b]);
            while (reader.TryRead(out var f)) frames.Add(f!);
        }
        Assert.Equal(new ushort[] { 506, 47, 505 }, frames.Select(f => f.Id).ToArray());
        Assert.Equal(70_000, frames[0].Body.Length);
        var bad = new KbeFrameReader();
        bad.Append(FakeKbe.Bare(600));
        Assert.Throws<KbeProtocolError>(() => bad.TryRead(out _));
        var capped = new KbeFrameReader(cap: 1000);
        capped.Append(FakeKbe.Var(506, new byte[2000]).AsSpan(0, 8));
        Assert.Throws<KbeProtocolError>(() => capped.TryRead(out _));
    }

    [Fact]
    public void A_frame_at_the_cap_may_arrive_in_one_read_with_the_start_of_the_next_frames()
    {
        // F2: only a single frame over the cap is refused; the read that completes a legal frame at the cap can also
        // carry the next frames' first bytes (KbeChannel appends up to ReadChunk bytes at once).
        var reader = new KbeFrameReader(cap: 1000);
        var bytes = FakeKbe.Var(506, new byte[1000]).ToList();
        for (int i = 0; i < 1500; i++) bytes.AddRange(FakeKbe.Bare(47));
        bytes.AddRange(FakeKbe.Var(506, new byte[10]).Take(3));        // a partial next frame at the end of the read
        Assert.True(bytes.Count <= KbeFrameReader.ReadChunk);
        reader.Append(bytes.ToArray());
        var frames = new List<KbeFrame>();
        while (reader.TryRead(out var f)) frames.Add(f!);
        Assert.Equal(1501, frames.Count);
        Assert.Equal(1000, frames[0].Body.Length);
        Assert.Equal(3, reader.Buffered);
        // a full read on top of an unfinished frame at the cap is still accepted ...
        var near = new KbeFrameReader(cap: 1000);
        near.Append(FakeKbe.Var(506, new byte[1000]).AsSpan(0, 1003));
        Assert.False(near.TryRead(out _));
        var tail = new byte[KbeFrameReader.ReadChunk];
        tail[0] = 0;                                                 // the last body byte of the frame, then id 47 frames
        for (int i = 1; i + 1 < tail.Length; i += 2) { tail[i] = 47; tail[i + 1] = 0; }
        near.Append(tail);
        int n = 0;
        while (near.TryRead(out _)) n++;
        Assert.Equal(1 + (KbeFrameReader.ReadChunk - 1) / 2, n);
        // ... while one frame over the cap is refused, and an over-long append is a caller error
        var over = new KbeFrameReader(cap: 1000);
        over.Append(FakeKbe.Var(506, new byte[1001]).AsSpan(0, 600));
        Assert.Throws<KbeProtocolError>(() => over.TryRead(out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => new KbeFrameReader().Append(new byte[KbeFrameReader.ReadChunk + 1]));
    }

    [Fact]
    public void The_token_is_read_from_LoginExtraData_field_3_only()
    {
        Assert.Equal(SyntheticGuest.ApiToken.Length, KbeGuestClient.TokenField(SyntheticGuest.LoginExtraData(SyntheticGuest.ApiToken))!.Length);
        Assert.Null(KbeGuestClient.TokenField(SyntheticGuest.LoginExtraData(null)));
        Assert.Null(KbeGuestClient.TokenField(SyntheticGuest.LoginExtraData("bad token with spaces")));
        Assert.True(KbeGuestClient.TokenField(SyntheticGuest.LoginExtraData(SyntheticGuest.ApiToken))!.Matches(Encoding.ASCII.GetBytes(SyntheticGuest.ApiToken)));
    }
}
