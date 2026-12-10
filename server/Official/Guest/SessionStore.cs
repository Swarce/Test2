using System.Text.Json;

namespace Cnr.Official.Guest;

/// <summary>
/// session.json in the guest folder: the /api token of the guest, when it was obtained and the FRONTEND origin it was obtained for
/// (design §6A.4, §6A.6, §8, §L.3.7). A stored token is valid only until (a) an /api read rejects it or (b) it is older than
/// 24 hours; and it is presented only to the FRONTEND origin it was obtained for. A rejected, expired or
/// foreign-origin token is deleted at once. The file lives in the guest folder (the phone's internal app storage; the PC
/// tool has no login and no guest folder), and its value is never printed (logs say <c>token: present (n chars)</c>).
/// </summary>
public sealed class SessionStore
{
    public const string FileName = "session.json";
    public const string Format = "cnr-workshop-session";
    public const int FormatVersion = 1;

    private readonly string _path;
    private readonly Func<DateTimeOffset> _clock;
    private readonly TimeSpan _maxAge;
    private SessionToken? _stored;
    private string? _storedOrigin;
    private DateTimeOffset _storedUtc;

    /// <summary>The token that may be presented to the bound FRONTEND origin, or null.</summary>
    public SessionToken? Current { get; private set; }
    /// <summary>True when <see cref="Current"/> was obtained by a login in this run (not loaded from disk).</summary>
    public bool CurrentFromThisRun { get; private set; }
    /// <summary>When the current token was obtained (UTC).</summary>
    public DateTimeOffset? CurrentObtainedUtc => Current == null ? null : _storedUtc;

    /// <param name="guestDir">The guest folder (the same folder as guest.json).</param>
    /// <param name="maxAge">At most <see cref="GuestConstants.TokenMaxAge"/> (overridable only downwards).</param>
    public SessionStore(string guestDir, Func<DateTimeOffset> clock, TimeSpan? maxAge = null)
    {
        _path = Path.Combine(guestDir, FileName);
        _clock = clock;
        _maxAge = maxAge is { } m && m < GuestConstants.TokenMaxAge ? m : GuestConstants.TokenMaxAge;
        LoadFile();
    }

    /// <summary>True when a token is stored on disk (whatever its origin) that is not yet too old: used before the
    /// router check to predict whether a login will be needed.</summary>
    public bool HasFreshStoredToken
    {
        get
        {
            var now = _clock();
            return _stored != null && now >= _storedUtc && now - _storedUtc < _maxAge;
        }
    }

    /// <summary>Bind to the FRONTEND origin of this run's accepted router answer. A stored token for another origin,
    /// an expired one or one from the future is deleted and never presented.</summary>
    public void Bind(string frontendOrigin)
    {
        Current = null; CurrentFromThisRun = false;
        if (_stored == null) return;
        if (_storedOrigin != frontendOrigin || !HasFreshStoredToken) { Invalidate(); return; }
        Current = _stored;
    }

    /// <summary>Store this run's new token for <paramref name="frontendOrigin"/> (atomic write).</summary>
    public void Save(SessionToken token, string frontendOrigin)
    {
        var now = _clock();
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteString("format", Format);
            w.WriteNumber("formatVersion", FormatVersion);
            w.WriteString("note", "The throwaway workshop guest's reading pass. Not yours, but do not post this file.");
            w.WriteString("token", token.ValueForStore);
            w.WriteString("obtainedUtc", GuestIdentity.Iso(now));
            w.WriteString("frontendOrigin", frontendOrigin);
            w.WriteEndObject();
        }
        AtomicFile.Write(_path, ms.ToArray());
        _stored = token; _storedOrigin = frontendOrigin; _storedUtc = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds());
        Current = token; CurrentFromThisRun = true;
    }

    /// <summary>Delete the stored token (an /api read rejected it, it expired, or FRONTEND changed).</summary>
    public void Invalidate()
    {
        Current = null; CurrentFromThisRun = false; _stored = null; _storedOrigin = null;
        try { if (File.Exists(_path)) File.Delete(_path); } catch (IOException) { }
    }

    private void LoadFile()
    {
        if (!File.Exists(_path)) return;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(_path));
            var e = doc.RootElement;
            if (S(e, "format") != Format || !e.TryGetProperty("formatVersion", out var v) || v.GetInt32() != FormatVersion) { Invalidate(); return; }
            if (!SessionToken.TryCreate(S(e, "token"), out var t)) { Invalidate(); return; }
            var origin = S(e, "frontendOrigin");
            var when = S(e, "obtainedUtc");
            if (origin == null || when == null) { Invalidate(); return; }
            _stored = t; _storedOrigin = origin; _storedUtc = GuestIdentity.Time(when);
        }
        catch (Exception x) when (x is JsonException or FormatException or InvalidOperationException) { Invalidate(); }
    }

    private static string? S(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

/// <summary>
/// The run's shared login budget, passed to both gates (design §6A.5, §L.3.7). <see cref="LoginPermitted"/> is true
/// only when no valid token is stored, this budget's login slots are not used up, the guest is usable and the rolling
/// daily cap (3 per 24 hours per guest) allows it. A PC run has ONE slot. The phone's process budget may have two
/// (one login plus one re-login after a stale stored token, design §L.3.7); never more. L1 and the game-session
/// handshake each consume their slot BEFORE the send (the L1 slot also records the login time in guest.json and saves
/// it first), so a failure after the send still counts and nothing can loop. One handshake per L1, never more.
/// </summary>
public sealed class RunBudget
{
    /// <summary>The most logins one budget (one PC run, one phone process) may ever hold.</summary>
    public const int MaxLoginsPerBudget = 2;

    private readonly SessionStore _session;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Action _persist;
    private int _l1, _kbe;

    /// <param name="loginSlots">1 (PC run, the default) or 2 (a phone process); clamped to 1..<see cref="MaxLoginsPerBudget"/>.</param>
    public RunBudget(GuestIdentity guest, SessionStore session, Func<DateTimeOffset> clock, Action persist, int loginSlots = 1)
    {
        Guest = guest; _session = session; _clock = clock; _persist = persist;
        LoginSlots = Math.Clamp(loginSlots, 1, MaxLoginsPerBudget);
    }

    public GuestIdentity Guest { get; }
    public int LoginSlots { get; }
    public int LoginsThisRun => _l1;
    public bool L1Used => _l1 > 0;

    /// <summary>The daily cap allows one more login now.</summary>
    public bool DailyCapAllows => Guest.LoginsInLast24h(_clock()) < GuestConstants.LoginsPer24h;

    public bool LoginPermitted => _session.Current == null && _l1 < LoginSlots && _kbe == _l1 && Guest.Unusable == null && DailyCapAllows;

    /// <summary>Called by the L1 gate rule right before the send. Throws when the slot is not available.</summary>
    internal void ConsumeL1()
    {
        if (!LoginPermitted) throw new GateRefused("L1 is not permitted now (a token is stored, this run's login slots are used, the daily cap is used or the guest is unusable)");
        _l1++;
        Guest.RecordLogin(_clock());
        _persist(); // the login time is on disk before the request leaves
    }

    /// <summary>The game-session handshake: only after an L1 of this budget, once per L1.</summary>
    public bool KbePermitted => _kbe < _l1;

    internal void ConsumeKbe()
    {
        if (!KbePermitted) throw new GateRefused("the game-session handshake is allowed once per account login, and only after it");
        _kbe++;
    }
}
