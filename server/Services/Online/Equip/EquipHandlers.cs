using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Config;
using Cnr.Services.Online.Rewards;
using Cnr.Services.Online.Weapons;

namespace Cnr.Services.Online.Equip;

/// <summary>
/// The equip and cosmetics CommonRequests (design §2.1, onl_equip): the avatar personalisation window (spray, background
/// frame, entrance effect, kill icon, honor medals), the warehouse equips (armor plans, hidden armor types, defense
/// modules, armor cards, survival props, hunter item, monster skin, badges, the match loadout, weapon nameplates),
/// system moulds and emote packs. Each persists what the client's global handler writes in-session, so the login
/// EquippedData / AvatarData hand back the same state (<see cref="EquipContributor"/>). Request and response field
/// numbers are from the client's message classes; the handler effects are from the disassembly (research notes).
/// Every kind answers (a refusal with the response's failure value rather than silence). Expected; to be confirmed on a
/// device.
/// </summary>
public sealed class EquipHandlers : ICommonHandler
{
    /// <summary>DefenseModuleConfig.gapLevel when the AllDefenseModules row is absent (every 18.6.0 row has 10).</summary>
    public const uint DefaultGapLevel = 10;
    /// <summary>DefenseModuleItem::MaxLevel = MaxGrade (5) x gapLevel (client constant).</summary>
    public const uint DefenseModuleMaxGrades = 5;
    /// <summary>Upgrade materials the client deducts when a defense module crosses a grade (UpgradeDefenseModuleResponse
    /// global handler, jump table [q=1 250 stones, q=2 500 stones, q=3 50 Grade_A cores, q=4 50 Grade_S cores]).</summary>
    public const uint StonesGrade1 = 250, StonesGrade2 = 500, CoresPerGrade = 50, CoreGradeA = 4, CoreGradeS = 5;
    /// <summary>Armor plans the warehouse offers (Plan1 / Plan2 buttons).</summary>
    public const uint ArmorPlans = 2;

    // PropsType values of the survival families (EquipSurvivalPropsRequest.propsType).
    public const uint PropsStrategyTool = 59, PropsToolSkin = 61, PropsGuard = 62, PropsGlider = 63, PropsDiveEffect = 64;

    private const int CodeNotOwned = 2;

    public IEnumerable<string> Kinds =>
    [
        "EquipSprayRequest", "EquipBackgroundFrameRequest", "EquipEntranceEffectRequest", "EquipKillIconRequest",
        "UpdateEquippedHonorMedalsRequest", "EquipPlannedArmorRequest", "UseArmorPlanRequest", "SetHiddenArmorTypesRequest",
        "EquipDefenseModuleRequest", "UpgradeDefenseModuleRequest", "EquipArmorInlayCardRequest", "EquipSurvivalPropsRequest",
        "UnEquipSurvivalPropsRequest", "EquipHunterItemRequest", "EquipMonsterSkinRequest", "ModifyEquippedPlayerBadgeRequest",
        "ModifyEquippedMonsterBadgeRequest", "UpdateEquippedWeapons_2_Request", "EquipSystemWeaponPlateRequest",
        "ActiveSystemMouldRequest", "UnlockNewEmotesRequest", "ReforgeArmorRequest",
    ];

