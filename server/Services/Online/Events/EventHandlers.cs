using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Benefit;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Equip;
using Cnr.Services.Online.Rewards;

namespace Cnr.Services.Online.Events;

/// <summary>
/// The live event tabs of this build (online-full.md §3.6, onl_events §0.3 with its verifier corrections):
/// <list type="bullet">
/// <item>FestivalGacha / FesSpecialGiftBoxDaily ("Xmas26Limited"): SlotEventVip, BuyEventVipCollection,
/// ReceiveEventGiftRecords, AddEventVipTaskCounter. State: CommonNotify EventVIPNotice.</item>
/// <item>CumulativeRecharge: RechargeEventReceiveRewards. State: ConfigNotify 23 + LoginExtraData 24.</item>
/// </list>
/// The Halloween tabs (COCGacha "Lantern Wishing" light event, DailyBattle "Pumpkin Party" special boss) are removed:
/// their kinds are clean refusals in <see cref="RefusalTable"/>.
/// The global handlers apply the rewards and their own counter writes; the server mirrors both, so the login state
/// matches. Rewards fields are always written on success (23 handlers throw on a null list). Tables marked INFERRED in
/// <see cref="EventTables"/>. Expected; to be confirmed on a device.
/// </summary>
public sealed class EventHandlers : ICommonHandler
{
    // BuyEventVipCollectionResponse.Code
    private const int CollectionPropsNotEnough = 2, CollectionCountLimited = 4;

    public IEnumerable<string> Kinds =>
    [
        "SlotEventVipRequest", "BuyEventVipCollectionRequest", "ReceiveEventGiftRecordsRequest", "AddEventVipTaskCounterRequest",
        "RechargeEventReceiveRewardsRequest",
    ];

    public CommonReply? Handle(CommonCtx ctx, string kind, byte[] body)
    {
        var f = RequestFields.Parse(body);
        if (f == null) return Grants.Refuse(kind, "malformed body");
        return kind switch
        {
            "SlotEventVipRequest" => SlotEventVip(ctx, kind, f.U32(1)),
            "BuyEventVipCollectionRequest" => BuyCollection(ctx, kind, (uint)Math.Max(0, f.I32(1))),
            "ReceiveEventGiftRecordsRequest" => GiftRecords(ctx, kind),
            "AddEventVipTaskCounterRequest" => TaskCounter(ctx, kind, f.U32(1), f.U32(2)),
            "RechargeEventReceiveRewardsRequest" => Recharge(ctx, kind, f.U32(1)),
            _ => null,
        };
    }

    // ---- EventVIP / FestivalGacha ----------------------------------------------------------------------------------------

    /// <summary>
    /// SlotEventVipRequest{1 count} -> {1 isSuccess, 2 rewards, 3 eventSlotCounter}: count draws (the FestivalGacha pool is
    /// not extracted: the basic chest pool stands in). The gacha costs gift boxes (pinned), never the event items
    /// (events verifier corr. 3). The first single draw of a day is the free one (daily key 26, as the handler counts).
    /// </summary>
    private static CommonReply SlotEventVip(CommonCtx ctx, string kind, uint count)
    {
        count = Math.Clamp(count, 1, 10);
        var pool = ChestPool.Basic(ctx.Config);
        AppliedRewards? res = null;
        uint counter = 0;
        ctx.Mutate(a =>
        {
            var o = a.Online;
            if (count == 1 && o.Daily.Get(DailyKeys.FestivalGachaFree, ctx.UnixNow) == 0) o.Daily.Add(DailyKeys.FestivalGachaFree, 1, ctx.UnixNow);
            o.Events.Vip.EventSlotCounter += count;
            counter = o.Events.Vip.EventSlotCounter;
            res = Grants.Apply(ctx, a, ChestPool.Draw(a, pool, (int)count).Select(p => p.Reward).ToList());
            return true;
        });
        if (res == null) return Grants.Refuse(kind, "no account");
        var w = CommonCodec.Ok();
        CommonCodec.WriteRewards(w, 2, res.Granted);
        w.OptVarint(3, counter);
        return Grants.Reply(kind, w, res, $"festival gacha x{count} (counter {counter}) rewards [{string.Join(" ", res.Granted)}]");
    }

