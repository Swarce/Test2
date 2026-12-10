using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Config;

namespace Cnr.Services.Online.Equip;

/// <summary>
/// The login EquippedData fields of the equip feature (online-full.md §3.1): 3 skins (the equipped character skin replaces the
/// always-empty list), 4 texturePkgId, 10/11 badges, 12-15 survival props, 16 sprayId, 17 weapons_2, 18 armorPlanInUse,
/// 19 armors, 20 hunterItemId, 21 backgroundFrameId, 22 honorMedals, 23 armorInlayCards, 24 defenseModules,
/// 25 entranceEffectId, 26 killIconId, 27 hiddenArmorTypes. Every field only when set, except the two the client needs
/// on every login: <b>18 armorPlanInUse = the stored plan or 1</b> (0 makes every armor equip a no-op) and <b>19 armors
/// = always two plan maps</b> (an empty plan is <c>9A 01 00</c>; fewer maps silently drop the equip). Expected; to be
/// confirmed on a device.
/// </summary>
public sealed class EquipContributor : IAvatarDataContributor
{
    public const int FSkins = 3, FTexturePkgId = 4, FPlayerBadge = 10, FMonsterBadge = 11, FSurvivalTool = 12, FSurvivalGuard = 13,
        FSurvivalGlider = 14, FSurvivalDive = 15, FSpray = 16, FWeapons2 = 17, FArmorPlanInUse = 18, FArmors = 19, FHunterItem = 20,
        FBackgroundFrame = 21, FHonorMedals = 22, FArmorInlayCards = 23, FDefenseModules = 24, FEntranceEffect = 25, FKillIcon = 26,
        FHiddenArmorTypes = 27;

    public void Contribute(LocalAccount a, AvatarDataParts parts)
    {
        var e = a.Online.Equip;
        var q = parts.Equipped;
        if (e.SkinId != 0) parts.EquippedSkins = EquipCodec.EquippedItems([(e.SkinId, e.SkinIsSystem)]);
        q.OptVarint(FTexturePkgId, e.TexturePkgId);
        q.OptVarint(FPlayerBadge, e.PlayerBadgeId);
        q.OptVarint(FMonsterBadge, e.MonsterBadgeId);
        q.OptVarint(FSurvivalTool, e.SurvivalStrategyToolId);
        q.OptVarint(FSurvivalGuard, e.SurvivalGuardId);
        q.OptVarint(FSurvivalGlider, e.SurvivalGliderId);
        q.OptVarint(FSurvivalDive, e.SurvivalDiveEffectId);
        q.OptVarint(FSpray, e.SprayId);
        if (e.Weapons2.Count > 0) q.Len(FWeapons2, EquipCodec.EquippedItems(e.Weapons2.Select(x => (x.Id, x.IsSystem))));
        q.Varint(FArmorPlanInUse, e.ArmorPlanInUse is >= 1 and <= EquipHandlers.ArmorPlans ? e.ArmorPlanInUse : 1);
        for (int i = 0; i < EquipHandlers.ArmorPlans; i++)
            q.Len(FArmors, i < e.ArmorPlans.Count ? EquipHandlers.PlanMap(e.ArmorPlans[i]) : []);
        q.OptVarint(FHunterItem, e.HunterItemId);
        q.OptVarint(FBackgroundFrame, e.BackgroundFrameId);
        q.Packed(FHonorMedals, e.HonorMedals);
        if (e.ArmorInlayCards.Count > 0)
            q.Len(FArmorInlayCards, EquipCodec.EquippedMap(e.ArmorInlayCards.Select(kv => (kv.Key, kv.Value.Id, kv.Value.IsSystem))));
        if (e.DefenseModules.Count > 0)
            q.Len(FDefenseModules, EquipCodec.EquippedMap(e.DefenseModules.Select(kv => (kv.Key, kv.Value.Id, kv.Value.IsSystem))));
        q.OptVarint(FEntranceEffect, e.EntranceEffectId);
        q.OptVarint(FKillIcon, e.KillIconId);
        q.Packed(FHiddenArmorTypes, e.HiddenArmorTypes);
    }
}

