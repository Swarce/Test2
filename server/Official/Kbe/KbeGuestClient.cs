using Cnr.Services.Kbe;
using Cnr.Official.Guest;
using Cnr.Official;

namespace Cnr.Official.Kbe;

/// <summary>How the game-session step ended (design §6A.9).</summary>
public enum KbeOutcome { OK, KBE_LOGIN_FAILED, KBE_BASEAPP_FAILED, KBE_KICKED, KBE_VERSION, KBE_PROTOCOL, KBE_TIMEOUT, NO_TOKEN,
    /// <summary>The owner stopped the handshake (the live workshop was switched off meanwhile): nothing more was sent.</summary>
    CANCELLED }

/// <summary>The result of the game-session step. Holds the /api token only on OK; nothing else of the session
/// (account name, entity id, avatar id, AvatarData, other LoginExtraData fields, properties) is kept.</summary>
public sealed class KbeResult
{
    public KbeOutcome Outcome { get; init; }
    /// <summary>The numeric server code of 503 / 505 / 517 (nothing else of those answers is kept).</summary>
    public int? Code { get; init; }
    public SessionToken? Token { get; init; }
    public string Detail { get; init; } = "";
    /// <summary>504 never came before alias 23 (accepted, noted).</summary>
    public bool CreatedProxiesMissing { get; init; }
    public int TicksSent { get; init; }
    /// <summary>When the connections were closed (UTC), for "seconds since the disconnect" in the decision file; null
    /// when the baseapp connection is held.</summary>
    public DateTimeOffset? ClosedUtc { get; init; }
    /// <summary>Hold mode (design §K, D6): the baseapp connection, still open, in the gate's keep-alive phase.</summary>
    public KbeHeldConnection? Held { get; init; }
}

