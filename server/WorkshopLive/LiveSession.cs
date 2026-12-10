using System.Text;
using Cnr.Core;
using Cnr.Official;
using Cnr.Official.Guest;
using Cnr.Official.Kbe;

namespace Cnr.WorkshopLive;

/// <summary>An accepted /api answer: the gated response and its decoded APIResponse.</summary>
public sealed record LiveRead(OfficialResponse Response, ApiAnswer Answer);

/// <summary>What one S3 GET came to: the object (<see cref="Ok"/>), a real absence (403/404: <see cref="Absent"/>),
/// or a failure that a later try may not have (<see cref="Failed"/>).</summary>
public enum BlobOutcome { Ok, Absent, Failed }

/// <summary>One S3 GET's result; <see cref="Body"/> only with <see cref="BlobOutcome.Ok"/>.</summary>
public readonly record struct BlobRead(BlobOutcome Outcome, byte[]? Body)
{
    public static BlobRead Absent => new(BlobOutcome.Absent, null);
    public static BlobRead Failed => new(BlobOutcome.Failed, null);
}

/// <summary>
/// The session of the live gallery (design §L.3.7 as changed by §K, user decision D6): nothing at game start; on the
/// first live-capable request, in the background and single-flight: the one guest (guest.json; created once from a
/// random R, never the phone's id), the gate (<see cref="GatePolicy.Live"/>, persistent seen ids, the guest's L1 rule and
/// the process login budget), the router check (cached for 6 h, refreshed after a failure) and - only for a request that
/// needs a tokened read - one guest login (account L1 + the game-session handshake) whose baseapp connection is then
/// HELD OPEN by <see cref="GuestSession"/>, sending nothing but the stock keep-alive, and closed 2 minutes after the last
/// workshop request. The token lives in memory only, as long as its game session (no session.json; an old one is
/// deleted unread). S3 GETs never log in (they need the router only). Logins: at least 60 s apart, at most 8 per process
/// and 16 per 24 hours; a request that would need one sooner is answered local-only. An auth rejection is classified
/// (<see cref="GuestSession.OnRejected"/>): one fresh login and one resend, or live off only after the same failure twice.
/// Every failure ends in a local-only answer, never an error to the client. The guest id, the tokens, the account name
/// and the game-session addresses are never logged.
/// </summary>
public sealed class LiveSession : IAsyncDisposable
{
    public static readonly TimeSpan RouterTtl = TimeSpan.FromHours(6);
    private static readonly TimeSpan DenialLogEvery = TimeSpan.FromSeconds(15);

    private readonly LiveOptions _o;
    private readonly LiveState _state;
    private readonly SeenIdsFile _seen;
    private readonly Func<SendGate, RateLimiter, GatedTransport> _transportFactory;
    private readonly IKbeConnector _connector;
    private readonly GuestSession _guestSession;
    private readonly object _lock = new();
    private Task<bool>? _ensuring;
    private bool _ensuringLogin;
    private GuestIdentity? _guest;
    private RunBudget? _budget;
    private SendGate? _gate;
    private GatedTransport? _transport;
    private RouterResult? _router;
    private DateTimeOffset _routerUtc;
    private bool _routerStale;                                       // a network failure since the last router check
    private string? _boundOrigin;
    private TimeSpan? _lastDenialLog;
    private string? _lastDenial;

    /// <param name="transportFactory">Wraps the host's sender (the phone: libcnrboot's HTTPS bridge) in a
    /// <see cref="GatedTransport"/> around the gate this session configures; the session never sees the raw sender.</param>
    /// <param name="connector">The game-session connector, handed only to <see cref="KbeGate"/> (through GuestLogin).</param>
    public LiveSession(LiveOptions options, LiveState state, SeenIdsFile seen,
        Func<SendGate, RateLimiter, GatedTransport> transportFactory, IKbeConnector connector)
    {
        _o = options; _state = state; _seen = seen; _transportFactory = transportFactory; _connector = connector;
        _guestSession = new GuestSession(options, state);
    }