/// <summary>
/// The ownership seed (online-full.md §3.1, setting <c>OwnAllCosmetics</c>, default on): at login every id of the cosmetic config
/// tables of the player's own APK is emitted as owned, unioned with the persisted grants (only the ids not already in a
/// persisted list are added, as a second occurrence of the packed field / extra map entries; protobuf parsers append
/// repeated fields). Families: sprays (props 28), honor medals (30), entrance effects (33), kill icons (36), armor cards
/// (props 31 id -&gt; false = no "new" marker, plus props 10 id -&gt; 1), icon frames (AvatarData 16), chat bubbles (18), emotes
/// (19), hunter items (33), background frames (34), monster skins (37), system moulds (11). No acquisition path exists for
/// these families offline (battle pass / event / season / VIP rewards), and the list UIs test ownership per id. Not
/// persisted: a newer config simply widens it; an absent table adds nothing. VIP-typed background frames still need
/// Social VIP (benefit feature). Expected; to be confirmed on a device.
/// </summary>
public sealed class OwnershipSeedContributor : IAvatarDataContributor
{
    private const int PArmorInlayCards = 10, PSprays = 28, PHonorMedals = 30, PNewArmorInlayCards = 31, PEntranceEffects = 33, PKillIcons = 36;
    private const int TSystemMoulds = 11, TUserIconFrames = 16, TChatBubbles = 18, TChatPhizs = 19, THunterItems = 33,
        TBackgroundFrames = 34, TMonsterSkins = 37;

    public void Contribute(LocalAccount a, AvatarDataParts parts)
    {
        var ctx = parts.Context;
        if (!ctx.Settings.OwnAllCosmetics) return;
        var cfg = ctx.Config;
        var c = a.Online.Cosmetics;
        var props = parts.Props;
        Missing(props, PSprays, cfg.Ids(CosmeticTable.Sprays), c.Sprays);
        Missing(props, PHonorMedals, cfg.Ids(CosmeticTable.HonorMedals), c.HonorMedals);
        Missing(props, PEntranceEffects, cfg.Ids(CosmeticTable.EntranceEffects), c.EntranceEffects);
        Missing(props, PKillIcons, cfg.Ids(CosmeticTable.KillIcons), c.KillIcons);

        var p = a.Online.Props;
        var cards = cfg.ArmorInlays.Keys.Where(id => id != 0).OrderBy(id => id).ToList();
        props.Write(PArmorInlayCards, w =>
        {
            foreach (var id in cards.Where(id => !p.ArmorInlayCards.ContainsKey(id)))
            {
                var e = new ProtoWriter(); e.VarintField(1, id); e.VarintField(2, 1);
                w.LenField(PArmorInlayCards, e.ToArray());
            }
        });
        props.Write(PNewArmorInlayCards, w =>
        {
            foreach (var id in cards.Where(id => !p.NewArmorInlayCards.ContainsKey(id)))
            {
                var e = new ProtoWriter(); e.VarintField(1, id); e.VarintField(2, 0);   // false: owned, no "new" marker
                w.LenField(PNewArmorInlayCards, e.ToArray());
            }
        });

        var top = parts.Top;
        Missing(top, TSystemMoulds, cfg.Ids(CosmeticTable.SystemMoulds), c.SystemMoulds);
        Missing(top, TUserIconFrames, cfg.Ids(CosmeticTable.UserIconFrames), a.UserIconFrames);
        Missing(top, TChatBubbles, cfg.Ids(CosmeticTable.ChatBubbles), a.ChatBubbles);
        MissingIds(top, TChatPhizs, cfg.ChatPhizs.Keys, c.ChatPhizs);
        Missing(top, THunterItems, cfg.Ids(CosmeticTable.HunterItems), c.HunterItems);
        Missing(top, TBackgroundFrames, cfg.Ids(CosmeticTable.BackgroundFrames), c.BackgroundFrames);
        Missing(top, TMonsterSkins, cfg.Ids(CosmeticTable.MonsterSkins), c.MonsterSkins);
    }

    private static void Missing(FieldChunks fc, int field, IReadOnlyList<IdRow> rows, IReadOnlyCollection<uint> owned)
        => MissingIds(fc, field, rows.Select(r => r.Id), owned);

    private static void MissingIds(FieldChunks fc, int field, IEnumerable<uint> ids, IReadOnlyCollection<uint> owned)
    {
        var set = owned as ISet<uint> ?? owned.ToHashSet();
        var add = ids.Where(id => id != 0 && !set.Contains(id)).Distinct().OrderBy(id => id).ToList();
        fc.Packed(field, add);
    }
}
