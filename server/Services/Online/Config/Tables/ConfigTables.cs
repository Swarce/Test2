using Cnr.Services.Online.Rewards;

namespace Cnr.Services.Online.Config;

/// <summary>
/// Hand-written decoders, one per config TextAsset, reading only the fields the server needs. Field numbers are from
/// the client's protobuf descriptors (riovox.protocol.*), noted per table. Every table is a message whose field 1 is a
/// <c>map&lt;key, Row&gt;</c>, except <c>const</c> (one ConstDataDefine). A row whose own id field is 0 takes the map
/// key. Malformed bytes throw <see cref="FormatException"/>; <see cref="GameConfig"/> logs and uses an empty table.
/// </summary>
public static partial class ConfigTables
{
    private static uint IdOr(Pb row, uint key) => row.U32(1) is var id && id != 0 ? id : key;

    // system_weapon = SystemWeapons{1 map<u32, SystemWeaponProps>}; SystemWeaponProps: 1 id, 3 weaponType, 4 lvInfos
    // map<u32 level, ..>, 13 isShowStore, 15 defaultGrade, 16 maxGrade, 17 exchangeType, 18 debris, 20 relations map<u32 level,
    // SystemWeaponRelation{1 relationValues, 2 upgradeRewards RewardList}>.
    public static IReadOnlyDictionary<uint, SystemWeaponRow>? SystemWeapons(byte[] b)
    {
        var t = new Dictionary<uint, SystemWeaponRow>();
        foreach (var (key, p) in new Pb(b).MapU32(1))
        {
            var id = IdOr(p, key);
            uint minLv = 0;
            foreach (var lv in p.All(4))
            {
                var level = new Pb(lv).U32(1);
                if (minLv == 0 || level < minLv) minLv = level;
            }
            var relations = p.MapU32(20)
                .Select(r => new WeaponRelationLevel(r.Key, r.Value.U32(1), r.Value.RewardList(2)))
                .OrderBy(r => r.Level).ToList();
            t[id] = new SystemWeaponRow(id, p.U32(3), minLv == 0 ? 1 : minLv, p.U32(15), relations, p.U32(16), p.U32(18), p.Bool(13), p.U32(17));
        }
        return t;
    }

    // system_weapon_skin = SystemWeaponSkins{1 map<u32, SystemWeaponSkin>}: 1 id, 2 weaponId, 5 isDefault, 40 grade,
    // 41 debris, 50 source.
    public static IReadOnlyDictionary<uint, WeaponSkinRow>? WeaponSkins(byte[] b) =>
        Map(b, (id, p) => new WeaponSkinRow(id, p.U32(2), p.U32(40), p.Str(50), p.Bool(5), p.U32(41)));

    // weapon_inlay = WeaponInlayCards{1 map<u32, InlayCardWeapon>}: 1 id, 4 grade, 12 isSlots.
    public static IReadOnlyDictionary<uint, WeaponInlayRow>? WeaponInlays(byte[] b) =>
        Map(b, (id, p) => new WeaponInlayRow(id, p.U32(4), p.Bool(12)));

    // system_armor = SystemArmors{1 map<u32, SystemArmorProps>}: 1 id, 3 armorType, 10 isFree, 21 debris.
    public static IReadOnlyDictionary<uint, SystemArmorRow>? SystemArmors(byte[] b) =>
        Map(b, (id, p) => new SystemArmorRow(id, p.U32(3), p.Bool(10), p.U32(21)));

    // armor_inlay = InlayCardArmorMap{1 map<u32, InlayCardArmor>}: 1 id, 4 level, 13 armorType.
    public static IReadOnlyDictionary<uint, ArmorInlayRow>? ArmorInlays(byte[] b) =>
        Map(b, (id, p) => new ArmorInlayRow(id, p.U32(13), p.U32(4)));

    // AllDefenseModules{1 map<u32, DefenseModuleConfig>}: 1 id, 2 armorType, 7 activePrice, 8 upgradePrice, 9 gapLevel.
    public static IReadOnlyDictionary<uint, DefenseModuleRow>? DefenseModules(byte[] b) =>
        Map(b, (id, p) => new DefenseModuleRow(id, p.U32(2), p.U32(9), p.U32(7), p.U32(8)));

