using Cnr.Services.Online.Rewards;

namespace Cnr.Services.Online.Events;

/// <summary>
/// Constants of the live events. Client constants are marked with where they come from; everything marked INFERRED is
/// authored because the real table is baked in a client constructor that has not been extracted (FestivalGacha exchange)
/// or lives only on the real server (daily gift box). A device log can contradict any INFERRED value;
/// the client's own screen may then show other items than the ones granted.
/// </summary>
public static class EventTables
{
    // ---- EventVIP (FestivalGacha "Xmas26Limited") ------------------------------------------------------------------

    /// <summary>Starting event items (the exchange currency) and the daily top-up (online-full.md §3.6).</summary>
    public const uint StartingEventItems = 1000, DailyEventItems = 500;
    /// <summary>FestivalGacha exchange (INFERRED): event items per index and buys per index.</summary>
    public const uint CollectionPrice = 100, CollectionLimit = 5;

    /// <summary>Exchange item of an index (INFERRED).</summary>
    public static Reward CollectionReward(uint index) => (index % 3) switch
    {
        0 => new Reward(RewardEngine.WeaponGradeStone, 300),
        1 => new Reward(RewardEngine.WeaponGradeCore, 5, 4),
        _ => new Reward(RewardEngine.WeaponGradeCore, 2, 5),
    };

    /// <summary>The daily Xmas gift box (INFERRED) and its 1-in-10 lucky bonus.</summary>
    public static List<Reward> DailyGiftBox() => [new(RewardEngine.WeaponGradeStone, 100), new(RewardEngine.GiftBox, 10)];
    public static Reward LuckyBonus() => new(RewardEngine.WeaponGradeCore, 2, 5);
    public const uint LuckyOneIn = 10;

    // ---- cumulative recharge ("Recharge26", ConfigNotify 23, server-authored) -------------------------------------

    public const string RechargeEventName = "Recharge26";

    /// <summary>
    /// Recharge tiers (coupons spent) and their rewards: exactly the six rows the client's UI bakes in
    /// (<c>CumulativeRechargeEventCtrl::CreateTiers</c> 0x369C058 and its <c>.cctor</c> 0x369D1F8, read with dg6; the
    /// event window ignores the tiers pushed in ConfigNotify 23 and claims by these targets). GiftBox x n is
    /// <c>CreateLightEventReward(n)</c> = Reward{type 3, num n}; the four specified rewards are {type, num 1, itemId}.
    /// The tiers before polish tier 1 (980 / 1980 / 3280 / 6480, INFERRED) never matched a client claim; a save that
    /// holds one of them in its received set still loads (the old target simply never matches again).
    /// </summary>
    public static readonly IReadOnlyList<(uint Target, Reward[] Rewards)> RechargeTiers =
    [
        (60, [new(RewardEngine.GiftBox, 10)]),
        (300, [new(RewardEngine.GiftBox, 25)]),
        (900, [new(RewardEngine.GiftBox, 25), new(RewardEngine.UserIconFrame, 1, 169)]),
        (1600, [new(RewardEngine.GiftBox, 50), new(RewardEngine.Spray, 1, 67)]),
        (2800, [new(RewardEngine.GiftBox, 50), new(RewardEngine.BackgroundFrame, 1, 17)]),
        (3888, [new(RewardEngine.GiftBox, 100), new(RewardEngine.Armor, 1, 446)]),
    ];
}
