using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Config;
using Cnr.Services.Online.Equip;
using Cnr.Services.Online.Rewards;

namespace Cnr.Services.Online.Weapons;

/// <summary>
/// The weapon CommonRequests (online-full.md §3.2, onl_weapons with its verifier corrections): weapon-skin chests, weapon
/// rebuild (use / apply / reset), inlay-card decomposition, weapon relations (result-screen totals and level rewards),
/// promotion buys and the mutation-monster retrofit trio. State lives in <see cref="WeaponState"/> and the props
/// counters; login emission is <see cref="WeaponContributor"/> and the reward-state contributor. Event-gated weapon tries
/// stay in the refusal table. Expected; to be confirmed on a device.
/// </summary>
public sealed class WeaponHandlers : ICommonHandler
{
    /// <summary>Most draws one skin-chest request makes (the client sends 1 or 10).</summary>
    public const uint MaxChestDraws = 10;

    public IEnumerable<string> Kinds =>
    [
        "SlotSystemWeaponSkinOrDebrisRequest", "UseWeaponModifierRequest", "ApplyWeaponModifierRequest",
        "ResetWeaponModifyRecordRequest", "DestroyWeaponInlayCardsForDebrisRequest", "ReceiveWeaponRelationRewardsRequest",
        "TryAddWeaponRelationRequest", "BuyPromotionWeaponRequest", "ModifyMonsterRetrofitRequest", "ResetMonsterRetrofitRequest",
        "BuyMonsterFactorRequest",
    ];

    public CommonReply? Handle(CommonCtx ctx, string kind, byte[] body)
    {
        var f = RequestFields.Parse(body);
        if (f == null) return Refuse(kind, "malformed body");
        return kind switch
        {
            "SlotSystemWeaponSkinOrDebrisRequest" => SkinChest(ctx, kind, f.U32(1), f.U32(3)),
            "UseWeaponModifierRequest" => UseModifier(ctx, kind, f.U32(1)),
            "ApplyWeaponModifierRequest" => ApplyModifier(ctx, kind, f.U32(1), f.Bool(2)),
            "ResetWeaponModifyRecordRequest" => ResetRecord(ctx, kind, f.U32(1)),
            "DestroyWeaponInlayCardsForDebrisRequest" => DestroyCards(ctx, kind, f.U32Map(1)),
            "ReceiveWeaponRelationRewardsRequest" => RelationRewards(ctx, kind, f.U32(1), f.U32(2)),
            "TryAddWeaponRelationRequest" => AddRelations(ctx, kind, f.U32Map(2)),
            "BuyPromotionWeaponRequest" => BuyPromotion(ctx, kind, f.U32(1), f.I32(2)),
            "ModifyMonsterRetrofitRequest" => ModifyRetrofit(ctx, kind, f.U32(1), f.U32Map(2), f.U32(3)),
            "ResetMonsterRetrofitRequest" => ResetRetrofit(ctx, kind, f.U32(1), f.U32(3)),
            "BuyMonsterFactorRequest" => BuyFactor(ctx, kind, f.U32(2)),
            _ => null,
        };
    }

    private static CommonReply Ok(string kind, string log, byte[]? value = null)
        => new(CommonCodec.ResponseFor(kind), value ?? CommonCodec.OkBytes(), log);
    private static CommonReply Refuse(string kind, string why) => new(CommonCodec.ResponseFor(kind), [], $"refused ({why})");
    private static CommonReply Code(string kind, int code, string why)
        => new(CommonCodec.ResponseFor(kind), CommonCodec.Code(code).ToArray(), $"refused code={code} ({why})");

    // ---- skin chests -------------------------------------------------------------------------------------------

