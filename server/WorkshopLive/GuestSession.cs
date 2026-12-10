using Cnr.Core;
using Cnr.Official;
using Cnr.Official.Guest;
using Cnr.Official.Kbe;

namespace Cnr.WorkshopLive;

/// <summary>The life of the guest's game session (design §K.4.1).</summary>
public enum GuestSessionState { Closed, Opening, Open }

/// <summary>The three cases of an auth rejection (design §K.4.3 with checker C3/C4).</summary>
public enum TokenRejectClass { REFUSED_FIRST_READ, EXPIRED, DIED_WHILE_OPEN }

/// <summary>What <see cref="LiveSession"/> does after a rejection: one fresh login and one resend, or live off.</summary>
internal readonly record struct RejectDecision(TokenRejectClass Class, string? OffReason);

/// <summary>
/// The long-lived owner of one guest login (design §K.4.1, user decision D6): the state (Closed -> Opening -> Open ->
/// Closed), a generation per Opening, the token (memory only, bound to its generation, with its good-read counts), the
/// workshop activity time, the held connection's pump (<see cref="KbeKeepAlive"/>) and the diagnostics. Closed means no
/// socket, no task, no timer: no work. Opening happens only through <see cref="LiveSession"/>'s login path (a player
/// request that needs a tokened read), never from a timer. The token is dropped on every close of ours (idle, switch
/// off, stop, ...); after a close the SERVER caused (EOF, kick, tick timeout, ...) it is kept, orphaned, until it is
/// refused (checker C4), so no login is made that a refusal did not ask for. Thread-safe: one lock guards the state;
/// nothing under it calls <see cref="LiveState"/>, logs with I/O, awaits or touches a socket (checker C7); closes are
/// non-blocking (the gate seal closes the socket at once) and only <see cref="DisposeAsync"/> waits for the pump.
/// Expected; to be confirmed on a device.
/// </summary>
public sealed class GuestSession : IAsyncDisposable
{
    private readonly object _lock = new();
    private readonly LiveOptions _o;
    private readonly LiveState _state;

    private GuestSessionState _st;
    private int _gen;
    private Held? _token;
    private KbeKeepAlive? _pump;
    private int _pumpGen;
    private KbeGate? _openingGate;
    private CancellationTokenSource? _openingCts;
    private long _lastActivityTicks;
    private TimeSpan _openedAt;
    private HeldCloseReason? _closeReason;
    private string _closeDetail = "";
    private TimeSpan _closedAt, _lastOpenFor;
    private TimeSpan? _heldClosedAt;
    private HeldCloseReason _heldCloseReason;
    private string? _pendingTokenNote;
    private KeepAliveSummary? _lastSummary;
    private bool _prevDroppedEarly;
    private string? _droppedRepeat;
    private bool _lastFirstReadRefused;
    private TimeSpan? _lastDiedAt;
    private bool _diedTriggerPending;
    private int _diedTriggeredGen = -1;
    private bool _disposed;

    /// <summary>The token of one generation with its read history (memory only).</summary>
    private sealed class Held
    {
        public required SessionToken Token { get; init; }
        public required int Generation { get; init; }
        public required TimeSpan Obtained { get; init; }
        public int GoodReads;
        public TimeSpan? FirstGood, LastGood;
        public bool Orphaned;
        public TimeSpan? LastOrphanLog;
    }

    public GuestSession(LiveOptions options, LiveState state)
    {
        _o = options; _state = state;
        _state.Changed += OnSwitchChanged;
    }

    private TimeSpan Now => _o.Monotonic();

    public GuestSessionState State { get { lock (_lock) return _st; } }
    public int Generation { get { lock (_lock) return _gen; } }
    /// <summary>The current pump (tests: settle on the virtual clock), or null.</summary>
    internal KbeKeepAlive? Pump { get { lock (_lock) return _pump; } }
    public HeldCloseReason? LastCloseReason { get { lock (_lock) return _closeReason; } }
    /// <summary>SESSION_DROPPED_REPEAT diagnostic (null when not seen): never an off-switch (checker C2).</summary>
    public string? DroppedRepeat { get { lock (_lock) return _droppedRepeat; } }

