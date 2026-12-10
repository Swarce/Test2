using Cnr.Official;
using Cnr.Official.Guest;
using Cnr.Official.Kbe;
using Cnr.Services.Kbe;
using Cnr.Tests.Workshop.Fakes;
using static Cnr.Tests.Workshop.Fakes.SyntheticUgc;

namespace Cnr.Tests.Workshop;

/// <summary>
/// Design §K / §K checker (user decision D6): the held game session below the WorkshopLive layer - the gate's keep-alive
/// phase and the pump (<see cref="KbeKeepAlive"/>) - against <see cref="FakeKbe"/> (frames from our own server's KBE
/// encoders in the recorded SHAPE, synthetic values) on a VIRTUAL monotonic clock. No socket, no live call.
/// </summary>
public sealed class KeepAlivePumpTests : IDisposable
{
    private static readonly DateTimeOffset Today = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan S16 = GuestConstants.KbeKeepAliveInterval;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cnr-keepalive-test-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTime _time = new(Today);
    private readonly List<string> _log = new();
    private KbeKeepAlive? _pump;
    private FakeKbeStream? _stream;
    private KeepAliveSummary? _closed;
    private bool _alwaysActive = true;
    private TimeSpan _activity;

    public KeepAlivePumpTests() { _time.AfterAdvance = Settle; }

