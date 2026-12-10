namespace Cnr.Services.Online.Events;

/// <summary>Event, coupon, shop and chest state (online-full.md §3.6). Saves written before the Halloween light and special-boss
/// events were removed still hold <c>Light</c> and <c>SpecialBoss</c> members: the account store's JSON reader skips
/// unknown members (System.Text.Json default, pinned by a test), so they load and are dropped at the next save.</summary>
public sealed class EventState
{
    public EventVipState Vip { get; set; } = new();
    /// <summary>Coupons spent through purchases: the cumulative recharge counter (RechargeEventRecord.counter).</summary>
    public uint RechargeCounter { get; set; }
    /// <summary>Recharge tiers (targets) already claimed.</summary>
    public List<uint> RechargeReceived { get; set; } = [];
    /// <summary>BuyItemWithCoupon limit counters: "group/name" -> counts (CouponLimitCounter, LoginExtraData 23).</summary>
    public Dictionary<string, CouponCount> CouponCounts { get; set; } = new();
    /// <summary>Special offers bought: "kind:id" -> DayStart of the purchase (hasPurchased while that offer period lasts).</summary>
    public Dictionary<string, ulong> SpecialOfferPurchases { get; set; } = new();
    /// <summary>Candy treasure boxes (theme chests; off by default).</summary>
    public Dictionary<uint, uint> CandyBoxes { get; set; } = new();
}

/// <summary>One coupon item's purchase counts: all time, and in the period of its limit type (day / week / month)
/// starting at <see cref="Stamp"/>.</summary>
public sealed class CouponCount
{
    public uint Total { get; set; }
    public ulong Stamp { get; set; }
    public uint InPeriod { get; set; }
}

/// <summary>EventVIP (CommonNotify EventVIPNotice): item count, gacha counter, daily record, collections.</summary>
public sealed class EventVipState
{
    public uint ItemCount { get; set; }
    public uint EventSlotCounter { get; set; }
    public ulong DailyRecordDay { get; set; }
    public bool DailyGiftReceived { get; set; }
    public uint ReceivedGiftCount { get; set; }
    /// <summary>Exchange-shop index -> times bought (EventVIP.limitedCollections map).</summary>
    public Dictionary<uint, uint> LimitedCollections { get; set; } = new();
    /// <summary>EventTasks.counters: taskType -> count.</summary>
    public Dictionary<uint, uint> Tasks { get; set; } = new();
    /// <summary>DayStart of the last daily event-item grant (0 = the starting balance was never granted).</summary>
    public ulong LastDailyGrant { get; set; }
}
