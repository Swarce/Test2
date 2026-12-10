using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Config;
using Cnr.Services.Online.Equip;
using Cnr.Services.Online.Rewards;

namespace Cnr.Services.Online.Badges;

/// <summary>
/// The mutation-mode badge CommonRequests (online-full.md §3.3, onl_equip 1c): the badge chest (BadgeSlot), compose (grade up),
/// durability recovery and consumption, and the chance-up pick. Badges live in <see cref="BadgeState"/> (AvatarPropsData
/// 19, emitted by the reward-state contributor); the chance-up pick in AvatarData records 14/15. The chest's real odds are
/// server-side and not in the client, so the roll below is INFERRED (documented constants). Expected; to be confirmed on a
/// device.
/// </summary>
public sealed class BadgeHandlers : ICommonHandler
{
    /// <summary>AvatarData record keys the chance-up window reads: 14 = favoured badge, 15 = pick timestamp.</summary>
    public const uint RecordChanceUpBadge = 14, RecordChanceUpTime = 15;
    /// <summary>How long a chance-up pick favours its badge (INFERRED: the countdown constant looks like 3 days).</summary>
    public const ulong ChanceUpSeconds = 3 * 86_400;
    /// <summary>Monster factors one factor-paid roll costs (the client also subtracts them: AddMonsterFactor(-5)).</summary>
    public const uint FactorRollCost = 5;
    /// <summary>PropsType.MonsterFactor, the useProps of a factor-paid roll.</summary>
    public const uint UsePropsMonsterFactor = 55;
    /// <summary>Most rolls one request draws (the client sends 1 or 10).</summary>
    public const uint MaxSlotCount = 10;

    // INFERRED roll: 1 in 4 rolls is debris (2..6 pieces), otherwise a badge whose grade is weighted towards low grades;
    // a chance-up badge wins half of the badge rolls while its pick is fresh.
    private const uint DebrisPercent = 25, DebrisMin = 2, DebrisMax = 6;
    private static int GradeWeight(uint grade) => grade switch { 2 => 60, 3 => 28, 4 => 10, 5 => 2, _ => 5 };

    // Response Code enums: Success 1, Limited 2 / Invalid 2, ResourceNotEnough 3.
    private const int CodeLimited = 2, CodeInvalid = 2, CodeNotEnough = 3;

    public IEnumerable<string> Kinds =>
    [
        "BadgeSlotRequest", "ComposeBadgeRequest", "RecoverBadgeDurabilityRequest", "ConsumeBadgeDurabilityRequest",
        "SetBadgeSlotPriorityRequest",
    ];

    public CommonReply? Handle(CommonCtx ctx, string kind, byte[] body)
    {
        var f = RequestFields.Parse(body);
        if (f == null)
            return kind is "ConsumeBadgeDurabilityRequest" or "SetBadgeSlotPriorityRequest"
                ? new CommonReply(CommonCodec.ResponseFor(kind), [], "malformed body (nothing changed)")
                : new CommonReply(CommonCodec.ResponseFor(kind), [], "refused (malformed body)");
        return kind switch
        {
            "BadgeSlotRequest" => Slot(ctx, kind, f.Bool(1), f.U32(2), f.U32(3)),
            "ComposeBadgeRequest" => Compose(ctx, kind, f.U32(1), f.U32(2)),
            "RecoverBadgeDurabilityRequest" => Recover(ctx, kind, f.U32(1), f.U32(3)),
            "ConsumeBadgeDurabilityRequest" => Consume(ctx, kind, f.U32Map(1)),
            "SetBadgeSlotPriorityRequest" => Priority(ctx, kind, f.U32(1)),
            _ => null,
        };
    }

    private static CommonReply Code(string kind, int code, string why)
        => new(CommonCodec.ResponseFor(kind), CommonCodec.Code(code).ToArray(), $"refused code={code} ({why})");

