using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Badges;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Config;
using Cnr.Services.Online.Homeland;
using Cnr.Services.Online.Notify;
using Cnr.Services.Online.Weapons;

namespace Cnr.Services.Online.Rewards;

/// <summary>Who applies a reward list on the client.</summary>
public enum RewardSource
{
    /// <summary>The reply's global handler applies the list (the normal CommonResponse case): the server only mirrors
    /// it, and pushes nothing that would add it twice.</summary>
    ClientApplies,
    /// <summary>No reply applies it (mail claims, UnlockNewEmotes, server timer grants): the engine also returns alias 1
    /// notifyReceiveReward(RewardList) in <see cref="AppliedRewards.Before"/>.</summary>
    ServerPush,
}

/// <summary>What <see cref="RewardEngine.Apply"/> did: the list as granted (echoed in replies), the pushes to send
/// Before / After the reply, and which out-of-AvatarData state changed.</summary>
public sealed class AppliedRewards
{
    public List<Reward> Granted { get; } = [];
    public List<KbePush> Before { get; } = [];
    public List<KbePush> After { get; } = [];
    public bool BpExpChanged { get; set; }
    public bool EnergyChanged { get; set; }
    public bool HomelandChanged { get; set; }
}

/// <summary>
/// The one reward engine every feature uses. It mirrors the client's <c>NewUserDataPrefs::AddRewardsToUserData</c>
/// (switch on <c>type - 4</c>, jump table verified by three research verifiers) so the persisted state equals what the
/// client computed in-session, and the next login hands back the same inventory (online-full.md §1.3). Types the client skips
/// are still persisted where they have a login field (debris 17/18/19, battle-pass exp 41, energy 37, fishing rods 66),
/// with the push that refreshes them in-session. Pinned currencies (coins, gems, gift boxes, guild coin, exp: KBE
/// properties at 2e9 / level 100) are echoed only. Call inside the store lock (it mutates the account and draws no
/// randomness). Expected; to be confirmed on a device.
/// </summary>
public static class RewardEngine
{
    // PropsType values (riovox.protocol.common.enum.PropsType, from the client's descriptor).
    public const uint Coin = 1, Gem = 2, GiftBox = 3, Weapon = 4, Skin = 5, WeaponTryCard = 6, WeaponCutCard = 7,
        DoubleRewardCard = 8, NickNameCard = 9, GuildCoin = 10, GuildFund = 11, Exp = 12, GuildATP = 14, TexturePkg = 15,
        Armor = 16, WeaponDebris = 17, ArmorDebris = 18, SkinDebris = 19, WeaponEffect = 21, ArmorEffect = 22,
        ArmorInlayCard = 23, WeaponMould = 25, WeaponSkinDebris = 26, WeaponInlayDebris = 27, WeaponGradeStone = 28,
        SystemWeaponDebris = 29, WeaponInlayCard = 30, WeaponSkin = 31, WeaponGradeCore = 32, WeaponComponent = 33,
        VipDay = 35, UserIconFrame = 36, EnergyPoint = 37, TreasureBox = 38, ChatBubble = 39, AchievementPoint = 40,
        BattlePassExp = 41, ChatPhiz = 42, FlyEffect = 43, EventVipItem = 44, CommemorativeCoin = 45, EventVipRealItem = 47,
        MonsterItem = 50, CharacterItem = 51, Badge = 53, BadgeDebris = 54, MonsterFactor = 55, CharacterItemDebris = 56,
        FlyEffectDebris = 57, HomelandItem = 58, SurvivalStrategyTool = 59, HomelandCoin = 60, SurvivalToolSkin = 61,
        SurvivalGuard = 62, SurvivalGlider = 63, SurvivalDiveEffect = 64, HomelandCrystal = 65, HomelandFishingRod = 66,
        HomelandFishingBait = 67, HomelandFish = 68, Spray = 70, GiftBoxInBank = 72, HunterItem = 73, BackgroundFrame = 74,
        SystemWeaponPlate = 75, HonorMedal = 76, DefenseModule = 77, ChaosCoin = 78, EntranceEffect = 80, MonsterSkin = 81,
        WeaponRelation = 82, Coupon = 83, WeaponPropertyModifier = 84, KillIcon = 85, LightEventItem = 86;

    /// <summary>The VIPType a VipDay reward extends (2 = VIP_Social, inferred from the FreeVip path).</summary>
    public const uint VipSocial = 2;

    /// <summary>Durability of a rod when its config row is absent (the seeded starter rod's value).</summary>
    public const uint DefaultRodPersistance = 20;

