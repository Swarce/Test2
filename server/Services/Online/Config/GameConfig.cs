using Cnr.Core;
using Cnr.Services.Online.Rewards;

namespace Cnr.Services.Online.Config;

/// <summary>
/// Raw config TextAssets by name (e.g. "system_weapon"). The game-config reader (APK -> ZIP -> UnityFS ->
/// SerializedFile, online-full.md §2: <see cref="BundleConfigSource"/>, found by <see cref="ApkLocator"/>) implements it from
/// the player's own APK; tests use <see cref="DirectoryConfigSource"/> over synthetic files. Returns null for a missing
/// asset. Never copies game data out of the process.
/// </summary>
public interface IConfigSource
{
    byte[]? Read(string textAssetName);
}

/// <summary>
/// The typed game-config facade every online handler depends on. Each accessor decodes its TextAsset lazily on first
/// use and caches it for the process lifetime; any failure (no source, missing asset, decode error) logs one warning
/// for that table and yields an EMPTY table, and every consumer has a documented fallback. The decoders are the
/// hand-written <see cref="ConfigTables"/> (Config/Tables/*.cs; field numbers from the client's descriptors).
/// </summary>
public sealed class GameConfig
{
    /// <summary>A config with no source: every table empty, constants at their defaults. Shared: never <see cref="Preload{T}"/> it.</summary>
    public static GameConfig Empty { get; } = new(null);

    private readonly IConfigSource? _source;
    private readonly Dictionary<string, object> _cache = new();
    private readonly object _gate = new();

    public GameConfig(IConfigSource? source) { _source = source; }

    /// <summary>Set one decoded table directly (by its TextAsset name, e.g. "system_weapon"), bypassing the source: unit
    /// tests and dev tools use it to give a feature synthetic rows. Returns this config.</summary>
    public GameConfig Preload<T>(string asset, T table) where T : class
    {
        lock (_gate) _cache[asset] = table;
        return this;
    }

    /// <summary>True when a source is attached (the tables may still be empty if their assets are missing).</summary>
    public bool HasSource => _source != null;

    public IReadOnlyDictionary<uint, SystemWeaponRow> SystemWeapons => Get("system_weapon", ConfigTables.SystemWeapons, None<SystemWeaponRow>());
    public IReadOnlyDictionary<uint, WeaponSkinRow> WeaponSkins => Get("system_weapon_skin", ConfigTables.WeaponSkins, None<WeaponSkinRow>());
    public IReadOnlyDictionary<uint, WeaponInlayRow> WeaponInlays => Get("weapon_inlay", ConfigTables.WeaponInlays, None<WeaponInlayRow>());
    public IReadOnlyDictionary<uint, SystemArmorRow> SystemArmors => Get("system_armor", ConfigTables.SystemArmors, None<SystemArmorRow>());
    public IReadOnlyDictionary<uint, ArmorInlayRow> ArmorInlays => Get("armor_inlay", ConfigTables.ArmorInlays, None<ArmorInlayRow>());
    public IReadOnlyDictionary<uint, DefenseModuleRow> DefenseModules => Get("AllDefenseModules", ConfigTables.DefenseModules, None<DefenseModuleRow>());
    public IReadOnlyDictionary<uint, BadgeRow> Badges => Get("badge", ConfigTables.Badges, None<BadgeRow>());
    public IReadOnlyDictionary<uint, ChatPhizRow> ChatPhizs => Get("chat_phiz", ConfigTables.ChatPhizs, None<ChatPhizRow>());
    public IReadOnlyDictionary<uint, uint> SurvivalToolSkins => Get("AllSurvivalModeStrategyToolSkin", ConfigTables.SurvivalToolSkins, None<uint>());
    public IReadOnlyDictionary<uint, BattlePassTaskRow> BattlePassTasks => Get("AllBattlePassTaskConfigs", ConfigTables.BattlePassTasks, None<BattlePassTaskRow>());
    public IReadOnlyDictionary<uint, TaskRow> Tasks => Get("task", ConfigTables.Tasks, None<TaskRow>());
    public IReadOnlyList<CouponItemRow> CouponItems => Get("AllCouponItemGroups", ConfigTables.CouponItems, (IReadOnlyList<CouponItemRow>)[]);
    /// <summary>One kind of special-offer pack (its own TextAsset).</summary>
    public IReadOnlyList<SpecialOfferRow> SpecialOffersOf(SpecialOfferKind kind) =>
        Get(SpecialOfferTableName(kind), b => ConfigTables.SpecialOffers(kind, b), (IReadOnlyList<SpecialOfferRow>)[]);
    /// <summary>All three kinds (regular, resupply, limited), in that order; preload it under "AllSpecialOfferPacks".</summary>
    public IReadOnlyList<SpecialOfferRow> SpecialOffers
    {
        get
        {
            lock (_gate)
            {
                if (_cache.TryGetValue(AllSpecialOffersKey, out var hit)) return (IReadOnlyList<SpecialOfferRow>)hit;
                IReadOnlyList<SpecialOfferRow> all = [.. SpecialOffersOf(SpecialOfferKind.Regular), .. SpecialOffersOf(SpecialOfferKind.Resupply), .. SpecialOffersOf(SpecialOfferKind.Limited)];
                _cache[AllSpecialOffersKey] = all;
                return all;
            }
        }
    }
    public IReadOnlyDictionary<uint, FishRow> HomelandFish => Get("AllHomelandFishAttribute", ConfigTables.HomelandFish, None<FishRow>());
    public IReadOnlyDictionary<uint, BaitRow> HomelandBaits => Get("AllHomelandFishingBaitAttribute", ConfigTables.HomelandBaits, None<BaitRow>());
    public IReadOnlyDictionary<uint, RodRow> HomelandRods => Get("AllHomelandFishingRodAttribute", ConfigTables.HomelandRods, None<RodRow>());
    public IReadOnlyDictionary<uint, HomelandPropRow> HomelandProps => Get("homeland_props", ConfigTables.HomelandProps, None<HomelandPropRow>());
    public IReadOnlyDictionary<uint, GuildStoreRow> GuildStore => Get("guild_store", ConfigTables.GuildStore, None<GuildStoreRow>());
    public ConstRow Const => Get("const", ConfigTables.Const, ConstRow.Defaults);

