namespace Cnr.Official.Guest;

/// <summary>
/// The <c>session.json</c> an older build kept in the guest folder (the /api token, design §6A.6). The token now lives
/// in memory only, as long as its game session (design §K.4.4: a token dies with its game session, so a stored token
/// is useless after a restart); nothing writes or reads the file any more, and <see cref="DeleteStoredFile"/> removes
/// one left behind, unread.
/// </summary>
public static class SessionStore
{
    public const string FileName = "session.json";

    /// <summary>Delete <c>session.json</c> in <paramref name="guestDir"/> without reading it; true when one was there.</summary>
    public static bool DeleteStoredFile(string guestDir)
    {
        var path = Path.Combine(guestDir, FileName);
        try
        {
            if (!File.Exists(path)) return false;
            File.Delete(path);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}

/// <summary>
/// The process's shared login budget, passed to both gates (design §6A.5, §L.3.7, §K.4.4). <see cref="LoginPermitted"/> is
/// true only when no token is held, this budget's login slots are not used up, the guest is usable, the rolling daily
/// cap (<see cref="GuestConstants.LoginsPer24h"/> per guest) allows it and, where a minimum spacing is set (the phone:
/// 60 s), the previous L1 is long enough ago (in-process on the monotonic clock, across restarts from guest.json). The
/// phone's process budget has <see cref="GuestConstants.LoginsPerProcess"/> slots, never more. L1 and the
/// game-session handshake each consume their slot BEFORE the send (the L1 slot also records the login time in
/// guest.json and saves it first), so a failure after the send still counts and nothing can loop. One handshake per L1.
/// </summary>
public sealed class RunBudget
{
    /// <summary>The most logins one budget (one phone process) may ever hold.</summary>
    public const int MaxLoginsPerBudget = GuestConstants.LoginsPerProcess;

    private readonly Func<bool> _tokenHeld;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<TimeSpan>? _mono;
    private readonly TimeSpan _minSpacing;
    private readonly Action _persist;
    private readonly object _sync = new();
    private TimeSpan? _lastL1Mono;
    private int _l1, _kbe;
    private readonly Func<TimeSpan?>? _settleUntil;
    private int _stillHeld;
    private TimeSpan? _stillHeldUntil;

    /// <param name="tokenHeld">True while a token is held (no login is needed then).</param>
    /// <param name="loginSlots">1 (the default) up to <see cref="MaxLoginsPerBudget"/> (the phone's process budget).</param>
    /// <param name="minSpacing">The least time between two L1 sends (the phone: <see cref="GuestConstants.MinLoginSpacing"/>).</param>
    /// <param name="monotonic">The in-process clock of the spacing (null: the wall clock from guest.json only).</param>
    /// <param name="settleUntil">The phone (embLIVE2 F4): until when (monotonic) the official server is still releasing
    /// the previous game session, or null; no L1 before then (<c>SETTLE: ...</c>). Needs <paramref name="monotonic"/>.</param>
    public RunBudget(GuestIdentity guest, Func<bool> tokenHeld, Func<DateTimeOffset> clock, Action persist, int loginSlots = 1,
        TimeSpan minSpacing = default, Func<TimeSpan>? monotonic = null, Func<TimeSpan?>? settleUntil = null)
    {
        Guest = guest; _tokenHeld = tokenHeld; _clock = clock; _persist = persist; _minSpacing = minSpacing; _mono = monotonic;
        _settleUntil = settleUntil;
        LoginSlots = Math.Clamp(loginSlots, 1, MaxLoginsPerBudget);
    }

    public GuestIdentity Guest { get; }
    public int LoginSlots { get; }
    public int LoginsThisRun { get { lock (_sync) return _l1; } }
    public bool L1Used => LoginsThisRun > 0;

    /// <summary>The daily cap allows one more login now.</summary>
    public bool DailyCapAllows => LoginsInLast24h < GuestConstants.LoginsPer24h;

    /// <summary>The guest's logins in the rolling 24 hours (read under the budget's lock: a login records into the same
    /// list on another thread).</summary>
    public int LoginsInLast24h { get { lock (_sync) return Guest.LoginsInLast24h(_clock()); } }

    public bool LoginPermitted => LoginDenial == null;

    /// <summary>Why a login is not permitted now (null: permitted). Cap reasons start with <c>LOGIN_CAP:</c>.</summary>
    public string? LoginDenial
    {
        get
        {
            lock (_sync)
            {
                if (_tokenHeld()) return "a token is held";
                if (Guest.Unusable != null) return "the guest is unusable";
                if (_kbe != _l1) return "the previous login's game-session step has not run";
                if (_l1 >= LoginSlots) return $"LOGIN_CAP: all {LoginSlots} logins of this run are used";
                var now = _clock();
                if (Guest.LoginsInLast24h(now) >= GuestConstants.LoginsPer24h)    // one clock read for the check and the wait
                {
                    var inWindow = Guest.LoginUtc.Where(t => t <= now && now - t < TimeSpan.FromHours(24)).OrderBy(t => t).ToList();
                    var next = inWindow[inWindow.Count - GuestConstants.LoginsPer24h] + TimeSpan.FromHours(24) - now;
                    return $"LOGIN_CAP: {GuestConstants.LoginsPer24h} logins in the last 24 hours (next allowed in {Math.Ceiling(next.TotalMinutes):0} min)";
                }
                return TimedDenialLocked(now).Why;
            }
        }
    }

    /// <summary>How long until the timed rules (spacing, settle, "still held" backoff) allow the next L1: the longest of
    /// their waits (zero: none of them holds it back; a cap or an unusable guest is not a wait).</summary>
    public TimeSpan LoginWait { get { lock (_sync) return TimedDenialLocked(_clock()).Wait; } }

    /// <summary>The longest of the timed waits and its text (the waits all end in "(next login in N s)" or "in N s").</summary>
    private (TimeSpan Wait, string? Why) TimedDenialLocked(DateTimeOffset now)
    {
        var wait = SpacingWaitLocked(now);
        string? why = wait > TimeSpan.Zero ? $"LOGIN_CAP: next login allowed in {Secs(wait)} s" : null;
        if (_mono != null)
        {
            var mono = _mono();
            if (_settleUntil?.Invoke() is { } settle && settle > mono && settle - mono >= wait)
            {
                wait = settle - mono;
                why = $"SETTLE: the official server is still releasing the previous game session (next login in {Secs(wait)} s)";
            }
            if (_stillHeldUntil is { } held && held > mono && held - mono >= wait)
            {
                wait = held - mono;
                why = _stillHeld > GuestConstants.StillHeldBackoff.Length
                    ? $"SESSION_STILL_HELD_REPEAT: the official server answered \"previous session still held\" {_stillHeld} times in a row; cached pages only (next login in {Secs(wait)} s)"
                    : $"STILL_HELD: the official server still holds the previous game session (next login in {Secs(wait)} s)";
            }
        }
        return (wait, why);
    }

    private static string Secs(TimeSpan t) => Math.Ceiling(t.TotalSeconds).ToString("0", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The game-session login was answered "previous session still held" (KBE code 8 SERVER_ERR_BUSY or 10
    /// ACCOUNT_IS_ONLINE; embLIVE2 F5): no failure, a bounded backoff instead. After the k-th such answer in a row the
    /// next login waits <see cref="GuestConstants.StillHeldBackoff"/>[k-1] (60 / 90 / 120 s) on top of the 60 s spacing:
    /// the backoff starts when the spacing of the answered L1 ends (or at the answer, when that is later; embLIVE2
    /// review R3), so a code 8 three seconds after the L1 allows the next L1 120 s after it, not 63 s;
    /// the 4th and later hold every login for <see cref="GuestConstants.StillHeldRepeatHold"/> the same way. Logins still
    /// happen only on a player request. Returns the count in this episode and the wait from now.</summary>
    public (int Count, TimeSpan Wait) NoteStillHeld()
    {
        lock (_sync)
        {
            _stillHeld++;
            var wait = _stillHeld <= GuestConstants.StillHeldBackoff.Length
                ? GuestConstants.StillHeldBackoff[_stillHeld - 1] : GuestConstants.StillHeldRepeatHold;
            if (_mono != null)
            {
                var start = _mono();
                var mono = start;
                if (_lastL1Mono is { } l1 && l1 + _minSpacing > start) start = l1 + _minSpacing;
                _stillHeldUntil = start + wait;
                wait = _stillHeldUntil.Value - mono;                         // the wait from now
            }
            return (_stillHeld, wait);
        }
    }

    /// <summary>A login succeeded: the "still held" episode is over.</summary>
    public void NoteLoginOk()
    {
        lock (_sync) { _stillHeld = 0; _stillHeldUntil = null; }
    }

    /// <summary>"still held" answers in the current episode (status page, tests).</summary>
    public int StillHeldCount { get { lock (_sync) return _stillHeld; } }

    /// <summary>How long until the minimum spacing allows the next L1 (zero: now).</summary>
    public TimeSpan SpacingWait { get { lock (_sync) return SpacingWaitLocked(_clock()); } }

    private TimeSpan SpacingWaitLocked(DateTimeOffset now)
    {
        if (_minSpacing <= TimeSpan.Zero) return TimeSpan.Zero;
        TimeSpan elapsed;
        if (_lastL1Mono is { } m && _mono != null) elapsed = _mono() - m;      // in-process: monotonic (checker C10)
        else
        {
            if (Guest.LoginUtc.Count == 0) return TimeSpan.Zero;
            var last = Guest.LoginUtc[^1];
            if (now < last) return TimeSpan.Zero;                            // the wall clock went back: no basis to wait
            elapsed = now - last;
        }
        return elapsed >= _minSpacing ? TimeSpan.Zero : _minSpacing - elapsed;
    }

    /// <summary>Called by the L1 gate rule right before the send. Throws when the slot is not available.</summary>
    internal void ConsumeL1()
    {
        lock (_sync)
        {
            if (LoginDenial is { } why) throw new GateRefused($"L1 is not permitted now ({why})");
            _l1++;
            _lastL1Mono = _mono?.Invoke();
            Guest.RecordLogin(_clock());
        }
        _persist(); // the login time is on disk before the request leaves
    }

    /// <summary>The game-session handshake: only after an L1 of this budget, once per L1.</summary>
    public bool KbePermitted { get { lock (_sync) return _kbe < _l1; } }

    internal void ConsumeKbe()
    {
        lock (_sync)
        {
            if (_kbe >= _l1) throw new GateRefused("the game-session handshake is allowed once per account login, and only after it");
            _kbe++;
        }
    }

    /// <summary>The login of the last L1 is over (GuestLogin returned or threw): its game-session step either ran or
    /// will never run (L1 failed, was refused or cancelled, or the gate was sealed before the handshake). Its slot is
    /// closed so the next login is judged by the caps and the spacing alone; the L1 still counts, and no handshake
    /// can be added to an L1 that is over.</summary>
    internal void EndLogin()
    {
        lock (_sync) _kbe = _l1;
    }
}