    public SendGate? Gate => _gate;
    public bool GuestPresent => _guest != null || File.Exists(GuestIdentity.PathIn(_o.Dir));
    public SessionToken? Token => _guestSession.CurrentToken;
    /// <summary>When the router was last accepted (null before the first accepted check).</summary>
    public DateTimeOffset? RouterUtc => _router == null ? null : _routerUtc;
    /// <summary>A network failure since <see cref="RouterUtc"/>: the next read checks the router again first.</summary>
    public bool RouterStale => _routerStale;
    public GuestSession Guest => _guestSession;

    private bool RouterFresh => _router?.Targets != null && !_routerStale && _o.Now() - _routerUtc < RouterTtl && _o.Now() >= _routerUtc;

    /// <summary>True when router + token are ready now (no wait, no traffic).</summary>
    public bool Ready => RouterFresh && _guestSession.HasToken;

    /// <summary>The player used the workshop (moves the idle close; never opens or sends).</summary>
    public void NoteActivity() => _guestSession.NoteActivity();

    /// <summary>The status-page line about logins (no guest value).</summary>
    public string LoginsLine()
    {
        if (_budget is not { } b) return $"guest logins: none in this run (at most {GuestConstants.LoginsPerProcess} per run, {GuestConstants.LoginsPer24h} per 24 hours, 60 s apart)";
        var denial = b.LoginDenial;
        string next = denial == null ? "now" : denial.StartsWith("LOGIN_CAP: next login allowed in ", StringComparison.Ordinal)
            ? denial["LOGIN_CAP: next login allowed ".Length..] : denial == "a token is held" ? "not needed (a token is held)" : denial;
        string held = b.StillHeldCount > 0 ? $"; \"previous session still held\" answers in this episode: {b.StillHeldCount}" : "";
        return $"guest logins: this run {b.LoginsThisRun} of {b.LoginSlots}, last 24 h {b.Guest.LoginsInLast24h(_o.Now())} of {GuestConstants.LoginsPer24h}, next allowed {next}{held}";
    }

    /// <summary>Make sure the router is accepted and a token is held (a login only if none is), waiting at most
    /// <paramref name="wait"/>; the work goes on in the background (single-flight), so the next request can use it.
    /// Only for requests that need a tokened read.</summary>
    public Task<bool> EnsureLoginAsync(TimeSpan wait, CancellationToken ct) => EnsureAsync(true, wait, ct);

    /// <summary>Make sure the router is accepted (S3 GETs): never a login (checker C5).</summary>
    public Task<bool> EnsureRouterAsync(TimeSpan wait, CancellationToken ct) => EnsureAsync(false, wait, ct);

    private async Task<bool> EnsureAsync(bool login, TimeSpan wait, CancellationToken ct)
    {
        if (!_state.Allowed(out _)) return false;
        if (login ? Ready : RouterFresh) return true;
        Task<bool> t;
        lock (_lock)
        {
            if (_ensuring == null || _ensuring.IsCompleted || (login && !_ensuringLogin))
            {
                var before = _ensuring;
                _ensuringLogin = login;
                _ensuring = Task.Run(async () =>
                {
                    if (before != null) { try { await before.ConfigureAwait(false); } catch (Exception) { } }
                    return await EnsureCoreAsync(login).ConfigureAwait(false);
                });
            }
            t = _ensuring;
        }
        try { await t.WaitAsync(wait, ct).ConfigureAwait(false); }
        catch (TimeoutException) { Log.Info("live", "the session is still being set up; this request is answered local-only"); return false; }
        catch (OperationCanceledException) { return false; }
        return login ? Ready : RouterFresh;
    }

