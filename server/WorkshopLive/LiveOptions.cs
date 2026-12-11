using Cnr.Core;
using Cnr.Official.Platform;

namespace Cnr.WorkshopLive;

/// <summary>
/// The time budgets of the live gallery (design §L.3.4, §L.3.5, §L.3.7; all I until a device run measures the client's
/// own timeouts, LD8/LD9). The gallery is never blocked longer than its budget: on expiry the request is answered
/// local-only (lists) or 404 (GETs). Tests shorten them.
/// </summary>
public sealed record LiveBudgets
{
    /// <summary>How long the first live-capable request waits for router + guest login; the login goes on in the
    /// background and the next request uses it.</summary>
    public TimeSpan FirstSessionWait { get; init; } = TimeSpan.FromSeconds(6);
    /// <summary>One client list request (all its official calls together).</summary>
    public TimeSpan List { get; init; } = TimeSpan.FromSeconds(8);
    /// <summary>One /api read (the bridge's read timeout).</summary>
    public TimeSpan ApiRead { get; init; } = TimeSpan.FromSeconds(6);
    /// <summary>The router check.</summary>
    public TimeSpan Router { get; init; } = TimeSpan.FromSeconds(8);
    /// <summary>A preview or creator icon GET.</summary>
    public TimeSpan Preview { get; init; } = TimeSpan.FromSeconds(8);
    /// <summary>A Data GET (Share/Data for a copy, Shadow/Data during a room join, checker C8).</summary>
    public TimeSpan Data { get; init; } = TimeSpan.FromSeconds(20);
    /// <summary>The whole "use" (copy) handler.</summary>
    public TimeSpan Copy { get; init; } = TimeSpan.FromSeconds(25);
}

/// <summary>
/// Everything the live gallery needs from its host (design §L.3.9): where its files live, the settings, the clock, the
/// random source for the one guest id R (the phone: /dev/urandom), and where the stock Greetings channel may be found in
/// the player's own installed copy (design §L.1.2). Nothing here is read or sent at construction.
/// </summary>
public sealed record LiveOptions
{
    /// <summary><c>&lt;files&gt;/cnr-data/workshop-live</c>: guest.json, seen.bin, cache/, ended.json (internal storage;
    /// never mirrored to the external log folder). No session.json any more: the token lives in memory only.</summary>
    public required string Dir { get; init; }
    /// <summary>The kill-switch markers (design §L.3.8): the first is the internal one the status page writes.</summary>
    public required IReadOnlyList<string> MarkerPaths { get; init; }
    public required LiveWorkshopSettings Settings { get; init; }
    public required Func<DateTimeOffset> Now { get; init; }
    public required IRandomSource Random { get; init; }
    /// <summary>Candidate files holding the stock Greetings channel, in order (global-metadata.dat, then base.apk).</summary>
    public Func<IEnumerable<string>> BusinessIdCandidates { get; init; } = () => [];
    /// <summary>The rate limiter's and the login's wait (tests advance a fake clock instead of sleeping).</summary>
    public Func<TimeSpan, CancellationToken, Task>? Delay { get; init; }
    /// <summary>The monotonic clock of the held game session, the idle close and the in-process login spacing (design
    /// §K, checker C10): a wall-clock jump must not close a session or suppress a tick. Default: Stopwatch.</summary>
    public Func<TimeSpan> Monotonic { get; init; } = SystemMonotonic;
    /// <summary>Whether the player is in the workshop scene (embLIVE2 F1; on the same clock as <see cref="Monotonic"/>).
    /// Null: no scene signal (the PC host, older loaders, most tests): only workshop requests move the idle clock.
    /// The embedded host passes <see cref="WorkshopPresence.Shared"/>, fed by the <c>cnr_game_state</c> export.</summary>
    public WorkshopPresence? Presence { get; init; }
    /// <summary>The held game session's pump wait (default Task.Delay; tests: a virtual timer the test advances).</summary>
    public Func<TimeSpan, CancellationToken, Task> KeepAliveDelay { get; init; } = (d, ct) => Task.Delay(d, ct);

    private static readonly long Origin = System.Diagnostics.Stopwatch.GetTimestamp();
    /// <summary>The process's monotonic clock (Stopwatch since the type was first used): the default of
    /// <see cref="Monotonic"/> and the clock of <see cref="WorkshopPresence.Shared"/>.</summary>
    public static TimeSpan SystemMonotonic() => System.Diagnostics.Stopwatch.GetElapsedTime(Origin);
    public LiveBudgets Budgets { get; init; } = new();

    /// <summary>The folder layout and markers of the embedded server: <paramref name="dataDir"/> is
    /// <c>&lt;files&gt;/cnr-data</c>; the internal marker is <c>&lt;files&gt;/cnr_no_live_workshop</c> (the
    /// cnr_no_t3 / cnr_no_b2 pattern) and the external one sits in the app's external files folder.</summary>
    public static (string Dir, IReadOnlyList<string> Markers) Layout(string dataDir, string package = Cnr.Services.Online.Config.ApkLocator.Package)
    {
        string files = Path.GetDirectoryName(Path.GetFullPath(dataDir)) ?? dataDir;
        return (Path.Combine(dataDir, "workshop-live"),
            [Path.Combine(files, LiveState.MarkerName), $"/storage/emulated/0/Android/data/{package}/files/{LiveState.MarkerName}"]);
    }
}