    public CommonReply? Handle(CommonCtx ctx, string kind, byte[] body)
    {
        var f = RequestFields.Parse(body);
        if (f == null) return Refuse(kind, "malformed body");
        return kind switch
        {
            "EquipSprayRequest" => SetCosmetic(ctx, kind, f.U32(1), e => e.SprayId, (e, v) => e.SprayId = v, o => o.Cosmetics.Sprays, codeEnum: true),
            "EquipBackgroundFrameRequest" => SetCosmetic(ctx, kind, f.U32(1), e => e.BackgroundFrameId, (e, v) => e.BackgroundFrameId = v, o => o.Cosmetics.BackgroundFrames, codeEnum: false),
            "EquipEntranceEffectRequest" => SetCosmetic(ctx, kind, f.U32(1), e => e.EntranceEffectId, (e, v) => e.EntranceEffectId = v, o => o.Cosmetics.EntranceEffects, codeEnum: true),
            "EquipKillIconRequest" => SetCosmetic(ctx, kind, f.U32(1), e => e.KillIconId, (e, v) => e.KillIconId = v, o => o.Cosmetics.KillIcons, codeEnum: true),
            "EquipHunterItemRequest" => SetCosmetic(ctx, kind, f.U32(1), e => e.HunterItemId, (e, v) => e.HunterItemId = v, o => o.Cosmetics.HunterItems, codeEnum: false),
            "UpdateEquippedHonorMedalsRequest" => HonorMedals(ctx, kind, f),
            "EquipPlannedArmorRequest" => PlannedArmor(ctx, kind, f),
            "UseArmorPlanRequest" => UseArmorPlan(ctx, kind, f.U32(1)),
            "SetHiddenArmorTypesRequest" => HiddenArmorTypes(ctx, kind, f),
            "EquipDefenseModuleRequest" => EquipDefenseModule(ctx, kind, f.U32(1), f.U32(2)),
            "UpgradeDefenseModuleRequest" => UpgradeDefenseModule(ctx, kind, f.U32(1)),
            "EquipArmorInlayCardRequest" => EquipArmorCard(ctx, kind, f.U32(1), f.U32(2)),
            "EquipSurvivalPropsRequest" => SurvivalProps(ctx, kind, f.U32(1), f.U32(2), equip: true),
            "UnEquipSurvivalPropsRequest" => SurvivalProps(ctx, kind, f.U32(1), f.U32(2), equip: false),
            "EquipMonsterSkinRequest" => MonsterSkin(ctx, kind, f.U32(1), f.U32(2)),
            "ModifyEquippedPlayerBadgeRequest" => Badge(ctx, kind, f.U32(1), player: true),
            "ModifyEquippedMonsterBadgeRequest" => Badge(ctx, kind, f.U32(1), player: false),
            "UpdateEquippedWeapons_2_Request" => Weapons2(ctx, kind, f),
            "EquipSystemWeaponPlateRequest" => WeaponPlate(ctx, kind, f.U32(1), f.U32(2)),
            "ActiveSystemMouldRequest" => SystemMould(ctx, kind, f.U32(1)),
            "UnlockNewEmotesRequest" => UnlockEmotes(ctx, kind, f.Str(2)),
            "ReforgeArmorRequest" => ReforgeArmor(ctx, kind, f),
            _ => null,
        };
    }

    // ---- replies ---------------------------------------------------------------------------------------------

    private static CommonReply Ok(string kind, string log, byte[]? value = null)
        => new(CommonCodec.ResponseFor(kind), value ?? CommonCodec.OkBytes(), log);

    /// <summary>ErrorCode=1 + the response with an empty value (isSuccess=false / code=0): the callback closes its
    /// spinner and changes nothing.</summary>
    private static CommonReply Refuse(string kind, string why) => new(CommonCodec.ResponseFor(kind), [], $"refused ({why})");

    private static CommonReply RefuseCode(string kind, int code, string why)
        => new(CommonCodec.ResponseFor(kind), CommonCodec.Code(code).ToArray(), $"refused code={code} ({why})");

    // ---- personalisation window --------------------------------------------------------------------------------

    /// <summary>One equipped-id field (spray 16, background frame 21, entrance effect 25, kill icon 26, hunter item 20).
    /// Owned = the ownership seed is on (every id of the family is emitted at login) or the id was granted; 0 unequips.
    /// A code-enum response refuses with NotOwned (2), a bool one with isSuccess=false.</summary>
    private static CommonReply SetCosmetic(CommonCtx ctx, string kind, uint id, Func<EquipState, uint> get, Action<EquipState, uint> set,
                                           Func<OnlineState, List<uint>> owned, bool codeEnum)
    {
        bool ok = true;
        ctx.Mutate(a =>
        {
            if (id != 0 && !ctx.Settings.OwnAllCosmetics && !owned(a.Online).Contains(id)) { ok = false; return false; }
            if (get(a.Online.Equip) == id) return false;
            set(a.Online.Equip, id);
            return true;
        });
        if (!ok) return codeEnum ? RefuseCode(kind, CodeNotOwned, $"id {id} not owned") : Refuse(kind, $"id {id} not owned");
        return Ok(kind, $"equipped {id}");
    }

