namespace Cnr.Services.Online.Events;

/// <summary>Event, coupon, shop and chest state (design §2.6).</summary>
public sealed class EventState
{
    public LightEventState Light { get; set; } = new();
    public EventVipState Vip { get; set; } = new();
    public SpecialBossState SpecialBoss { get; set; } = new();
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

/// <summary>LightEventRecord (LoginExtraData 22): pumpkins (first) / crystals (second) and the gacha bookkeeping.</summary>
public sealed class LightEventState
{
    public uint FirstItems { get; set; }
    public uint SecondItems { get; set; }
    public uint Lighted { get; set; }
    public uint HasSlotedCount { get; set; }
    public uint LimitedSlotedCount { get; set; }
    public List<uint> LightedRewards { get; set; } = [];
    public Dictionary<uint, uint> ExchangeCounters { get; set; } = new();
    /// <summary>DayStart of the last daily pumpkin grant (0 = the starting balance was never granted).</summary>
    public ulong LastDailyGrant { get; set; }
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

/// <summary>SpecialBossStorage (LoginExtraData 18); the daily fields belong to <see cref="RecordDay"/>.</summary>
public sealed class SpecialBossState
{
    public ulong RecordDay { get; set; }
    public uint DailyItems { get; set; }
    public List<uint> DailyReceived { get; set; } = [];
}