    // badge = AllBadgeProps{1 map<u32, BadgeProps{1 gradeProps map<u32 GradeType, BadgeGradeProps>}>};
    // BadgeGradeProps: 3 badgeType, 7 durability, 8 composeDebris, 9 debrisFix, 10 gemFix.
    public static IReadOnlyDictionary<uint, BadgeRow>? Badges(byte[] b)
    {
        var t = new Dictionary<uint, BadgeRow>();
        foreach (var (key, p) in new Pb(b).MapU32(1))
        {
            var grades = new Dictionary<uint, BadgeGradeRow>();
            foreach (var (grade, g) in p.MapU32(1))
                grades[grade] = new BadgeGradeRow(g.U32(7), g.U32(8), g.U32(9), g.U32(10), g.Str(3));
            t[key] = new BadgeRow(key, grades);
        }
        return t;
    }

    // chat_phiz = AllChatPhizProps{1 map<u32, ChatPhizProps>}: 1 id, 8 isFree, 9 packageName.
    public static IReadOnlyDictionary<uint, ChatPhizRow>? ChatPhizs(byte[] b) =>
        Map(b, (id, p) => new ChatPhizRow(id, p.Str(9), p.Bool(8)));

    // AllSurvivalModeStrategyToolSkin{1 map<u32, SurvivalModeStrategyToolSkin>}: 1 id, 2 toolID. Skin id -> tool id.
    public static IReadOnlyDictionary<uint, uint>? SurvivalToolSkins(byte[] b)
    {
        var t = new Dictionary<uint, uint>();
        foreach (var (key, p) in new Pb(b).MapU32(1)) t[IdOr(p, key)] = p.U32(2);
        return t;
    }

    // Cosmetic families, all {1 map<u32, Props>} with 1 id; the "free/default" flag field per message:
    // SprayProps 7 isFree, KillIconConfig 5 isFree, EntranceEffectConfig none, HonorMedalProps none,
    // BackgroundFrameProps 8 isFree, UserIconFrameProps 8 isFree, ChatBubbleProps 9 isFree, HunterItemProps 4 isFree,
    // MonsterSkin 3 isDefault, SystemMouldProps 9 isFree.
    public static IReadOnlyList<IdRow>? Ids(CosmeticTable table, byte[] b)
    {
        int freeField = table switch
        {
            CosmeticTable.Sprays => 7,
            CosmeticTable.KillIcons => 5,
            CosmeticTable.BackgroundFrames or CosmeticTable.UserIconFrames => 8,
            CosmeticTable.ChatBubbles or CosmeticTable.SystemMoulds => 9,
            CosmeticTable.HunterItems => 4,
            CosmeticTable.MonsterSkins => 3,
            _ => 0,
        };
        return new Pb(b).MapU32(1)
            .Select(e => new IdRow(IdOr(e.Value, e.Key), freeField != 0 && e.Value.Bool(freeField)))
            .OrderBy(r => r.Id).ToList();
    }

    // AllBattlePassTaskConfigs{1 map<u32, BattlePassTaskConfig>}: 1 id, 3 refreshCondition, 4 taskType,
    // 5 targetC, 6 targetB, 7 targetA, 8 targetS.
    public static IReadOnlyDictionary<uint, BattlePassTaskRow>? BattlePassTasks(byte[] b) =>
        Map(b, (id, p) => new BattlePassTaskRow(id, p.U32(4), [p.U32(5), p.U32(6), p.U32(7), p.U32(8)], p.U32(3)));

    // task = riovox.protocol.task.client.AllTasks{1 map<u32, TaskDetail>}: 1 id, 2 type, 5 targetNum, 7 rewards
    // rep PriorityReward{1 rep Reward}, 8 eventName, 9 processName, 10 refreshType, 11 canAds.
    public static IReadOnlyDictionary<uint, TaskRow>? Tasks(byte[] b) =>
        Map(b, (id, p) =>
        {
            var groups = p.All(7).Select(g => (IReadOnlyList<Reward>)new Pb(g).Rewards(1)).ToList();
            var first = groups.Where(g => g.Count > 0).Select(g => g[0]).ToList();
            return new TaskRow(id, p.U32(2), p.U32(5), first, p.Str(9), groups, p.U32(10), p.Str(8), p.Bool(11));
        });

    // AllCouponItemGroups{1 map<string group, CouponItemGroup{1 map<string name, CouponItem>}>};
    // CouponItem: 1 costCount, 2 limitType, 3 limitValue, 4 rewards rep Reward, 5 allowGift.
    public static IReadOnlyList<CouponItemRow>? CouponItems(byte[] b)
    {
        var list = new List<CouponItemRow>();
        foreach (var (group, g) in new Pb(b).MapStr(1))
            foreach (var (name, i) in g.MapStr(1))
                list.Add(new CouponItemRow(group, name, i.U32(1), i.Rewards(4), i.U32(2), i.U32(3), i.Bool(5)));
        return list;
    }

