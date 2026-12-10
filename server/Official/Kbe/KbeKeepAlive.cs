using System.Net.Sockets;
using Cnr.Official.Guest;
using Cnr.Services.Kbe;

namespace Cnr.Official.Kbe;

/// <summary>Why a held game session ended (design §K.4.1, checker C4/C10/C11).</summary>
public enum HeldCloseReason
{
    // our closes: the token is dropped with the session
    Idle, LiveOff, Stopped, MaxLifetime, Stalled, Internal, TokenRefused, TokenDied,
    // server-ended closes: the token is kept until it is refused (checker C4)
    EOF, Kicked, TickTimeout, Protocol, InboundCap, EntityDestroyed,
}

public static class HeldCloseReasons
{
    /// <summary>True when the server (or the network) ended the session; false for our own closes.</summary>
    public static bool ServerEnded(this HeldCloseReason r) =>
        r is HeldCloseReason.EOF or HeldCloseReason.Kicked or HeldCloseReason.TickTimeout or HeldCloseReason.Protocol
            or HeldCloseReason.InboundCap or HeldCloseReason.EntityDestroyed;
}

/// <summary>
/// The guest's baseapp connection, still open after alias 23 (design §K.4.1 hand-over): the gate in its keep-alive
/// phase, the channel, the read that was outstanding at the hand-over (if any, so there are never two concurrent reads
/// on one stream) and the proxy's entity id from 504 (memory only, never logged). Only <see cref="KbeKeepAlive"/>
/// reads or writes it from here on; <see cref="Close"/> discards it without a pump.
/// </summary>
public sealed class KbeHeldConnection
{
    internal KbeHeldConnection(KbeGate gate, KbeChannel baseapp, Task<int>? pendingRead, int? proxyId)
    {
        Gate = gate; Baseapp = baseapp; PendingRead = pendingRead; ProxyId = proxyId;
    }

    internal KbeGate Gate { get; }
    internal KbeChannel Baseapp { get; }
    internal Task<int>? PendingRead { get; }
    internal int? ProxyId { get; }

    /// <summary>Seal the gate and close the connection (an owner that does not keep it).</summary>
    public void Close()
    {
        Gate.Seal();
        PendingRead?.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
    }
}

/// <summary>What the pump needs from its owner; no WorkshopLive type, so the Official library stays self-contained.</summary>
public sealed record KeepAliveHooks
{
    /// <summary>The monotonic clock (the phone: Stopwatch; tests: a virtual clock).</summary>
    public required Func<TimeSpan> Mono { get; init; }
    /// <summary>The pump's wait (the phone: Task.Delay; tests: a virtual timer).</summary>
    public required Func<TimeSpan, CancellationToken, Task> Delay { get; init; }
    /// <summary>Non-null: live traffic is not allowed any more (kill switch, settings, end of life, process off) and the
    /// session closes as <see cref="HeldCloseReason.LiveOff"/>.</summary>
    public required Func<string?> StopReason { get; init; }
    /// <summary>Monotonic time of the last workshop activity (the idle close counts from it).</summary>
    public required Func<TimeSpan> LastActivity { get; init; }
    /// <summary>The detail of an idle close (null or no hook: "no workshop use for 120 s").</summary>
    public Func<string?>? IdleDetail { get; init; }
    public Action<string>? Log { get; init; }
    /// <summary>Called once from the pump when it has ended (whoever closed it).</summary>
    public Action<KeepAliveSummary>? Closed { get; init; }
}

/// <summary>The close summary of one held session (no token, address, account name or entity id in it).</summary>
public sealed record KeepAliveSummary(HeldCloseReason Reason, string Detail, TimeSpan OpenFor, int Ticks, int Acks,
    TimeSpan? LastAckAgo, long InboundFrames, long InboundBytes, string TopIds);