    private async Task<bool> EnsureCoreAsync(bool login)
    {
        int gen = -1;
        try
        {
            if (!_state.Allowed(out _)) return false;
            if (!PrepareGuest()) return false;
            if (_gate == null)
            {
                var gate = new SendGate(GatePolicy.Live(_o.Settings.Search, _o.Settings.CreatorIcons), ServerTarget.Front, _seen);
                var held = _guestSession;
                gate.UseSession(() => held.CurrentToken, new GuestLoginRule(_guest!, _budget!));
                _transport = _transportFactory(gate, new RateLimiter(_o.Now, _o.Delay, apiPerSecond: RateLimiter.ApiHardMaxPerSecond,
                    blobPerSecond: RateLimiter.BlobHardMaxPerSecond));
                _gate = gate;
            }
            if (!RouterFresh && !await RouterAsync().ConfigureAwait(false)) return false;
            if (!login || _guestSession.HasToken) return true;
            if (_budget!.LoginDenial is { } denied)
            {
                LogDenial(denied);
                return false;
            }
            var previous = _guestSession.LastHeldClose;
            var startedAt = _o.Monotonic();
            (gen, var cancel) = _guestSession.BeginOpening();
            int g = gen;
            var guestLogin = new GuestLogin(_o.Dir, _guest!, null, _budget!, _transport!, _connector, _o.Now, new LogWriter(), _o.Delay,
                hold: true, onGate: kg => _guestSession.RegisterGate(g, kg), monotonic: _o.Monotonic);
            var result = await guestLogin.RunAsync(_router!, new List<RequestRecord>(), cancel).ConfigureAwait(false);
            gen = -1;
            LogRelogin(result, previous, startedAt);
            return OnLogin(result, g);
        }
        catch (OperationCanceledException)
        {
            Log.Info("live", "the guest login was stopped (the live workshop was switched off meanwhile); nothing more is sent");
            return false;
        }
        catch (GateRefused g)
        {
            Log.Warn("live", $"internal: the send gate refused one of the server's own requests ({g.Reason}); it was not sent");
            return false;
        }
        catch (Exception e)
        {
            Log.Warn("live", $"session setup failed ({e.GetType().Name}: {e.Message}); local-only");
            _state.RecordFailure($"session setup: {e.GetType().Name}", unreachable: false);
            return false;
        }
        finally
        {
            if (gen >= 0) _guestSession.CompleteOpening(gen, null);       // an exception left the Opening behind
        }
    }

    private void LogDenial(string denied)
    {
        var now = _o.Monotonic();
        string key = WithoutDigits(denied);          // the countdown changes every second (13 lines in 25 s on embLIVE2)
        lock (_lock)
        {
            if (_lastDenial == key && _lastDenialLog is { } l && now - l < DenialLogEvery) return;
            _lastDenial = key; _lastDenialLog = now;
        }
        Log.Info("live", $"a guest login is needed but not permitted now ({denied}); this request is answered local-only");
    }

    internal static string WithoutDigits(string s)
    {
        var b = new StringBuilder(s.Length);
        foreach (char c in s) if (!char.IsAsciiDigit(c)) b.Append(c);
        return b.ToString();
    }

    /// <summary>embLIVE2 F6: one line per login with the time since the previous held session closed and how it ended,
    /// so the next device run pins how long the official server keeps a closed session (no guest value in it).</summary>
    private void LogRelogin(GuestLoginResult r, (TimeSpan At, HeldCloseReason Reason)? previous, TimeSpan startedAt)
    {
        if (r.Outcome is GuestOutcome.LOGIN_BUDGET or GuestOutcome.CANCELLED) return;
        string outcome = r.Outcome == null ? "OK"
            : r.Kbe?.Code is int c ? $"{r.Outcome} code {c} ({KbeServerErrors.Name(c)})" : r.Outcome.ToString()!;
        string when = previous is { } p
            ? $"re-login {(startedAt - p.At).TotalSeconds:0.0} s after the previous game session closed ({p.Reason})"
            : "first guest login of this run";
        Log.Info("live", $"{when} -> {outcome}");
    }