    /// <summary>
    /// Decode every table now (instead of on first use) and log one summary line with the row count of each, plus one
    /// FALLBACK warning naming the tables that came out empty (each consumer then uses its documented fallback). The
    /// host runs it once in the background at start, so the bundle is parsed before the first login and a device log
    /// shows whether the config was read from the installed APK. Returns the counts by TextAsset name.
    /// </summary>
    public IReadOnlyDictionary<string, int> WarmUp()
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["system_weapon"] = SystemWeapons.Count, ["system_weapon_skin"] = WeaponSkins.Count, ["weapon_inlay"] = WeaponInlays.Count,
            ["system_armor"] = SystemArmors.Count, ["armor_inlay"] = ArmorInlays.Count, ["AllDefenseModules"] = DefenseModules.Count,
            ["badge"] = Badges.Count, ["chat_phiz"] = ChatPhizs.Count, ["AllSurvivalModeStrategyToolSkin"] = SurvivalToolSkins.Count,
            ["AllBattlePassTaskConfigs"] = BattlePassTasks.Count, ["task"] = Tasks.Count, ["AllCouponItemGroups"] = CouponItems.Count,
            ["AllHomelandFishAttribute"] = HomelandFish.Count, ["AllHomelandFishingBaitAttribute"] = HomelandBaits.Count,
            ["AllHomelandFishingRodAttribute"] = HomelandRods.Count, ["homeland_props"] = HomelandProps.Count, ["guild_store"] = GuildStore.Count,
            ["const"] = ReferenceEquals(Const, ConstRow.Defaults) ? 0 : 1,
        };
        foreach (var k in Enum.GetValues<SpecialOfferKind>()) counts[SpecialOfferTableName(k)] = SpecialOffersOf(k).Count;
        foreach (var t in Enum.GetValues<CosmeticTable>()) counts[CosmeticTableName(t)] = Ids(t).Count;
        Log.Info("config", "tables: " + string.Join(" ", counts.Select(kv => $"{kv.Key}={kv.Value}")));
        var empty = counts.Where(kv => kv.Value == 0).Select(kv => kv.Key).ToList();
        if (empty.Count > 0) Log.Warn("config", $"FALLBACK: {empty.Count} of {counts.Count} tables empty ({string.Join(", ", empty)})");
        return counts;
    }

    /// <summary>Cache key of the combined special-offer list (not a TextAsset).</summary>
    public const string AllSpecialOffersKey = "AllSpecialOfferPacks";

    /// <summary>Every TextAsset name this facade reads (online-full.md §2 table).</summary>
    public static IReadOnlyList<string> TableNames { get; } =
    [
        "system_weapon", "system_weapon_skin", "weapon_inlay", "system_armor", "armor_inlay", "AllDefenseModules", "badge",
        "chat_phiz", "AllSurvivalModeStrategyToolSkin", "AllBattlePassTaskConfigs", "task", "AllCouponItemGroups",
        SpecialOfferTableName(SpecialOfferKind.Regular), SpecialOfferTableName(SpecialOfferKind.Resupply), SpecialOfferTableName(SpecialOfferKind.Limited),
        "AllHomelandFishAttribute", "AllHomelandFishingBaitAttribute", "AllHomelandFishingRodAttribute", "homeland_props", "guild_store", "const",
        .. Enum.GetValues<CosmeticTable>().Select(CosmeticTableName),
    ];

    public static string SpecialOfferTableName(SpecialOfferKind k) => k switch
    {
        SpecialOfferKind.Regular => "AllSpecialOfferOfRegularPacks",
        SpecialOfferKind.Resupply => "AllSpecialOfferOfResupplyPacks",
        SpecialOfferKind.Limited => "AllSpecialOfferOfLimitedPacks",
        _ => "",
    };

    /// <summary>Ids (+ isDefault) of one cosmetic family's table (sprays, kill icons, frames, ...); empty when absent.</summary>
    public IReadOnlyList<IdRow> Ids(CosmeticTable table) => Get(CosmeticTableName(table), b => ConfigTables.Ids(table, b), (IReadOnlyList<IdRow>)[]);

    /// <summary>The TextAsset each cosmetic family is read from (names from the 18.6.0 bundle, online-full.md §2).</summary>
    public static string CosmeticTableName(CosmeticTable t) => t switch
    {
        CosmeticTable.Sprays => "AllSprayProps",
        CosmeticTable.KillIcons => "AllKillIconConfigs",
        CosmeticTable.EntranceEffects => "AllEntranceEffects",
        CosmeticTable.HonorMedals => "AllHonorMedals",
        CosmeticTable.BackgroundFrames => "AllBackgroundFrameProps",
        CosmeticTable.UserIconFrames => "user_icon_frame",
        CosmeticTable.ChatBubbles => "chat_bubble",
        CosmeticTable.HunterItems => "AllHunterItemProps",
        CosmeticTable.MonsterSkins => "MonsterSkins",
        CosmeticTable.SystemMoulds => "system_mould",
        _ => "",
    };

    private static IReadOnlyDictionary<uint, T> None<T>() => new Dictionary<uint, T>();

    private T Get<T>(string asset, Func<byte[], T?> decode, T empty) where T : class
    {
        lock (_gate)
        {
            if (_cache.TryGetValue(asset, out var hit)) return (T)hit;
            T value = empty;
            if (_source != null && asset.Length > 0)
            {
                try
                {
                    var bytes = _source.Read(asset);
                    if (bytes == null) Log.Warn("config", $"{asset}: not found in the game config; using the fallback");
                    else value = decode(bytes) ?? empty;
                }
                catch (Exception e) when (e is FormatException or IOException or InvalidDataException or ArgumentException or IndexOutOfRangeException
                    or OverflowException or UnauthorizedAccessException or NotSupportedException)
                {
                    Log.Warn("config", $"{asset}: cannot be decoded ({e.Message}); using the fallback");
                }
            }
            _cache[asset] = value;
            return value;
        }
    }
}

