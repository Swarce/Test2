namespace Cnr.Services.Online.Common;

/// <summary>
/// The client's period functions (global build, not CN): the day starts at 00:00 UTC (GetStartServerTime, the CN +8 h
/// offset is not used) and the week on Monday 00:00 UTC (GetStartWeekTime). All arithmetic in unsigned unix seconds,
/// as in the client. The login flag buckets (<see cref="Kbe.LoginExtraDataBuilder"/>) and every daily/weekly counter use these.
/// </summary>
public static class Periods
{
    public const ulong Day = 86_400;
    public const ulong Week = 7 * Day;

    /// <summary>00:00 UTC of <paramref name="now"/>'s day, in unix seconds.</summary>
    public static ulong DayStart(ulong now) => now / Day * Day;

    /// <summary>Monday 00:00 UTC of <paramref name="now"/>'s week (offset 259200 = 3 days: unix day 0 is a Thursday).</summary>
    public static ulong WeekStart(ulong now) => (now + 259_200) / Week * Week - 259_200;

    public static ulong DayStart(DateTimeOffset now) => DayStart(Unix(now));
    public static ulong WeekStart(DateTimeOffset now) => WeekStart(Unix(now));

    /// <summary>Unix seconds of <paramref name="now"/> (0 for a time before the epoch).</summary>
    public static ulong Unix(DateTimeOffset now) => (ulong)Math.Max(0, now.ToUnixTimeSeconds());
}