    /// <summary>BadgeInfo{1 grade, 2 durability, 3 debris}.</summary>
    public static byte[] BadgeInfo(BadgeEntry b)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, b.Grade);
        w.OptVarint(2, b.Durability);
        w.OptVarint(3, b.Debris);
        return w.ToArray();
    }

    /// <summary>The rolls of one chest request (deterministic per account RNG). Empty when the badge table is absent.</summary>
    public static List<Reward> Roll(LocalAccount a, GameConfig cfg, uint count, ulong now)
    {
        var o = a.Online;
        var ids = cfg.Badges.Where(kv => kv.Value.Grades.Count > 0).Select(kv => kv.Key).OrderBy(x => x).ToList();
        var rolls = new List<Reward>();
        if (ids.Count == 0) return rolls;
        uint favoured = a.Records.GetValueOrDefault(RecordChanceUpBadge);
        bool fresh = favoured != 0 && ids.Contains(favoured) && now < a.Records.GetValueOrDefault(RecordChanceUpTime) + ChanceUpSeconds;
        for (uint i = 0; i < count; i++)
        {
            uint id = fresh && AccountRng.Below(o, 2) == 0 ? favoured : ids[(int)AccountRng.Below(o, (uint)ids.Count)];
            if (AccountRng.Below(o, 100) < DebrisPercent)
            {
                rolls.Add(new Reward(RewardEngine.BadgeDebris, AccountRng.Range(o, DebrisMin, DebrisMax), id));
                continue;
            }
            var grades = cfg.Badges[id].Grades.Keys.OrderBy(g => g).ToList();
            int pick = AccountRng.Weighted(o, grades.Select(GradeWeight).ToList());
            rolls.Add(new Reward(RewardEngine.Badge, 1, id, grades[Math.Max(pick, 0)]));
        }
        return rolls;
    }

    /// <summary>BadgeSlotRequest{1 isAds, 2 slotCount, 3 useProps} -> code=1 + RewardList. The client's global handler
    /// applies the list itself (AddRewardsToUserData: ActiveBadge / AddBadgeDebris), so the server mirrors it and pushes
    /// no alias 1; a factor-paid roll also costs 5 factors on both sides. No badge table: Limited (2).</summary>
    private static CommonReply Slot(CommonCtx ctx, string kind, bool isAds, uint slotCount, uint useProps)
    {
        uint count = Math.Clamp(slotCount, 1, MaxSlotCount);
        AppliedRewards? res = null;
        ctx.Mutate(a =>
        {
            var rolls = Roll(a, ctx.Config, count, ctx.UnixNow);
            if (rolls.Count == 0) return false;
            res = RewardEngine.Apply(a, rolls, RewardSource.ClientApplies, ctx.Now, ctx.Config);
            if (!isAds && useProps == UsePropsMonsterFactor)
            {
                var p = a.Online.Props;
                p.MonsterFactors = p.MonsterFactors > FactorRollCost ? p.MonsterFactors - FactorRollCost : 0;
            }
            return true;
        });
        if (res == null) return Code(kind, CodeLimited, "no badge table to roll from");
        var w = CommonCodec.Ok();
        CommonCodec.WriteRewards(w, 2, res.Granted);
        return new CommonReply(CommonCodec.ResponseFor(kind), w.ToArray(), $"{count} roll(s): {string.Join(" ", res.Granted)}")
        {
            Before = [.. res.Before], After = [.. res.After],
        };
    }

    /// <summary>ComposeBadgeRequest{1 badgeId, 2 grade (target)} -> code=1 + BadgeInfo{grade, durability = config,
    /// debris - composeDebris}; ResourceNotEnough (3) when the debris is short, Invalid (2) for an unknown grade.</summary>
    private static CommonReply Compose(CommonCtx ctx, string kind, uint badgeId, uint grade)
    {
        if (!ctx.Config.Badges.TryGetValue(badgeId, out var row) || !row.Grades.TryGetValue(grade, out var g))
            return Code(kind, CodeInvalid, $"badge {badgeId} grade {grade} not in the badge table");
        BadgeEntry? done = null;
        bool shortDebris = false;
        ctx.Mutate(a =>
        {
            var owned = a.Online.Badges.Owned;
            var b = owned.GetValueOrDefault(badgeId) ?? new BadgeEntry();
            if (b.Debris < g.ComposeDebris) { shortDebris = true; return false; }
            b.Debris -= g.ComposeDebris;
            b.Grade = grade;
            b.Durability = g.Durability;
            owned[badgeId] = b;
            done = b;
            return true;
        });
        if (done == null) return Code(kind, shortDebris ? CodeNotEnough : CodeInvalid, shortDebris ? "debris short" : "unknown account");
        var w = CommonCodec.Ok();
        w.LenField(2, BadgeInfo(done));
        return new CommonReply(CommonCodec.ResponseFor(kind), w.ToArray(), $"badge {badgeId} -> grade {grade}");
    }

    /// <summary>RecoverBadgeDurabilityRequest{1 badgeId, 2 costGems, 3 costDebris} -> code=1 + BadgeInfo{durability = the
    /// grade's config maximum, debris - costDebris}; gems are pinned offline (not charged).</summary>
    private static CommonReply Recover(CommonCtx ctx, string kind, uint badgeId, uint costDebris)
    {
        BadgeEntry? done = null;
        string why = "badge not owned";
        ctx.Mutate(a =>
        {
            if (!a.Online.Badges.Owned.TryGetValue(badgeId, out var b) || b.Grade == 0) return false;
            if (b.Debris < costDebris) { why = "debris short"; return false; }
            b.Debris -= costDebris;
            if (ctx.Config.Badges.TryGetValue(badgeId, out var row) && row.Grades.TryGetValue(b.Grade, out var g) && g.Durability > 0)
                b.Durability = g.Durability;
            done = b;
            return true;
        });
        if (done == null) return Code(kind, CodeNotEnough, why);
        var w = CommonCodec.Ok();
        w.LenField(2, BadgeInfo(done));
        return new CommonReply(CommonCodec.ResponseFor(kind), w.ToArray(), $"badge {badgeId} durability {done.Durability}");
    }

    /// <summary>ConsumeBadgeDurabilityRequest{1 map badgeId -&gt; amount}: durability -= amount, floored at 0; the response
    /// has no fields (ErrorCode=1 + empty value), the client applies the request itself.</summary>
    private static CommonReply Consume(CommonCtx ctx, string kind, Dictionary<uint, uint>? consumes)
    {
        if (consumes == null) return new CommonReply(CommonCodec.ResponseFor(kind), [], "malformed map (nothing changed)");
        ctx.Mutate(a =>
        {
            bool changed = false;
            foreach (var (id, n) in consumes)
                if (a.Online.Badges.Owned.TryGetValue(id, out var b) && n > 0)
                {
                    b.Durability = b.Durability > n ? b.Durability - n : 0;
                    changed = true;
                }
            return changed;
        });
        return new CommonReply(CommonCodec.ResponseFor(kind), [], $"durability consumed on {consumes.Count} badge(s)");
    }

    /// <summary>SetBadgeSlotPriorityRequest{1 badgeId} -> {1 timestamp = now}: records[14] = badgeId, records[15] = now.</summary>
    private static CommonReply Priority(CommonCtx ctx, string kind, uint badgeId)
    {
        uint now = (uint)Math.Min(ctx.UnixNow, uint.MaxValue);
        ctx.Mutate(a =>
        {
            a.Records[RecordChanceUpBadge] = badgeId;
            a.Records[RecordChanceUpTime] = now;
            return true;
        });
        var w = new ProtoWriter();
        w.VarintField(1, now);
        return new CommonReply(CommonCodec.ResponseFor(kind), w.ToArray(), $"chance-up badge {badgeId} at {now}");
    }
}
