namespace Cnr.Core;

/// <summary>
/// The server's notion of "now". Everything time-based (events, daily resets, rewards) reads this,
/// never DateTime directly, so the simulated-clock run can move time forward.
/// </summary>
public interface IClock
{
    DateTimeOffset Now { get; }
}

public sealed class SystemClock : IClock
{
    private long _offsetTicks;

    public DateTimeOffset Now => DateTimeOffset.UtcNow.AddTicks(Interlocked.Read(ref _offsetTicks));

    /// <summary>Shift the clock (tests, simulated runs, the settings page). Never goes negative relative to real time unless asked.</summary>
    public void Advance(TimeSpan by) => Interlocked.Add(ref _offsetTicks, by.Ticks);

    public TimeSpan Offset => TimeSpan.FromTicks(Interlocked.Read(ref _offsetTicks));
}

public static class ClockExtensions
{
    public static ulong UnixSeconds(this IClock c) => (ulong)c.Now.ToUnixTimeSeconds();
    public static ulong UnixMillis(this IClock c) => (ulong)c.Now.ToUnixTimeMilliseconds();
}