/// <summary>
/// The held game session (design §K.4.1, user decision D6): one pump task per held connection, the ONLY code that reads
/// or writes it after the hand-over. It sends nothing but the stock keep-alive (the bare tick <c>CE 00</c>, through the
/// gate's keep-alive phase, 16 s after the run's previous tick) and reads and DISCARDS everything the server pushes,
/// undecoded and never answered, so the server's send queue to us stays drained. It closes the connection:
/// <list type="bullet">
/// <item>Idle: 2 minutes after the last workshop activity; MaxLifetime: after 4 hours; LiveOff: when the owner's
/// switches forbid live traffic (polled at least every 5 s; the owner also closes at once on a switch change);</item>
/// <item>TickTimeout: the previous tick got no 47 by the time the next one is due (the stock "Receive appTick timeout!"
/// rule, including its 1 s slack); Kicked: 517; EntityDestroyed: 512 / 508 for the guest's own entity; Protocol: 522 /
/// 523, an id outside the 63-entry table, a malformed or over-cap frame; InboundCap: over 1 MiB in 60 s or 64 MiB in
/// all; EOF: the server closed or the connection broke;</item>
/// <item>Stalled: the pump woke far later than planned (the app was frozen); Internal: the gate refused a tick (never
/// retried, so the loop cannot spin).</item>
/// </list>
/// Every interval is measured on the injected monotonic clock; every wait is at least 50 ms and the losing timer of
/// each wait is cancelled. <see cref="Close"/> is non-blocking and may run on any thread (it seals the gate, which
/// closes the socket at once); <see cref="CloseAsync"/> also waits for the pump, bounded. NativeAOT-safe: no
/// reflection, no crypto. Expected; to be confirmed on a device.
/// </summary>
public sealed class KbeKeepAlive
{
    private const int LoggedDiscards = 10;

    private readonly KbeGate _gate;
    private readonly KbeChannel _ba;
    private readonly KeepAliveHooks _hooks;
    private readonly int? _proxyId;
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource _signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _countsLock = new();
    private readonly Dictionary<ushort, int> _counts = new();
    private readonly TimeSpan _opened;

    private Task<int>? _read;
    private volatile Task? _delayTask;
    private volatile bool _parked;
    private int _parkSeq;
    private long _processedBytes;
    private int _closeState;
    private HeldCloseReason _reason;
    private string _detail = "";
    private TimeSpan _lastTick, _lastAck, _windowStart;
    private long _windowBytes, _inboundBytes, _frames;
    private int _ticks, _acks, _discardsLogged, _delayCalls;

    private KbeKeepAlive(KbeHeldConnection held, KeepAliveHooks hooks)
    {
        _gate = held.Gate; _ba = held.Baseapp; _hooks = hooks; _proxyId = held.ProxyId; _read = held.PendingRead;
        _opened = hooks.Mono();
        _lastTick = _gate.RunLastTickMono;                                      // stock: one _lastTickTime per login
        _lastAck = _ba.LastAckMono > _ba.ConnectedMono ? _ba.LastAckMono : _ba.ConnectedMono; // onConnectTo_baseapp_callback
        _windowStart = _opened;
        Completion = Task.Run(PumpAsync);
    }

    /// <summary>Start the pump on a held connection (the gate must be in its keep-alive phase).</summary>
    public static KbeKeepAlive Start(KbeHeldConnection held, KeepAliveHooks hooks)
    {
        if (!held.Gate.KeepAlive) throw new GateRefused("the held connection's gate is not in the keep-alive phase");
        return new KbeKeepAlive(held, hooks);
    }