    /// <summary>The draws of one skin-chest request: new skins (owned or already drawn ones become weapon debris by grade).</summary>
    public static (List<uint> Skins, uint Debris) DrawSkins(LocalAccount a, GameConfig cfg, uint chest, uint count)
    {
        var pool = WeaponTables.SkinChestPool(cfg, chest);
        var skins = new List<uint>();
        uint debris = 0;
        if (pool.Count == 0) return (skins, 0);
        uint Grade(uint id) => cfg.WeaponSkins.TryGetValue(id, out var r) ? r.Grade : 0;
        var weights = pool.Select(id => WeaponTables.SkinGradeWeight(Grade(id))).ToList();
        for (uint i = 0; i < count; i++)
        {
            uint id = pool[Math.Max(AccountRng.Weighted(a.Online, weights), 0)];
            if (a.SystemWeaponSkins.Contains(id) || skins.Contains(id)) debris += WeaponTables.SkinDuplicateDebris(Grade(id));
            else skins.Add(id);
        }
        return (skins, debris);
    }

    /// <summary>SlotSystemWeaponSkinOrDebrisRequest{1 chestNum 0..3 (A..D), 2 isFree, 3 count} -> errorCode=1, skinIds,
    /// debris. The global handler adds the skins (type 31) but ignores the debris reward (type 17 is a no-op in
    /// AddRewardsToUserData), so the server persists the debris and pushes alias 46 onPropsChanged(17, total) After (the
    /// reward engine does). Gift boxes are pinned offline (no cost). chestNum &gt; 3: errorCode Unknown (0). Device-seen.</summary>
    private static CommonReply SkinChest(CommonCtx ctx, string kind, uint chest, uint count)
    {
        if (chest > 3) return Refuse(kind, $"chest {chest}");
        uint n = Math.Clamp(count, 1, MaxChestDraws);
        List<uint> skins = [];
        uint debris = 0;
        AppliedRewards? res = null;
        ctx.Mutate(a =>
        {
            (skins, debris) = DrawSkins(a, ctx.Config, chest, n);
            var rewards = skins.Select(id => new Reward(RewardEngine.WeaponSkin, 1, id)).ToList();
            if (debris > 0) rewards.Add(new Reward(RewardEngine.WeaponDebris, debris));
            res = RewardEngine.Apply(a, rewards, RewardSource.ClientApplies, ctx.Now, ctx.Config);
            return true;
        });
        if (res == null) return Refuse(kind, "unknown account");
        var w = CommonCodec.Ok();
        w.PackedUInt32(2, skins);
        w.OptVarint(3, debris);
        return new CommonReply(CommonCodec.ResponseFor(kind), w.ToArray(), $"chest {chest} x{n}: skins [{string.Join(",", skins)}] debris {debris}")
        {
            After = [.. res.After],
        };
    }

    // ---- rebuild -----------------------------------------------------------------------------------------------

    /// <summary>SystemWeaponModifiedRecord{1 properties map&lt;PropertyType, int32&gt; (negative values sign-extended),
    /// 2 waiting_add, 3 waiting_sub}.</summary>
    public static byte[] Record(WeaponModifiedRecord r)
    {
        var w = new ProtoWriter();
        CommonCodec.WriteI32Map(w, 1, r.Properties);
        w.OptVarint(2, r.WaitingAdd);
        w.OptVarint(3, r.WaitingSub);
        return w.ToArray();
    }

    private static CommonReply WithRecord(string kind, WeaponModifiedRecord r, string log)
    {
        var w = CommonCodec.Ok();
        w.LenField(2, Record(r));
        return Ok(kind, log, w.ToArray());
    }