/// <summary>
/// The guest's game-session handshake (design §6A.3 steps 4-7; guest_kbe §9.2):
/// <c>connect loginapp -> hello(4) -> 521 -> login(3) -> 502 -> close -> connect baseapp -> hello(200) -> 521 ->
/// loginBaseapp(202) -> [504] [511 ...] -> 506 alias 23 -> token -> seal and close</c>; with <c>hold</c> (the phone,
/// design §K, D6) the baseapp connection is NOT closed at alias 23: the gate enters its keep-alive phase (only the
/// stock tick can be sent from then on) and the connection is handed over (<see cref="KbeResult.Held"/>) to
/// <see cref="KbeKeepAlive"/>. A cancelled <c>ct</c> or a gate sealed by the owner ends the step as CANCELLED.
/// Every server frame is framed by the 63-entry table and skipped undecoded unless it is 521, 502, 503, 504 (only the
/// entity id is kept), 505, 517, 522, 523 or a 506 whose alias is 23; 511 and AvatarData are never decoded. Only
/// LoginExtraData field 3 is read, with a minimal protobuf scan. A bare tick is sent only when the gate's run-level
/// spacing allows one (more than 15 s since the run's last tick or the loginapp connect); the whole step has a 30 s
/// deadline from the loginapp connect. There is no retry and no reconnect.
/// All sends go through <see cref="KbeGate"/>, which can express only the six handshake ids.
/// </summary>
public sealed class KbeGuestClient(KbeGate gate, Func<DateTimeOffset> clock, TextWriter log,
    Func<TimeSpan, CancellationToken, Task>? delay = null, bool hold = false)
{
    private KbeHeldConnection? _held;
    private const byte AliasOnConnectInitSuccessNew = 23; // Avatar client method utype 146 (V, avatar table)
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? ((d, ct) => Task.Delay(d, ct));
    private DateTimeOffset _deadline;
    private int _ticks;
    private readonly Dictionary<KbeChannel, Task<int>> _pending = new();

    private sealed class Stop(KbeOutcome outcome, string detail, int? code = null) : Exception(detail)
    {
        public KbeOutcome Outcome { get; } = outcome;
        public int? Code { get; } = code;
    }

    public async Task<KbeResult> RunAsync(CancellationToken ct)
    {
        try
        {
            return await RunCore(ct).ConfigureAwait(false);
        }
        catch (Exception e) when (gate.Sealed && _held == null || ct.IsCancellationRequested)
        {
            // the owner sealed the gate or cancelled (live switched off during the handshake): nothing more is sent
            gate.Seal();
            log.WriteLine($"      game session: CANCELLED: stopped by the owner ({e.GetType().Name})");
            return new KbeResult { Outcome = KbeOutcome.CANCELLED, Detail = "stopped by the owner during the handshake", TicksSent = _ticks, ClosedUtc = clock() };
        }
        catch (Stop s)
        {
            gate.Seal();
            log.WriteLine($"      game session: {s.Outcome}{(s.Code is int c ? " code=" + c : "")}: {s.Message}");
            return new KbeResult { Outcome = s.Outcome, Code = s.Code, Detail = s.Message, TicksSent = _ticks, ClosedUtc = clock() };
        }
        catch (Exception e) when (e is KbeProtocolError or KbeShort or FormatException or OverflowException)
        {
            gate.Seal();
            string why = e is KbeShort ? "a frame body is shorter than its fields" : e.Message;
            log.WriteLine($"      game session: KBE_PROTOCOL: {why}");
            return new KbeResult { Outcome = KbeOutcome.KBE_PROTOCOL, Detail = why, TicksSent = _ticks, ClosedUtc = clock() };
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or KbeConnectFailed or System.Net.Sockets.SocketException)
        {
            gate.Seal();
            log.WriteLine($"      game session: KBE_TIMEOUT: {e.Message}");
            return new KbeResult { Outcome = KbeOutcome.KBE_TIMEOUT, Detail = "connection failed or lost: " + e.Message, TicksSent = _ticks, ClosedUtc = clock() };
        }
        finally
        {
            if (_held == null) gate.Seal();
            foreach (var t in _pending.Values) _ = t.ContinueWith(x => _ = x.Exception, TaskScheduler.Default);
        }
    }

    private async Task<KbeResult> RunCore(CancellationToken ct)
    {
        // ---- K1 loginapp
        KbeChannel la;
        try { la = await gate.OpenLoginappAsync(ct).ConfigureAwait(false); }
        catch (KbeConnectFailed e) { throw new Stop(KbeOutcome.KBE_TIMEOUT, "loginapp: " + e.Message); }
        _deadline = clock() + GuestConstants.KbeDeadline;
        log.WriteLine("      game session: loginapp connected (address from the router, not shown); hello");
        await gate.SendHelloAsync(la, ct).ConfigureAwait(false);
        await ExpectHelloCb(la, ct).ConfigureAwait(false);
        log.WriteLine("      game session: loginapp onHelloCB; login (clientType 7, LoginReq, fixed user)");
        await gate.SendLoginAsync(la, ct).ConfigureAwait(false);

        string ip; ushort port;
        while (true)
        {
            var f = await NextAsync(la, ct).ConfigureAwait(false);
            if (f.Id == KbeFrames.OnLoginSuccessfully)
            {
                var r = new KbeReader(f.Body, 0, f.Body.Length);
                r.Str(); ip = r.Str(); port = r.U16(); r.Blob(); // accountName (kept by the channel), baseappIP, port, serverdatas
                if (la.LoginSuccessName == null) throw new Stop(KbeOutcome.KBE_PROTOCOL, "onLoginSuccessfully: the account name is not printable ASCII (1-64)");
                break;
            }
            if (f.Id == KbeFrames.OnLoginFailed) throw new Stop(KbeOutcome.KBE_LOGIN_FAILED, "onLoginFailed", U16(f));
            CommonStops(f);
            Skip(f);
        }
        la.Dispose(); // the stock client resets the loginapp connection before it connects to the baseapp (V)
        log.WriteLine("      game session: loginapp onLoginSuccessfully; loginapp closed");

        // ---- K2 baseapp
        KbeEndpoint ep;
        try { ep = gate.BaseappEndpoint(ip, port); }
        catch (GateRefused g) { throw new Stop(KbeOutcome.KBE_PROTOCOL, g.Reason); }
        KbeChannel ba;
        try { ba = await gate.OpenBaseappAsync(ep, ct).ConfigureAwait(false); }
        catch (KbeConnectFailed e) { throw new Stop(KbeOutcome.KBE_TIMEOUT, "baseapp: " + e.Message); }
        log.WriteLine("      game session: baseapp connected (address from onLoginSuccessfully, not shown); hello");
        await gate.SendHelloAsync(ba, ct).ConfigureAwait(false);
        await ExpectHelloCb(ba, ct).ConfigureAwait(false);
        log.WriteLine("      game session: baseapp onHelloCB; loginBaseapp");
        await gate.SendLoginBaseappAsync(ba, ct).ConfigureAwait(false);

        int? eid = null;
        while (true)
        {
            var f = await NextAsync(ba, ct).ConfigureAwait(false);
            switch (f.Id)
            {
                case KbeFrames.OnCreatedProxies:
                {
                    var r = new KbeReader(f.Body, 0, f.Body.Length);
                    r.U64(); eid = r.I32(); // the entity type string is not needed
                    log.WriteLine($"      game session: onCreatedProxies ({f.Body.Length} bytes)");
                    continue;
                }
                case KbeFrames.OnLoginBaseappFailed: throw new Stop(KbeOutcome.KBE_BASEAPP_FAILED, "onLoginBaseappFailed", U16(f));
                case KbeFrames.OnRemoteMethodCall:
                {
                    var r = new KbeReader(f.Body, 0, f.Body.Length);
                    int target = r.I32();
                    byte alias = r.U8();
                    if (alias != AliasOnConnectInitSuccessNew || (eid is int e && e != target))
                    {
                        log.WriteLine($"      game session: skipped onRemoteMethodCall alias {alias} ({f.Body.Length} bytes)");
                        continue;
                    }
                    r.U64(); r.U64();   // avatarId, now: discarded
                    r.Blob();           // AvatarData: skipped undecoded, never stored
                    var extra = r.Blob(); // LoginExtraData: only field 3 is read
                    var token = TokenField(extra);
                    if (token != null && hold)
                    {
                        // D6: keep the connection; from here only the stock keep-alive tick can be sent on it
                        gate.EnterKeepAlive(ba);
                        _pending.Remove(ba, out var pendingRead);
                        _held = new KbeHeldConnection(gate, ba, pendingRead, eid);
                        log.WriteLine($"      game session: onConnectInitSuccessNew; {token}; connection held open (keep-alive only)");
                        return new KbeResult { Outcome = KbeOutcome.OK, Detail = "token received; connection held", Token = token,
                            CreatedProxiesMissing = eid == null, TicksSent = _ticks, Held = _held };
                    }
                    gate.Seal();        // nothing more can be sent; both connections are closed now
                    var closed = clock();
                    if (token == null)
                        return Done(KbeOutcome.NO_TOKEN, "onConnectInitSuccessNew came without LoginExtraData field 3", null, eid == null, closed);
                    log.WriteLine($"      game session: onConnectInitSuccessNew; {token}; disconnected at once");
                    return Done(KbeOutcome.OK, "token received", token, eid == null, closed);
                }
                case KbeFrames.OnRemoteMethodCallOptimized:
                    log.WriteLine($"      game session: skipped onRemoteMethodCallOptimized ({f.Body.Length} bytes)");
                    continue;
            }
            CommonStops(f);
            Skip(f);
        }
    }

    private KbeResult Done(KbeOutcome o, string detail, SessionToken? token, bool noProxies, DateTimeOffset closed) =>
        new() { Outcome = o, Detail = detail, Token = token, CreatedProxiesMissing = noProxies, TicksSent = _ticks, ClosedUtc = closed };

    private async Task ExpectHelloCb(KbeChannel ch, CancellationToken ct)
    {
        while (true)
        {
            var f = await NextAsync(ch, ct).ConfigureAwait(false);
            if (f.Id == KbeFrames.OnHelloCB) return;
            CommonStops(f);
            Skip(f);
        }
    }

    private static void CommonStops(KbeFrame f)
    {
        if (f.Id is KbeFrames.OnVersionNotMatch or KbeFrames.OnScriptVersionNotMatch)
            throw new Stop(KbeOutcome.KBE_VERSION, f.Name);
        if (f.Id == KbeFrames.OnKicked) throw new Stop(KbeOutcome.KBE_KICKED, "onKicked", U16(f));
    }

    private void Skip(KbeFrame f) => log.WriteLine($"      game session: skipped {f.Name} ({f.Id}, {f.Body.Length} bytes)");

    private static int U16(KbeFrame f) => new KbeReader(f.Body, 0, f.Body.Length).U16();

    /// <summary>LoginExtraData field 3 (string), by a minimal protobuf scan; null when missing, empty or not a valid
    /// token.</summary>
    internal static SessionToken? TokenField(byte[] extra)
    {
        string? v = null;
        foreach (var f in StrictProto.ReadLenient(extra))
            if (f.Number == 3 && f.Wire == 2) v = System.Text.Encoding.UTF8.GetString(f.Bytes!);
        return SessionToken.TryCreate(v, out var t) ? t : null;
    }

    /// <summary>The next frame that is not a tick answer, honouring the deadline and sending a bare tick when one is
    /// due. One read is outstanding per connection at a time.</summary>
    private async Task<KbeFrame> NextAsync(KbeChannel ch, CancellationToken ct)
    {
        while (true)
        {
            if (ch.TryTakeFrame(out var f))
            {
                if (f!.Id == KbeFrames.OnAppActiveTickCB) continue;
                return f;
            }
            if (!_pending.TryGetValue(ch, out var read)) _pending[ch] = read = ch.FillAsync(ct);
            var now = clock();
            if (now >= _deadline) throw new Stop(KbeOutcome.KBE_TIMEOUT, $"no token within {GuestConstants.KbeDeadline.TotalSeconds:0} s");
            var untilTick = gate.UntilTickAllowed();
            if (untilTick < TimeSpan.Zero && !read.IsCompleted)
            {
                await gate.SendTickAsync(ch, ct).ConfigureAwait(false);
                _ticks++;
                continue;
            }
            if (!read.IsCompleted)
            {
                // wait for bytes, the next tick or the deadline, whichever comes first (no timer when bytes are there)
                var wait = _deadline - now;
                if (untilTick >= TimeSpan.Zero && untilTick + TimeSpan.FromMilliseconds(1) < wait) wait = untilTick + TimeSpan.FromMilliseconds(1);
                using var dcts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var d = _delay(wait, dcts.Token);
                var done = await Task.WhenAny(read, d).ConfigureAwait(false);
                if (done != read)
                {
                    ct.ThrowIfCancellationRequested();
                    continue;
                }
                dcts.Cancel();
            }
            _pending.Remove(ch);
            if (await read.ConfigureAwait(false) == 0) throw new Stop(KbeOutcome.KBE_TIMEOUT, $"the {ch.Role} closed the connection");
        }
    }
}