    /// <summary>The handler copies the REQUEST list into equippeds.honorMedals; the reply echoes it.</summary>
    private static CommonReply HonorMedals(CommonCtx ctx, string kind, RequestFields f)
    {
        var ids = f.TryU32s(1);
        if (ids == null) return Refuse(kind, "malformed medal list");
        if (ids.Count > 64) ids = ids.Take(64).ToList();
        ctx.Mutate(a => { a.Online.Equip.HonorMedals = [.. ids]; return true; });
        var w = CommonCodec.Ok();
        w.PackedUInt32(2, ids);
        return Ok(kind, $"medals [{string.Join(",", ids)}]", w.ToArray());
    }

    // ---- armor -------------------------------------------------------------------------------------------------

    /// <summary>The armor type of an armor: system armors from the system_armor table (or, when that table is empty
    /// because the config could not be read, from the build-time snapshot <see cref="SystemArmorTypes"/>), custom ones
    /// from the type stored by reqActiveCustomArmorNew; 0 when unknown.</summary>
    public static uint ArmorTypeOf(CommonCtx ctx, LocalAccount a, uint armorId, bool isSystem)
        => isSystem
            ? SystemArmorTypeOf(ctx.Config.SystemArmors, armorId)
            : a.Online.Equip.CustomArmorTypes.GetValueOrDefault(armorId);

    /// <summary>A system armor's type from the run-time table, or from the build-time snapshot when the run-time table
    /// is empty; 0 when unknown.</summary>
    public static uint SystemArmorTypeOf(IReadOnlyDictionary<uint, SystemArmorRow> runtime, uint armorId)
        => runtime.Count > 0
            ? (runtime.TryGetValue(armorId, out var row) ? row.ArmorType : 0)
            : SystemArmorTypes.Table.GetValueOrDefault(armorId);

    /// <summary>Make sure the stored plans list has exactly <see cref="ArmorPlans"/> entries.</summary>
    public static void EnsurePlans(EquipState e)
    {
        e.ArmorPlans ??= [];
        while (e.ArmorPlans.Count < ArmorPlans) e.ArmorPlans.Add(new ArmorPlan());
        if (e.ArmorPlans.Count > ArmorPlans) e.ArmorPlans.RemoveRange((int)ArmorPlans, e.ArmorPlans.Count - (int)ArmorPlans);
    }

    public static byte[] PlanMap(ArmorPlan plan)
        => EquipCodec.EquippedMap(plan.Slots.Select(kv => (kv.Key, kv.Value.Id, kv.Value.IsSystem)));

    /// <summary>EquipPlannedArmorRequest{1 index (1-based plan), 2 armorId, 3 isEquipped, 4 isSystem} -> isSuccess + the
    /// WHOLE plan after the change (a missing map would wipe the plan client-side, so field 2 is always written).</summary>
    private static CommonReply PlannedArmor(CommonCtx ctx, string kind, RequestFields f)
    {
        uint index = f.U32(1), armorId = f.U32(2);
        bool equip = f.Bool(3), isSystem = f.Bool(4);
        if (index < 1 || index > ArmorPlans) return Refuse(kind, $"plan index {index}");
        uint type = 0;
        byte[]? map = null;
        ctx.Mutate(a =>
        {
            type = ArmorTypeOf(ctx, a, armorId, isSystem);
            if (type == 0) return false;
            var e = a.Online.Equip;
            EnsurePlans(e);
            var plan = e.ArmorPlans[(int)index - 1];
            if (equip) plan.Slots[type] = new EquippedRef { Id = armorId, IsSystem = isSystem };
            else if (plan.Slots.TryGetValue(type, out var cur) && cur.Id == armorId && cur.IsSystem == isSystem) plan.Slots.Remove(type);
            map = PlanMap(plan);
            return true;
        });
        if (map == null) return Refuse(kind, $"armor {armorId} (system={isSystem}) has no known armor type");
        var w = CommonCodec.Ok();
        w.LenField(2, map);
        return Ok(kind, $"plan {index} {(equip ? "equip" : "unequip")} armor {armorId} type {type}", w.ToArray());
    }