    /// <summary>BuyEventVipCollectionRequest{1 index, 2 useKills, 3 name} -> {1 code (Success 1, PropsNotEnough 2,
    /// AlreadyOwned 3, CountLimited 4), 2 rewards, 3 itemCount = event items after the price}; the handler stores
    /// itemCount and adds 1 to limitedCollections[index].</summary>
    private static CommonReply BuyCollection(CommonCtx ctx, string kind, uint index)
    {
        AppliedRewards? res = null;
        uint left = 0;
        int code = 0;
        ctx.Mutate(a =>
        {
            var v = a.Online.Events.Vip;
            uint bought = v.LimitedCollections.GetValueOrDefault(index);
            if (bought >= EventTables.CollectionLimit) { code = CollectionCountLimited; return false; }
            if (v.ItemCount < EventTables.CollectionPrice) { code = CollectionPropsNotEnough; return false; }
            v.ItemCount -= EventTables.CollectionPrice;
            v.LimitedCollections[index] = bought + 1;
            res = Grants.Apply(ctx, a, [EventTables.CollectionReward(index)]);
            left = v.ItemCount;
            code = 1;
            return true;
        });
        if (code is CollectionCountLimited or CollectionPropsNotEnough) return Grants.RefuseCode(kind, code, $"collection {index}");
        if (res == null) return Grants.Refuse(kind, "no account");
        var w = CommonCodec.Ok();
        CommonCodec.WriteRewards(w, 2, res.Granted);
        w.OptVarint(3, left);
        return Grants.Reply(kind, w, res, $"festival exchange {index} -> items {left}, rewards [{string.Join(" ", res.Granted)}]");
    }

    /// <summary>ReceiveEventGiftRecordsRequest{} -> {1 isSuccess, 2 rewards, 3 luckyTriggered}: the daily Xmas gift box,
    /// once per UTC day (the handler sets dailyRecord.hasReceivedGift and adds 1 to receivedGiftCount); 1 in 10 adds the
    /// lucky bonus.</summary>
    private static CommonReply GiftRecords(CommonCtx ctx, string kind)
    {
        AppliedRewards? res = null;
        bool lucky = false, already = false;
        ctx.Mutate(a =>
        {
            var v = a.Online.Events.Vip;
            ulong today = Periods.DayStart(ctx.UnixNow);
            if (v.DailyRecordDay != today) { v.DailyRecordDay = today; v.DailyGiftReceived = false; }
            if (v.DailyGiftReceived) { already = true; return true; }
            v.DailyGiftReceived = true;
            v.ReceivedGiftCount++;
            var rewards = EventTables.DailyGiftBox();
            lucky = AccountRng.Below(a.Online, EventTables.LuckyOneIn) == 0;
            if (lucky) rewards.Add(EventTables.LuckyBonus());
            res = Grants.Apply(ctx, a, rewards);
            return true;
        });
        if (already) return Grants.Refuse(kind, "today's gift box already opened");
        if (res == null) return Grants.Refuse(kind, "no account");
        var w = CommonCodec.Ok();
        CommonCodec.WriteRewards(w, 2, res.Granted);
        w.OptBool(3, lucky);
        return Grants.Reply(kind, w, res, $"daily gift box{(lucky ? " (lucky)" : "")} rewards [{string.Join(" ", res.Granted)}]");
    }

    /// <summary>AddEventVipTaskCounterRequest{1 taskType, 2 addCount} -> {1 isSuccess, 2 count = stored + addCount}
    /// (background call from result screens; the handler stores count).</summary>
    private static CommonReply TaskCounter(CommonCtx ctx, string kind, uint taskType, uint add)
    {
        uint count = 0;
        ctx.Mutate(a =>
        {
            var t = a.Online.Events.Vip.Tasks;
            ulong n = (ulong)t.GetValueOrDefault(taskType) + Math.Min(add, 1000u);
            count = (uint)Math.Min(n, uint.MaxValue);
            t[taskType] = count;
            return true;
        });
        var w = CommonCodec.Ok();
        w.OptVarint(2, count);
        return Grants.Reply(kind, w, null, $"event task {taskType} -> {count}");
    }

    // ---- cumulative recharge ----------------------------------------------------------------------------------------

    /// <summary>RechargeEventReceiveRewardsRequest{1 target} -> {1 isSuccess, 2 rewards}: the tier's rewards once the
    /// recharge counter (coupons spent) reaches the target, once per tier (the handler marks received[target]).</summary>
    private static CommonReply Recharge(CommonCtx ctx, string kind, uint target)
    {
        var tier = EventTables.RechargeTiers.FirstOrDefault(t => t.Target == target);
        if (tier.Rewards == null) return Grants.Refuse(kind, $"no tier {target}");
        AppliedRewards? res = null;
        string why = "no account";
        ctx.Mutate(a =>
        {
            var e = a.Online.Events;
            if (e.RechargeReceived.Contains(target)) { why = $"tier {target} already received"; return false; }
            if (e.RechargeCounter < target) { why = $"counter {e.RechargeCounter} < {target}"; return false; }
            e.RechargeReceived.Add(target);
            res = Grants.Apply(ctx, a, tier.Rewards.Select(r => r.Copy()).ToList());
            return true;
        });
        return res == null ? Grants.Refuse(kind, why) : Grants.Rewards(kind, res, $"recharge tier {target}");
    }
}
