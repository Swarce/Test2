using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;

namespace Cnr.Services.Online.Rewards;

/// <summary>
/// Emits at login every AvatarData field the reward engine persists that the base builder does not already write:
/// the AvatarPropsData counters of <see cref="PropsState"/> plus badges (19), cosmetic id lists (28/30/33/36) and weapon
/// modifiers (35); and the top-level vips (17), chat emotes (19), system moulds (11), weapon plates (31), hunter items
/// (33), background frames (34), monster skins (37) and weapon relations (38). Each field only when non-default, so an
/// account that never earned one keeps today's bytes. The ownership seed of the config tables (online-full.md §3.1) and the
/// equip / weapon / single-mode fields belong to their feature contributors.
/// </summary>
public sealed class RewardStateContributor : IAvatarDataContributor
{
    // AvatarPropsData field numbers.
    private const int FDoubleRewardCards = 1, FTryCards = 3, FCutCards = 4, FWeaponDebris = 5, FArmorDebris = 6, FSkinDebris = 7,
        FArmorEffects = 9, FArmorInlayCards = 10, FWeaponInlayCards = 11, FWeaponInlayDebris = 12, FWeaponSkinDebris = 13,
        FSystemWeaponDebris = 14, FWeaponComponents = 17, FCommemorativeCoins = 18, FBadges = 19, FMonsterFactors = 20,
        FFlyEffectDebris = 21, FCharacterItemDebris = 22, FSprays = 28, FGiftboxInBank = 29, FHonorMedals = 30,
        FNewArmorInlayCards = 31, FDefenseModules = 32, FEntranceEffects = 33, FCoupons = 34, FWeaponModifiers = 35, FKillIcons = 36;
    // AvatarData field numbers.
    private const int FActivedSystemMoulds = 11, FVips = 17, FChatPhizs = 19, FSystemWeaponPlates = 31, FHunterItems = 33,
        FBackgroundFrames = 34, FMonsterSkins = 37, FSystemWeaponRelations = 38;

