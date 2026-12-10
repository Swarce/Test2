using Cnr.Services.Online.Rewards;

namespace Cnr.Services.Online.Events;

/// <summary>
/// Constants of the live events. Client constants are marked with where they come from; everything marked INFERRED is
/// authored because the real table is baked in a client constructor that has not been extracted (COCGacha stages and
/// exchange, FestivalGacha exchange, DailyBattle tiers) or lives only on the real server (recharge tiers, daily gift
/// box). A device log can contradict any INFERRED value; the client's own screen may then show other items than the
/// ones granted.
/// </summary>
public static class EventTables
{
    // ---- COCGacha (light event "Halloween26Limited") --------------------------------------------------------------

    /// <summary>Pumpkins per draw (COCGachaIAPCtrl.EventItemCostPerGacha = 50, client constant); the client deducts
    /// 50 x count locally (AddLightEventItem(1, -50*count)) and the server mirrors it.</summary>
    public const uint PumpkinsPerDraw = 50;
    /// <summary>Pity target (COCGachaIAPCtrl.LimitedPityTarget = 50, client constant).</summary>
    public const uint LimitedPityTarget = 50;
    /// <summary>Daily lucky-point exchanges (COCGachaIAPCtrl.LuckyPointDailyLimit = 5, client constant) and the pumpkins
    /// one exchange gives (INFERRED: one draw's worth).</summary>
    public const int LuckyExchangeDailyCap = 5;
    public const uint LuckyExchangePumpkins = 50;
    /// <summary>Starting pumpkins and the daily top-up (design §1.4).</summary>
    public const uint StartingPumpkins = 1000, DailyPumpkins = 500;
    /// <summary>Lit lamps needed per stage reward index 0..3 (INFERRED); later indices need 50 more each.</summary>
    public static readonly uint[] LightedThresholds = [10, 30, 60, 100];

    public static uint LightedThreshold(uint index)
        => index < LightedThresholds.Length ? LightedThresholds[index] : LightedThresholds[^1] + 50 * (index - (uint)LightedThresholds.Length + 1);

    /// <summary>Stage reward of a lit-lamp index (INFERRED): crystals 50 x (index + 1) and grade stones x200.</summary>
    public static List<Reward> LightedReward(uint index) =>
    [
        new(RewardEngine.LightEventItem, 50 * (index + 1), 2),
        new(RewardEngine.WeaponGradeStone, 200),
    ];

    /// <summary>The pity reward at <see cref="LimitedPityTarget"/> (the client's FullLampReward is not extracted;
    /// INFERRED): the first weapon skin of the recovered COCGacha list, else crystals x100.</summary>
    public static Reward PityReward(IReadOnlyList<Reward> pool)
        => pool.FirstOrDefault(r => r.Type == RewardEngine.WeaponSkin && r.ItemId != 0)?.Copy() is { } s
            ? new Reward(s.Type, 1, s.ItemId, s.Level)
            : new Reward(RewardEngine.LightEventItem, 100, 2);

    /// <summary>Crystal exchange (INFERRED): price per index, stock per index and the item.</summary>
    public const uint ExchangePrice = 100, ExchangeStock = 10;

    public static Reward ExchangeReward(uint index) => (index % 3) switch
    {
        0 => new Reward(RewardEngine.WeaponGradeStone, 300),
        1 => new Reward(RewardEngine.WeaponGradeCore, 5, 4),
        _ => new Reward(RewardEngine.WeaponGradeCore, 2, 5),
    };

    // ---- EventVIP (FestivalGacha "Xmas26Limited") ------------------------------------------------------------------

    /// <summary>Starting event items (the exchange currency) and the daily top-up (design §1.4).</summary>
    public const uint StartingEventItems = 1000, DailyEventItems = 500;
    /// <summary>FestivalGacha exchange (INFERRED): event items per index and buys per index.</summary>
    public const uint CollectionPrice = 100, CollectionLimit = 5;

    public static Reward CollectionReward(uint index) => ExchangeReward(index);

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

    // ---- special boss / DailyBattle ("Halloween26Limited") ---------------------------------------------------------

    /// <summary>DailyBattle tiers (matches finished today) and rewards (INFERRED, design: 3 / 6 / 10). Another target
    /// the client may send gets grade stones 50 x target.</summary>
    public static readonly IReadOnlyList<(uint Target, Reward[] Rewards)> DailyBattleTiers =
    [
        (3, [new(RewardEngine.WeaponGradeStone, 150)]),
        (6, [new(RewardEngine.WeaponGradeStone, 300), new(RewardEngine.GiftBox, 10)]),
        (10, [new(RewardEngine.WeaponGradeCore, 5, 4), new(RewardEngine.GiftBox, 20)]),
    ];

    public static List<Reward> DailyBattleReward(uint target)
    {
        foreach (var (t, r) in DailyBattleTiers) if (t == target) return r.Select(x => x.Copy()).ToList();
        return [new Reward(RewardEngine.WeaponGradeStone, 50 * Math.Max(target, 1))];
    }
}