    public void Dispose()
    {
        _time.AfterAdvance = null;
        _pump?.Close(HeldCloseReason.Stopped, "test end");
        _pump?.Completion.Wait(TimeSpan.FromSeconds(5));
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private sealed record Held(FakeKbe Kbe, FakeKbeStream Stream, KbeHeldConnection Conn, GuestLoginResult R);

    /// <summary>One guest login in hold mode through the library (L1 through the gated transport, then the handshake).</summary>
    private async Task<Held> HoldAsync(Action<FakeKbe>? kbe = null)
    {
        var fake = new FakeOfficial();
        var k = new FakeKbe { Mono = _time.Monotonic };
        kbe?.Invoke(k);
        Directory.CreateDirectory(_dir);
        var guest = GuestIdentity.Create(SyntheticGuest.BusinessId, Today, new CountingRandom());
        var budget = new RunBudget(guest, () => false, _time.Clock, () => guest.Save(_dir), loginSlots: 8);
        var gate = new SendGate(GatePolicy.Live(), Front);
        gate.UseSession(() => null, new GuestLoginRule(guest, budget));
        var router = DefaultRouter();
        gate.AcceptRouter(router);
        var transport = new GatedTransport(gate, fake, new RateLimiter(_time.Clock, _time.Delay));
        var sw = new StringWriter();
        var r = await new GuestLogin(_dir, guest, budget, transport, k, _time.Clock, sw, _time.Delay, hold: true, monotonic: _time.Monotonic)
            .RunAsync(router, [], CancellationToken.None);
        Assert.Null(r.Outcome);
        Assert.NotNull(r.Kbe!.Held);
        Assert.False(File.Exists(Path.Combine(_dir, SessionStore.FileName)));      // hold mode stores no token
        Assert.Contains("held open", sw.ToString());
        Assert.True(k.Streams[0].Disposed);                                         // the loginapp is closed
        Assert.False(k.Streams[1].Disposed);                                        // the baseapp is held
        return new Held(k, k.Streams[1], r.Kbe.Held!, r);
    }

    private KbeKeepAlive Start(Held h, Func<string?>? stop = null)
    {
        _activity = _time.Mono;
        _stream = h.Stream;
        _pump = KbeKeepAlive.Start(h.Conn, new KeepAliveHooks
        {
            Mono = _time.Monotonic,
            Delay = _time.Sleep,
            StopReason = stop ?? (() => null),
            LastActivity = () => _alwaysActive ? _time.Mono : _activity,
            Log = l => { lock (_log) _log.Add(l); },
            Closed = s => _closed = s,
        });
        Settle();
        return _pump;
    }

    private void Settle()
    {
        var p = _pump; var st = _stream;
        if (p == null || st == null) return;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!p.Completion.IsCompleted && !p.IsSettled(n => st.Pending == 0 && st.Delivered == n))
        {
            if (sw.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("the pump did not settle");
            Thread.Sleep(1);
        }
    }

    private void Push(byte[] bytes) { _stream!.Push(bytes); Settle(); }

    private void Ended(HeldCloseReason reason)
    {
        Assert.True(_pump!.Completion.Wait(TimeSpan.FromSeconds(5)));
        Assert.Equal(reason, _closed!.Reason);
        Assert.True(_stream!.Disposed);
    }

    private static int[] AfterHandshake(FakeKbe k) => k.Received.Skip(4).Select(x => (int)x.Id).ToArray();

    // ------------------------------------------------------------------ the gate's keep-alive phase

    [Fact]
    public async Task In_keep_alive_the_gate_accepts_only_CE_00_on_the_held_connection_at_the_stock_pace()
    {
        var h = await HoldAsync();
        var gate = h.Conn.Gate;
        var ba = h.Conn.Baseapp;
        Assert.True(gate.KeepAlive);
        var tick = KbeGate.TickFrame(KbeRole.Baseapp);
        Assert.Equal(new byte[] { 0xCE, 0x00 }, tick);
        _time.Advance(TimeSpan.FromSeconds(15));                                     // exactly 15 s: not yet
        Assert.Throws<GateRefused>(() => gate.Check(ba, tick));
        _time.Advance(TimeSpan.FromMilliseconds(10));
        gate.Check(ba, tick);
        // every other id, as a bare id and with a zero length, and every extra byte is refused
        for (int id = 0; id <= ushort.MaxValue; id++)
        {
            if (id == KbeGate.BaseappTick) continue;
            var bare = new byte[] { (byte)id, (byte)(id >> 8) };
            Assert.Throws<GateRefused>(() => gate.Check(ba, bare));
            Assert.Throws<GateRefused>(() => gate.Check(ba, [bare[0], bare[1], 0, 0]));
        }
        Assert.Throws<GateRefused>(() => gate.Check(ba, [0xCE, 0x00, 0x00]));
        Assert.Throws<GateRefused>(() => gate.Check(ba, KbeGate.HelloFrame(KbeRole.Baseapp)));
        Assert.Throws<GateRefused>(() => gate.Check(ba, KbeGate.TickFrame(KbeRole.Loginapp)));
        // the loginapp (closed) and the handshake sends are refused for good; EnterKeepAlive is once only
        await Assert.ThrowsAsync<GateRefused>(() => gate.SendLoginBaseappAsync(ba, CancellationToken.None));
        Assert.Throws<GateRefused>(() => gate.EnterKeepAlive(ba));
        // the typed tick goes out, and a second one within 15 s is refused
        await gate.SendKeepAliveTickAsync(ba, CancellationToken.None);
        Assert.Equal(KbeGate.BaseappTick, h.Kbe.Received[^1].Id);
        _time.Advance(TimeSpan.FromSeconds(14));
        await Assert.ThrowsAsync<GateRefused>(() => gate.SendKeepAliveTickAsync(ba, CancellationToken.None));
        Assert.Equal(new ushort[] { 4, 3, 200, 202, 206 }, gate.SentIds.ToArray());
        Assert.Empty(h.Kbe.Unexpected);
        gate.Seal();
        _time.Advance(TimeSpan.FromSeconds(30));
        Assert.Throws<GateRefused>(() => gate.Check(ba, tick));
        Assert.True(h.Stream.Disposed);
    }

    [Fact]
    public async Task Random_bytes_never_pass_the_keep_alive_gate()
    {
        var h = await HoldAsync();
        _time.Advance(TimeSpan.FromSeconds(20));
        var rnd = new Random(1234);
        for (int i = 0; i < 20000; i++)
        {
            var b = new byte[rnd.Next(1, 12)];
            rnd.NextBytes(b);
            if (b.Length == 2 && b[0] == 0xCE && b[1] == 0) continue;
            Assert.Throws<GateRefused>(() => h.Conn.Gate.Check(h.Conn.Baseapp, b));
        }
    }

    [Fact]
    public async Task EnterKeepAlive_needs_the_baseapp_login_and_this_gates_own_open_connection()
    {
        // a handshake that never sees alias 23: the gate is sealed (no hold) and nothing can enter the phase
        var fake = new FakeOfficial();
        var k = new FakeKbe { BaseappBurst = [] };
        Directory.CreateDirectory(_dir);
        var guest = GuestIdentity.Create(SyntheticGuest.BusinessId, Today, new CountingRandom());
        var budget = new RunBudget(guest, () => false, _time.Clock, () => { }, loginSlots: 8);
        budget.ConsumeL1();
        var gate = new KbeGate(DefaultRouter().SessionTargets!, budget, guest, k, _time.Clock, _time.Monotonic);
        Assert.True(AccountToken.TryCreate(SyntheticGuest.AccountToken, out var at));
        gate.BindAccountLogin(at!, SyntheticGuest.CreateTime);
        var la = await gate.OpenLoginappAsync(CancellationToken.None);
        Assert.Throws<GateRefused>(() => gate.EnterKeepAlive(la));                          // not the baseapp
        await gate.SendHelloAsync(la, CancellationToken.None);
        await la.FillAsync(CancellationToken.None);
        Assert.True(la.TryTakeFrame(out _));
        await gate.SendLoginAsync(la, CancellationToken.None);
        await la.FillAsync(CancellationToken.None);
        Assert.True(la.TryTakeFrame(out _));                                               // 502
        var ba = await gate.OpenBaseappAsync(gate.BaseappEndpoint("baseapp.example", 20014), CancellationToken.None);
        Assert.Throws<GateRefused>(() => gate.EnterKeepAlive(ba));                          // before hello / 521 / loginBaseapp
        await gate.SendHelloAsync(ba, CancellationToken.None);
        await ba.FillAsync(CancellationToken.None);
        Assert.True(ba.TryTakeFrame(out _));
        Assert.Throws<GateRefused>(() => gate.EnterKeepAlive(ba));                          // before loginBaseapp
        await gate.SendLoginBaseappAsync(ba, CancellationToken.None);
        var other = (await HoldAsync()).Conn.Baseapp;
        Assert.Throws<GateRefused>(() => gate.EnterKeepAlive(other));                       // a foreign channel
        gate.EnterKeepAlive(ba);
        Assert.True(la.Closed);
        Assert.Throws<GateRefused>(() => gate.EnterKeepAlive(ba));                          // twice
        Assert.Throws<GateRefused>(() => gate.Check(ba, KbeGate.HelloFrame(KbeRole.Baseapp)));
    }

    // ------------------------------------------------------------------ the pump

    [Fact]
    public async Task Ten_minutes_of_browsing_send_only_bare_ticks_every_16_seconds()
    {
        var h = await HoldAsync();
        var t0 = h.Conn.Gate.RunLastTickMono;                     // the run's tick base: the loginapp connect
        var pump = Start(h);
        _time.Run(TimeSpan.FromMinutes(10));
        Assert.False(pump.Closing);
        var expected = new List<TimeSpan>();
        for (var t = t0 + S16; t <= _time.Mono; t += S16) expected.Add(t);
        Assert.Equal(expected, h.Kbe.TickTimes);                  // first at +16 s, then every 16 s (+-0)
        Assert.True(expected.Count >= 37);
        Assert.Empty(h.Kbe.Unexpected);
        Assert.All(AfterHandshake(h.Kbe), id => Assert.Equal(206, id));
        Assert.Equal(4 + expected.Count, h.Kbe.Received.Count);
        Assert.Equal(expected.Count, pump.Ticks);
        Assert.True(pump.Acks >= expected.Count);
        lock (_log) Assert.Contains(_log, l => l.StartsWith("game session: tick 1 sent", StringComparison.Ordinal) && l.Contains("ack 0 ms"));
        Assert.True(pump.DelayCalls < 1000, $"{pump.DelayCalls} waits");
    }

    [Fact]
    public async Task The_session_closes_two_minutes_after_the_last_activity_and_leaves_nothing_running()
    {
        var h = await HoldAsync();
        _alwaysActive = false;
        var pump = Start(h);
        var start = _time.Mono;
        _time.Run(TimeSpan.FromSeconds(60)); _activity = _time.Mono;
        _time.Run(TimeSpan.FromSeconds(40)); _activity = _time.Mono;
        _time.Run(TimeSpan.FromSeconds(119));
        Assert.False(pump.Closing);
        Assert.Equal(start + TimeSpan.FromSeconds(219), _time.Mono);
        _time.Run(TimeSpan.FromSeconds(1));
        Ended(HeldCloseReason.Idle);
        int ticks = h.Kbe.TickTimes.Count, frames = h.Kbe.Received.Count;
        _time.Run(TimeSpan.FromMinutes(2));
        Assert.Equal(ticks, h.Kbe.TickTimes.Count);
        Assert.Equal(frames, h.Kbe.Received.Count);
        Assert.Equal(0, _time.PendingTimers);
    }

    [Fact]
    public async Task Pushes_are_drained_undecoded_and_never_answered()
    {
        var h = await HoldAsync();
        var pump = Start(h);
        h.Kbe.Chunk = 1;                                          // split at every byte boundary
        var burst = new List<byte>();
        burst.AddRange(FakeKbe.Var(KbeMsg.Client_onUpdatePropertys, KbeMsg.UpdatePropertys(FakeKbe.Eid, true, [(13, KbeMsg.StringProp("Synthetic", 64))])));
        burst.AddRange(FakeKbe.Var(KbeMsg.Client_onRemoteMethodCall, KbeMsg.RemoteMethodCall(FakeKbe.Eid, true, 79, [1, 2, 3])));
        burst.AddRange(FakeKbe.Var(9, [7, 0, 0, 0, 5]));
        burst.AddRange(FakeKbe.Var(507, new byte[30]));
        burst.AddRange(FakeKbe.Fixed(12, new byte[12]));
        burst.AddRange(FakeKbe.Var(KbeMsg.Client_onRemoteMethodCall, new byte[70_000], extended: true));
        burst.AddRange(FakeKbe.Fixed(512, [9, 0, 0, 0]));          // another entity: discarded
        Push(burst.ToArray());
        h.Kbe.Chunk = 0;                                          // coalesced from here on
        for (int i = 0; i < 600; i++)
        {
            h.Stream.Push(FakeKbe.Var(KbeMsg.Client_onUpdatePropertys, new byte[40]));
            _time.Run(TimeSpan.FromSeconds(1));
            Assert.True(h.Conn.Baseapp.Buffered <= KbeFrameReader.ReadChunk + 8);
        }
        Assert.False(pump.Closing);
        var c = pump.DiscardedById;
        Assert.Equal(601, c[511]);
        Assert.Equal(2, c[506]);
        Assert.Equal(1, c[9]);
        Assert.Equal(1, c[507]);
        Assert.Equal(1, c[12]);
        Assert.Equal(1, c[512]);
        Assert.All(AfterHandshake(h.Kbe), id => Assert.Equal(206, id));
        Assert.Empty(h.Kbe.Unexpected);
    }

    [Fact]
    public async Task A_push_flood_over_the_inbound_cap_closes_the_session()
    {
        var h = await HoldAsync();
        Start(h);
        var frame = FakeKbe.Var(KbeMsg.Client_onUpdatePropertys, new byte[16_000]);
        var all = new List<byte>();
        for (int i = 0; i < 80; i++) all.AddRange(frame);         // ~1.25 MiB within a second
        Push(all.ToArray());
        Ended(HeldCloseReason.InboundCap);
    }

    [Fact]
    public async Task A_server_that_stops_acking_is_dropped_at_the_next_tick_like_the_stock_client_does()
    {
        var h = await HoldAsync();
        var t0 = h.Conn.Gate.RunLastTickMono;
        h.Kbe.AnswerTicks = false;
        var pump = Start(h);
        _time.Run(t0 + TimeSpan.FromSeconds(31) - _time.Mono);
        Assert.False(pump.Closing);
        Assert.Single(h.Kbe.TickTimes);
        _time.Run(TimeSpan.FromSeconds(1));
        Ended(HeldCloseReason.TickTimeout);
        Assert.Single(h.Kbe.TickTimes);                           // no second tick
    }

    public static TheoryData<string, HeldCloseReason> ServerEnds => new()
    {
        { "kick", HeldCloseReason.Kicked },
        { "fin", HeldCloseReason.EOF },
        { "reset", HeldCloseReason.EOF },
        { "unknown id", HeldCloseReason.Protocol },
        { "over cap", HeldCloseReason.Protocol },
        { "version", HeldCloseReason.Protocol },
        { "own entity destroyed", HeldCloseReason.EntityDestroyed },
        { "own entity left", HeldCloseReason.EntityDestroyed },
    };

    [Theory]
    [MemberData(nameof(ServerEnds))]
    public async Task Server_ends_close_the_session_with_their_reason(string what, HeldCloseReason reason)
    {
        var h = await HoldAsync();
        Start(h);
        switch (what)
        {
            case "kick": Push(FakeKbe.Fixed(517, FakeKbe.U16Body(3))); break;
            case "fin": h.Stream.CloseFromServer(); Settle(); break;
            case "reset": h.Stream.Reset(); Settle(); break;
            case "unknown id": Push(FakeKbe.Bare(600)); break;
            case "over cap": Push([0xFA, 0x01, 0xFF, 0xFF, 0x00, 0x00, 0x50, 0x00]); break;   // 506, extended length 5 MiB
            case "version": Push(FakeKbe.Var(523, [])); break;
            case "own entity destroyed": Push(FakeKbe.Fixed(512, [FakeKbe.Eid, 0, 0, 0])); break;
            case "own entity left": Push(FakeKbe.Fixed(508, [FakeKbe.Eid, 0, 0, 0])); break;
        }
        Ended(reason);
        Assert.True(reason.ServerEnded());
        if (what == "kick") Assert.Contains("code 3", _closed!.Detail);
        Assert.All(AfterHandshake(h.Kbe), id => Assert.Equal(206, id));
    }

    [Fact]
    public async Task A_tick_the_gate_refuses_closes_the_session_without_a_busy_loop()
    {
        var h = await HoldAsync();
        var t0 = h.Conn.Gate.RunLastTickMono;
        var pump = Start(h);
        _time.Run(t0 + TimeSpan.FromSeconds(15.5) - _time.Mono);
        await h.Conn.Gate.SendKeepAliveTickAsync(h.Conn.Baseapp, CancellationToken.None);   // someone else ticked first
        Settle();
        _time.Run(TimeSpan.FromSeconds(1));
        Ended(HeldCloseReason.Internal);
        Assert.Contains("refused", _closed!.Detail);
        Assert.True(pump.DelayCalls < 20, $"{pump.DelayCalls} waits");
        Assert.Single(h.Kbe.TickTimes);
    }

    [Fact]
    public async Task A_frozen_app_is_closed_as_Stalled()
    {
        var h = await HoldAsync();
        Start(h);
        _time.Advance(TimeSpan.FromMinutes(3));                   // the cached-app freezer: one big jump
        Ended(HeldCloseReason.Stalled);
        Assert.False(HeldCloseReason.Stalled.ServerEnded());
    }

    [Fact]
    public async Task Frames_that_arrive_only_after_a_handshake_tick_are_read_once_and_handed_over_without_a_read()
    {
        // the baseapp stays quiet after loginBaseapp until the handshake's first tick (> 15 s on the virtual clock), then
        // sends the whole burst; the fake completes the outstanding read inside that write, so the read has finished
        // before the handshake looks for frames again
        byte[] burst = FakeKbe.DefaultBurst(SyntheticGuest.ApiToken).SelectMany(b => b).ToArray();
        var h = await HoldAsync(k =>
        {
            k.BaseappBurst = [];
            k.InlineReads = true;
            k.OnClientFrame = (_, id) => { if (id == KbeGate.BaseappTick) k.Streams[1].Push(burst); };
        });
        Assert.NotNull(h.R.Token);
        Assert.Equal(new ushort[] { 4, 3, 200, 202, 206 }, h.R.KbeFramesSent);
        Assert.Null(h.Conn.PendingRead);                          // every handshake byte came through an awaited read
        var pump = Start(h);
        Assert.Equal(2, pump.InboundBytes);                       // only the tick's 47 followed alias 23 (not the burst again)
        Assert.False(pump.Closing);
    }

    [Fact]
    public async Task An_owner_close_from_another_thread_reaches_the_summary_with_its_reason_and_detail()
    {
        var h = await HoldAsync();
        var pump = Start(h);
        await Task.Run(() => pump.Close(HeldCloseReason.LiveOff, "switched off by the owner"));
        Ended(HeldCloseReason.LiveOff);
        Assert.Equal("switched off by the owner", _closed!.Detail);
    }

    [Fact]
    public async Task The_owners_switch_closes_the_session_at_the_next_poll_and_Close_is_immediate()
    {
        var h = await HoldAsync();
        string? off = null;
        var pump = Start(h, () => off);
        _time.Run(TimeSpan.FromSeconds(3));
        off = "switched off by the test";
        _time.Run(GuestConstants.KbePumpPoll);
        Ended(HeldCloseReason.LiveOff);

        var h2 = await HoldAsync();
        var p2 = Start(h2);
        p2.Close(HeldCloseReason.Stopped, "test");
        Assert.True(h2.Stream.Disposed);                          // the socket closes before Close returns
        await p2.CloseAsync(HeldCloseReason.Idle, "second close is ignored", TimeSpan.FromSeconds(5));
        Assert.True(p2.Completion.IsCompleted);
        Assert.Equal(HeldCloseReason.Stopped, _closed!.Reason);
        _ = pump;
    }

    [Fact]
    public void A_4_MiB_legal_push_is_discarded_without_allocating_its_size()
    {
        var r = new KbeFrameReader();
        var header = new byte[] { 0xFF, 0x01, 0xFF, 0xFF, 0x00, 0x00, 0x40, 0x00 };       // 511, extended length 4 MiB
        r.Append(header);
        Assert.True(r.TryReadOrSkip(_ => false, out var f, out var id, out var len));
        Assert.Null(f);
        Assert.Equal(511, id);
        Assert.Equal(4L << 20, len);
        var chunk = new byte[KbeFrameReader.ReadChunk];
        int maxBuffered = 0;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < (4 << 20) / chunk.Length; i++)
        {
            r.Append(chunk);
            maxBuffered = Math.Max(maxBuffered, r.Buffered);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 64 * 1024, $"{allocated} bytes allocated");
        Assert.Equal(0, maxBuffered);
        Assert.Equal(0, r.Skipping);
        r.Append(FakeKbe.Bare(47));
        Assert.True(r.TryRead(out var next));
        Assert.Equal(47, next!.Id);
    }

    [Fact]
    public void The_keep_alive_and_the_guest_session_are_NativeAOT_safe()
    {
        // no .NET crypto, no reflection emit / activation, no socket of their own (the connector is handed in)
        foreach (var asm in new[] { typeof(KbeKeepAlive).Assembly.Location, typeof(Cnr.WorkshopLive.GuestSession).Assembly.Location })
        {
            var refs = NoWriteBuildableTests.TypeRefNames(asm);
            Assert.DoesNotContain(refs, r => r.StartsWith("System.Security.Cryptography.", StringComparison.Ordinal));
            Assert.DoesNotContain(refs, r => r.StartsWith("System.Reflection.Emit", StringComparison.Ordinal));
            Assert.DoesNotContain("System.Activator", refs);
        }
        Assert.DoesNotContain(nameof(KbeKeepAlive), NoWriteBuildableTests.NewObjSites(typeof(KbeKeepAlive).Assembly.Location, "Socket"));
        Assert.Empty(NoWriteBuildableTests.NewObjSites(typeof(Cnr.WorkshopLive.GuestSession).Assembly.Location, "TcpKbeConnector"));
    }
}