    /// <summary>UseWeaponModifierRequest{1 weaponId} -> code=1 + record with a fresh pending pair (waitingAdd != waitingSub,
    /// drawn from PropertyType 1..8 minus the weapon's invalid attribute); one modifier of the weapon's WeaponType is spent.
    /// NoSuchWeapon (2) for a weapon not owned or not in the config, NoEnoughModifier (4) when the count is 0. Never a
    /// record with a failure code (the callback would show a success).</summary>
    private static CommonReply UseModifier(CommonCtx ctx, string kind, uint weaponId)
    {
        uint type = ctx.Config.SystemWeapons.TryGetValue(weaponId, out var row) ? row.WeaponType : 0;
        WeaponModifiedRecord? rec = null;
        int fail = 2;
        ctx.Mutate(a =>
        {
            if (!a.SystemWeapons.Contains(weaponId) || type == 0) return false;
            var ws = a.Online.Weapons;
            uint have = ws.Modifiers.GetValueOrDefault(type);
            if (have == 0) { fail = 4; return false; }
            ws.Modifiers[type] = have - 1;
            var props = Enumerable.Range((int)WeaponTables.FirstProperty, (int)(WeaponTables.LastProperty - WeaponTables.FirstProperty + 1))
                .Select(x => (uint)x)
                .Where(p => !(p == WeaponTables.PropertyAccuracy && type == WeaponTables.WeaponTypeSniper))
                .Where(p => !(p == WeaponTables.PropertyClip && weaponId == WeaponTables.NoClipWeapon)).ToList();
            uint add = props[(int)AccountRng.Below(a.Online, (uint)props.Count)];
            props.Remove(add);
            uint sub = props[(int)AccountRng.Below(a.Online, (uint)props.Count)];
            rec = ws.ModifiedRecords.GetValueOrDefault(weaponId) ?? new WeaponModifiedRecord();
            rec.WaitingAdd = add;
            rec.WaitingSub = sub;
            ws.ModifiedRecords[weaponId] = rec;
            return true;
        });
        if (rec == null) return Code(kind, fail, fail == 4 ? $"no modifier of weapon type {type}" : $"weapon {weaponId} not owned or unknown");
        return WithRecord(kind, rec, $"weapon {weaponId} rebuild pending +{rec.WaitingAdd} -{rec.WaitingSub}");
    }

    /// <summary>ApplyWeaponModifierRequest{1 weaponId, 2 apply} -> code=1 + the whole record: apply moves one point from
    /// waitingSub to waitingAdd; either way nothing stays pending. NoModifyProperty (2) when nothing is pending.</summary>
    private static CommonReply ApplyModifier(CommonCtx ctx, string kind, uint weaponId, bool apply)
    {
        WeaponModifiedRecord? rec = null;
        ctx.Mutate(a =>
        {
            if (!a.Online.Weapons.ModifiedRecords.TryGetValue(weaponId, out var r) || r.WaitingAdd == 0 || r.WaitingSub == 0) return false;
            if (apply)
            {
                r.Properties[r.WaitingAdd] = r.Properties.GetValueOrDefault(r.WaitingAdd) + 1;
                r.Properties[r.WaitingSub] = r.Properties.GetValueOrDefault(r.WaitingSub) - 1;
            }
            r.WaitingAdd = r.WaitingSub = 0;
            rec = r;
            return true;
        });
        if (rec == null) return Code(kind, 2, $"weapon {weaponId} has nothing pending");
        return WithRecord(kind, rec, $"weapon {weaponId} rebuild {(apply ? "applied" : "discarded")}");
    }

    /// <summary>ResetWeaponModifyRecordRequest{1 weaponId} -> isSuccess; the record is removed (modifiers are not refunded,
    /// as on the client).</summary>
    private static CommonReply ResetRecord(CommonCtx ctx, string kind, uint weaponId)
    {
        ctx.Mutate(a => a.Online.Weapons.ModifiedRecords.Remove(weaponId));
        return Ok(kind, $"weapon {weaponId} rebuild reset");
    }

    // ---- inlay cards -------------------------------------------------------------------------------------------

