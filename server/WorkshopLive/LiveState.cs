using System.Text.Json;
using Cnr.Core;
using Cnr.Official;

namespace Cnr.WorkshopLive;

/// <summary>
/// On / off for the live gallery (design §L.3.7, §L.3.8): the settings switch, the kill-switch markers (stat cached for
/// 10 s), the end of life (from 2027-01-16 the first unreachable failure writes <c>ended.json</c> and live stays off;
/// from 2027-02-01 nothing is sent at all, whatever the files say), reasons that switch live off for this process
/// (TOKEN_REFUSED_FIRST_READ, TOKEN_DIES_WHILE_CONNECTED, NO_BUSINESS_ID, an unusable guest, no bridge, ...), and the circuit breaker (3 consecutive failures:
/// paused 10 minutes; 429 / RequestDuplicated: paused max(Retry-After, 5 minutes)). Thread-safe.
/// </summary>
public sealed class LiveState
{
    public const string MarkerName = "cnr_no_live_workshop";
    public const string EndedFile = "ended.json";
    public const int BreakerFailures = 3;
    public static readonly TimeSpan BreakerPause = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan RateLimitPause = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan MarkerCache = TimeSpan.FromSeconds(10);

    private readonly LiveOptions _o;
    private readonly object _lock = new();
    private int _failures;
    private DateTimeOffset _pausedUntil;
    private string? _pauseReason;
    private DateTimeOffset _markerChecked = DateTimeOffset.MinValue;
    private bool _marker;

    public LiveState(LiveOptions options) { _o = options; }

    /// <summary>Raised AFTER a switch may have turned live off (player switch, process off, a pause, ended.json), always
    /// outside this object's lock (checker C7): the held game session closes at once instead of at its next poll.</summary>
    public event Action? Changed;

    private void RaiseChanged()
    {
        var h = Changed;
        if (h == null) return;
        try { h(); } catch (Exception e) { Log.Warn("live", $"internal: a switch listener failed ({e.GetType().Name})"); }
    }

    /// <summary>Why live is off for the rest of this process (null while it may run).</summary>
    public string? ProcessOff { get; private set; }
    public string? LastOutcome { get; private set; }
    public DateTimeOffset? LastOutcomeUtc { get; private set; }

    private string EndedPath => Path.Combine(_o.Dir, EndedFile);

    /// <summary>True when live traffic may be attempted now; otherwise <paramref name="reason"/> says why not.</summary>
    public bool Allowed(out string reason)
    {
        var now = _o.Now();
        lock (_lock)
        {
            if (!_o.Settings.Enabled) { reason = "switched off in online.json (LiveWorkshop.Enabled)"; return false; }
            if (now >= Endpoints.RefuseFrom) { reason = "the official servers closed on 16 January 2027; nothing is sent after 1 February 2027"; return false; }
            if (MarkerPresent(now)) { reason = $"switched off by the {MarkerName} marker"; return false; }
            if (File.Exists(EndedPath)) { reason = "ended: the official workshop stopped answering after the shutdown (delete workshop-live/ended.json to allow one new attempt)"; return false; }
            if (ProcessOff != null) { reason = ProcessOff; return false; }
            if (now < _pausedUntil) { reason = $"paused until {_pausedUntil:HH:mm} UTC ({_pauseReason})"; return false; }
        }
        reason = "";
        return true;
    }

    private bool MarkerPresent(DateTimeOffset now)
    {
        if (now - _markerChecked < MarkerCache && now >= _markerChecked) return _marker;
        _markerChecked = now;
        _marker = _o.MarkerPaths.Any(p => { try { return File.Exists(p); } catch (Exception) { return false; } });
        return _marker;
    }

    /// <summary>Consecutive failures counted towards the breaker (tests, status).</summary>
    internal int Failures { get { lock (_lock) return _failures; } }

    public void RecordSuccess(string what)
    {
        lock (_lock) { _failures = 0; Note(what); }
    }

    /// <summary>A network, TLS, 5xx or protocol failure. <paramref name="unreachable"/>: DNS, connect, TLS, a router
    /// error or maintenance (the kinds that, after the shutdown date, mean the official side is gone).</summary>
    public void RecordFailure(string what, bool unreachable)
    {
        var now = _o.Now();
        bool changed = false;
        lock (_lock)
        {
            Note(what);
            if (unreachable && now >= Endpoints.Shutdown && !File.Exists(EndedPath)) { WriteEnded(now, what); changed = true; }
            if (++_failures >= BreakerFailures)
            {
                _failures = 0;
                _pausedUntil = now + BreakerPause;
                _pauseReason = $"{BreakerFailures} failures in a row; last: {what}";
                Log.Warn("live", $"paused for {BreakerPause.TotalMinutes:0} minutes after {BreakerFailures} failures in a row (last: {what}); the gallery is local-only meanwhile");
                changed = true;
            }
        }
        if (changed) RaiseChanged();
    }

    public void Pause(TimeSpan d, string why)
    {
        var now = _o.Now();
        lock (_lock)
        {
            Note(why);
            if (now + d > _pausedUntil) { _pausedUntil = now + d; _pauseReason = why; }
            Log.Warn("live", $"paused for {d.TotalMinutes:0} minutes ({why})");
        }
        RaiseChanged();
    }

    /// <summary>Live off for the rest of this process (a new process tries again, except where a file says otherwise).</summary>
    public void SetProcessOff(string reason)
    {
        lock (_lock)
        {
            if (ProcessOff != null) return;
            ProcessOff = reason;
            Note(reason);
            Log.Warn("live", $"live workshop off for this run: {reason}; the gallery is local-only");
        }
        RaiseChanged();
    }

    /// <summary>The status-page switch: writes (off) or deletes (on) the internal marker.</summary>
    public void SetPlayerSwitch(bool on)
    {
        var marker = _o.MarkerPaths.FirstOrDefault();
        if (marker == null) return;
        try
        {
            if (on) { if (File.Exists(marker)) File.Delete(marker); }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
                File.WriteAllText(marker, "The player switched the live workshop off on the status page.\n");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn("live", $"cannot {(on ? "delete" : "write")} the kill-switch marker: {e.Message}");
        }
        lock (_lock) _markerChecked = DateTimeOffset.MinValue;
        Log.Info("live", on ? "the player switched the live workshop on" : "the player switched the live workshop off");
        if (!on) RaiseChanged();
    }

    private void Note(string what) { LastOutcome = what; LastOutcomeUtc = _o.Now(); }

    private void WriteEnded(DateTimeOffset now, string why)
    {
        try
        {
            Directory.CreateDirectory(_o.Dir);
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
            {
                w.WriteStartObject();
                w.WriteString("utc", LiveFiles.Iso(now));
                w.WriteString("reason", why);
                w.WriteString("note", "The official workshop stopped answering after the shutdown. Delete this file to allow one new attempt.");
                w.WriteEndObject();
            }
            LiveFiles.WriteAtomic(EndedPath, ms.ToArray());
            Log.Warn("live", $"the official workshop is gone ({why}); live stays off from now on (workshop-live/{EndedFile})");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn("live", $"cannot write {EndedFile}: {e.Message}");
        }
    }
}