    /// <summary>Apply <paramref name="rewards"/> to <paramref name="a"/> (see the class summary).</summary>
    public static AppliedRewards Apply(LocalAccount a, IReadOnlyList<Reward> rewards, RewardSource src, DateTimeOffset now, GameConfig cfg)
    {
        var res = new AppliedRewards();
        var o = a.Online;
        var p = o.Props;
        ulong t = Periods.Unix(now);
        var notify = new ServerNotifyBuilder();
        var propsChanged = new SortedSet<uint>();       // debris types refreshed by alias 46 (absolute values)
        bool notifyEnergy = false, notifyBp = false;

        foreach (var r in rewards)
        {
            res.Granted.Add(r.Copy());
            uint n = r.Num, id = r.ItemId;
            switch (r.Type)
            {
                case Weapon:
                    AddId(a.SystemWeapons, id);
                    if (r.Level > a.WeaponLevels.GetValueOrDefault(id)) a.WeaponLevels[id] = r.Level;
                    p.TryCards.Remove(id);                                  // owning the weapon retires its try / cut card (I)
                    p.CutCards.Remove(id);
                    break;
                case Skin: AddId(a.SystemSkins, id); break;
                case WeaponTryCard:
                {
                    uint owned = a.SystemWeapons.Contains(id) ? Math.Max(WeaponGrades.For(id).level, a.WeaponLevels.GetValueOrDefault(id)) : 0;
                    if (owned >= r.Level && owned > 0) break;                // the client skips a card below the owned level
                    var card = p.TryCards.GetValueOrDefault(id) ?? new TryCard();
                    card.Level = Math.Max(card.Level, r.Level);
                    card.Expire = (card.Expire > t ? card.Expire : t) + n;   // num = seconds; an unexpired card is extended
                    p.TryCards[id] = card;
                    break;
                }
                case WeaponCutCard:
                {
                    var card = p.CutCards.GetValueOrDefault(id) ?? new CutCard();
                    card.Cut = Reward.FiniteOrZero(r.Cut);   // PERSIST-1: never a non-finite float in the save
                    card.Expire = (card.Expire > t ? card.Expire : t) + n;
                    p.CutCards[id] = card;
                    break;
                }
                case DoubleRewardCard: p.DoubleRewardCards = Sat(p.DoubleRewardCards, n); break;
                case NickNameCard: a.NickNameCards = Sat(a.NickNameCards, n); break;
                case GuildFund: if (o.Guild != null) o.Guild.Funds = SatI(o.Guild.Funds, n); break;
                case GuildATP: if (o.Guild != null) o.Guild.Atp = SatI(o.Guild.Atp, n); break;
                case Armor:
                    AddId(a.SystemArmors, id);
                    // AddRewardsToUserData parses Reward.extraData as the armor's SystemArmorExtraData (0x33C3324): the
                    // granted copy carries the armor's attributes so a rinseable armor has them in-session too
                    // (Online/Equip/ArmorReforge).
                    if (res.Granted[^1].ExtraData is not { Length: > 0 }) res.Granted[^1].ExtraData = Equip.ArmorReforge.ExtraDataFor(a, id);
                    break;
                case WeaponDebris: p.WeaponDebris = Sat(p.WeaponDebris, n); propsChanged.Add(WeaponDebris); break;
                case ArmorDebris: p.ArmorDebris = Sat(p.ArmorDebris, n); propsChanged.Add(ArmorDebris); break;
                case SkinDebris: p.SkinDebris = Sat(p.SkinDebris, n); propsChanged.Add(SkinDebris); break;
                case WeaponEffect:
                {
                    bool added = !a.WeaponEffects.Contains(id);
                    if (added) a.WeaponEffects.Add(id);
                    AvatarDataBuilder.AddWeaponEffectCount(a, id, added, (int)Math.Min(n, int.MaxValue));
                    break;
                }
                case ArmorEffect: AddCount(p.ArmorEffects, id, n); break;
                case ArmorInlayCard:
                    AddCount(p.ArmorInlayCards, id, n);
                    p.NewArmorInlayCards[id] = true;                         // ownership = key present in props 31
                    break;
                case WeaponSkinDebris: AddCount(p.WeaponSkinDebris, id, n); break;
                case WeaponInlayDebris: p.WeaponInlayDebris = Sat(p.WeaponInlayDebris, n); propsChanged.Add(WeaponInlayDebris); break;
                case WeaponGradeStone: a.WeaponGradeStones = Sat(a.WeaponGradeStones, n); break;
                case SystemWeaponDebris: AddCount(p.SystemWeaponDebris, id, n); break;
                case WeaponInlayCard: AddCount(p.WeaponInlayCards, id, n); break;
                case WeaponSkin: AddId(a.SystemWeaponSkins, id); break;
                case WeaponGradeCore: AddCount(a.WeaponGradeCores, id, n); break;
                case WeaponComponent: AddCount(p.WeaponComponents, id, n); break;
                case VipDay:
                {
                    ulong from = Math.Max(t, o.Benefit.Vips.GetValueOrDefault(VipSocial));
                    o.Benefit.Vips[VipSocial] = (uint)Math.Min(from + (ulong)n * Periods.Day, uint.MaxValue);
                    break;
                }
                case UserIconFrame: AddId(a.UserIconFrames, id); break;
                case EnergyPoint: o.BattlePass.EnergyPoints = Sat(o.BattlePass.EnergyPoints, n); res.EnergyChanged = notifyEnergy = true; break;
                case ChatBubble: AddId(a.ChatBubbles, id); break;
                case AchievementPoint: o.Tasks.AchievementPoint = SatI(o.Tasks.AchievementPoint, n); break;
                case BattlePassExp: o.BattlePass.Exp = Sat(o.BattlePass.Exp, n); res.BpExpChanged = notifyBp = true; break;
                case ChatPhiz: AddId(o.Cosmetics.ChatPhizs, id); break;
                case FlyEffect: AddId(a.FlyEffects, id); break;
                case EventVipItem: o.Events.Vip.ItemCount = Sat(o.Events.Vip.ItemCount, n); break;
                case CommemorativeCoin: p.CommemorativeCoins = Sat(p.CommemorativeCoins, n); break;
                case MonsterItem: AddId(a.MutationMonsterItems, id); break;
                case CharacterItem: AddId(a.CharacterItems, id); break;
                case Badge: ActiveBadge(o.Badges, id, r.Level, n, cfg); break;
                case BadgeDebris:
                {
                    var b = o.Badges.Owned.GetValueOrDefault(id) ?? new BadgeEntry();
                    b.Debris = Sat(b.Debris, n);
                    o.Badges.Owned[id] = b;
                    break;
                }
                case MonsterFactor: p.MonsterFactors = Sat(p.MonsterFactors, n); break;
                case CharacterItemDebris: AddCount(p.CharacterItemDebris, id, n); break;
                case FlyEffectDebris: AddCount(p.FlyEffectDebris, id, n); break;
                case HomelandItem: AddCount(o.Homeland.Props, id, n); res.HomelandChanged = true; break;
                case HomelandCoin: o.Homeland.Coins = Sat(o.Homeland.Coins, n); res.HomelandChanged = true; break;
                case HomelandCrystal: o.Homeland.Crystals = Sat(o.Homeland.Crystals, n); res.HomelandChanged = true; break;
                case HomelandFishingBait: AddCount(o.Homeland.Baits, id, n); res.HomelandChanged = true; break;
                case HomelandFish: AddCount(o.Homeland.Fishes, id, n); res.HomelandChanged = true; break;
                case HomelandFishingRod:
                {
                    // Skipped by AddRewardsToUserData: rods only arrive through the AddFishingRodsNotice CommonNotify,
                    // which must precede the reply (onl_homeland).
                    uint persist = cfg.HomelandRods.TryGetValue(id, out var row) && row.Persistance > 0 ? row.Persistance : DefaultRodPersistance;
                    var seqs = new List<uint>();
                    for (uint i = 0; i < Math.Min(n, 100u); i++)
                    {
                        uint seq = o.Homeland.NextRodSeq++;
                        o.Homeland.Rods[seq] = new HomelandRod { RodId = id, Persistance = persist };
                        seqs.Add(seq);
                    }
                    if (seqs.Count > 0) res.Before.AddRange(new ServerNotifyBuilder()
                        .Common("AddFishingRodsNotice", CommonCodec.Homeland("AddFishingRodsNotice"), AddFishingRodsNotice(id, persist, seqs)).Pushes());
                    res.HomelandChanged = true;
                    break;
                }
                case SurvivalStrategyTool: a.SurvivalStrategyTools.TryAdd(id, 1); break;
                case SurvivalToolSkin: AddId(o.Cosmetics.SurvivalToolSkins, id); break;
                case SurvivalGuard: AddId(a.SurvivalGuards, id); break;
                case SurvivalGlider: AddId(a.SurvivalGliders, id); break;
                case SurvivalDiveEffect: AddId(a.SurvivalDiveEffects, id); break;
                case Spray: AddId(o.Cosmetics.Sprays, id); break;
                case GiftBoxInBank: p.GiftboxInBank = n; break;                 // set, not add (client)
                case HunterItem: AddId(o.Cosmetics.HunterItems, id); break;
                case BackgroundFrame: AddId(o.Cosmetics.BackgroundFrames, id); break;
                case SystemWeaponPlate:
                {
                    // AddSystemWeaponPlate(itemId = weapon, level = plate number).
                    if (!o.Weapons.Plates.TryGetValue(id, out var plates)) o.Weapons.Plates[id] = plates = [];
                    if (!plates.Contains(r.Level)) plates.Add(r.Level);
                    break;
                }
                case HonorMedal: AddId(o.Cosmetics.HonorMedals, id); break;
                case DefenseModule: p.DefenseModules[id] = Math.Max(p.DefenseModules.GetValueOrDefault(id), Math.Max(r.Level, 1u)); break;
                case EntranceEffect: AddId(o.Cosmetics.EntranceEffects, id); break;
                case MonsterSkin: AddId(o.Cosmetics.MonsterSkins, id); break;
                case WeaponRelation:
                {
                    // AddSystemWeaponRelationValue: only weapons that have relations, clamped at the highest threshold.
                    if (!cfg.SystemWeapons.TryGetValue(id, out var w) || w.MaxRelationValue == 0) break;
                    var rel = o.Weapons.Relations.GetValueOrDefault(id) ?? new WeaponRelation();
                    rel.Value = (uint)Math.Min((ulong)rel.Value + n, w.MaxRelationValue);
                    o.Weapons.Relations[id] = rel;
                    break;
                }
                case Coupon: p.Coupons = (int)Math.Clamp((long)p.Coupons + n, int.MinValue, int.MaxValue); break;
                case WeaponPropertyModifier: AddCount(o.Weapons.Modifiers, id, n); break;
                case KillIcon: AddId(o.Cosmetics.KillIcons, id); break;
                default:
                    // Coin, Gem, GiftBox, GuildCoin, Exp (pinned KBE properties), TexturePkg, WeaponMould, TreasureBox,
                    // EventVipRealItem, ChaosCoin and the retired event items (LightEventItem too: the Halloween light
                    // event is removed and the client's AddLightEventItem skips it without a record): echoed only.
                    break;
            }
        }

        foreach (var type in propsChanged)
            res.After.Add(new KbePush(AvatarDef.Method_onPropsChanged, PropsChangedArgs(type, DebrisValue(p, type))));
        if (notifyEnergy) notify.Props(EnergyPoint);
        if (notifyBp) notify.Props(BattlePassExp);
        res.After.AddRange(notify.Pushes());
        if (src == RewardSource.ServerPush && res.Granted.Count > 0)
            res.Before.Insert(0, NotifyReceiveReward(res.Granted));
        return res;
    }