    /// <summary>Completes when the pump has ended and <see cref="KeepAliveHooks.Closed"/> has run.</summary>
    public Task Completion { get; }
    public bool Closing => Volatile.Read(ref _closeState) != 0;
    public int Ticks => Volatile.Read(ref _ticks);
    public int Acks => Volatile.Read(ref _acks);
    public TimeSpan OpenedMono => _opened;
    public TimeSpan LastAckMono { get { lock (_countsLock) return _lastAck; } }
    public long InboundBytes => Interlocked.Read(ref _inboundBytes);
    public long InboundFrames => Interlocked.Read(ref _frames);
    /// <summary>How often the pump has waited (tests: no busy loop).</summary>
    public int DelayCalls => Volatile.Read(ref _delayCalls);
    /// <summary>Discarded frames per id (a snapshot).</summary>
    public IReadOnlyDictionary<ushort, int> DiscardedById { get { lock (_countsLock) return new Dictionary<ushort, int>(_counts); } }

    /// <summary>
    /// Tests on a virtual clock: true when the pump is parked on its wait with nothing to do - its timer and read are
    /// pending, no close is signalled, and <paramref name="quiet"/> (given the bytes the pump has processed) says the
    /// stream has delivered nothing beyond them - and it did not unpark meanwhile.
    /// </summary>
    internal bool IsSettled(Func<long, bool> quiet)
    {
        int seq = Volatile.Read(ref _parkSeq);
        if (!_parked) return false;
        if (_delayTask is not { IsCompleted: false } || _read is not { IsCompleted: false } || _signal.Task.IsCompleted) return false;
        if (!quiet(Interlocked.Read(ref _processedBytes))) return false;
        return _parked && Volatile.Read(ref _parkSeq) == seq;
    }

    /// <summary>Close the session (non-blocking, idempotent, any thread): the first reason wins; the gate is sealed,
    /// which closes the socket at once; the pump ends at its next step.</summary>
    public void Close(HeldCloseReason reason, string detail)
    {
        lock (_countsLock)
        {
            // the reason is in place before Closing turns true, so a pump that sees Closing reports this reason
            if (Volatile.Read(ref _closeState) != 0) return;
            _reason = reason; _detail = detail;
            Volatile.Write(ref _closeState, 1);
        }
        _gate.Seal();
        _signal.TrySetResult();
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary><see cref="Close"/>, then wait for the pump (at most <paramref name="bound"/>).</summary>
    public async Task CloseAsync(HeldCloseReason reason, string detail, TimeSpan bound)
    {
        Close(reason, detail);
        try { await Completion.WaitAsync(bound).ConfigureAwait(false); }
        catch (TimeoutException) { }
    }

    private void Log(string line) { try { _hooks.Log?.Invoke(line); } catch (Exception) { } }

    private async Task PumpAsync()
    {
        try { await LoopAsync().ConfigureAwait(false); }
        catch (Exception e) { Close(HeldCloseReason.Internal, $"pump error ({e.GetType().Name})"); }
        finally
        {
            _parked = false;
            _gate.Seal();
            var r = _read;
            if (r != null) _ = r.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
            if (Volatile.Read(ref _closeState) == 0) Close(HeldCloseReason.Internal, "the pump ended");
            KeepAliveSummary s = Summary();
            try { _hooks.Closed?.Invoke(s); } catch (Exception) { }
        }
    }

    private KeepAliveSummary Summary()
    {
        var now = _hooks.Mono();
        string top;
        HeldCloseReason reason;
        string detail;
        lock (_countsLock)
        {
            top = string.Join(", ", _counts.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).Take(5)
                .Select(kv => $"{KbeFrames.Name(kv.Key)} ({kv.Key}) x{kv.Value}"));
            reason = _reason; detail = _detail;
        }
        TimeSpan? lastAck = Acks > 0 ? now - LastAckMono : null;
        return new KeepAliveSummary(reason, detail, now - _opened, Ticks, Acks, lastAck, InboundFrames, InboundBytes, top);
    }