/// <summary>The cosmetic families of the ownership seed (online-full.md §3.1).</summary>
public enum CosmeticTable { Sprays, KillIcons, EntranceEffects, HonorMedals, BackgroundFrames, UserIconFrames, ChatBubbles, HunterItems, MonsterSkins, SystemMoulds }

/// <summary>The three special-offer pack tables (LoginExtraData SpecialOfferCollection regular/resupply/limited).</summary>
public enum SpecialOfferKind { Regular = 1, Resupply = 2, Limited = 3 }

// ---- rows: only the fields the server needs (online-full.md §2 table). Field numbers are in the decoders (Config/Tables).
// Trailing parameters with defaults were added by the config reader; positional construction in tests stays valid.

/// <summary>system_weapon: weaponType, minLv (lowest lvInfos key), defaultGrade and the relation levels; exchangeType (a
/// PropsType: 29 SystemWeaponDebris or 33 WeaponComponent) and debris are what KBE 107 spends.</summary>
public sealed record SystemWeaponRow(uint Id, uint WeaponType, uint MinLv, uint DefaultGrade, IReadOnlyList<WeaponRelationLevel> Relations,
    uint MaxGrade = 0, uint Debris = 0, bool IsShowStore = false, uint ExchangeType = 0)
{
    /// <summary>The highest relation threshold (the clamp for relation value), 0 when the weapon has none.</summary>
    public uint MaxRelationValue => Relations.Count == 0 ? 0 : Relations.Max(r => r.RelationValues);
}

