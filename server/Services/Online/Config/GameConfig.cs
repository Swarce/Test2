using Cnr.Core;
using Cnr.Services.Online.Rewards;

namespace Cnr.Services.Online.Config;

/// <summary>
/// Raw config TextAssets by name (e.g. "system_weapon"). The game-config reader (APK -> ZIP -> UnityFS ->
/// SerializedFile, design §1.6) implements it on the device from the player's own APK; tests use a directory of
/// synthetic files. Returns null for a missing asset. Never copies game data out of the process.
/// </summary>
public interface IConfigSource
{
    byte[]? Read(string textAssetName);
}

/// <summary>
/// The typed game-config facade every online handler depends on. Each accessor decodes its TextAsset lazily on first
/// use and caches it for the process lifetime; any failure (no source, missing asset, decode error) logs one warning
/// for that table and yields an EMPTY table, and every consumer has a documented fallback. The decoders are filled by
/// the config-reader step (<see cref="ConfigTables"/>); until then every table is empty.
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
    public IReadOnlyList<SpecialOfferRow> SpecialOffers => Get("AllSpecialOfferPacks", ConfigTables.SpecialOffers, (IReadOnlyList<SpecialOfferRow>)[]);
    public IReadOnlyDictionary<uint, FishRow> HomelandFish => Get("AllHomelandFishAttribute", ConfigTables.HomelandFish, None<FishRow>());
    public IReadOnlyDictionary<uint, BaitRow> HomelandBaits => Get("AllHomelandFishingBaitAttribute", ConfigTables.HomelandBaits, None<BaitRow>());
    public IReadOnlyDictionary<uint, RodRow> HomelandRods => Get("AllHomelandFishingRodAttribute", ConfigTables.HomelandRods, None<RodRow>());
    public IReadOnlyDictionary<uint, HomelandPropRow> HomelandProps => Get("homeland_props", ConfigTables.HomelandProps, None<HomelandPropRow>());
    public IReadOnlyDictionary<uint, GuildStoreRow> GuildStore => Get("guild_store", ConfigTables.GuildStore, None<GuildStoreRow>());
    public ConstRow Const => Get("const", ConfigTables.Const, ConstRow.Defaults);

    /// <summary>Ids (+ isDefault) of one cosmetic family's table (sprays, kill icons, frames, ...); empty when absent.</summary>
    public IReadOnlyList<IdRow> Ids(CosmeticTable table) => Get(CosmeticTableName(table), b => ConfigTables.Ids(table, b), (IReadOnlyList<IdRow>)[]);

    /// <summary>The TextAsset each cosmetic family is read from (names from the 18.6.0 bundle, design §1.6).</summary>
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
                catch (Exception e) when (e is FormatException or IOException or InvalidDataException or ArgumentException or IndexOutOfRangeException or OverflowException)
                {
                    Log.Warn("config", $"{asset}: cannot be decoded ({e.Message}); using the fallback");
                }
            }
            _cache[asset] = value;
            return value;
        }
    }
}

/// <summary>The cosmetic families of the ownership seed (design §2.1).</summary>
public enum CosmeticTable { Sprays, KillIcons, EntranceEffects, HonorMedals, BackgroundFrames, UserIconFrames, ChatBubbles, HunterItems, MonsterSkins, SystemMoulds }