    public void Contribute(LocalAccount a, AvatarDataParts parts)
    {
        var o = a.Online;
        var p = o.Props;
        var props = parts.Props;
        props.OptVarint(FDoubleRewardCards, p.DoubleRewardCards);
        props.Write(FTryCards, w => CommonCodec.WriteMessageMap(w, FTryCards, p.TryCards, c =>
        {
            var m = new ProtoWriter(); m.OptVarint(1, c.Level); m.OptVarint(2, c.Expire); return m.ToArray();
        }));
        props.Write(FCutCards, w => CommonCodec.WriteMessageMap(w, FCutCards, p.CutCards, c =>
        {
            var m = new ProtoWriter(); m.OptFloat(1, c.Cut); m.OptVarint(2, c.Expire); return m.ToArray();
        }));
        props.OptVarint(FWeaponDebris, p.WeaponDebris);
        props.OptVarint(FArmorDebris, p.ArmorDebris);
        props.OptVarint(FSkinDebris, p.SkinDebris);
        props.Write(FArmorEffects, w => CommonCodec.WriteU32Map(w, FArmorEffects, p.ArmorEffects));
        props.Write(FArmorInlayCards, w => CommonCodec.WriteU32Map(w, FArmorInlayCards, p.ArmorInlayCards));
        props.Write(FWeaponInlayCards, w => CommonCodec.WriteU32Map(w, FWeaponInlayCards, p.WeaponInlayCards));
        props.OptVarint(FWeaponInlayDebris, p.WeaponInlayDebris);
        props.Write(FWeaponSkinDebris, w => CommonCodec.WriteU32Map(w, FWeaponSkinDebris, p.WeaponSkinDebris));
        props.Write(FSystemWeaponDebris, w => CommonCodec.WriteU32Map(w, FSystemWeaponDebris, p.SystemWeaponDebris));
        props.Write(FWeaponComponents, w => CommonCodec.WriteU32Map(w, FWeaponComponents, p.WeaponComponents));
        props.OptVarint(FCommemorativeCoins, p.CommemorativeCoins);
        props.Write(FBadges, w => CommonCodec.WriteMessageMap(w, FBadges, o.Badges.Owned, b =>
        {
            var m = new ProtoWriter(); m.OptVarint(1, b.Grade); m.OptVarint(2, b.Durability); m.OptVarint(3, b.Debris); return m.ToArray();
        }));
        props.OptVarint(FMonsterFactors, p.MonsterFactors);
        props.Write(FFlyEffectDebris, w => CommonCodec.WriteU32Map(w, FFlyEffectDebris, p.FlyEffectDebris));
        props.Write(FCharacterItemDebris, w => CommonCodec.WriteU32Map(w, FCharacterItemDebris, p.CharacterItemDebris));
        props.Write(FSprays, w => CommonCodec.WritePackedSet(w, FSprays, o.Cosmetics.Sprays));
        props.OptVarint(FGiftboxInBank, p.GiftboxInBank);
        props.Write(FHonorMedals, w => CommonCodec.WritePackedSet(w, FHonorMedals, o.Cosmetics.HonorMedals));
        props.Write(FNewArmorInlayCards, w =>
        {
            foreach (var (k, v) in p.NewArmorInlayCards.OrderBy(kv => kv.Key))
            {
                var e = new ProtoWriter(); e.VarintField(1, k); e.VarintField(2, v ? 1UL : 0UL);
                w.LenField(FNewArmorInlayCards, e.ToArray());
            }
        });
        props.Write(FDefenseModules, w => CommonCodec.WriteU32Map(w, FDefenseModules, p.DefenseModules));
        props.Write(FEntranceEffects, w => CommonCodec.WritePackedSet(w, FEntranceEffects, o.Cosmetics.EntranceEffects));
        props.Write(FCoupons, w => CommonCodec.WriteInt32(w, FCoupons, p.Coupons));
        props.Write(FWeaponModifiers, w => CommonCodec.WriteU32Map(w, FWeaponModifiers, o.Weapons.Modifiers));
        props.Write(FKillIcons, w => CommonCodec.WritePackedSet(w, FKillIcons, o.Cosmetics.KillIcons));

        var top = parts.Top;
        top.Write(FActivedSystemMoulds, w => CommonCodec.WritePackedSet(w, FActivedSystemMoulds, o.Cosmetics.SystemMoulds));
        top.Write(FVips, w =>
        {
            foreach (var (k, v) in o.Benefit.Vips.OrderBy(kv => kv.Key))
            {
                if (v == 0) continue;
                var e = new ProtoWriter(); e.VarintField(1, k); e.VarintField(2, v);        // map<int32 VIPType, uint32 expire>
                w.LenField(FVips, e.ToArray());
            }
        });
        top.Write(FChatPhizs, w => CommonCodec.WritePackedSet(w, FChatPhizs, o.Cosmetics.ChatPhizs));
        top.Write(FSystemWeaponPlates, w => CommonCodec.WriteMessageMap(w, FSystemWeaponPlates,
            o.Weapons.Plates.Where(kv => kv.Value.Count > 0), plates =>
            {
                var m = new ProtoWriter(); m.PackedUInt32(1, plates); return m.ToArray();   // SystemWeaponPlates{1 numbers}
            }));
        top.Write(FHunterItems, w => CommonCodec.WritePackedSet(w, FHunterItems, o.Cosmetics.HunterItems));
        top.Write(FBackgroundFrames, w => CommonCodec.WritePackedSet(w, FBackgroundFrames, o.Cosmetics.BackgroundFrames));
        top.Write(FMonsterSkins, w => CommonCodec.WritePackedSet(w, FMonsterSkins, o.Cosmetics.MonsterSkins));
        top.Write(FSystemWeaponRelations, w => CommonCodec.WriteMessageMap(w, FSystemWeaponRelations, o.Weapons.Relations, rel =>
        {
            var m = new ProtoWriter(); m.OptVarint(1, rel.Value); m.PackedUInt32(2, rel.Received); return m.ToArray();
        }));
    }
}
