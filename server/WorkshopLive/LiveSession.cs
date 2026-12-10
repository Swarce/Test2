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
/// The session of the live gallery (design §L.3.7): nothing at game start; on the first live-capable request, in the
/// background and single-flight: the one guest (guest.json; created once from a random R, never the phone's id), the
/// gate (<see cref="GatePolicy.Live"/>, persistent seen ids, the guest's L1 rule and the process login budget of one
/// login plus one re-login, at most 3 per 24 h), the router check (cached for 6 h, refreshed after a failure), and the
/// stored token (reused across restarts for 24 h) or one guest login (account L1 + the game-session handshake, sealed
/// and closed after the token: D5.3). The /api reads then carry exactly that token; an auth rejection deletes a stored
/// token, logs in once and resends that read once, while this process's own fresh token being refused switches live off
/// (TOKEN_REJECTED, GB1). Every failure ends in a local-only answer, never an error to the client. The guest id, the
/// tokens, the account name and the game-session addresses are never logged.
/// </summary>
public sealed class LiveSession
{
    public static readonly TimeSpan RouterTtl = TimeSpan.FromHours(6);

    private readonly LiveOptions _o;
    private readonly LiveState _state;
    private readonly SeenIdsFile _seen;
    private readonly Func<SendGate, RateLimiter, GatedTransport> _transportFactory;
    private readonly IKbeConnector _connector;
    private readonly object _lock = new();
    private Task<bool>? _ensuring;
    private GuestIdentity? _guest;
    private SessionStore? _session;
    private RunBudget? _budget;
    private SendGate? _gate;
    private GatedTransport? _transport;
    private RouterResult? _router;
    private DateTimeOffset _routerUtc;
    private string? _boundOrigin;

    /// <param name="transportFactory">Wraps the host's sender (the phone: libcnrboot's HTTPS bridge) in a
    /// <see cref="GatedTransport"/> around the gate this session configures; the session never sees the raw sender.</param>
    /// <param name="connector">The game-session connector, handed only to <see cref="KbeGate"/> (through GuestLogin).</param>
    public LiveSession(LiveOptions options, LiveState state, SeenIdsFile seen,
        Func<SendGate, RateLimiter, GatedTransport> transportFactory, IKbeConnector connector)
    {
        _o = options; _state = state; _seen = seen; _transportFactory = transportFactory; _connector = connector;
    }

    public SendGate? Gate => _gate;
    public RouterTargets? Targets => _router?.Targets;
    public bool GuestPresent => _guest != null || File.Exists(GuestIdentity.PathIn(_o.Dir));
    public SessionToken? Token => _session?.Current;
    public DateTimeOffset? RouterUtc => _router == null ? null : _routerUtc;
    public int LoginsThisProcess => _budget?.LoginsThisRun ?? 0;

    private bool RouterFresh => _router?.Targets != null && _o.Now() - _routerUtc < RouterTtl && _o.Now() >= _routerUtc;

    /// <summary>True when router + token are ready now (no wait, no traffic).</summary>
    public bool Ready => RouterFresh && _session?.Current != null;

    /// <summary>Make sure the router is accepted and a token is held, waiting at most <paramref name="wait"/>; the work
    /// itself goes on in the background (single-flight), so the next request can use it.</summary>
    public async Task<bool> EnsureAsync(TimeSpan wait, CancellationToken ct)
    {
        if (!_state.Allowed(out _)) return false;
        if (Ready) return true;
        Task<bool> t;
        lock (_lock)
        {
            if (_ensuring == null || _ensuring.IsCompleted) _ensuring = Task.Run(EnsureCoreAsync);
            t = _ensuring;
        }
        try { return await t.WaitAsync(wait, ct).ConfigureAwait(false); }
        catch (TimeoutException) { Log.Info("live", "the session is still being set up; this request is answered local-only"); return false; }
        catch (OperationCanceledException) { return false; }
    }

