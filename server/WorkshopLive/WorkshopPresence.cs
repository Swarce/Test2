namespace Cnr.WorkshopLive;

/// <summary>A snapshot of <see cref="WorkshopPresence"/>: whether a game state was reported at all, whether the player
/// is in the workshop, the last reported state, when the in/out classification last changed (monotonic) and whether
/// the app is in the background (<see cref="WorkshopPresence.PausedState"/>; it then counts as outside the workshop).</summary>
public readonly record struct PresenceSnapshot(bool Known, bool InWorkshop, int State, TimeSpan Since, bool Paused = false);

/// <summary>
/// Whether the player is in the workshop scene (embLIVE2 finding A, live_relogin F1): the game's own scene funnel
/// <c>GameStateManager::ChangeGameStateTo(state)</c> is traced by libcnrboot, which passes the state to libcnrsrv's
/// <c>cnr_game_state</c> export on every change. Workshop states (Game.SceneState.GameStateType, V from the Cpp2IL
/// skeletons): GS_UGC 9, GS_MapEditSelect 10, GS_MapEdit 11, GS_SkinEdit 12, GS_WeaponEdit 13, GS_MapReview 14,
/// GS_MapPrefabEdit 15, GS_MapPrefabReview 16, GS_CustomWeapon 19, GS_ArmorEdit 20, GS_CustomEdit 26. GS_Loading 4 and
/// GS_WeaponTest 18 inherit the previous classification (the workshop's weapon test goes 9 -> 4 -> 18 -> 9; 18 entered
/// from the lobby is the shooting range, not the workshop). Everything else (GS_Home 2, battles, the store 17, ...) is
/// outside. The held game session's idle clock does not run while the player is inside (bounded by
/// GuestConstants.WorkshopSceneIdleCap without any workshop request) and counts from the moment they left.
/// The app going to the background counts as leaving the workshop (embLIVE2 review R1): libcnrboot also traces the
/// stock <c>clientapp::OnApplicationPause(bool)</c> and passes the pseudo-states <see cref="PausedState"/> (-1) and
/// <see cref="ResumedState"/> (-2); pausing changes no GameStateType, so without it a player who backgrounds the app in a
/// workshop scene would keep the held session (one stock tick every 16 s) for the 30-minute scene cap instead of 2 min.
/// While paused the player is outside (since the pause); on resume the scene classification is back, a workshop scene
/// counting from the resume. It is only a signal: it never opens a session and never sends anything. Thread-safe; <see cref="Set"/> runs on the
/// game's main thread (through the native export) and does no I/O, no logging and no waiting beyond one short lock.
/// Expected; to be confirmed on a device.
/// </summary>
public sealed class WorkshopPresence
{
    /// <summary>The process-wide instance the native export feeds (the embedded host wires it into LiveOptions).</summary>
    public static WorkshopPresence Shared { get; } = new(LiveOptions.SystemMonotonic);

    private readonly Func<TimeSpan> _mono;
    private readonly object _lock = new();
    private bool _known, _in;
    private int _state = -1;
    private TimeSpan _since;
    private bool _paused;
    private TimeSpan _pausedAt;
    private long _changes;

    /// <summary>The pseudo-state libcnrboot passes when the app goes to the background (OnApplicationPause(true)).</summary>
    public const int PausedState = -1;
    /// <summary>The pseudo-state libcnrboot passes when the app comes back (OnApplicationPause(false)).</summary>
    public const int ResumedState = -2;

    public WorkshopPresence(Func<TimeSpan> monotonic) => _mono = monotonic;

    /// <summary>True for the states that are the workshop itself.</summary>
    public static bool IsWorkshopState(int state) => state is >= 9 and <= 16 or 19 or 20 or 26;

    /// <summary>True for the states that keep the previous classification (GS_Loading 4, GS_WeaponTest 18).</summary>
    public static bool Inherits(int state) => state is 4 or 18;

    /// <summary>How many states were reported (status page, tests).</summary>
    public long Reports => Interlocked.Read(ref _changes);

    /// <summary>A state change of the game (any thread; never throws).</summary>
    public void Set(int state)
    {
        var now = _mono();
        lock (_lock)
        {
            if (state == PausedState)
            {
                if (!_paused) { _paused = true; _pausedAt = now; }
                if (!_known) { _known = true; _in = false; _since = now; }
                Interlocked.Increment(ref _changes);
                return;
            }
            if (state == ResumedState)
            {
                if (_paused)
                {
                    _paused = false;
                    if (_in) _since = now;                                   // back in a workshop scene from now on
                }
                Interlocked.Increment(ref _changes);
                return;
            }
            bool inside = IsWorkshopState(state) || (Inherits(state) && _in);
            if (!_known || inside != _in) _since = now;
            _known = true;
            _in = inside;
            _state = state;
        }
        Interlocked.Increment(ref _changes);
    }

    public PresenceSnapshot Snapshot()
    {
        lock (_lock)
        {
            if (!_paused) return new PresenceSnapshot(_known, _in, _state, _since);
            // in the background: outside the workshop, since the pause when the player was inside (or entered one meanwhile)
            var since = _in ? (_since > _pausedAt ? _since : _pausedAt) : _since;
            return new PresenceSnapshot(_known, false, _state, since, Paused: true);
        }
    }
}