    /// <summary>DestroyWeaponInlayCardsForDebrisRequest{1 map card -&gt; n} -> isSuccess + debrisCount = sum of n x rate(grade)
    /// (n clamped to the stored count). The client adds debrisCount to its inlay debris and removes the cards.</summary>
    private static CommonReply DestroyCards(CommonCtx ctx, string kind, Dictionary<uint, uint>? cards)
    {
        if (cards == null) return Refuse(kind, "malformed card map");
        uint debris = 0;
        ctx.Mutate(a =>
        {
            var p = a.Online.Props;
            foreach (var (card, want) in cards)
            {
                uint have = p.WeaponInlayCards.GetValueOrDefault(card), n = Math.Min(want, have);
                if (n == 0) continue;
                if (have - n == 0) p.WeaponInlayCards.Remove(card); else p.WeaponInlayCards[card] = have - n;
                uint grade = ctx.Config.WeaponInlays.TryGetValue(card, out var r) ? r.Grade : 0;
                debris = (uint)Math.Min((ulong)debris + (ulong)n * WeaponTables.CardDebris(grade), uint.MaxValue);
            }
            p.WeaponInlayDebris = (uint)Math.Min((ulong)p.WeaponInlayDebris + debris, uint.MaxValue);
            return debris > 0;
        });
        var w = CommonCodec.Ok();
        w.OptVarint(2, debris);
        return Ok(kind, $"{cards.Count} card kind(s) destroyed for {debris} debris", w.ToArray());
    }

    // ---- relations ---------------------------------------------------------------------------------------------

    /// <summary>TryAddWeaponRelationRequest{1 mode, 2 map weapon -&gt; add} -> relations = the NEW totals for weapons that
    /// have relations (clamped at their highest threshold, as SetSystemWeaponRelationValue does); others are omitted.
    /// Device-seen (the result screen sends it after every match).</summary>
    private static CommonReply AddRelations(CommonCtx ctx, string kind, Dictionary<uint, uint>? add)
    {
        var totals = new Dictionary<uint, uint>();
        if (add != null)
            ctx.Mutate(a =>
            {
                foreach (var (weapon, n) in add)
                {
                    if (!ctx.Config.SystemWeapons.TryGetValue(weapon, out var row) || row.MaxRelationValue == 0) continue;
                    var rel = a.Online.Weapons.Relations.GetValueOrDefault(weapon) ?? new WeaponRelation();
                    rel.Value = (uint)Math.Min((ulong)rel.Value + n, row.MaxRelationValue);
                    a.Online.Weapons.Relations[weapon] = rel;
                    totals[weapon] = rel.Value;
                }
                return totals.Count > 0;
            });
        var w = new ProtoWriter();
        CommonCodec.WriteU32Map(w, 1, totals, skipZero: false);
        return Ok(kind, totals.Count == 0 ? "no relation weapons" : $"relations {string.Join(" ", totals.Select(kv => $"{kv.Key}={kv.Value}"))}", w.ToArray());
    }

    /// <summary>ReceiveWeaponRelationRewardsRequest{1 weaponId, 2 relationLevel} -> isSuccess + the level's config rewards
    /// when the stored value reaches its threshold and the level was not received (the client applies the list and records
    /// the level); else isSuccess=false.</summary>
    private static CommonReply RelationRewards(CommonCtx ctx, string kind, uint weaponId, uint level)
    {
        if (!ctx.Config.SystemWeapons.TryGetValue(weaponId, out var row)) return Refuse(kind, $"weapon {weaponId} has no relations");
        var lv = row.Relations.FirstOrDefault(r => r.Level == level);
        if (lv == null) return Refuse(kind, $"weapon {weaponId} has no relation level {level}");
        AppliedRewards? res = null;
        ctx.Mutate(a =>
        {
            if (!a.Online.Weapons.Relations.TryGetValue(weaponId, out var rel) || rel.Value < lv.RelationValues || rel.Received.Contains(level)) return false;
            rel.Received.Add(level);
            res = RewardEngine.Apply(a, lv.Rewards, RewardSource.ClientApplies, ctx.Now, ctx.Config);
            return true;
        });
        if (res == null) return Refuse(kind, $"weapon {weaponId} level {level} not reached or already received");
        var w = CommonCodec.Ok();
        CommonCodec.WriteRewards(w, 2, res.Granted);
        return new CommonReply(CommonCodec.ResponseFor(kind), w.ToArray(), $"weapon {weaponId} relation level {level} rewards")
        {
            Before = [.. res.Before], After = [.. res.After],
        };
    }