    private static CommonReply UseArmorPlan(CommonCtx ctx, string kind, uint index)
    {
        if (index < 1 || index > ArmorPlans) return Refuse(kind, $"plan index {index}");
        ctx.Mutate(a => { a.Online.Equip.ArmorPlanInUse = index; return true; });
        return Ok(kind, $"plan {index} in use");
    }

    /// <summary>Fire-and-forget: the response has no fields; ErrorCode=1 + the empty message applies the request list.</summary>
    private static CommonReply HiddenArmorTypes(CommonCtx ctx, string kind, RequestFields f)
    {
        var types = f.TryU32s(1);
        if (types == null) return new CommonReply(CommonCodec.ResponseFor(kind), [], "malformed list (nothing stored)");
        var list = types.Where(t => t <= 5).Distinct().ToList();               // ArmorType 0..5
        ctx.Mutate(a => { a.Online.Equip.HiddenArmorTypes = list; return true; });
        return new CommonReply(CommonCodec.ResponseFor(kind), [], $"hidden armor types [{string.Join(",", list)}]");
    }

    private static CommonReply EquipDefenseModule(CommonCtx ctx, string kind, uint armorType, uint id)
    {
        bool ok = false;
        ctx.Mutate(a =>
        {
            if (id != 0 && a.Online.Props.DefenseModules.GetValueOrDefault(id) < 1) return false;
            ok = true;
            var slots = a.Online.Equip.DefenseModules;
            if (id == 0) return slots.Remove(armorType);
            slots[armorType] = new EquippedRef { Id = id, IsSystem = false };   // the handler writes EquippedItem{id} only
            return true;
        });
        return ok ? Ok(kind, $"defense module {id} on armor type {armorType}") : Refuse(kind, $"defense module {id} not activated");
    }

    /// <summary>UpgradeDefenseModuleRequest{1 id} -> isSuccess + upgradedLevel = stored + 1 (0 -> 1 is the activation),
    /// refused at the cap (5 x gapLevel). The client deducts the grade materials when the new level crosses a grade;
    /// the same deduction is mirrored on the stored stones / cores (floored at 0). Device-seen (spinner hung before).</summary>
    private static CommonReply UpgradeDefenseModule(CommonCtx ctx, string kind, uint id)
    {
        uint gap = ctx.Config.DefenseModules.TryGetValue(id, out var row) && row.GapLevel > 0 ? row.GapLevel : DefaultGapLevel;
        uint max = DefenseModuleMaxGrades * gap, level = 0;
        string spent = "";
        ctx.Mutate(a =>
        {
            var p = a.Online.Props;
            uint next = p.DefenseModules.GetValueOrDefault(id) + 1;
            if (next > max) return false;
            p.DefenseModules[id] = level = next;
            spent = SpendDefenseModuleMaterials(a, next, gap);
            return true;
        });
        if (level == 0) return Refuse(kind, $"module {id} already at the top level {max}");
        var w = CommonCodec.Ok();
        w.VarintField(2, level);
        return Ok(kind, $"module {id} -> level {level}{spent}", w.ToArray());
    }

