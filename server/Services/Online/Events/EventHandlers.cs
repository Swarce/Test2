using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Benefit;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Equip;
using Cnr.Services.Online.Rewards;

namespace Cnr.Services.Online.Events;

/// <summary>
/// The live event tabs of this build (design §2.6, onl_events §0.3 with its verifier corrections):
/// <list type="bullet">
/// <item>COCGacha (light event "Halloween26Limited"): LightEventSlot, LightEventReceiveLightedRewards, LightEventExchange,
/// LightEventDailyExchange. State: LoginExtraData 22 LightEventRecord.</item>
/// <item>FestivalGacha / FesSpecialGiftBoxDaily ("Xmas26Limited"): SlotEventVip, BuyEventVipCollection,
/// ReceiveEventGiftRecords, AddEventVipTaskCounter. State: CommonNotify EventVIPNotice.</item>
/// <item>CumulativeRecharge: RechargeEventReceiveRewards. State: ConfigNotify 23 + LoginExtraData 24.</item>
/// <item>DailyBattle (special boss): SpecialBossReceiveDailyRewards. State: LoginExtraData 18; progress = matches finished
/// today (<see cref="SpecialBossMatchHook"/>).</item>
/// </list>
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
        "LightEventSlotRequest", "LightEventReceiveLightedRewardsRequest", "LightEventExchangeRequest", "LightEventDailyExchangeRequest",
        "SlotEventVipRequest", "BuyEventVipCollectionRequest", "ReceiveEventGiftRecordsRequest", "AddEventVipTaskCounterRequest",
        "RechargeEventReceiveRewardsRequest", "SpecialBossReceiveDailyRewardsRequest",
    ];

    public CommonReply? Handle(CommonCtx ctx, string kind, byte[] body)
    {
        var f = RequestFields.Parse(body);
        if (f == null) return Grants.Refuse(kind, "malformed body");
        return kind switch
        {
            "LightEventSlotRequest" => LightSlot(ctx, kind, f.U32(1)),
            "LightEventReceiveLightedRewardsRequest" => LightedRewards(ctx, kind, f.U32(1)),
            "LightEventExchangeRequest" => LightExchange(ctx, kind, f.U32(1)),
            "LightEventDailyExchangeRequest" => LightDailyExchange(ctx, kind),
            "SlotEventVipRequest" => SlotEventVip(ctx, kind, f.U32(1)),
            "BuyEventVipCollectionRequest" => BuyCollection(ctx, kind, (uint)Math.Max(0, f.I32(1))),
            "ReceiveEventGiftRecordsRequest" => GiftRecords(ctx, kind),
            "AddEventVipTaskCounterRequest" => TaskCounter(ctx, kind, f.U32(1), f.U32(2)),
            "RechargeEventReceiveRewardsRequest" => Recharge(ctx, kind, f.U32(1)),
            "SpecialBossReceiveDailyRewardsRequest" => DailyBattle(ctx, kind, f.U32(1)),
            _ => null,
        };
    }

    // ---- COCGacha ----------------------------------------------------------------------------------------------------

    /// <summary>
    /// LightEventSlotRequest{1 count} -> {1 isSuccess, 2 rewards, 3 hasSlotedCount, 4 lightedsByThisOperation,
    /// 5 limitedSlotedCount}. Refused when the pumpkins are short of 50 x count. Each draw lights one lamp (INFERRED);
    /// the pity counter adds count and at 50 grants the pity reward and restarts. The handler stores fields 3 and 5,
    /// adds 4 to lighted and deducts the pumpkins itself; the server mirrors all of it.
    /// </summary>
    private static CommonReply LightSlot(CommonCtx ctx, string kind, uint count)
    {
        count = Math.Clamp(count, 1, 10);
        var pool = ChestPool.CocGachaPool(ctx.Config);
        AppliedRewards? res = null;
        uint has = 0, pity = 0, cost = EventTables.PumpkinsPerDraw * count;
        bool short_ = false;
        ctx.Mutate(a =>
        {
            var l = a.Online.Events.Light;
            if (l.FirstItems < cost) { short_ = true; return false; }
            l.FirstItems -= cost;
            var rewards = ChestPool.Draw(a, pool, (int)count).Select(p => p.Reward).ToList();
            l.LimitedSlotedCount += count;
            if (l.LimitedSlotedCount >= EventTables.LimitedPityTarget)
            {
                l.LimitedSlotedCount -= EventTables.LimitedPityTarget;
                rewards.Add(EventTables.PityReward(pool));
            }
            l.HasSlotedCount += count;
            l.Lighted += count;
            has = l.HasSlotedCount;
            pity = l.LimitedSlotedCount;
            res = Grants.Apply(ctx, a, rewards);
            return true;
        });
        if (short_) return Grants.Refuse(kind, $"pumpkins short of {cost}");
        if (res == null) return Grants.Refuse(kind, "no account");
        var w = CommonCodec.Ok();
        CommonCodec.WriteRewards(w, 2, res.Granted);
        w.OptVarint(3, has);
        w.OptVarint(4, count);
        w.OptVarint(5, pity);
        return Grants.Reply(kind, w, res, $"light event x{count} (sloted {has}, pity {pity}) rewards [{string.Join(" ", res.Granted)}]");
    }

    /// <summary>LightEventReceiveLightedRewardsRequest{1 index} -> {1 isSuccess, 2 rewards}: the stage reward once the
    /// lit lamps reach the stage threshold, once per index (the handler adds the index to lightedRewards).</summary>
    private static CommonReply LightedRewards(CommonCtx ctx, string kind, uint index)
    {
        AppliedRewards? res = null;
        string why = "no account";
        ctx.Mutate(a =>
        {
            var l = a.Online.Events.Light;
            if (l.LightedRewards.Contains(index)) { why = $"stage {index} already received"; return false; }
            uint need = EventTables.LightedThreshold(index);
            if (l.Lighted < need) { why = $"lit {l.Lighted} < {need}"; return false; }
            l.LightedRewards.Add(index);
            res = Grants.Apply(ctx, a, EventTables.LightedReward(index));
            return true;
        });
        return res == null ? Grants.Refuse(kind, why) : Grants.Rewards(kind, res, $"light event stage {index}");
    }

    /// <summary>LightEventExchangeRequest{1 index} -> {1 isSuccess, 2 rewards, 3 items = crystals after the purchase}
    /// (the handler stores items as secondItems and counts exchangeCounters[index]).</summary>
    private static CommonReply LightExchange(CommonCtx ctx, string kind, uint index)
    {
        AppliedRewards? res = null;
        uint left = 0;
        string why = "no account";
        ctx.Mutate(a =>
        {
            var l = a.Online.Events.Light;
            uint bought = l.ExchangeCounters.GetValueOrDefault(index);
            if (bought >= EventTables.ExchangeStock) { why = $"index {index} sold out"; return false; }
            if (l.SecondItems < EventTables.ExchangePrice) { why = $"crystals short of {EventTables.ExchangePrice}"; return false; }
            l.SecondItems -= EventTables.ExchangePrice;
            l.ExchangeCounters[index] = bought + 1;
            res = Grants.Apply(ctx, a, [EventTables.ExchangeReward(index)]);
            left = l.SecondItems;
            return true;
        });
        if (res == null) return Grants.Refuse(kind, why);
        var w = CommonCodec.Ok();
        CommonCodec.WriteRewards(w, 2, res.Granted);
        w.OptVarint(3, left);
        return Grants.Reply(kind, w, res, $"light exchange {index} -> crystals {left}, rewards [{string.Join(" ", res.Granted)}]");
    }

    /// <summary>LightEventDailyExchangeRequest{} -> {1 isSuccess, 2 rewards}: pumpkins x50 for lucky points (gift boxes,
    /// pinned), at most 5 a day (daily key 68, counted by the handler too).</summary>
    private static CommonReply LightDailyExchange(CommonCtx ctx, string kind)
    {
        AppliedRewards? res = null;
        bool capped = false;
        ctx.Mutate(a =>
        {
            if (a.Online.Daily.TakeUpTo(DailyKeys.LightEventLuckyExchange, 1, EventTables.LuckyExchangeDailyCap, ctx.UnixNow) == 0) { capped = true; return false; }
            res = Grants.Apply(ctx, a, [new Reward(RewardEngine.LightEventItem, EventTables.LuckyExchangePumpkins, 1)]);
            return true;
        });
        if (capped) return Grants.Refuse(kind, $"daily cap {EventTables.LuckyExchangeDailyCap}");
        return res == null ? Grants.Refuse(kind, "no account") : Grants.Rewards(kind, res, "lucky-point exchange");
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

    // ---- special boss / DailyBattle ---------------------------------------------------------------------------------

    /// <summary>Move the special-boss daily fields to today (the client clears them on a recordDay change too).</summary>
    public static void RollBoss(SpecialBossState b, ulong now)
    {
        ulong today = Periods.DayStart(now);
        if (b.RecordDay == today) return;
        b.RecordDay = today;
        b.DailyItems = 0;
        b.DailyReceived.Clear();
    }

    /// <summary>SpecialBossReceiveDailyRewardsRequest{1 targetCount} -> {1 isSuccess, 2 rewards}: the tier reward when
    /// today's dailyItems reached the target, once per target per day (the handler marks dailyReceiveds[target]).</summary>
    private static CommonReply DailyBattle(CommonCtx ctx, string kind, uint target)
    {
        AppliedRewards? res = null;
        string why = "no account";
        ctx.Mutate(a =>
        {
            var b = a.Online.Events.SpecialBoss;
            RollBoss(b, ctx.UnixNow);
            if (target == 0) { why = "target 0"; return false; }
            if (b.DailyReceived.Contains(target)) { why = $"target {target} already received today"; return false; }
            if (b.DailyItems < target) { why = $"daily items {b.DailyItems} < {target}"; return false; }
            b.DailyReceived.Add(target);
            res = Grants.Apply(ctx, a, EventTables.DailyBattleReward(target));
            return true;
        });
        return res == null ? Grants.Refuse(kind, why) : Grants.Rewards(kind, res, $"daily battle target {target}");
    }
}

/// <summary>
/// DailyBattle progress: every newly recorded match counts one daily item (special-boss matches cannot be played
/// offline, so any finished match counts; INFERRED). Only while the events are on. No push: the tab reads the state
/// at the next login (LoginExtraData 18).
/// </summary>
public sealed class SpecialBossMatchHook : IMatchHook
{
    public List<KbePush> OnMatchRecorded(MatchCtx ctx, ResultCodec.MatchResult match)
    {
        if (!ctx.Settings.EventsAlwaysOn) return [];
        ctx.Mutate(a =>
        {
            var b = a.Online.Events.SpecialBoss;
            EventHandlers.RollBoss(b, ctx.UnixNow);
            b.DailyItems++;
            return true;
        });
        return [];
    }
}
