using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Rewards;

namespace Cnr.Services.Online.Benefit;

/// <summary>
/// Reply helpers shared by the benefit and event handlers: success replies that carry the reward engine's pushes, the
/// two refusal shapes, the client's PriorityReward resolution and nums doubling for the "watch an ad" variants.
/// </summary>
public static class Grants
{
    /// <summary>A success reply: <paramref name="w"/> already holds field 1 = Success and the kind's other fields;
    /// the engine's Before / After pushes are attached (never alias 1 for a reply-applied list).</summary>
    public static CommonReply Reply(string kind, ProtoWriter w, AppliedRewards? res, string log)
    {
        var r = new CommonReply(CommonCodec.ResponseFor(kind), w.ToArray(), log);
        if (res != null)
        {
            r.Before.AddRange(res.Before);
            r.After.AddRange(res.After);
        }
        return r;
    }

    /// <summary>The usual "isSuccess, rewards (field 2)" success reply.</summary>
    public static CommonReply Rewards(string kind, AppliedRewards res, string log, int rewardsField = 2)
    {
        var w = CommonCodec.Ok();
        CommonCodec.WriteRewards(w, rewardsField, res.Granted);
        return Reply(kind, w, res, $"{log} rewards [{string.Join(" ", res.Granted)}]");
    }

    /// <summary>ErrorCode=1 + the response with an empty value (isSuccess=false / code=0): the callback closes its
    /// spinner and changes nothing.</summary>
    public static CommonReply Refuse(string kind, string why) => new(CommonCodec.ResponseFor(kind), [], $"refused ({why})");

    /// <summary>ErrorCode=1 + the response with field 1 = <paramref name="code"/> (a failure enum value).</summary>
    public static CommonReply RefuseCode(string kind, int code, string why)
        => new(CommonCodec.ResponseFor(kind), CommonCodec.Code(code).ToArray(), $"refused code={code} ({why})");

    /// <summary>Apply <paramref name="rewards"/> as a reply-applied list (the client's global handler adds them).</summary>
    public static AppliedRewards Apply(CommonCtx ctx, LocalAccount a, IReadOnlyList<Reward> rewards)
        => RewardEngine.Apply(a, rewards, RewardSource.ClientApplies, ctx.Now, ctx.Config);

    /// <summary>The client's GetRewardListFromPriorityRewardList: per group, the first reward the account does not own
    /// yet (the last one when it owns them all). Copies.</summary>
    public static List<Reward> Resolve(LocalAccount a, IReadOnlyList<IReadOnlyList<Reward>> groups)
    {
        var list = new List<Reward>();
        foreach (var g in groups)
        {
            if (g.Count == 0) continue;
            var pick = g.FirstOrDefault(r => !IsOwned(a, r)) ?? g[^1];
            list.Add(pick.Copy());
        }
        return list;
    }

    /// <summary>True when <paramref name="r"/> is a unique item the account already owns (IsRewardOwned, for the
    /// families the server tracks); counters and currencies are never "owned".</summary>
    public static bool IsOwned(LocalAccount a, Reward r) => r.Type switch
    {
        RewardEngine.Weapon => a.SystemWeapons.Contains(r.ItemId),
        RewardEngine.Skin => a.SystemSkins.Contains(r.ItemId),
        RewardEngine.Armor => a.SystemArmors.Contains(r.ItemId),
        RewardEngine.WeaponSkin => a.SystemWeaponSkins.Contains(r.ItemId),
        RewardEngine.FlyEffect => a.FlyEffects.Contains(r.ItemId),
        RewardEngine.UserIconFrame => a.UserIconFrames.Contains(r.ItemId),
        RewardEngine.ChatBubble => a.ChatBubbles.Contains(r.ItemId),
        RewardEngine.ChatPhiz => a.Online.Cosmetics.ChatPhizs.Contains(r.ItemId),
        RewardEngine.Spray => a.Online.Cosmetics.Sprays.Contains(r.ItemId),
        RewardEngine.CharacterItem => a.CharacterItems.Contains(r.ItemId),
        RewardEngine.MonsterItem => a.MutationMonsterItems.Contains(r.ItemId),
        RewardEngine.MonsterSkin => a.Online.Cosmetics.MonsterSkins.Contains(r.ItemId),
        _ => false,
    };

    /// <summary>Copies with every num multiplied by <paramref name="multiple"/> (saturating; values below 1 count as 1).
    /// Unique items (weapons, skins, armors, weapon skins) keep their num.</summary>
    public static List<Reward> Scaled(IEnumerable<Reward> rewards, int multiple)
        => rewards.Select(r =>
        {
            var c = r.Copy();
            if (multiple > 1 && c.Type is not (RewardEngine.Weapon or RewardEngine.Skin or RewardEngine.Armor or RewardEngine.WeaponSkin))
                c.Num = (uint)Math.Min((ulong)c.Num * (ulong)multiple, uint.MaxValue);
            return c;
        }).ToList();

    /// <summary>Copies with every num doubled (the "double with an ad" buttons; inferred). Unique items keep num 1.</summary>
    public static List<Reward> Doubled(IEnumerable<Reward> rewards) => Scaled(rewards, 2);

    /// <summary>A reward whose num is 0 in a baked table means "not recovered": treat it as 1.</summary>
    public static Reward Normalized(Reward r)
    {
        var c = r.Copy();
        if (c.Num == 0) c.Num = 1;
        return c;
    }

    /// <summary>Reward types that name an item: an entry with itemId 0 of such a type was not recovered and is skipped.</summary>
    public static bool NeedsItemId(uint type) => type is RewardEngine.Weapon or RewardEngine.Skin or RewardEngine.Armor
        or RewardEngine.WeaponSkin or RewardEngine.WeaponTryCard or RewardEngine.WeaponCutCard or RewardEngine.ArmorInlayCard
        or RewardEngine.WeaponInlayCard or RewardEngine.FlyEffect or RewardEngine.Spray or RewardEngine.UserIconFrame
        or RewardEngine.ChatBubble or RewardEngine.ChatPhiz or RewardEngine.CharacterItem or RewardEngine.MonsterItem
        or RewardEngine.MonsterSkin or RewardEngine.HunterItem or RewardEngine.BackgroundFrame or RewardEngine.KillIcon
        or RewardEngine.EntranceEffect or RewardEngine.HonorMedal or RewardEngine.LightEventItem or RewardEngine.HomelandItem;
}