    /// <summary>The client's deduction for reaching <paramref name="level"/> (see the constants); returns a log note.</summary>
    public static string SpendDefenseModuleMaterials(LocalAccount a, uint level, uint gap)
    {
        if (level <= 1 || gap == 0 || (level - 1) % gap != 0) return "";
        switch ((level - 1) / gap)
        {
            case 1: a.WeaponGradeStones = a.WeaponGradeStones > StonesGrade1 ? a.WeaponGradeStones - StonesGrade1 : 0; return $" (-{StonesGrade1} stones)";
            case 2: a.WeaponGradeStones = a.WeaponGradeStones > StonesGrade2 ? a.WeaponGradeStones - StonesGrade2 : 0; return $" (-{StonesGrade2} stones)";
            case 3: SpendCores(a, CoreGradeA); return $" (-{CoresPerGrade} grade A cores)";
            case 4: SpendCores(a, CoreGradeS); return $" (-{CoresPerGrade} grade S cores)";
            default: return "";
        }
    }

    private static void SpendCores(LocalAccount a, uint grade)
    {
        uint have = a.WeaponGradeCores.GetValueOrDefault(grade);
        if (have > CoresPerGrade) a.WeaponGradeCores[grade] = have - CoresPerGrade;
        else a.WeaponGradeCores.Remove(grade);
    }

    private static CommonReply EquipArmorCard(CommonCtx ctx, string kind, uint armorType, uint cardId)
    {
        bool ok = false;
        ctx.Mutate(a =>
        {
            var slots = a.Online.Equip.ArmorInlayCards;
            if (cardId == 0) { ok = true; return slots.Remove(armorType); }
            if (!ctx.Settings.OwnAllCosmetics && !a.Online.Props.NewArmorInlayCards.ContainsKey(cardId)) return false;
            ok = true;
            slots[armorType] = new EquippedRef { Id = cardId, IsSystem = true };
            return true;
        });
        return ok ? Ok(kind, $"armor card {cardId} on armor type {armorType}") : Refuse(kind, $"armor card {cardId} not owned");
    }

    /// <summary>ReforgeArmorRequest{1 armorId, 2 isSystem, 3 isFree, 4 lockedItems (repeated int32, lock button indices),
    /// 5 useProps} -> ReforgeArmorResponse{1 code (Success 1), 2 systemArmor SystemArmorExtraData, 3 customArmor}. The
    /// global handler (NewUserDataPrefs .cctor b__137_158, 0x34159FC) runs UpdateSystemArmorCache(armorId, systemArmor)
    /// on Success for a system armor and counts daily key 9 for a free reforge; the window then shows the new
    /// tempProperties next to the current properties (<see cref="ArmorReforge"/>). The free reforge is counted the same
    /// way here (the client's cap is CN-build only). Custom (UGC) armors keep their attributes in the UGC file, which
    /// the server does not rewrite: they get the empty response (code Unknown, the window's failure message; code 2
    /// would open the coin shop). Ownership is not checked (free armors are shown without being granted; the store is
    /// bounded by <see cref="ArmorReforge.MaxStoredArmors"/>).</summary>
    private static CommonReply ReforgeArmor(CommonCtx ctx, string kind, RequestFields f)
    {
        uint armorId = f.U32(1);
        bool isSystem = f.Bool(2), isFree = f.Bool(3);
        var locked = f.TryU32s(4);
        if (locked == null) return Refuse(kind, "malformed lockedItems");
        if (!isSystem) return Refuse(kind, $"custom armor {armorId}: attributes live in the UGC file");
        if (armorId == 0) return Refuse(kind, "armor id 0");
        byte[]? data = null;
        string note = "";
        ctx.Mutate(a =>
        {
            var e = ArmorReforge.Reforge(a, armorId, locked.ToHashSet());
            if (e == null) return false;
            if (isFree) a.Online.Daily.Add(DailyKeys.FreeReforge, 1, ctx.UnixNow);
            data = ArmorReforge.ExtraData(e, withTemp: true);
            note = $"{ArmorReforge.Describe(e.Properties)} -> {ArmorReforge.Describe(e.Temp)}";
            return true;
        });
        if (data == null) return Refuse(kind, "armor attribute store full");
        var w = CommonCodec.Ok();
        w.LenField(2, data);
        return Ok(kind, $"armor {armorId} locked [{string.Join(",", locked)}]{(isFree ? " free" : "")}: {note}", w.ToArray());
    }