    /// <summary>guest.json: load it, or create the one guest (R from the random source; written to disk right before the
    /// first login). Never a second guest: an unreadable file or an unusable guest switches live off instead.</summary>
    private bool PrepareGuest()
    {
        if (_guest == null)
        {
            if (SessionStore.DeleteStoredFile(_o.Dir))
                Log.Info("live", "old stored token deleted: tokens now live only as long as their game session");
            GuestIdentity? g;
            try { g = GuestIdentity.Load(_o.Dir); }
            catch (GuestFileInvalid e)
            {
                _state.SetProcessOff($"GUEST_FILE_INVALID: {e.Message} (the file is never replaced automatically)");
                return false;
            }
            if (g == null)
            {
                var biz = BusinessIdSource.FromCandidates(_o.BusinessIdCandidates());
                if (biz == null)
                {
                    _state.SetProcessOff("NO_BUSINESS_ID: the game's stock Greetings channel was not found in the installed game; nothing was sent");
                    return false;
                }
                g = GuestIdentity.Create(biz, _o.Now(), _o.Random);
                Log.Info("live", "guest: created (one throwaway guest for this install; it is saved before the first login)");
            }
            else Log.Info("live", "guest: present");
            var guest = g;
            var held = _guestSession;
            _budget = new RunBudget(guest, () => held.HasToken, _o.Now, () => guest.Save(_o.Dir),
                loginSlots: GuestConstants.LoginsPerProcess, minSpacing: GuestConstants.MinLoginSpacing, monotonic: _o.Monotonic,
                settleUntil: held.SettleUntil);
            _guest = guest;
        }
        if (_guest.Unusable is { } un)
        {
            _state.SetProcessOff($"GUEST_UNUSABLE: the official side locked the guest on {LiveFiles.Iso(un.Utc)} ({un.StateCode}); no second guest is made");
            return false;
        }
        return true;
    }

    private async Task<bool> RouterAsync()
    {
        var req = OfficialRequests.ServerCheck(ServerTarget.Front, null);
        OfficialResponse r;
        using (var cts = new CancellationTokenSource(_o.Budgets.Router))
        {
            try { r = await _transport!.SendAsync(req, _o.Budgets.Router, cts.Token).ConfigureAwait(false); }
            catch (TransportFailure tf) { OnTransportFailure(tf, "router check"); return false; }
            catch (OperationCanceledException) { _state.RecordFailure("router check: no answer in time", unreachable: false); return false; }
        }
        if (r.Http.Status != 200) { _state.RecordFailure($"router check: HTTP {r.Http.Status}", unreachable: true); return false; }
        RouterResult router;
        try { router = RouterReply.Parse(r.Http.Body); }
        catch (Exception e) when (e is FormatException or OverflowException or ArgumentException)
        {
            _state.RecordFailure("router check: the answer did not decode", unreachable: true);
            return false;
        }
        if (router.Maintenance) { _state.RecordFailure("router check: maintenance (no server group is open)", unreachable: true); return false; }
        if (router.Targets == null) { _state.RecordFailure("router check: " + (router.Failure ?? "unusable answer"), unreachable: true); return false; }
        string origin = router.Targets.Frontend.Origin;
        if (_boundOrigin != null && _boundOrigin != origin)
            _guestSession.Close(HeldCloseReason.LiveOff, "FRONTEND changed");     // a token is presented only to its origin
        _boundOrigin = origin;
        _gate!.AcceptRouter(router);
        _router = router;
        _routerUtc = _o.Now();
        _routerStale = false;
        _state.RecordSuccess("router OK");
        Log.Info("live", "router OK");
        return true;
    }

