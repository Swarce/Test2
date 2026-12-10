namespace Cnr.Services.Online.Events;

/// <summary>Event, coupon, shop and chest state (design §2.6).</summary>
public sealed class EventState
{
    public LightEventState Light { get; set; } = new();
    public EventVipState Vip { get; set; } = new();
    public SpecialBossState SpecialBoss { get; set; } = new();
    /// <summary>Coupon spent through purchases: the cumulative recharge counter.</summary>
    public uint RechargeCounter { get; set; }
    public List<uint> RechargeReceived { get; set; } = [];
    /// <summary>Coupon item limits: "group/name" -> all-time count; daily counts live in the weekly/daily counters.</summary>
    public Dictionary<string, uint> CouponAllTime { get; set; } = new();
    public Dictionary<string, uint> CouponDaily { get; set; } = new();
    public ulong CouponDailyStamp { get; set; }
    /// <summary>Special offer collection (LoginExtraData 8): kind -> offers.</summary>
    public Dictionary<uint, List<SpecialOfferState>> SpecialOffers { get; set; } = new();
    public ulong SpecialOffersExpire { get; set; }
    /// <summary>Candy treasure boxes (theme chests).</summary>
    public Dictionary<uint, uint> CandyBoxes { get; set; } = new();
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
    public List<uint> LimitedCollections { get; set; } = [];
    public Dictionary<uint, uint> Tasks { get; set; } = new();
    public ulong LastDailyGrant { get; set; }
}

/// <summary>SpecialBossStorage (LoginExtraData 18).</summary>
public sealed class SpecialBossState
{
    public ulong RecordDay { get; set; }
    public uint DailyItems { get; set; }
    public List<uint> DailyReceived { get; set; } = [];
}

public sealed class SpecialOfferState
{
    public uint Id { get; set; }
    public bool HasPurchased { get; set; }
}
