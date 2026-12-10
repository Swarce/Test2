using Cnr.Services.Kbe;
using Cnr.Services.Online.Benefit;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Equip;
using Cnr.Services.Online.Rewards;

namespace Cnr.Services.Online.Events;

/// <summary>
/// The two event-group kinds reachable without any state push (online-full.md §3.6; both hung the spinner ~31 s before this
/// wave) and two acknowledgements:
/// <list type="bullet">
/// <item>CommonSlots: the home "Treasure" chest, single or ten draws from the basic chest pool.</item>
/// <item>GetCustomSkinEntryReward: sent on opening the UGC custom-skin page while records[21] is 0.</item>
/// <item>MoonLightEventGetGlobalLights (retired page, background call): {value = 0}.</item>
/// <item>CompleteTimeLimitedGame (CN-only result path): isSuccess = true.</item>
/// </list>
/// Rewards are applied by the client's global handlers; the server mirrors them (reward engine, no alias 1) and always
/// writes the rewards field on success. Expected; to be confirmed on a device.
/// </summary>
public sealed class ChestHandlers : ICommonHandler
{
    /// <summary>Free single draws per day (daily key 7; the client pre-checks its own counter; INFERRED cap).</summary>
    public const int FreeChestDailyCap = 1;
    /// <summary>Most draws one CommonSlots request may ask for (the client sends 1 or 10).</summary>
    public const uint MaxDraws = 10;
    /// <summary>AvatarData.records keys: 1 total chest opens, 21 custom-skin entry reward taken.</summary>
    public const uint RecordChestOpens = 1, RecordCustomSkinEntry = 21;
    /// <summary>The custom-skin entry reward (INFERRED: the real one is unknown): grade stones x200.</summary>
    public static readonly Reward CustomSkinEntryReward = new(RewardEngine.WeaponGradeStone, 200);

    private const int CodeTimesLimit = 3;

    public IEnumerable<string> Kinds =>
        ["CommonSlotsRequest", "GetCustomSkinEntryRewardRequest", "MoonLightEventGetGlobalLightsRequest", "CompleteTimeLimitedGameRequest"];

    public CommonReply? Handle(CommonCtx ctx, string kind, byte[] body)
    {
        var f = RequestFields.Parse(body);
        if (f == null) return Grants.Refuse(kind, "malformed body");
        return kind switch
        {
            "CommonSlotsRequest" => CommonSlots(ctx, kind, f.Bool(1), f.U32(2)),
            "GetCustomSkinEntryRewardRequest" => CustomSkinEntry(ctx, kind),
            "MoonLightEventGetGlobalLightsRequest" => new CommonReply(CommonCodec.ResponseFor(kind), [], "global lights 0 (retired event)"),
            "CompleteTimeLimitedGameRequest" => new CommonReply(CommonCodec.ResponseFor(kind), CommonCodec.OkBytes(), "acknowledged"),
            _ => null,
        };
    }

    /// <summary>
    /// CommonSlotsRequest{1 isFree, 2 count} -> {1 errorCode (Success 1, GiftBoxNotEnough 2, TimesLimit 3), 2 rewards,
    /// 3 slotIndex, 4 hasLuckyChance, 5 slotsIndexes}: <c>count</c> draws from <see cref="ChestPool.Basic"/>. Gift boxes
    /// are pinned (nothing to deduct). The global handler adds 1 to records[1] for a paid open and counts daily key 7
    /// for a free one; the server mirrors both. slotIndex / slotsIndexes = the pool positions (the callback reads only
    /// errorCode and rewards); hasLuckyChance stays false (LuckySlots is retired).
    /// </summary>
    private static CommonReply CommonSlots(CommonCtx ctx, string kind, bool isFree, uint count)
    {
        count = Math.Clamp(count, 1, MaxDraws);
        if (isFree) count = 1;
        var pool = ChestPool.Basic(ctx.Config);
        AppliedRewards? res = null;
        List<int> indexes = [];
        bool capped = false;
        ctx.Mutate(a =>
        {
            if (isFree && a.Online.Daily.TakeUpTo(DailyKeys.FreeChest, 1, FreeChestDailyCap, ctx.UnixNow) == 0) { capped = true; return false; }
            var picks = ChestPool.Draw(a, pool, (int)count);
            indexes = picks.Select(p => p.Index).ToList();
            if (!isFree) a.Records[RecordChestOpens] = a.Records.GetValueOrDefault(RecordChestOpens) + 1;
            res = Grants.Apply(ctx, a, picks.Select(p => p.Reward).ToList());
            return true;
        });
        if (capped) return Grants.RefuseCode(kind, CodeTimesLimit, $"free chest already opened today");
        if (res == null) return Grants.Refuse(kind, "no account");
        var w = CommonCodec.Ok();
        CommonCodec.WriteRewards(w, 2, res.Granted);
        if (indexes.Count > 0) CommonCodec.WriteInt32(w, 3, indexes[0]);
        w.PackedUInt32(5, indexes.Select(i => (uint)i).ToList());
        return Grants.Reply(kind, w, res, $"{(isFree ? "free " : "")}chest x{count} rewards [{string.Join(" ", res.Granted)}]");
    }

    /// <summary>GetCustomSkinEntryRewardRequest{} -> {1 isSuccess, 2 rewards}: once per account; records[21] = 1 (the
    /// client sets it too and stops asking; AvatarData 4 carries it at login). A repeat is refused.</summary>
    private static CommonReply CustomSkinEntry(CommonCtx ctx, string kind)
    {
        AppliedRewards? res = null;
        bool already = false;
        ctx.Mutate(a =>
        {
            var b = a.Online.Benefit;
            if (b.CustomSkinEntryRewardTaken || a.Records.GetValueOrDefault(RecordCustomSkinEntry) != 0)
            {
                already = true;
                bool fix = a.Records.GetValueOrDefault(RecordCustomSkinEntry) == 0 || !b.CustomSkinEntryRewardTaken;
                a.Records[RecordCustomSkinEntry] = 1;
                b.CustomSkinEntryRewardTaken = true;
                return fix;
            }
            b.CustomSkinEntryRewardTaken = true;
            a.Records[RecordCustomSkinEntry] = 1;
            res = Grants.Apply(ctx, a, [CustomSkinEntryReward.Copy()]);
            return true;
        });
        if (already) return Grants.Refuse(kind, "custom-skin entry reward already taken");
        if (res == null) return Grants.Refuse(kind, "no account");
        return Grants.Rewards(kind, res, "custom-skin entry");
    }
}