    /// <summary>Alias 1 notifyReceiveReward(BLOB RewardList).</summary>
    public static KbePush NotifyReceiveReward(IEnumerable<Reward> rewards)
    {
        var w = new KbeWriter();
        w.Blob(RewardList.Encode(rewards));
        return new KbePush(AvatarDef.Method_notifyReceiveReward, w.ToArray());
    }

    /// <summary>Alias 46 onPropsChanged(INT32 propsType, INT32 newAbsolute).</summary>
    public static byte[] PropsChangedArgs(uint type, uint value)
    {
        var w = new KbeWriter();
        w.I32((int)type);
        w.I32((int)Math.Min(value, int.MaxValue));
        return w.ToArray();
    }

    /// <summary>AddFishingRodsNotice{1 rodId, 2 persistance, 3 seqIds packed} (homeland.client).</summary>
    public static byte[] AddFishingRodsNotice(uint rodId, uint persistance, IReadOnlyList<uint> seqIds)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, rodId);
        w.OptVarint(2, persistance);
        w.PackedUInt32(3, seqIds);
        return w.ToArray();
    }

    private static uint DebrisValue(PropsState p, uint type) => type switch
    {
        WeaponDebris => p.WeaponDebris,
        ArmorDebris => p.ArmorDebris,
        SkinDebris => p.SkinDebris,
        WeaponInlayDebris => p.WeaponInlayDebris,
        _ => 0,
    };

    /// <summary>ActiveBadge(itemId, level = grade): a new badge gets the grade and the config durability; an owned one
    /// is raised when the grade is higher, else the roll counts as debris (online-full.md §3.3).</summary>
    private static void ActiveBadge(BadgeState badges, uint id, uint grade, uint num, GameConfig cfg)
    {
        var b = badges.Owned.GetValueOrDefault(id) ?? new BadgeEntry();
        uint durability = cfg.Badges.TryGetValue(id, out var row) && row.Grades.TryGetValue(grade, out var g) ? g.Durability : 0;
        if (b.Grade == 0 || grade > b.Grade)
        {
            b.Grade = Math.Max(grade, 1);
            b.Durability = Math.Max(b.Durability, durability);
        }
        else b.Debris = Sat(b.Debris, Math.Max(num, 1));
        badges.Owned[id] = b;
    }

    private static void AddId(List<uint> list, uint id) { if (!list.Contains(id)) list.Add(id); }
    private static void AddCount(Dictionary<uint, uint> map, uint id, uint n) => map[id] = Sat(map.GetValueOrDefault(id), n);
    private static uint Sat(uint a, uint b) => a > uint.MaxValue - b ? uint.MaxValue : a + b;
    private static int SatI(int a, uint b) => (int)Math.Min((long)a + b, int.MaxValue);
}