    // ---- promotion ---------------------------------------------------------------------------------------------

    /// <summary>BuyPromotionWeaponRequest{1 weaponId, 2 level, 3 extraCut} -> code=1: owned, level = max(minLv, level), the
    /// try card (when its level &lt;= level) and the cut card are removed, as the client's handler does. Owned (3) when the
    /// weapon is already owned.</summary>
    private static CommonReply BuyPromotion(CommonCtx ctx, string kind, uint weaponId, int level)
    {
        bool owned = false;
        uint stored = 0;
        ctx.Mutate(a =>
        {
            if (a.SystemWeapons.Contains(weaponId)) { owned = true; return false; }
            a.SystemWeapons.Add(weaponId);
            stored = Math.Max(WeaponTables.Info(ctx.Config, weaponId).level, level > 0 ? (uint)level : 0);
            if (stored > a.WeaponLevels.GetValueOrDefault(weaponId)) a.WeaponLevels[weaponId] = stored;
            var p = a.Online.Props;
            if (p.TryCards.TryGetValue(weaponId, out var card) && card.Level <= stored) p.TryCards.Remove(weaponId);
            p.CutCards.Remove(weaponId);
            return true;
        });
        if (owned) return Code(kind, 3, $"weapon {weaponId} already owned");
        return Ok(kind, $"weapon {weaponId} bought at level {stored}");
    }

    // ---- monster retrofit ----------------------------------------------------------------------------------------

    /// <summary>ModifyMonsterRetrofitRequest{1 monsterId, 2 retrofitPoints (the whole new map), 3 factorCost} -> code=1:
    /// the points replace the stored map, factors -= cost. PropsNotEnough (3) when the factors are short.</summary>
    private static CommonReply ModifyRetrofit(CommonCtx ctx, string kind, uint monsterId, Dictionary<uint, uint>? points, uint cost)
    {
        if (points == null) return Refuse(kind, "malformed points map");
        bool shortFactors = false;
        ctx.Mutate(a =>
        {
            var p = a.Online.Props;
            if (p.MonsterFactors < cost) { shortFactors = true; return false; }
            p.MonsterFactors -= cost;
            var m = a.Online.Weapons.Monsters;
            if (!m.TryGetValue(monsterId, out var info)) m[monsterId] = info = new MonsterInfo();
            info.RetrofitPoints = new Dictionary<uint, uint>(points);
            return true;
        });
        if (shortFactors) return Code(kind, 3, $"monster factors short of {cost}");
        return Ok(kind, $"monster {monsterId} retrofit ({points.Count} point(s), -{cost} factors)");
    }

    /// <summary>ResetMonsterRetrofitRequest{1 monsterId, 2 costGems, 3 factorReturn} -> code=1: points cleared, factors +=
    /// factorReturn (gems pinned offline).</summary>
    private static CommonReply ResetRetrofit(CommonCtx ctx, string kind, uint monsterId, uint factorReturn)
    {
        ctx.Mutate(a =>
        {
            if (a.Online.Weapons.Monsters.TryGetValue(monsterId, out var info)) info.RetrofitPoints.Clear();
            var p = a.Online.Props;
            p.MonsterFactors = (uint)Math.Min((ulong)p.MonsterFactors + factorReturn, uint.MaxValue);
            return true;
        });
        return Ok(kind, $"monster {monsterId} retrofit reset (+{factorReturn} factors)");
    }

    /// <summary>BuyMonsterFactorRequest{1 costGems, 2 monsterFactor} -> code=1, factors += amount (gems pinned offline).</summary>
    private static CommonReply BuyFactor(CommonCtx ctx, string kind, uint amount)
    {
        ctx.Mutate(a =>
        {
            var p = a.Online.Props;
            p.MonsterFactors = (uint)Math.Min((ulong)p.MonsterFactors + amount, uint.MaxValue);
            return true;
        });
        return Ok(kind, $"+{amount} monster factors");
    }
}