    // ---- survival props ----------------------------------------------------------------------------------------

    /// <summary>EquipSurvivalPropsRequest (code=1, NotOwned 2) / UnEquipSurvivalPropsRequest (isSuccess) {1 propsType,
    /// 2 id}: 59 strategy tool (EquippedData 12), 61 tool skin (StrategyTool.skinId of its tool), 62 guard (13), 63 glider
    /// (14), 64 dive effect (15). Ownership is what the store persisted (StoreCommonHandlers).</summary>
    private static CommonReply SurvivalProps(CommonCtx ctx, string kind, uint type, uint id, bool equip)
    {
        bool owned = true;
        ctx.Mutate(a =>
        {
            var e = a.Online.Equip;
            switch (type)
            {
                case PropsStrategyTool:
                    if (equip && !a.SurvivalStrategyTools.ContainsKey(id)) { owned = false; return false; }
                    e.SurvivalStrategyToolId = equip ? id : 0; return true;
                case PropsToolSkin:
                {
                    if (equip && !a.Online.Cosmetics.SurvivalToolSkins.Contains(id)) { owned = false; return false; }
                    if (!ctx.Config.SurvivalToolSkins.TryGetValue(id, out var tool) || tool == 0) return false; // tool unknown: client-side only
                    if (equip) e.ToolSkins[tool] = id;
                    else if (e.ToolSkins.GetValueOrDefault(tool) == id) e.ToolSkins.Remove(tool);
                    return true;
                }
                case PropsGuard:
                    if (equip && !a.SurvivalGuards.Contains(id)) { owned = false; return false; }
                    e.SurvivalGuardId = equip ? id : 0; return true;
                case PropsGlider:
                    if (equip && !a.SurvivalGliders.Contains(id)) { owned = false; return false; }
                    e.SurvivalGliderId = equip ? id : 0; return true;
                case PropsDiveEffect:
                    if (equip && !a.SurvivalDiveEffects.Contains(id)) { owned = false; return false; }
                    e.SurvivalDiveEffectId = equip ? id : 0; return true;
                default:
                    owned = false; return false;
            }
        });
        if (!owned) return equip ? RefuseCode(kind, CodeNotOwned, $"propsType {type} id {id} not owned") : Refuse(kind, $"propsType {type}");
        return Ok(kind, $"{(equip ? "equipped" : "unequipped")} propsType {type} id {id}");
    }

    // ---- warehouse misc ------------------------------------------------------------------------------------------

    /// <summary>mutationMonsterInfos[monster].skinId = skin; the retrofit points written by the retrofit kinds are kept.</summary>
    private static CommonReply MonsterSkin(CommonCtx ctx, string kind, uint monsterId, uint skinId)
    {
        ctx.Mutate(a =>
        {
            var m = a.Online.Weapons.Monsters;
            if (!m.TryGetValue(monsterId, out var info)) m[monsterId] = info = new MonsterInfo();
            info.SkinId = skinId;
            return true;
        });
        return Ok(kind, $"monster {monsterId} skin {skinId}");
    }

    /// <summary>Modify the equipped player (EquippedData 10) or monster (11) badge: code=1; NotOwned 2 for a badge that
    /// is not activated (0 unequips).</summary>
    private static CommonReply Badge(CommonCtx ctx, string kind, uint itemId, bool player)
    {
        bool ok = true;
        ctx.Mutate(a =>
        {
            if (itemId != 0 && (!a.Online.Badges.Owned.TryGetValue(itemId, out var b) || b.Grade == 0)) { ok = false; return false; }
            if (player) a.Online.Equip.PlayerBadgeId = itemId; else a.Online.Equip.MonsterBadgeId = itemId;
            return true;
        });
        return ok ? Ok(kind, $"{(player ? "player" : "monster")} badge {itemId}") : RefuseCode(kind, CodeNotOwned, $"badge {itemId} not owned");
    }