    private bool OnLogin(GuestLoginResult r, int generation)
    {
        if (r.Outcome == null)
        {
            if (!_guestSession.CompleteOpening(generation, r)) return false;
            _budget?.NoteLoginOk();
            _state.RecordSuccess("guest login OK");
            Log.Info("live", $"guest login OK; {r.Token}; memory only; {LoginsLine()}");
            Log.Info("live", $"game session held open for the workshop: only the stock keep-alive (bare tick every {GuestConstants.KbeKeepAliveInterval.TotalSeconds:0} s), " +
                             $"nothing else; closes after {GuestConstants.WorkshopIdleClose.TotalMinutes:0} min without workshop use");
            return true;
        }
        _guestSession.CompleteOpening(generation, r);
        var o = r.Outcome.Value;
        string what = $"guest login: {o} ({r.Detail})";
        switch (o)
        {
            case GuestOutcome.CANCELLED:
                Log.Info("live", what + "; nothing more is sent");
                break;
            case GuestOutcome.LOGIN_BUDGET:
                LogDenial(r.Detail);
                break;
            case GuestOutcome.KBE_SESSION_STILL_HELD:
            {
                // embLIVE2 F5: a known transient (the previous session is still being released), not a failure: the
                // breaker is untouched, live stays on, the next login waits; cached pages are served meanwhile
                var (n, wait) = _budget?.NoteStillHeld() ?? (0, TimeSpan.Zero);
                string next = n > GuestConstants.StillHeldBackoff.Length
                    ? $"SESSION_STILL_HELD_REPEAT: {n} such answers in a row; no login for {wait.TotalMinutes:0} min, cached pages only (diagnostic)"
                    : $"next login not before {wait.TotalSeconds:0} s from now (answer {n} of this episode)";
                Log.Info("live", $"{what}: the official server still holds the previous game session; {next}");
                break;
            }
            case GuestOutcome.UNREACHABLE:
                _state.RecordFailure(what, unreachable: true);
                break;
            case GuestOutcome.KBE_TIMEOUT or GuestOutcome.KBE_LOGIN_FAILED or GuestOutcome.KBE_BASEAPP_FAILED or GuestOutcome.KBE_KICKED:
                _state.RecordFailure(what, unreachable: false);
                break;
            case GuestOutcome.GUEST_REFUSED or GuestOutcome.ACCOUNT_NAME_MISMATCH when _guest?.Unusable != null:
                _state.SetProcessOff($"GUEST_UNUSABLE: {what}; no second guest is made");
                break;
            default:
                _state.SetProcessOff(what);
                break;
        }
        return false;
    }

