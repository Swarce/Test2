namespace Cnr.Services.Online.Common;

/// <summary>
/// A per-period counter map (the client's <c>DailyContent.dailyLimit</c> keys, <c>AddDailyLimitNum</c>): the values
/// belong to the period that starts at <see cref="Stamp"/> and read as empty in any other period. Every accessor takes
/// the current time and resets the map first when the period rolled over, so a cap is enforced by the server whatever
/// the client counted (its own counter is a no-op until alias 26 onDailyContent arrives). Daily counters use
/// <see cref="Periods.DayStart(ulong)"/>, weekly ones <see cref="Periods.WeekStart(ulong)"/>.
/// </summary>
public sealed class PeriodCounters
{
    /// <summary>Start of the period the values belong to (unix seconds); 0 = never used.</summary>
    public ulong Stamp { get; set; }

    /// <summary>Counter key -> count in the current period.</summary>
    public Dictionary<uint, int> Values { get; set; } = new();

    /// <summary>Move to the period containing <paramref name="now"/>; returns true when the stored values were dropped
    /// (a rollover). <paramref name="weekly"/> picks the week instead of the day.</summary>
    public bool Roll(ulong now, bool weekly = false)
    {
        ulong start = weekly ? Periods.WeekStart(now) : Periods.DayStart(now);
        if (Stamp == start) return false;
        bool had = Values.Count > 0;
        Stamp = start;
        Values.Clear();
        return had;
    }

    /// <summary>The count of <paramref name="key"/> in the period of <paramref name="now"/>.</summary>
    public int Get(uint key, ulong now, bool weekly = false)
    {
        Roll(now, weekly);
        return Values.GetValueOrDefault(key);
    }

    /// <summary>Add <paramref name="n"/> to <paramref name="key"/> (saturating at int range) and return the new count.</summary>
    public int Add(uint key, int n, ulong now, bool weekly = false)
    {
        Roll(now, weekly);
        long v = (long)Values.GetValueOrDefault(key) + n;
        int r = (int)Math.Clamp(v, int.MinValue, int.MaxValue);
        Values[key] = r;
        return r;
    }

    /// <summary>Take up to <paramref name="want"/> of the remaining allowance under <paramref name="cap"/>; returns the
    /// amount granted (0 when the cap is reached) and counts it.</summary>
    public int TakeUpTo(uint key, int want, int cap, ulong now, bool weekly = false)
    {
        int have = Get(key, now, weekly);
        int n = Math.Max(0, Math.Min(want, cap - have));
        if (n > 0) Add(key, n, now, weekly);
        return n;
    }

    public PeriodCounters Clone() => new() { Stamp = Stamp, Values = new Dictionary<uint, int>(Values) };
}

/// <summary>The daily-limit keys this wave uses (the client's AddDailyLimitNum keys, research notes; caps from the
/// client's const table where it has one).</summary>
public static class DailyKeys
{
    public const uint GuildSignIn = 1, GuildDonateCoins = 2, GuildDonateGems = 3, FreeChest = 7, FreeReforge = 9,
        GuildStoreItem1 = 10, SinglePoints = 11, FreeDoubleReward = 12, FestivalGachaFree = 26, VideoSlot = 31,
        ThemeChestAds = 46, HomelandFreeGift = 48, GemBoost = 49, FreeSupply = 50, SlotFreeAds1 = 53, SlotFreeAds2 = 54,
        ElectionLike = 55, FreeMaterial = 59, BattlePassPostMatchExp = 62, PurchaseWindowDaily = 65, LightEventLuckyExchange = 68;
}