    private async Task LoopAsync()
    {
        var ct = _cts.Token;
        // C11: the bytes that came after alias 23 in the handshake's last read are inbound traffic of this session too
        Interlocked.Add(ref _inboundBytes, _ba.Buffered);
        if (_read == null)                          // a read handed over still owns the reader until it completes
        {
            if (!Drain()) return;
            Interlocked.Exchange(ref _processedBytes, _ba.BytesRead);
        }
        while (true)
        {
            if (Closing) return;
            var now = _hooks.Mono();
            if (_hooks.StopReason() is { } why) { Close(HeldCloseReason.LiveOff, why); return; }
            var activity = _hooks.LastActivity();
            if (activity < _opened) activity = _opened;
            if (now - activity >= GuestConstants.WorkshopIdleClose)
            {
                string? detail = null;
                try { detail = _hooks.IdleDetail?.Invoke(); } catch (Exception) { }
                Close(HeldCloseReason.Idle, detail ?? $"no workshop use for {GuestConstants.WorkshopIdleClose.TotalSeconds:0} s");
                return;
            }
            if (now - _opened >= GuestConstants.SessionMaxLifetime)
            {
                Close(HeldCloseReason.MaxLifetime, $"open for {GuestConstants.SessionMaxLifetime.TotalHours:0} hours");
                return;
            }
            if (now - _lastTick >= GuestConstants.KbeKeepAliveInterval)
            {
                if (LastAckMono < _lastTick - GuestConstants.KbeTickAckSlack)
                {
                    Close(HeldCloseReason.TickTimeout, "the previous tick got no onAppActiveTickCB (the stock client drops such a connection too)");
                    return;
                }
                try { await _gate.SendKeepAliveTickAsync(_ba, ct).ConfigureAwait(false); }
                catch (GateRefused g)
                {
                    Close(HeldCloseReason.Internal, "the gate refused the keep-alive tick: " + g.Reason);
                    return;
                }
                catch (Exception e) when (e is IOException or ObjectDisposedException or SocketException or OperationCanceledException)
                {
                    if (!Closing) Close(HeldCloseReason.EOF, "the connection broke on a write");
                    return;
                }
                _lastTick = _hooks.Mono();
                Interlocked.Increment(ref _ticks);
                now = _lastTick;
            }

            var wake = Min(Min(_lastTick + GuestConstants.KbeKeepAliveInterval, activity + GuestConstants.WorkshopIdleClose),
                Min(_opened + GuestConstants.SessionMaxLifetime, now + GuestConstants.KbePumpPoll));
            var wait = wake - now;
            if (wait < GuestConstants.KbePumpMinWait) wait = GuestConstants.KbePumpMinWait;

            _read ??= _ba.FillAsync(ct);
            using (var dcts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                var delay = _hooks.Delay(wait, dcts.Token);
                Interlocked.Increment(ref _delayCalls);
                _delayTask = delay;
                Interlocked.Increment(ref _parkSeq);
                _parked = true;
                await Task.WhenAny(_read, delay, _signal.Task).ConfigureAwait(false);
                _parked = false;
                dcts.Cancel();                       // the losing timer does not linger (C10)
                _ = delay.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
            }
            if (Closing) return;

            // C10: a stall first (the app was frozen or the phone slept): close before looking at bytes or acks
            var after = _hooks.Mono();
            var late = after - (now + wait);
            var allowed = wait + wait > GuestConstants.KbeStallMin ? wait + wait : GuestConstants.KbeStallMin;
            if (late > allowed)
            {
                Close(HeldCloseReason.Stalled, $"the pump woke {late.TotalSeconds:0} s late (the app was frozen or the phone asleep)");
                return;
            }
            if (!_read.IsCompleted) continue;
            int n;
            try { n = await _read.ConfigureAwait(false); }
            catch (KbeProtocolError e) { Close(HeldCloseReason.Protocol, e.Message); return; }
            catch (Exception e) when (e is IOException or ObjectDisposedException or SocketException or OperationCanceledException)
            {
                if (!Closing) Close(HeldCloseReason.EOF, "the connection broke");
                return;
            }
            _read = null;
            if (n == 0) { Close(HeldCloseReason.EOF, "the server closed the connection"); return; }
            if (!CountInbound(n, after)) return;
            if (!Drain()) return;
            Interlocked.Exchange(ref _processedBytes, _ba.BytesRead);
        }
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private bool CountInbound(int n, TimeSpan now)
    {
        long total = Interlocked.Add(ref _inboundBytes, n);
        if (now - _windowStart >= GuestConstants.KbeInboundWindow) { _windowStart = now; _windowBytes = 0; }
        _windowBytes += n;
        if (_windowBytes > GuestConstants.KbeInboundWindowCap)
        {
            Close(HeldCloseReason.InboundCap, $"more than {GuestConstants.KbeInboundWindowCap >> 20} MiB pushed within {GuestConstants.KbeInboundWindow.TotalSeconds:0} s");
            return false;
        }
        if (total > GuestConstants.KbeInboundSessionCap)
        {
            Close(HeldCloseReason.InboundCap, $"more than {GuestConstants.KbeInboundSessionCap >> 20} MiB pushed in this session");
            return false;
        }
        return true;
    }

    /// <summary>The frames whose bodies the pump reads (everything else is discarded without decoding).</summary>
    private static bool Keep(ushort id) => id is KbeFrames.OnAppActiveTickCB or KbeFrames.OnKicked or KbeFrames.OnScriptVersionNotMatch
        or KbeFrames.OnVersionNotMatch or OnEntityDestroyed or OnEntityLeaveWorld;

    private const ushort OnEntityLeaveWorld = 508, OnEntityDestroyed = 512;

    /// <summary>Consume every complete frame: 47 is the tick answer, 517 / 522 / 523 / 512-or-508 for our own entity end
    /// the session, everything else is counted by id and discarded, never answered.</summary>
    private bool Drain()
    {
        try
        {
            while (_ba.TryTakeOrSkip(Keep, out var f, out var id, out var len))
            {
                Interlocked.Increment(ref _frames);
                if (f == null) { Discarded(id, len); continue; }
                switch (f.Id)
                {
                    case KbeFrames.OnAppActiveTickCB:
                    {
                        var at = _hooks.Mono();
                        lock (_countsLock) _lastAck = at;
                        Interlocked.Increment(ref _acks);
                        if (Ticks > 0)
                            Log($"game session: tick {Ticks} sent (open {(_lastTick - _opened).TotalSeconds:0} s); ack {(at - _lastTick).TotalMilliseconds:0} ms");
                        break;
                    }
                    case KbeFrames.OnKicked:
                        Close(HeldCloseReason.Kicked, "onKicked code " + new KbeReader(f.Body, 0, f.Body.Length).U16());
                        return false;
                    case KbeFrames.OnScriptVersionNotMatch or KbeFrames.OnVersionNotMatch:
                        Close(HeldCloseReason.Protocol, f.Name);
                        return false;
                    default: // 512 / 508: fixed 4 bytes, the entity id
                    {
                        int eid = new KbeReader(f.Body, 0, f.Body.Length).I32();
                        if (_proxyId is int own && own == eid)
                        {
                            Close(HeldCloseReason.EntityDestroyed, $"{f.Name} for the guest's own entity (the server ended the game session)");
                            return false;
                        }
                        Discarded(f.Id, f.Body.Length);
                        break;
                    }
                }
            }
            return true;
        }
        catch (Exception e) when (e is KbeProtocolError or KbeShort)
        {
            Close(HeldCloseReason.Protocol, e is KbeShort ? "a frame body is shorter than its fields" : e.Message);
            return false;
        }
    }

    private void Discarded(ushort id, long len)
    {
        lock (_countsLock) _counts[id] = _counts.TryGetValue(id, out var c) ? c + 1 : 1;
        if (_discardsLogged < LoggedDiscards)
        {
            _discardsLogged++;
            Log($"game session: discarded {KbeFrames.Name(id)} ({id}, {len} bytes; never answered)");
        }
    }
}
