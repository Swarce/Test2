using Cnr.Services.Online.Rewards;

namespace Cnr.Services.Online.Events;

/// <summary>
/// Constants of the live events. Client constants are marked with where they come from; everything marked INFERRED is
/// authored because the real table is baked in a client constructor that has not been extracted (FestivalGacha exchange)
/// or lives only on the real server (recharge tiers, daily gift box). A device log can contradict any INFERRED value;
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

    /// <summary>Recharge tiers (coupons spent) and their rewards (INFERRED, design: 60 / 300 / 980 / 1980 / 3280 / 6480).</summary>
    public static readonly IReadOnlyList<(uint Target, Reward[] Rewards)> RechargeTiers =
    [
        (60, [new(RewardEngine.GiftBox, 20), new(RewardEngine.WeaponGradeStone, 200)]),
        (300, [new(RewardEngine.GiftBox, 50), new(RewardEngine.WeaponGradeCore, 5, 4)]),
        (980, [new(RewardEngine.GiftBox, 100), new(RewardEngine.WeaponGradeCore, 10, 4)]),
        (1980, [new(RewardEngine.GiftBox, 200), new(RewardEngine.WeaponGradeCore, 5, 5)]),
        (3280, [new(RewardEngine.GiftBox, 300), new(RewardEngine.WeaponGradeCore, 10, 5)]),
        (6480, [new(RewardEngine.GiftBox, 500), new(RewardEngine.WeaponGradeCore, 20, 5)]),
    ];
}