    /// <summary>
    /// One /api read with the current token (design §K.4.3). Null on any failure (the caller answers local-only). An auth
    /// rejection is classified by <see cref="GuestSession.OnRejected"/>: one fresh login (subject to the spacing and the
    /// caps) and this read resent once, or live off when the same failure repeats.
    /// </summary>
    public async Task<LiveRead?> ApiAsync(ApiMethod method, Func<ServerTarget, SessionToken, OutboundRequest> build, CancellationToken ct)
    {
        bool joined = false;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (!_state.Allowed(out _) || !RouterFresh) return null;
            if (!_guestSession.TryGetToken(out var token, out int gen))
            {
                // no token now: typically a sibling read's refusal just closed the session and its fresh login is
                // running; join that single-flight login (never a second one) once, then read with the new token
                if (attempt > 0 || joined) return null;
                joined = true;
                if (!await EnsureLoginAsync(_o.Budgets.FirstSessionWait, ct).ConfigureAwait(false)) return null;
                attempt--;
                continue;
            }
            var req = build(_router!.Targets!.Frontend, token);
            OfficialResponse resp;
            bool dropped = false;
            try { resp = await _transport!.SendAsync(req, _o.Budgets.ApiRead, ct).ConfigureAwait(false); }
            catch (TransportFailure tf) { OnTransportFailure(tf, req.Label); return null; }
            catch (GateRefused g) when (!_guestSession.IsCurrent(token, gen))
            {
                // checker C8: the token was dropped (idle close, a refusal elsewhere) between building and sending
                Log.Info("live", $"{req.Label}: the token was dropped while this read was being sent (game session {_guestSession.LastCloseReason}); not sent ({g.Reason})");
                resp = null!;
                dropped = true;
            }
            catch (GateRefused g) { Log.Warn("live", $"internal: the send gate refused {req.Label} ({g.Reason}); it was not sent"); return null; }
            catch (OperationCanceledException) { _state.RecordFailure($"{req.Label}: no answer within the budget", unreachable: false); return null; }

            if (!dropped)
            {
                var (answer, auth) = Classify(resp, method, req.Label);
                if (auth == null)
                {
                    if (answer == null) return null;
                    _guestSession.NoteGoodRead(token, gen);
                    return new LiveRead(resp, answer);
                }
                var (decision, line) = _guestSession.OnRejected(token, gen, auth, method.ToString());
                Log.Info("live", line);
                if (decision.OffReason is { } off) { _state.SetProcessOff(off); return null; }
            }
            if (attempt > 0) return null;
            if (!await EnsureLoginAsync(_o.Budgets.FirstSessionWait, ct).ConfigureAwait(false))
            {
                // embLIVE2 review R5: the longest timed wait (spacing, settle, "still held" backoff) and its rule, not
                // the spacing alone
                var wait = _budget?.LoginWait ?? TimeSpan.Zero;
                var rule = _budget?.LoginDenial is { } d && d.IndexOf(':') is > 0 and var i ? $"; {d[..i]}" : "";
                Log.Info("live", $"{req.Label}: answered local-only (next login allowed in {Math.Ceiling(wait.TotalSeconds):0} s{rule})");
                return null;
            }
        }
        return null;
    }

    /// <summary>The list methods: errorCode 4 there is an auth rejection; on by-id reads it means "absent" (checker C6).</summary>
    private static bool IsList(ApiMethod m) => m is ApiMethod.GetShareFileRank or ApiMethod.GetShareFileBySystemTags or ApiMethod.GetRecommends
        or ApiMethod.GetSystemRecommends or ApiMethod.GetShadowRank or ApiMethod.SearchShareFile;

    /// <summary>The answer, or the auth-rejection kind (HTTP 401, ugc TOKEN_INVALID 5, errorCode 4 on a list method). HTTP
    /// 403 is an ordinary failure (the stock client maps it to a generic error, not an auth code: checker C6); errorCode 4 on
    /// a by-id read means "absent" (no token action, no breaker failure).</summary>
    private (ApiAnswer? Answer, string? Auth) Classify(OfficialResponse resp, ApiMethod method, string label)
    {
        int st = resp.Http.Status;
        if (st == 401) return (null, "HTTP 401");
        if (st == 429)
        {
            var d = resp.Http.RetryAfter is { } ra && ra > LiveState.RateLimitPause ? ra : LiveState.RateLimitPause;
            _state.Pause(d, $"{label}: HTTP 429 Too Many Requests");
            return (null, null);
        }
        if (st != 200) { _state.RecordFailure($"{label}: HTTP {st}", unreachable: false); return (null, null); }
        ApiAnswer a;
        try { a = ResponseParsers.ParseApiResponse(resp.Http.Body); }
        catch (Exception e) when (e is FormatException or OverflowException or ArgumentException)
        {
            _state.RecordFailure($"{label}: not an APIResponse", unreachable: false);
            return (null, null);
        }
        var web = ResponseParsers.UgcWebResponseCode(a);
        if (web == Endpoints.UgcWebResponseTokenInvalid) return (null, "TOKEN_INVALID (5)");
        if (web == RequestDuplicated) { _state.Pause(LiveState.RateLimitPause, $"{label}: RequestDuplicated"); return (null, null); }
        if (a.ErrorCode == ApiAnswer.PermissionDenied)
        {
            if (IsList(method)) return (null, "errorCode 4");
            Log.Info("live", $"{label}: errorCode 4 PermissionDenied on a by-id read: those ids are treated as absent");
            return (null, null);
        }
        if (a.ErrorCode != ApiAnswer.Success)
        {
            _state.RecordFailure($"{label}: errorCode {a.ErrorCode} {ApiAnswer.CodeName(a.ErrorCode)}", unreachable: false);
            return (null, null);
        }
        if (a.TypeUrl != Endpoints.ResponseTypeUrl(method)) { _state.RecordFailure($"{label}: unexpected answer type", unreachable: false); return (null, null); }
        _state.RecordSuccess(label);
        return (a, null);
    }

    /// <summary>ugc.client WebResponse.ErrorCode RequestDuplicated (design §L.3.7, I).</summary>
    private const int RequestDuplicated = 15;

    /// <summary>One S3 GET (no token): <see cref="BlobOutcome.Ok"/> with the body for 200, <see cref="BlobOutcome.Absent"/>
    /// for 403/404 (the object is not there; no breaker failure), <see cref="BlobOutcome.Failed"/> for everything that
    /// may work on a later try (live off, no session yet, a transport failure, the budget, 5xx, 429, any other status).</summary>
    public async Task<BlobRead> BlobAsync(Func<ServerTarget, OutboundRequest> build, TimeSpan timeout, CancellationToken ct)
    {
        if (!_state.Allowed(out _)) return BlobRead.Failed;
        if (!RouterFresh && !await EnsureRouterAsync(_o.Budgets.FirstSessionWait, ct).ConfigureAwait(false)) return BlobRead.Failed;
        var req = build(_router!.Targets!.S3);
        OfficialResponse resp;
        try { resp = await _transport!.SendAsync(req, timeout, ct).ConfigureAwait(false); }
        catch (TransportFailure tf) { OnTransportFailure(tf, req.Label); return BlobRead.Failed; }
        catch (GateRefused g) { Log.Info("live", $"{req.Label} not sent: {g.Reason}"); return BlobRead.Failed; }
        catch (OperationCanceledException) { return BlobRead.Failed; }
        int st = resp.Http.Status;
        if (st == 200) { _state.RecordSuccess(req.Label); return new BlobRead(BlobOutcome.Ok, resp.Http.Body); }
        if (st is 403 or 404) return BlobRead.Absent;
        if (st == 429) _state.Pause(LiveState.RateLimitPause, $"{req.Label}: HTTP 429");
        else if (st >= 500) _state.RecordFailure($"{req.Label}: HTTP {st}", unreachable: false);
        return BlobRead.Failed;
    }

    /// <summary>Close the game session and wait for its pump (app stop; tests).</summary>
    public ValueTask DisposeAsync() => _guestSession.DisposeAsync();

    private void OnTransportFailure(TransportFailure tf, string what)
    {
        string text = $"{what}: {TransportText.PublicError(tf)}";
        switch (tf.Kind)
        {
            case FailureKind.Busy:
                Log.Info("live", text + "; answered local-only");
                break;
            case FailureKind.Unavailable:
                _state.SetProcessOff("the phone's HTTPS bridge is unavailable or switched off");
                break;
            case FailureKind.Dns or FailureKind.Connect or FailureKind.Tls or FailureKind.Refused:
                _routerStale = true;                                    // refresh the router after a network failure
                _state.RecordFailure(text, unreachable: true);
                break;
            default:
                _state.RecordFailure(text, unreachable: false);
                break;
        }
    }

    /// <summary>GuestLogin's progress lines go to the server log, one line each (they carry no guest value: the login
    /// code prints only lengths and "present").</summary>
    private sealed class LogWriter : TextWriter
    {
        private readonly StringBuilder _line = new();
        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            if (value == '\n') { Flush(); return; }
            if (value != '\r') _line.Append(value);
        }

        public override void Flush()
        {
            var s = _line.ToString().Trim();
            _line.Clear();
            if (s.Length > 0) Log.Info("live", s);
        }
    }
}
