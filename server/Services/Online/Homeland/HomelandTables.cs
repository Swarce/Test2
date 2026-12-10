using Cnr.Services.Online.Rewards;

namespace Cnr.Services.Online.Homeland;

/// <summary>
/// Small homeland constants baked into the client's code (not config TextAssets), transcribed with the method they come
/// from (onl_homeland §2, verifier-confirmed), plus the server's own INFERRED choices, each marked. The fish / bait / rod
/// / prop tables themselves come from the player's APK at runtime (<see cref="Config.GameConfig"/>).
/// </summary>
public static class HomelandTables
{
    /// <summary>One row of the crystal exchange (HomeLandStoreCtrl::GetHomeLandExchangeItems 0x3FA7024): the item, the
    /// weekly cap (int.MaxValue = unlimited) and the price in homeland crystals per unit.</summary>
    public sealed record ExchangeRow(uint Index, uint Type, uint ItemId, uint WeeklyCap, uint Price);

    public static readonly IReadOnlyList<ExchangeRow> Exchange =
    [
        new(1, RewardEngine.Weapon, 322, 1, 5000),
        new(2, RewardEngine.UserIconFrame, 83, 1, 5000),
        new(3, RewardEngine.WeaponInlayCard, 87, 1, 1500),
        new(4, RewardEngine.WeaponInlayCard, 86, 3, 500),
        new(5, RewardEngine.HomelandFishingRod, 3, int.MaxValue, 200),
        new(6, RewardEngine.HomelandItem, 3030, 1, 1000),
        new(7, RewardEngine.HomelandItem, 3031, 1, 1000),
        new(8, RewardEngine.HomelandItem, 3032, 1, 1000),
        new(9, RewardEngine.WeaponInlayCard, 85, int.MaxValue, 100),
    ];

    /// <summary>One row of the Colee shop draw (HomeLandIceFishCtrl::BuildSlotProbabilityPreviewList 0x3FA083C):
    /// weight in permille, limited rows (limit 1) are never granted twice.</summary>
    public sealed record ColeeRow(uint Type, uint ItemId, uint Num, int Permille, bool Limited);

    /// <summary>The Colee pool. Coin / gem rows carry no amount in the client table (currencies are pinned offline):
    /// the nums below are INFERRED display amounts.</summary>
    public static readonly IReadOnlyList<ColeeRow> ColeePool =
    [
        new(RewardEngine.Weapon, 584, 1, 5, true),
        new(RewardEngine.UserIconFrame, 168, 1, 10, true),
        new(RewardEngine.Spray, 66, 1, 10, true),
        new(RewardEngine.Armor, 445, 1, 10, true),
        new(RewardEngine.ArmorInlayCard, 111, 1, 10, true),
        new(RewardEngine.Weapon, 479, 1, 5, true),
        new(RewardEngine.CharacterItem, 51, 1, 10, true),       // itemId = HomeLandIceFishCtrl.CharacterItemId (ctor 0x3FA3A20)
        new(RewardEngine.Weapon, 530, 1, 5, true),
        new(RewardEngine.SurvivalGuard, 7, 1, 5, true),
        new(RewardEngine.Spray, 52, 1, 10, true),
        new(RewardEngine.ArmorInlayCard, 82, 1, 10, true),
        new(RewardEngine.UserIconFrame, 144, 1, 10, true),
        new(RewardEngine.Coin, 0, 1000, 300, false),             // num INFERRED
        new(RewardEngine.Gem, 0, 50, 200, false),                // num INFERRED
        new(RewardEngine.WeaponGradeCore, 5, 5, 100, false),
        new(RewardEngine.WeaponGradeCore, 4, 10, 100, false),
        new(RewardEngine.WeaponGradeStone, 0, 300, 200, false),
    ];

    // Client constants (onl_homeland verifier): coin exchange 100 coins per gem (HomeLandCurrencyBuy callback), pray
    // costs 1000 / 10000 coins, free gift 200 coins (const 0x1265680), collection rewards 500 / 1000 per +50 score up to
    // record 16 <= 499 (get_NextHomelandCollectionReward 0x33E7AB4), Colee welcome 50 bait 3, daily 25 bait 3 + 1 fish 18,
    // pity every 50 draws (PitySlotTotal), auto-fish 3 fish 18 per day (ColeeShopAutoFishingExpectedCount 0x33E863C).
    public const uint CoinsPerGem = 100;
    public const uint PrayOnceCost = 1000, PrayTenCost = 10_000;
    public const uint FreeGiftCoins = 200;
    public const uint CollectionStep = 50, CollectionMaxRecord = 499, CollectionCoins = 500, CollectionCoinsRound = 1000;
    public const uint ChristmasBait = 3, IceFish = 18;
    public const uint WelcomeBait = 50, DailyFreeBait = 25, DailyFreeFish = 1;
    public const uint ColeePity = 50;
    public const uint AutoFishPerDay = 3;
    /// <summary>The client clamps TryFish.throwDistance to 10 (CheckThrowArea, verifier corr. 2).</summary>
    public const float MaxThrowDistance = 10f;

    // Server choices (INFERRED; no client table exists).
    /// <summary>Starting space at migration: 2000 coins, one Primary rod (type 1, durability 20), 20 Primary bait.</summary>
    public const uint StartCoins = 2000, StartRodType = 1, StartRodPersistance = 20, StartBait = 1, StartBaitCount = 20;
    /// <summary>The homeland guide reward: 1000 coins and 20 Primary bait (record 17 = 1).</summary>
    public static IReadOnlyList<Reward> GuideRewards() => [new(RewardEngine.HomelandCoin, 1000), new(RewardEngine.HomelandFishingBait, 20, 1)];
    /// <summary>Fish quality weights for a normal bait: Grade_B and below 70, Grade_A 25, Grade_S 5; A and S are raised by
    /// the bait's highQualityFixRate (x (1 + rate)).</summary>
    public const int WeightLow = 70, WeightA = 25, WeightS = 5;
    public const uint GradeA = 4, GradeS = 5;
    /// <summary>Christmas bait: ice fish 18 with 80 %, else one of the other event fish.</summary>
    public const int ChristmasIceFishPermille = 800;
    /// <summary>Most rods / baits / props one purchase may buy (bounds the persisted maps).</summary>
    public const uint MaxBuyCount = 999;
    /// <summary>Weapon-rack slots kept (the client's rack has a few; bounded for the save).</summary>
    public const int MaxRackItems = 32;

    /// <summary>The prayer pool (INFERRED, the client has only a static probability prefab): rare non-store props, crystals,
    /// baits 1 / 2 and a coin refund. Weights in permille; the prop row is dropped when no such prop is configured.</summary>
    public sealed record PrayRow(uint Type, uint ItemId, uint Num, int Permille);

    public static readonly IReadOnlyList<PrayRow> PrayPool =
    [
        new(RewardEngine.HomelandItem, 0, 1, 50),            // itemId drawn from the non-store props
        new(RewardEngine.HomelandCrystal, 0, 50, 300),
        new(RewardEngine.HomelandFishingBait, 1, 5, 250),
        new(RewardEngine.HomelandFishingBait, 2, 3, 200),
        new(RewardEngine.HomelandCoin, 0, 300, 200),
    ];
}