    // ------------------------------------------------------------------ activity and the token

    /// <summary>A workshop request of the player (start and end of each live entry point). It only moves the idle
    /// clock: it never opens a session and never sends.</summary>
    public void NoteActivity() => Interlocked.Exchange(ref _lastActivityTicks, Now.Ticks);

    private TimeSpan LastRequest() => TimeSpan.FromTicks(Interlocked.Read(ref _lastActivityTicks));

    /// <summary>
    /// The time the idle close counts from (the hook <see cref="KbeKeepAlive"/> reads; embLIVE2 F1): the last workshop
    /// request, or - with the game-state signal - "now" while the player is in the workshop scene (at most
    /// <see cref="GuestConstants.WorkshopSceneIdleCap"/> after the later of the last request and entering the scene),
    /// and the later of the last request and leaving the scene once they left.
    /// </summary>
    private TimeSpan LastActivity()
    {
        var req = LastRequest();
        if (_o.Presence?.Snapshot() is not { Known: true } p) return req;
        var basis = req > p.Since ? req : p.Since;
        if (!p.InWorkshop) return basis;
        var held = basis + (GuestConstants.WorkshopSceneIdleCap - GuestConstants.WorkshopIdleClose);
        var now = Now;
        return now < held ? now : held;
    }

    /// <summary>The idle-close detail (the pump's log line): why the session counted as idle.</summary>
    private string? IdleDetail()
    {
        string idle = $"no workshop use for {GuestConstants.WorkshopIdleClose.TotalSeconds:0} s";
        if (_o.Presence?.Snapshot() is not { Known: true } p) return idle;
        if (p.InWorkshop)
            return $"in the workshop scene but no workshop request for {GuestConstants.WorkshopSceneIdleCap.TotalMinutes:0} min";
        if (p.Paused) return $"{idle}; the app is in the background ({(Now - p.Since).TotalSeconds:0} s outside the workshop)";
        return $"{idle}; left the workshop {(Now - p.Since).TotalSeconds:0} s ago (game state {p.State})";
    }

    /// <summary>The last close of an OPEN game session (monotonic time and reason), or null when none closed yet.</summary>
    public (TimeSpan At, HeldCloseReason Reason)? LastHeldClose
    {
        get { lock (_lock) return _heldClosedAt is { } at ? (at, _heldCloseReason) : null; }
    }

    /// <summary>
    /// Until when no new account login may start because the official server is still releasing the previous game
    /// session (embLIVE2 F4: <see cref="GuestConstants.ReloginSettle"/> after any close of an open session, except a
    /// close for a refused token, which keeps its "one login and one resend"), or null.
    /// </summary>
    public TimeSpan? SettleUntil()
    {
        lock (_lock)
        {
            if (_heldClosedAt is not { } at || _heldCloseReason is HeldCloseReason.TokenRefused or HeldCloseReason.TokenDied) return null;
            var until = at + GuestConstants.ReloginSettle;
            return Now < until ? until : null;
        }
    }

    /// <summary>The token the next read may carry, with its generation: the Open session's, or an orphaned one after a
    /// server-ended close (until it is refused).</summary>
    public bool TryGetToken(out SessionToken token, out int generation)
    {
        lock (_lock)
        {
            if (_token != null && (_token.Orphaned || (_st == GuestSessionState.Open && _token.Generation == _gen)))
            {
                token = _token.Token; generation = _token.Generation;
                return true;
            }
        }
        token = null!; generation = 0;
        return false;
    }

    public SessionToken? CurrentToken => TryGetToken(out var t, out _) ? t : null;
    public bool HasToken => TryGetToken(out _, out _);

    /// <summary>True while (<paramref name="token"/>, <paramref name="generation"/>) is still the token reads carry.</summary>
    public bool IsCurrent(SessionToken token, int generation) =>
        TryGetToken(out var t, out var g) && ReferenceEquals(t, token) && g == generation;