/// <summary>
/// The per-table decoders (hand-written ProtoReader decoders over the TextAsset bytes, field numbers from the client's
/// descriptors). Every decoder returns null until the config-reader step implements it: the table is then empty.
/// </summary>
public static partial class ConfigTables
{
    public static IReadOnlyDictionary<uint, SystemWeaponRow>? SystemWeapons(byte[] b) => null;
    public static IReadOnlyDictionary<uint, WeaponSkinRow>? WeaponSkins(byte[] b) => null;
    public static IReadOnlyDictionary<uint, WeaponInlayRow>? WeaponInlays(byte[] b) => null;
    public static IReadOnlyDictionary<uint, SystemArmorRow>? SystemArmors(byte[] b) => null;
    public static IReadOnlyDictionary<uint, ArmorInlayRow>? ArmorInlays(byte[] b) => null;
    public static IReadOnlyDictionary<uint, DefenseModuleRow>? DefenseModules(byte[] b) => null;
    public static IReadOnlyDictionary<uint, BadgeRow>? Badges(byte[] b) => null;
    public static IReadOnlyDictionary<uint, ChatPhizRow>? ChatPhizs(byte[] b) => null;
    public static IReadOnlyDictionary<uint, uint>? SurvivalToolSkins(byte[] b) => null;
    public static IReadOnlyDictionary<uint, BattlePassTaskRow>? BattlePassTasks(byte[] b) => null;
    public static IReadOnlyDictionary<uint, TaskRow>? Tasks(byte[] b) => null;
    public static IReadOnlyList<CouponItemRow>? CouponItems(byte[] b) => null;
    public static IReadOnlyList<SpecialOfferRow>? SpecialOffers(byte[] b) => null;
    public static IReadOnlyDictionary<uint, FishRow>? HomelandFish(byte[] b) => null;
    public static IReadOnlyDictionary<uint, BaitRow>? HomelandBaits(byte[] b) => null;
    public static IReadOnlyDictionary<uint, RodRow>? HomelandRods(byte[] b) => null;
    public static IReadOnlyDictionary<uint, HomelandPropRow>? HomelandProps(byte[] b) => null;
    public static IReadOnlyDictionary<uint, GuildStoreRow>? GuildStore(byte[] b) => null;
    public static ConstRow? Const(byte[] b) => null;
    public static IReadOnlyList<IdRow>? Ids(CosmeticTable table, byte[] b) => null;
}

// ---- rows: only the fields the server needs (design §1.6 table) ----

/// <summary>system_weapon: weaponType, minLv, defaultGrade and the relation levels (thresholds + rewards).</summary>
public sealed record SystemWeaponRow(uint Id, uint WeaponType, uint MinLv, uint DefaultGrade, IReadOnlyList<WeaponRelationLevel> Relations)
{
    /// <summary>The highest relation threshold (the clamp for relation value), 0 when the weapon has none.</summary>
    public uint MaxRelationValue => Relations.Count == 0 ? 0 : Relations.Max(r => r.RelationValues);
}

public sealed record WeaponRelationLevel(uint Level, uint RelationValues, IReadOnlyList<Reward> Rewards);
public sealed record WeaponSkinRow(uint Id, uint WeaponId, uint Grade, string Source);
public sealed record WeaponInlayRow(uint Id, uint Grade, bool IsSlots);
public sealed record SystemArmorRow(uint Id, uint ArmorType);
public sealed record ArmorInlayRow(uint Id, uint ArmorType);
public sealed record DefenseModuleRow(uint Id, uint ArmorType, uint GapLevel);
/// <summary>badge: per grade (index = GradeType) durability and compose debris.</summary>
public sealed record BadgeRow(uint Id, IReadOnlyDictionary<uint, BadgeGradeRow> Grades);
public sealed record BadgeGradeRow(uint Durability, uint ComposeDebris);
public sealed record ChatPhizRow(uint Id, string PackageName, bool IsFree);
public sealed record IdRow(uint Id, bool IsDefault);
public sealed record BattlePassTaskRow(uint Id, uint TaskType, IReadOnlyList<uint> Targets);
public sealed record TaskRow(uint Id, uint Type, uint TargetNum, IReadOnlyList<Reward> Rewards, string ProcessName);
public sealed record CouponItemRow(string Group, string Name, uint CostCount, IReadOnlyList<Reward> Rewards, uint LimitType, uint LimitValue);
public sealed record SpecialOfferRow(uint Kind, uint Id, IReadOnlyList<Reward> Rewards, int RandomWeight, uint MinLevel, uint MaxLevel, string IapProductName);
public sealed record FishRow(uint Id, float MinDistance, float MaxDistance, float MinWeight, float MaxWeight, int Weight, bool FriendOnly, uint SellCoins, uint SellCrystals);
public sealed record BaitRow(uint Id, float SuccessRate, float HqFixRate, uint Price);
public sealed record RodRow(uint Id, uint Persistance, uint Price);
public sealed record HomelandPropRow(uint Id, uint MinCount, uint Price);
public sealed record GuildStoreRow(uint Id, int GuildLevel, int Atp, IReadOnlyList<Reward> Rewards);

/// <summary>const: the caps the server enforces. Defaults are the 18.6.0 values (research notes; small constants).</summary>
public sealed record ConstRow(int GuildDailySignLimit, int GuildDonateCoinLimit, int GuildDonateGemLimit, int SinglePointDailyLimit, int FriendCap)
{
    public static readonly ConstRow Defaults = new(1, 3, 10, 1000, 50);
}