    /// <summary>The match-battle loadout (EquippedData 17): the handler copies the REQUEST list.</summary>
    private static CommonReply Weapons2(CommonCtx ctx, string kind, RequestFields f)
    {
        var items = f.EquippedItems(1);
        if (items == null || items.Count > 16) return Refuse(kind, "malformed or oversized loadout");
        ctx.Mutate(a =>
        {
            a.Online.Equip.Weapons2 = items.Select(x => new EquippedRef { Id = x.Id, IsSystem = x.IsSystem }).ToList();
            return true;
        });
        return Ok(kind, $"match loadout [{string.Join(",", items.Select(x => x.Id))}]");
    }

    /// <summary>EquipSystemWeaponPlateRequest{1 weaponId, 2 number}: isSuccess when the plate is owned (0 unequips);
    /// WeaponExtraData 5 at login.</summary>
    private static CommonReply WeaponPlate(CommonCtx ctx, string kind, uint weaponId, uint number)
    {
        bool ok = false;
        ctx.Mutate(a =>
        {
            var w = a.Online.Weapons;
            if (number == 0) { ok = true; return w.EquippedPlate.Remove(weaponId); }
            if (!w.Plates.TryGetValue(weaponId, out var plates) || !plates.Contains(number)) return false;
            ok = true;
            w.EquippedPlate[weaponId] = number;
            return true;
        });
        return ok ? Ok(kind, $"weapon {weaponId} plate {number}") : Refuse(kind, $"plate {number} of weapon {weaponId} not owned");
    }

    /// <summary>ActiveSystemMouldRequest{1 mouldId, 2 isFree}: code=1 adds the mould (AvatarData 11); always granted
    /// (currencies are pinned offline), idempotent.</summary>
    private static CommonReply SystemMould(CommonCtx ctx, string kind, uint mouldId)
    {
        ctx.Mutate(a =>
        {
            var l = a.Online.Cosmetics.SystemMoulds;
            if (mouldId == 0 || l.Contains(mouldId)) return false;
            l.Add(mouldId);
            return true;
        });
        return Ok(kind, $"mould {mouldId} active");
    }

    /// <summary>UnlockNewEmotesRequest{2 packageName}: no global handler applies the reply, so the emotes of the package
    /// (chat_phiz packageName) are granted through alias 1 notifyReceiveReward BEFORE the reply (RewardSource.ServerPush),
    /// then isSuccess + the same list. Unknown package (or no chat_phiz table): isSuccess=false. Device-seen.</summary>
    private static CommonReply UnlockEmotes(CommonCtx ctx, string kind, string package)
    {
        var ids = package.Length == 0 ? [] : ctx.Config.ChatPhizs.Values
            .Where(r => string.Equals(r.PackageName, package, StringComparison.Ordinal)).Select(r => r.Id).OrderBy(x => x).ToList();
        if (ids.Count == 0) return Refuse(kind, $"no emotes in package '{KbeMsg.ClampUtf8(package, 64)}'");
        AppliedRewards? res = null;
        var rewards = ids.Select(id => new Reward(RewardEngine.ChatPhiz, 1, id)).ToList();
        ctx.Mutate(a => { res = RewardEngine.Apply(a, rewards, RewardSource.ServerPush, ctx.Now, ctx.Config); return true; });
        if (res == null) return Refuse(kind, "unknown account");
        var w = CommonCodec.Ok();
        CommonCodec.WriteRewards(w, 2, res.Granted);
        return new CommonReply(CommonCodec.ResponseFor(kind), w.ToArray(), $"package unlocked, {ids.Count} emote(s)")
        {
            Before = [.. res.Before],
            After = [.. res.After],
        };
    }
}