    /// <summary>A tokened read with this generation's token was accepted.</summary>
    public void NoteGoodRead(SessionToken token, int generation)
    {
        string? line = null;
        lock (_lock)
        {
            var t = _token;
            if (t == null || !ReferenceEquals(t.Token, token) || t.Generation != generation) return;
            var now = Now;
            t.GoodReads++;
            t.FirstGood ??= now - t.Obtained;
            t.LastGood = now - t.Obtained;
            _lastFirstReadRefused = false;                    // the chain of first-read refusals is broken
            if (t.Orphaned && (t.LastOrphanLog is not { } l || now - l >= TimeSpan.FromSeconds(60)))
            {
                t.LastOrphanLog = now;
                line = $"token used after the game session ended ({_closeReason} {(now - _closedAt).TotalSeconds:0} s ago): OK (token age {(now - t.Obtained).TotalSeconds:0} s, good reads {t.GoodReads})";
            }
        }
        if (line != null) Log.Info("live", line);
    }

    // ------------------------------------------------------------------ opening

    /// <summary>Start an Opening (only from the login path, with no token held): a new generation and the cancellation
    /// a close uses to stop the handshake (checker C9).</summary>
    internal (int Generation, CancellationToken Cancel) BeginOpening()
    {
        lock (_lock)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(GuestSession));
            if (_st != GuestSessionState.Closed) throw new InvalidOperationException($"a login while the game session is {_st}");
            _gen++;
            _st = GuestSessionState.Opening;
            _token = null;
            _openingGate = null;
            _openingCts = new CancellationTokenSource();
            return (_gen, _openingCts.Token);
        }
    }

    /// <summary>The login's game-session gate, as soon as it exists, so a close can seal it mid-handshake.</summary>
    internal void RegisterGate(int generation, KbeGate gate)
    {
        lock (_lock)
        {
            if (_st == GuestSessionState.Opening && generation == _gen) { _openingGate = gate; return; }
        }
        gate.Seal();                                            // closed meanwhile: nothing more may leave
    }

    /// <summary>The login of <paramref name="generation"/> finished. True when the session is now Open with its token
    /// and pump; false when it failed or was closed meanwhile (its connection is closed, its token dropped).</summary>
    internal bool CompleteOpening(int generation, GuestLoginResult? result)
    {
        var held = result?.Kbe?.Held;
        bool discard;
        CancellationTokenSource? cts;
        KbeGate? gate = null;
        lock (_lock)
        {
            cts = _openingCts;
            bool mine = _st == GuestSessionState.Opening && generation == _gen && _openingCts != null;
            if (mine) { gate = _openingGate; _openingCts = null; _openingGate = null; }
            else cts = null;
            if (mine && result is { Outcome: null, Token: { } token } && held != null && !_disposed)
            {
                var now = Now;
                _st = GuestSessionState.Open;
                _token = new Held { Token = token, Generation = generation, Obtained = now };
                _openedAt = now;
                Interlocked.Exchange(ref _lastActivityTicks, now.Ticks);
                if (_diedTriggerPending) { _diedTriggeredGen = generation; _diedTriggerPending = false; }
                int gen = generation;
                _pumpGen = gen;
                _pump = KbeKeepAlive.Start(held, new KeepAliveHooks
                {
                    Mono = _o.Monotonic,
                    Delay = _o.KeepAliveDelay,
                    StopReason = () => _state.Allowed(out var why) ? null : why,
                    LastActivity = LastActivity,
                    IdleDetail = IdleDetail,
                    Log = line => Log.Info("live", line),
                    Closed = s => OnPumpClosed(gen, s),
                });
                discard = false;
            }
            else
            {
                if (mine) _st = GuestSessionState.Closed;
                discard = true;
            }
        }
        cts?.Dispose();
        if (discard)
        {
            // a failed login (also one that threw after the handshake handed its connection over, with no result here)
            // leaves nothing open: the gate seal closes every connection of that login at once
            gate?.Seal();
            if (held != null)
            {
                held.Close();
                Log.Info("live", "a guest login finished after its game session was closed: its connection is closed and its token dropped");
            }
        }
        return !discard;
    }

    // ------------------------------------------------------------------ closing

    private void OnSwitchChanged()
    {
        if (!_state.Allowed(out var why)) Close(HeldCloseReason.LiveOff, why);
    }

    /// <summary>
    /// Close the game session for one of OUR reasons (non-blocking, idempotent, any thread): the token is dropped, an
    /// Opening is cancelled and its gate sealed (nothing more leaves), an Open session's gate is sealed (the socket closes
    /// at once) and its pump ends at its next step. An orphaned token is dropped too.
    /// </summary>
    public void Close(HeldCloseReason reason, string detail)
    {
        KbeKeepAlive? pump = null;
        KbeGate? gate = null;
        CancellationTokenSource? cts = null;
        string? line = null;
        lock (_lock)
        {
            var now = Now;
            switch (_st)
            {
                case GuestSessionState.Closed:
                    if (_token is { Orphaned: true }) { _token = null; line = $"orphaned token dropped ({reason}: {detail})"; }
                    break;
                case GuestSessionState.Opening:
                    cts = _openingCts; gate = _openingGate;
                    _st = GuestSessionState.Closed;
                    _closeReason = reason; _closeDetail = detail; _closedAt = now; _lastOpenFor = TimeSpan.Zero;
                    line = $"game session closed during the login: {reason} ({detail}); nothing more is sent";
                    break;
                case GuestSessionState.Open:
                    pump = _pump;
                    _st = GuestSessionState.Closed;
                    _closeReason = reason; _closeDetail = detail; _closedAt = now; _lastOpenFor = now - _openedAt;
                    _heldClosedAt = now; _heldCloseReason = reason;
                    _pendingTokenNote = TokenNote(_token, now, dropped: true);
                    _token = null;
                    break;
            }
        }
        if (line != null) Log.Info("live", line);
        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
        gate?.Seal();
        pump?.Close(reason, detail);
    }

    /// <summary>The pump ended (for any reason). A close the pump decided itself (idle, max lifetime, a server-ended
    /// close, ...) is recorded here; the close line is logged here for every close.</summary>
    private void OnPumpClosed(int generation, KeepAliveSummary s)
    {
        var lines = new List<string>();
        lock (_lock)
        {
            var now = Now;
            bool current = generation == _pumpGen;
            string tokenNote;
            if (current && _st == GuestSessionState.Open)
            {
                _st = GuestSessionState.Closed;
                _closeReason = s.Reason; _closeDetail = s.Detail; _closedAt = now; _lastOpenFor = s.OpenFor;
                _heldClosedAt = HeldCloseBasis(s, now); _heldCloseReason = s.Reason;
                if (s.Reason.ServerEnded() && _token != null)
                {
                    _token.Orphaned = true;
                    tokenNote = TokenNote(_token, now, dropped: false);
                }
                else
                {
                    tokenNote = TokenNote(_token, now, dropped: true);
                    _token = null;
                }
            }
            else tokenNote = _pendingTokenNote ?? "token dropped";
            _pendingTokenNote = null;
            if (current) { _lastSummary = s; _pump = null; }
            string ack = s.LastAckAgo is { } a ? $"{a.TotalSeconds:0} s ago" : "never";
            string top = s.TopIds.Length > 0 ? $" ({s.TopIds})" : "";
            lines.Add($"game session closed: {s.Reason} after {s.OpenFor.TotalSeconds:0} s open ({s.Detail}); ticks {s.Ticks}, acks {s.Acks}, " +
                      $"last ack {ack}; inbound {s.InboundFrames} frames / {s.InboundBytes} bytes discarded{top}; {tokenNote}");
            if (s.Reason.ServerEnded())
            {
                bool early = s.OpenFor < GuestConstants.SessionDropRepeatWindow;
                if (early && _prevDroppedEarly)
                {
                    _droppedRepeat = $"SESSION_DROPPED_REPEAT: the official game server closed the guest's session twice within minutes (last: {s.Reason} after {s.OpenFor.TotalSeconds:0} s)";
                    lines.Add(_droppedRepeat + "; diagnostic only: the login caps bound the cost, live stays on");
                }
                _prevDroppedEarly = early;
            }
            else if (s.Reason is not (HeldCloseReason.Stalled or HeldCloseReason.LiveOff or HeldCloseReason.Stopped)) _prevDroppedEarly = false;
        }
        foreach (var l in lines) Log.Info("live", l);
    }

    /// <summary>
    /// The time the re-login settle counts from for a close the pump noticed (embLIVE2 review R2): "now" for every close
    /// of a live socket, except a <see cref="HeldCloseReason.Stalled"/> close whose socket had been silent (no ack, the
    /// app frozen or the phone asleep) for at least <see cref="GuestConstants.ReloginSettle"/>: the official server has
    /// had that long to release the session already, so the settle counts from the last contact and is over at once
    /// (no 60 s of local-only answers after a long background). A shorter stall keeps the full settle from now (the
    /// server may have held the session until our close).
    /// </summary>
    private static TimeSpan HeldCloseBasis(KeepAliveSummary s, TimeSpan now)
    {
        if (s.Reason != HeldCloseReason.Stalled) return now;
        var silent = s.LastAckAgo ?? s.OpenFor;
        return silent >= GuestConstants.ReloginSettle ? now - silent : now;
    }

    private static string TokenNote(Held? t, TimeSpan now, bool dropped)
    {
        if (t == null) return dropped ? "token dropped" : "no token";
        string last = t.LastGood is { } lg ? $", last {(now - t.Obtained - lg).TotalSeconds:0} s ago" : "";
        return dropped ? $"token dropped (good reads {t.GoodReads}{last})"
            : $"token kept until it is refused (good reads {t.GoodReads}{last})";
    }

    /// <summary>Close for good (app stop / tests; the phone's process is killed instead and the kernel closes the
    /// socket, checker C12) and wait for the pump, at most 2 s. No synchronisation context is needed.</summary>
    public async ValueTask DisposeAsync()
    {
        KbeKeepAlive? pump;
        lock (_lock) { _disposed = true; pump = _pump; }
        _state.Changed -= OnSwitchChanged;
        Close(HeldCloseReason.Stopped, "the server is stopping");
        lock (_lock) if (_token is { Orphaned: true }) _token = null;
        if (pump != null)
        {
            try { await pump.Completion.WaitAsync(GuestConstants.KbeCloseWait).ConfigureAwait(false); }
            catch (TimeoutException) { }
        }
    }

    // ------------------------------------------------------------------ auth rejections (design §K.4.3)

    /// <summary>
    /// Classify an auth rejection of a read that carried (<paramref name="token"/>, <paramref name="generation"/>) and
    /// act on the session: (a) REFUSED_FIRST_READ - Open, same generation, no good read: close and one fresh login; the
    /// second in a row switches live off; (b) EXPIRED - the token is orphaned (server-ended close) or no longer held (a
    /// race with a close / a newer login): drop it, one fresh login; (c) DIED_WHILE_OPEN - Open, same generation, good
    /// reads before: close and one fresh login; again within 10 minutes, or on the token of the login a previous (c)
    /// triggered, live off. Returns the class and, for an off-switch, its reason (the caller calls SetProcessOff outside
    /// any lock) plus the diagnostics line.
    /// </summary>
    internal (RejectDecision Decision, string Line) OnRejected(SessionToken token, int generation, string kind, string method)
    {
        TokenRejectClass cls;
        string? off = null;
        HeldCloseReason? close = null;
        string line, extra = "";
        lock (_lock)
        {
            var now = Now;
            var t = _token;
            string diag = Diagnostics(t != null && ReferenceEquals(t.Token, token) && t.Generation == generation ? t : null, now);
            if (t == null || !ReferenceEquals(t.Token, token) || t.Generation != generation)
            {
                cls = TokenRejectClass.EXPIRED;
            }
            else if (t.Orphaned)
            {
                cls = TokenRejectClass.EXPIRED;
                _token = null;
                extra = $"token used after the game session ended ({_closeReason} {(now - _closedAt).TotalSeconds:0} s ago): refused; ";
            }
            else if (_st == GuestSessionState.Open && t.GoodReads == 0)
            {
                cls = TokenRejectClass.REFUSED_FIRST_READ;
                close = HeldCloseReason.TokenRefused;
                if (_lastFirstReadRefused)
                    off = $"TOKEN_REFUSED_FIRST_READ: two consecutive guest logins got a token that was refused on its first read while its game session was open ({kind}); live is off for this run";
                _lastFirstReadRefused = true;
            }
            else if (_st == GuestSessionState.Open)
            {
                cls = TokenRejectClass.DIED_WHILE_OPEN;
                close = HeldCloseReason.TokenDied;
                bool repeat = (_lastDiedAt is { } d && now - d < GuestConstants.TokenDeathRepeatWindow) || generation == _diedTriggeredGen;
                _lastDiedAt = now;
                _diedTriggerPending = !repeat;
                if (repeat)
                    off = $"TOKEN_DIES_WHILE_CONNECTED: the guest token stopped working twice within {GuestConstants.TokenDeathRepeatWindow.TotalMinutes:0} minutes although its game session was open ({diag}); live is off for this run";
            }
            else
            {
                cls = TokenRejectClass.EXPIRED;
                _token = null;
            }
            line = $"{extra}token refused ({kind}) on {method}: class {cls}; {diag}; action {(off != null ? "off" : "one login + resend")}";
        }
        if (close is { } c) Close(c, $"the token was refused ({kind})");
        return (new RejectDecision(cls, off), line);
    }

    /// <summary>The K.4.5 diagnostics of a token and the game session (no token value, id, address or account name).</summary>
    private string Diagnostics(Held? t, TimeSpan now)
    {
        string tok = t == null ? "token no longer held"
            : $"token age {(now - t.Obtained).TotalSeconds:0} s; good reads {t.GoodReads}" +
              (t.FirstGood is { } f ? $" (first {f.TotalSeconds:0} s, last {t.LastGood!.Value.TotalSeconds:0} s after the token)" : "");
        return tok + "; game session " + SessionText(now);
    }

    private string SessionText(TimeSpan now)
    {
        if (_st == GuestSessionState.Open && _pump is { } p)
        {
            string ack = p.Acks > 0 ? $"{(now - p.LastAckMono).TotalSeconds:0} s ago" : "none yet";
            return $"open {(now - _openedAt).TotalSeconds:0} s, ticks {p.Ticks}, acks {p.Acks}, last ack {ack}";
        }
        if (_st == GuestSessionState.Opening) return "opening";
        return _closeReason is { } r ? $"closed {(now - _closedAt).TotalSeconds:0} s ago ({r})" : "never opened";
    }

    // ------------------------------------------------------------------ status

    /// <summary>The status-page line of the game session (no token, guest id, account name or address).</summary>
    public string StatusLine()
    {
        lock (_lock)
        {
            var now = Now;
            switch (_st)
            {
                case GuestSessionState.Open when _pump is { } p:
                {
                    var activity = LastActivity();
                    if (activity < _openedAt) activity = _openedAt;
                    string ack = p.Acks > 0 ? $"last ack {Dur(now - p.LastAckMono)} ago" : "no ack yet";
                    return $"game session: open {Dur(now - _openedAt)} (ticks {p.Ticks}, acks {p.Acks}, {ack}; idle {(now - activity).TotalSeconds:0} s of {GuestConstants.WorkshopIdleClose.TotalSeconds:0}{PresenceText(now)})";
                }
                case GuestSessionState.Opening:
                    return "game session: logging in";
                default:
                    if (_closeReason is not { } r) return "game session: not opened in this run";
                    string orphan = _token is { Orphaned: true } ? "; its token is still used until it is refused" : "";
                    return $"game session: closed {Dur(now - _closedAt)} ago ({r}, open {Dur(_lastOpenFor)}){orphan}";
            }
        }
    }

    private string PresenceText(TimeSpan now)
    {
        if (_o.Presence?.Snapshot() is not { Known: true } p) return "";
        if (p.Paused) return $"; the app is in the background ({Dur(now - p.Since)} outside the workshop)";
        return p.InWorkshop ? $"; in the workshop for {Dur(now - p.Since)}" : $"; left the workshop {Dur(now - p.Since)} ago";
    }

    private static string Dur(TimeSpan d)
    {
        if (d < TimeSpan.Zero) d = TimeSpan.Zero;
        return d.TotalMinutes >= 1 ? $"{(int)d.TotalMinutes} min {d.Seconds} s" : $"{d.TotalSeconds:0} s";
    }
}