public sealed record WeaponRelationLevel(uint Level, uint RelationValues, IReadOnlyList<Reward> Rewards);
/// <summary>system_weapon_skin: weaponId, grade, source ("ChestOnly#N" for the skin chests), isDefault, debris.</summary>
public sealed record WeaponSkinRow(uint Id, uint WeaponId, uint Grade, string Source, bool IsDefault = false, uint Debris = 0);
public sealed record WeaponInlayRow(uint Id, uint Grade, bool IsSlots);
public sealed record SystemArmorRow(uint Id, uint ArmorType, bool IsFree = false, uint Debris = 0);
public sealed record ArmorInlayRow(uint Id, uint ArmorType, uint Level = 0);
public sealed record DefenseModuleRow(uint Id, uint ArmorType, uint GapLevel, uint ActivePrice = 0, uint UpgradePrice = 0);
/// <summary>badge: per grade (key = GradeType) durability, compose debris, fix costs and badge type ("Human"/"Monster").</summary>
public sealed record BadgeRow(uint Id, IReadOnlyDictionary<uint, BadgeGradeRow> Grades);
public sealed record BadgeGradeRow(uint Durability, uint ComposeDebris, uint DebrisFix = 0, uint GemFix = 0, string BadgeType = "");
public sealed record ChatPhizRow(uint Id, string PackageName, bool IsFree);
/// <summary>An id of a cosmetic family; IsDefault = the row's isFree (isDefault for monster skins).</summary>
public sealed record IdRow(uint Id, bool IsDefault);
/// <summary>AllBattlePassTaskConfigs: taskType, refreshCondition and the per-grade targets [C, B, A, S].</summary>
public sealed record BattlePassTaskRow(uint Id, uint TaskType, IReadOnlyList<uint> Targets, uint RefreshCondition = 0);
/// <summary>task (AllTasks): <see cref="RewardGroups"/> keeps the client's PriorityReward groups (per group the client
/// grants the first reward not yet owned); <see cref="Rewards"/> is the first reward of each group.</summary>
public sealed record TaskRow(uint Id, uint Type, uint TargetNum, IReadOnlyList<Reward> Rewards, string ProcessName,
    IReadOnlyList<IReadOnlyList<Reward>>? RewardGroups = null, uint RefreshType = 0, string EventName = "", bool CanAds = false);
public sealed record CouponItemRow(string Group, string Name, uint CostCount, IReadOnlyList<Reward> Rewards, uint LimitType, uint LimitValue, bool AllowGift = false);
/// <summary>A special-offer pack; <see cref="Kind"/> is a <see cref="SpecialOfferKind"/> value.</summary>
public sealed record SpecialOfferRow(uint Kind, uint Id, IReadOnlyList<Reward> Rewards, int RandomWeight, uint MinLevel, uint MaxLevel, string IapProductName,
    uint CurrentPrice = 0, uint OriginalPrice = 0);
/// <summary>AllHomelandFishAttribute (distances are integers in the client table, kept as float for comparisons).</summary>
public sealed record FishRow(uint Id, float MinDistance, float MaxDistance, float MinWeight, float MaxWeight, uint Quality, bool FriendOnly, uint SellCoins, uint SellCrystals);
public sealed record BaitRow(uint Id, float SuccessRate, float HqFixRate, uint Price, uint CurrencyType = 0, uint Quality = 0);
public sealed record RodRow(uint Id, uint Persistance, uint Price, uint CurrencyType = 0, uint Quality = 0);
/// <summary>homeland_props (AllStaticPropsConfig): minCount (default layout), price in homeland coins, maxCount (0 = no cap).</summary>
public sealed record HomelandPropRow(uint Id, uint MinCount, uint Price, uint MaxCount = 0, bool IsShowStore = false, string ActivityFlag = "", bool IsDefaultUnlocked = false);
public sealed record GuildStoreRow(uint Id, int GuildLevel, int Atp, IReadOnlyList<Reward> Rewards, uint PurchasedType = 0, uint Price = 0);

/// <summary>const (ConstDataDefine): the caps the server enforces. Defaults are the 18.6.0 values (research notes; small
/// constants), used when the table is absent.</summary>
public sealed record ConstRow(int GuildDailySignLimit, int GuildDonateCoinLimit, int GuildDonateGemLimit, int SinglePointDailyLimit, int FriendCap)
{
    public static readonly ConstRow Defaults = new(1, 3, 10, 1000, 50);
}