    private async Task<bool> EnsureCoreAsync()
    {
        try
        {
            if (!_state.Allowed(out _)) return false;
            if (!PrepareGuest()) return false;
            if (_gate == null)
            {
                var gate = new SendGate(GatePolicy.Live(_o.Settings.Search, _o.Settings.CreatorIcons), ServerTarget.Front, _seen);
                var session = _session!;
                gate.UseSession(() => session.Current, new GuestLoginRule(_guest!, _budget!));
                _transport = _transportFactory(gate, new RateLimiter(_o.Now, _o.Delay, apiPerSecond: RateLimiter.ApiHardMaxPerSecond,
                    blobPerSecond: RateLimiter.BlobHardMaxPerSecond));
                _gate = gate;
            }
            if (!RouterFresh && !await RouterAsync().ConfigureAwait(false)) return false;
            if (_session!.Current != null) return true;
            var login = new GuestLogin(_o.Dir, _guest!, _session, _budget!, _transport!, _connector, _o.Now, new LogWriter(), _o.Delay);
            var result = await login.RunAsync(_router!, new List<RequestRecord>(), CancellationToken.None).ConfigureAwait(false);
            return OnLogin(result);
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
    }

    /// <summary>guest.json: load it, or create the one guest (R from the random source; written to disk right before the
    /// first login). Never a second guest: an unreadable file or an unusable guest switches live off instead.</summary>
    private bool PrepareGuest()
    {
        if (_guest == null)
        {
            GuestIdentity? g;
            try { g = GuestIdentity.Load(_o.Dir); }
            catch (GuestFileInvalid e)
            {
                _state.SetProcessOff($"GUEST_FILE_INVALID: {e.Message} (the file is never replaced automatically)");
                return false;
            }
            var session = new SessionStore(_o.Dir, _o.Now);
            if (g == null)
            {
                session.Invalidate();                       // a token without its guest is never presented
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
            _session = session;
            var guest = g;
            _budget = new RunBudget(guest, _session, _o.Now, () => guest.Save(_o.Dir), loginSlots: RunBudget.MaxLoginsPerBudget);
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
        _gate!.AcceptRouter(router);
        _router = router;
        _routerUtc = _o.Now();
        string origin = router.Targets.Frontend.Origin;
        if (_boundOrigin != origin) { _session!.Bind(origin); _boundOrigin = origin; }
        _state.RecordSuccess("router OK");
        Log.Info("live", $"router OK; {(_session!.Current != null ? "stored " + _session.Current : "no stored token")}");
        return true;
    }

    private bool OnLogin(GuestLoginResult r)
    {
        if (r.Outcome == null)
        {
            _state.RecordSuccess("guest login OK");
            Log.Info("live", $"guest login OK; {r.Token}; game session closed after the token");
            return true;
        }
        var o = r.Outcome.Value;
        string what = $"guest login: {o} ({r.Detail})";
        switch (o)
        {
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
    /// One /api read with the current token (design §L.3.7). Null on any failure (the caller answers local-only). An auth
    /// rejection of a stored token deletes it, logs in once and resends this read once; this process's own new token
    /// being refused switches live off (TOKEN_REJECTED).
    /// </summary>
    public async Task<LiveRead?> ApiAsync(ApiMethod method, Func<ServerTarget, SessionToken, OutboundRequest> build, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (!_state.Allowed(out _) || !Ready) return null;
            var token = _session!.Current!;
            var req = build(_router!.Targets!.Frontend, token);
            OfficialResponse resp;
            try { resp = await _transport!.SendAsync(req, _o.Budgets.ApiRead, ct).ConfigureAwait(false); }
            catch (TransportFailure tf) { OnTransportFailure(tf, req.Label); return null; }
            catch (GateRefused g) { Log.Warn("live", $"internal: the send gate refused {req.Label} ({g.Reason}); it was not sent"); return null; }
            catch (OperationCanceledException) { _state.RecordFailure($"{req.Label}: no answer within the budget", unreachable: false); return null; }

            var (answer, rejected, why) = Classify(resp, method, req.Label);
            if (!rejected) return answer == null ? null : new LiveRead(resp, answer);

            bool relogin;
            lock (_lock)
            {
                if (!ReferenceEquals(_session.Current, token)) { relogin = false; }      // already replaced by another request
                else if (_session.CurrentFromThisRun)
                {
                    _session.Invalidate();
                    _state.SetProcessOff($"TOKEN_REJECTED: this run's new guest token was refused on its first read ({why}); expected risk GB1, the user decides what next");
                    return null;
                }
                else
                {
                    _session.Invalidate();
                    relogin = true;
                }
            }
            if (relogin) Log.Info("live", $"the stored guest token was refused ({why}); it is deleted; one login, then this read once more");
            if (attempt > 0 || !await EnsureAsync(_o.Budgets.FirstSessionWait, ct).ConfigureAwait(false)) return null;
        }
        return null;
    }

    private (ApiAnswer? Answer, bool Rejected, string Why) Classify(OfficialResponse resp, ApiMethod method, string label)
    {
        int st = resp.Http.Status;
        if (st is 401 or 403) return (null, true, $"HTTP {st}");
        if (st == 429)
        {
            var d = resp.Http.RetryAfter is { } ra && ra > LiveState.RateLimitPause ? ra : LiveState.RateLimitPause;
            _state.Pause(d, $"{label}: HTTP 429 Too Many Requests");
            return (null, false, "");
        }
        if (st != 200) { _state.RecordFailure($"{label}: HTTP {st}", unreachable: false); return (null, false, ""); }
        ApiAnswer a;
        try { a = ResponseParsers.ParseApiResponse(resp.Http.Body); }
        catch (Exception e) when (e is FormatException or OverflowException or ArgumentException)
        {
            _state.RecordFailure($"{label}: not an APIResponse", unreachable: false);
            return (null, false, "");
        }
        var web = ResponseParsers.UgcWebResponseCode(a);
        if (web == Endpoints.UgcWebResponseTokenInvalid) return (null, true, "TOKEN_INVALID (5)");
        if (web == RequestDuplicated) { _state.Pause(LiveState.RateLimitPause, $"{label}: RequestDuplicated"); return (null, false, ""); }
        if (a.ErrorCode == ApiAnswer.PermissionDenied) return (null, true, "errorCode 4 PermissionDenied");
        if (a.ErrorCode != ApiAnswer.Success)
        {
            _state.RecordFailure($"{label}: errorCode {a.ErrorCode} {ApiAnswer.CodeName(a.ErrorCode)}", unreachable: false);
            return (null, false, "");
        }
        if (a.TypeUrl != Endpoints.ResponseTypeUrl(method)) { _state.RecordFailure($"{label}: unexpected answer type", unreachable: false); return (null, false, ""); }
        _state.RecordSuccess(label);
        return (a, false, "");
    }

    /// <summary>ugc.client WebResponse.ErrorCode RequestDuplicated (design §L.3.7, I).</summary>
    private const int RequestDuplicated = 15;

    /// <summary>One S3 GET (no token): <see cref="BlobOutcome.Ok"/> with the body for 200, <see cref="BlobOutcome.Absent"/>
    /// for 403/404 (the object is not there; no breaker failure), <see cref="BlobOutcome.Failed"/> for everything that
    /// may work on a later try (live off, no session yet, a transport failure, the budget, 5xx, 429, any other status).</summary>
    public async Task<BlobRead> BlobAsync(Func<ServerTarget, OutboundRequest> build, TimeSpan timeout, CancellationToken ct)
    {
        if (!_state.Allowed(out _)) return BlobRead.Failed;
        if (!RouterFresh && !await EnsureAsync(_o.Budgets.FirstSessionWait, ct).ConfigureAwait(false)) return BlobRead.Failed;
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
                _routerUtc = DateTimeOffset.MinValue;                   // refresh the router after a network failure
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