    // AllSpecialOfferOf{Regular,Resupply,Limited}Packs{1 map<u32, SpecialOfferOf*PackConfig>} (one shape): 1 id,
    // 4 randomWeight, 5 minLevel, 6 maxLevel, 7 originalPrice, 8 currentPrice, 10 rewardList RewardList, 12 iapProductName.
    public static IReadOnlyList<SpecialOfferRow>? SpecialOffers(SpecialOfferKind kind, byte[] b) =>
        new Pb(b).MapU32(1)
            .Select(e => new SpecialOfferRow((uint)kind, IdOr(e.Value, e.Key), e.Value.RewardList(10), e.Value.I32(4),
                e.Value.U32(5), e.Value.U32(6), e.Value.Str(12), e.Value.U32(8), e.Value.U32(7)))
            .OrderBy(r => r.Id).ToList();

    // AllHomelandFishAttribute{1 map<u32, HomelandFishAttribute>}: 1 id, 5 quality, 6 minDistance u32, 7 maxDistance u32,
    // 8 minWeight float, 9 maxWeight float, 10 homelandCoins, 11 homelandCrystals, 12 isOnlyInFriendHomeland.
    // Weights are fixed32 floats in kg; rows without a weight range (the junk catches) omit 8 / 9 (proto3 default 0).
    public static IReadOnlyDictionary<uint, FishRow>? HomelandFish(byte[] b) =>
        Map(b, (id, p) => new FishRow(id, p.U32(6), p.U32(7), p.F32(8), p.F32(9), p.U32(5), p.Bool(12), p.U32(10), p.U32(11)));

    // AllHomelandFishingBaitAttribute{1 map}: 1 id, 5 quality, 6 currencyType, 7 price, 8 successRate float,
    // 9 highQualityFixRate float.
    public static IReadOnlyDictionary<uint, BaitRow>? HomelandBaits(byte[] b) =>
        Map(b, (id, p) => new BaitRow(id, p.F32(8), p.F32(9), p.U32(7), p.U32(6), p.U32(5)));

    // AllHomelandFishingRodAttribute{1 map}: 1 id, 5 quality, 6 currencyType, 7 price, 8 persistance.
    public static IReadOnlyDictionary<uint, RodRow>? HomelandRods(byte[] b) =>
        Map(b, (id, p) => new RodRow(id, p.U32(8), p.U32(7), p.U32(6), p.U32(5)));

    // homeland_props = AllStaticPropsConfig{1 map<u32, StaticPropsConfig>}: 1 id, 7 price, 10 isDefaultUnlocked,
    // 11 isShowStore, 12 maxCount, 14 minCount, 16 activityFlag.
    public static IReadOnlyDictionary<uint, HomelandPropRow>? HomelandProps(byte[] b) =>
        Map(b, (id, p) => new HomelandPropRow(id, p.U32(14), p.U32(7), p.U32(12), p.Bool(11), p.Str(16), p.Bool(10)));

    // guild_store = AllGuildStoreItems{1 map<u32, GuildStoreItem>}: 1 id, 3 purchasedType, 4 price, 5 guildLv,
    // 6 guildAtp, 8 props RewardList.
    public static IReadOnlyDictionary<uint, GuildStoreRow>? GuildStore(byte[] b) =>
        Map(b, (id, p) => new GuildStoreRow(id, p.I32(5), p.I32(6), p.RewardList(8), p.U32(3), p.U32(4)));

    // const = ConstDataDefine (not a map): 6 maxFriendNumLimit, 15 guildDailySignLimitNum, 16 guildDailyCoinDonateLimitNum,
    // 17 guildDailyGemDonateLimitNum, 18 singlePointDailyLimitNum. An absent (0) field keeps the 18.6.0 default.
    public static ConstRow? Const(byte[] b)
    {
        var p = new Pb(b);
        var d = ConstRow.Defaults;
        static int Or(uint v, int fallback) => v == 0 || v > int.MaxValue ? fallback : (int)v;
        return new ConstRow(Or(p.U32(15), d.GuildDailySignLimit), Or(p.U32(16), d.GuildDonateCoinLimit), Or(p.U32(17), d.GuildDonateGemLimit),
            Or(p.U32(18), d.SinglePointDailyLimit), Or(p.U32(6), d.FriendCap));
    }

    /// <summary>A <c>{1 map&lt;u32, Row&gt;}</c> table: one row per entry, keyed by the row's id (or the map key).</summary>
    private static Dictionary<uint, T> Map<T>(byte[] b, Func<uint, Pb, T> row)
    {
        var t = new Dictionary<uint, T>();
        foreach (var (key, p) in new Pb(b).MapU32(1))
        {
            var id = IdOr(p, key);
            t[id] = row(id, p);
        }
        return t;
    }
}
