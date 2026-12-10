using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Benefit;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Equip;
using Cnr.Services.Online.Events;
using Cnr.Services.Online.Notify;
using Cnr.Services.Online.Rewards;

namespace Cnr.Services.Online.BattlePass;

/// <summary>
/// The battle-pass and progression CommonRequests of online-full.md §3.4 (kbe.client): the task collection (TryRefresh, claim,
/// the one-minute timer, the after-ad finish / reroll), post-match battle-pass exp (moved here from KbeListener),
/// BanBattleSeasonWeapon (echo + stored vote), CompetitionExtraReward, the game battle counter, level speed-up, the
/// growth fund and the handbook (refused unless <see cref="OnlineSettings.Handbook"/>). Every kind answers: a refusal
/// (empty value = isSuccess=false) when nothing can be granted. Battle-pass exp goes through the reward engine, whose
/// alias 79 props(41) push makes the client re-read GetCurrentSeason. Field numbers from the client's message classes.
/// Expected; to be confirmed on a device.
/// </summary>
public sealed class BattlePassHandlers : ICommonHandler
{
    public const string TryRefresh = "TryRefreshBattlePassTasksRequest", ReceiveTask = "ReceiveBattlePassTaskRewardsRequest",
        RefreshTask = "RefreshBattlePassTaskRequest", Timer = "BattlePassTaskForTimerRequest",
        ExtraRewards = "TryReceiveBattlePassExtraRewardsRequest", BanWeapon = "BanBattleSeasonWeaponRequest",
        CompetitionExtra = "CompetitionExtraRewardRequest", CounterRewards = "ReceiveGameBattleCounterRewardsRequest",
        LevelSpeedUp = "LevelSpeedUpReceiveRewardsRequest", GrowthFund = "GetGrowthFundRewardsRequest",
        HandbookPurchase = "HandbookPurchaseRequest", HandbookRewards = "HandbookReceiveRewardsRequest",
        HandbookTask = "HandbookReceiveTaskRequest";

    /// <summary>Daily cap of the post-match battle-pass exp (CheckBattlePassEXPCanRecieveToday "({0}/50)", key 62).</summary>
    public const int PostMatchExpCap = 50;

    // CompetitionExtraRewardResponse.Code: Success 1, Invalid 2.
    private const int ExtraInvalid = 2;

    public IEnumerable<string> Kinds =>
    [
        TryRefresh, ReceiveTask, RefreshTask, Timer, ExtraRewards, BanWeapon, CompetitionExtra, CounterRewards, LevelSpeedUp,
        GrowthFund, HandbookPurchase, HandbookRewards, HandbookTask,
    ];

    public CommonReply? Handle(CommonCtx ctx, string kind, byte[] body)
    {
        var req = RequestFields.Parse(body);
        if (req == null) return kind == Timer ? Empty(kind, "malformed request") : Grants.Refuse(kind, "malformed request");
        return kind switch
        {
            TryRefresh => TryRefreshTasks(ctx),
            ReceiveTask => ReceiveTaskRewards(ctx, req.U32(1), req.U32(2), req.U32(3)),
            RefreshTask => RefreshOneTask(ctx, req.U32(1), req.U32(2)),
            Timer => TimerTick(ctx),
            ExtraRewards => PostMatchExp(ctx, req.U32(1)),
            BanWeapon => Ban(ctx, req.U32s(1)),
            CompetitionExtra => CompetitionExtraReward(ctx, req.U32(1)),
            CounterRewards => CounterReward(ctx, req.U32(1), req.U32(2)),
            LevelSpeedUp => LevelSpeedUpRewards(ctx, req.U32(1), req.U32(2)),
            GrowthFund => GrowthFundRewards(ctx, req.U32(1)),
            HandbookPurchase => Purchase(ctx, req.U32(1), req.I32(2)),
            HandbookRewards => HandbookLevel(ctx, req.Bool(1), req.U32(2)),
            HandbookTask => HandbookTaskExp(ctx, req.Bool(1), req.U32(2), req.U32(3)),
            _ => null,
        };
    }

    // ---- task collection --------------------------------------------------------------------------------------------

    /// <summary>TryRefreshBattlePassTasksRequest{} -> {1 tasks = the current collection} (never absent: the handler
    /// stores res.tasks without a null check).</summary>
    private static CommonReply TryRefreshTasks(CommonCtx ctx)
    {
        byte[] coll = [];
        int daily = 0, weeks = 0;
        ctx.Mutate(a =>
        {
            bool changed = BattlePassTasks.Ensure(a.Online, ctx.Config, ctx.UnixNow);
            coll = BattlePassTasks.Collection(a.Online.BattlePass);
            daily = a.Online.BattlePass.Collection.Daily.Count;
            weeks = a.Online.BattlePass.Collection.Weekly.Count;
            return changed;
        });
        var w = new ProtoWriter();
        w.LenField(1, coll);
        return new CommonReply(CommonCodec.ResponseFor(TryRefresh), w.ToArray(), $"collection ({daily} daily, {weeks} week(s))");
    }

    /// <summary>ReceiveBattlePassTaskRewardsRequest{1 index (0 daily, n week n), 2 taskId, 3 grade} -> {1 isSuccess,
    /// 2 rewards = BattlePassExp(41) x E}; refused when the task is missing, unfinished or already claimed.</summary>
    private static CommonReply ReceiveTaskRewards(CommonCtx ctx, uint index, uint taskId, uint grade)
    {
        AppliedRewards? res = null;
        string why = "no account";
        var notify = new ServerNotifyBuilder();
        ctx.Mutate(a =>
        {
            var o = a.Online;
            BattlePassTasks.Ensure(o, ctx.Config, ctx.UnixNow);
            var c = o.BattlePass.Collection;
            bool isFixed = ctx.Config.BattlePassTasks.TryGetValue(taskId, out var row) ? row.TaskType == BattlePassTasks.TypeFixed
                                                                                        : c.Fixed.Any(t => t.TaskId == taskId);
            var task = isFixed ? c.Fixed.FirstOrDefault(t => t.TaskId == taskId && t.Grade == grade)
                               : BattlePassTasks.TasksOf(c, index)?.FirstOrDefault(t => t.TaskId == taskId);
            if (task == null) { why = $"task {taskId} not in list {index}"; return true; }
            if (task.Received) { why = $"task {taskId} already claimed"; return true; }
            if (!task.Complete) { why = $"task {taskId} at {task.CurrentCount}/{task.TargetCount}"; return true; }
            task.Received = true;
            uint before = o.BattlePass.Exp;
            uint exp = BattlePassTasks.ExpFor(index == 0, isFixed, task.Grade);
            res = Grants.Apply(ctx, a, [new Reward(RewardEngine.BattlePassExp, exp)]);
            Progression.BpExpGained(o, before, ctx.UnixNow, ctx.Settings, notify);
            return true;
        });
        if (res == null) return Grants.Refuse(ReceiveTask, why);
        var reply = Grants.Rewards(ReceiveTask, res, $"task {taskId} (list {index}, grade {grade})");
        reply.After.AddRange(notify.Pushes());
        return reply;
    }

    /// <summary>RefreshBattlePassTaskRequest{1 index, 2 taskId} (after an ad, reached through the coupon skip) -> {1
    /// isSuccess, 2 task, 3 weeklyTaskRefreshDay, 4 weeklyTaskRefreshCount}: index 0 finishes the daily task, index n
    /// rerolls week n's task to an unused one of the same type.</summary>
    private static CommonReply RefreshOneTask(CommonCtx ctx, uint index, uint taskId)
    {
        BattlePassTaskState? result = null;
        ulong day = 0; uint count = 0;
        string why = "no account";
        ctx.Mutate(a =>
        {
            var o = a.Online;
            BattlePassTasks.Ensure(o, ctx.Config, ctx.UnixNow);
            var c = o.BattlePass.Collection;
            var tasks = BattlePassTasks.TasksOf(c, index);
            var task = tasks?.FirstOrDefault(t => t.TaskId == taskId);
            if (tasks == null || task == null) { why = $"task {taskId} not in list {index}"; return true; }
            if (task.Received) { why = $"task {taskId} already claimed"; return true; }
            if (index == 0)
            {
                task.CurrentCount = task.TargetCount;
                result = task;
            }
            else
            {
                var fresh = BattlePassTasks.Reroll(o, ctx.Config, tasks, taskId, ctx.UnixNow);
                if (fresh == null) { why = "no other task to roll"; return true; }
                tasks.Remove(task);
                tasks.Add(fresh);
                ulong today = Periods.DayStart(ctx.UnixNow);
                if (c.WeeklyRefreshDay != today) { c.WeeklyRefreshDay = today; c.WeeklyRefreshCount = 0; }
                c.WeeklyRefreshCount++;
                result = fresh;
            }
            day = c.WeeklyRefreshDay;
            count = c.WeeklyRefreshCount;
            return true;
        });
        if (result == null) return Grants.Refuse(RefreshTask, why);
        var w = CommonCodec.Ok();
        w.LenField(2, BattlePassTasks.Task(result));
        w.OptVarint(3, (uint)Math.Min(day, uint.MaxValue));
        w.OptVarint(4, count);
        return new CommonReply(CommonCodec.ResponseFor(RefreshTask), w.ToArray(),
            index == 0 ? $"daily task {taskId} finished" : $"week {index} task {taskId} -> {result.TaskId}");
    }

    /// <summary>BattlePassTaskForTimerRequest{} (every 60 s while a timer task is open) -> the empty response, and After it
    /// one BattlePassTaskValueChanged per task moved: today's task 26 and the current week's task 72, +1 each (absolute
    /// counts; a finished task stops counting, so the client's timer stops).</summary>
    private static CommonReply TimerTick(CommonCtx ctx)
    {
        var notify = new ServerNotifyBuilder();
        var moved = new List<string>();
        ctx.Mutate(a =>
        {
            var o = a.Online;
            bool changed = BattlePassTasks.Ensure(o, ctx.Config, ctx.UnixNow);
            var c = o.BattlePass.Collection;
            uint week = BattlePassTasks.WeekIndex(BattlePassTasks.WindowStart(o, ctx.UnixNow), ctx.UnixNow);
            foreach (var (index, id) in new[] { (0u, BattlePassTasks.DailyOnlineMinutes), (week, BattlePassTasks.WeeklyOnlineMinutes) })
            {
                var t = BattlePassTasks.TasksOf(c, index)?.FirstOrDefault(x => x.TaskId == id);
                if (t == null || t.Complete) continue;
                t.CurrentCount++;
                BattlePassTasks.ValueChanged(notify, index, t);
                moved.Add($"{id}={t.CurrentCount}/{t.TargetCount}");
                changed = true;
            }
            return changed;
        });
        var reply = new CommonReply(CommonCodec.ResponseFor(Timer), [], moved.Count == 0 ? "no timer task open" : $"online minutes {string.Join(", ", moved)}");
        reply.After.AddRange(notify.Pushes());
        return reply;
    }

    private static CommonReply Empty(string kind, string why) => new(CommonCodec.ResponseFor(kind), [], why);

    // ---- post-match exp, season vote, extra match reward ---------------------------------------------------------------

    /// <summary>TryReceiveBattlePassExtraRewardsRequest{1 addExp} -> {1 isSuccess, 2 rewards = BattlePassExp(41) x n} with
    /// n = min(addExp, 50 - today's key 62); n = 0 refuses (the client hands 0 to its callback, as before).</summary>
    private static CommonReply PostMatchExp(CommonCtx ctx, uint addExp)
    {
        AppliedRewards? res = null;
        int n = 0;
        var notify = new ServerNotifyBuilder();
        ctx.Mutate(a =>
        {
            var o = a.Online;
            n = o.Daily.TakeUpTo(DailyKeys.BattlePassPostMatchExp, (int)Math.Min(addExp, int.MaxValue), PostMatchExpCap, ctx.UnixNow);
            if (n <= 0) return false;
            uint before = o.BattlePass.Exp;
            res = Grants.Apply(ctx, a, [new Reward(RewardEngine.BattlePassExp, (uint)n)]);
            Progression.BpExpGained(o, before, ctx.UnixNow, ctx.Settings, notify);
            return true;
        });
        if (res == null) return Grants.Refuse(ExtraRewards, addExp == 0 ? "no exp asked" : "daily cap of 50 reached");
        var reply = Grants.Rewards(ExtraRewards, res, $"post-match exp {n} of {addExp}");
        reply.After.AddRange(notify.Pushes());
        return reply;
    }

    /// <summary>BanBattleSeasonWeaponRequest{1 weaponIds} -> isSuccess=true; the vote is stored (no ranked season offline,
    /// so it changes nothing else).</summary>
    private static CommonReply Ban(CommonCtx ctx, List<uint> weapons)
    {
        var ids = weapons.Distinct().Take(16).ToList();
        ctx.Mutate(a =>
        {
            a.Online.BattlePass.BannedWeaponVotes = ids;
            a.Online.BattlePass.BannedWeekTime = Periods.WeekStart(ctx.UnixNow);
            return true;
        });
        return new CommonReply(CommonCodec.ResponseFor(BanWeapon), CommonCodec.OkBytes(), $"vote stored [{string.Join(" ", ids)}]");
    }

    /// <summary>CompetitionExtraRewardRequest{1 rewardType (Double 0, Const 1), 2 mode} (after an ad) -> {1 code=1, 2
    /// rewards = Coin x the last match's coins}, once per match and type; Invalid (2) without a recorded match.</summary>
    private static CommonReply CompetitionExtraReward(CommonCtx ctx, uint rewardType)
    {
        AppliedRewards? res = null;
        string why = "no recorded match";
        ctx.Mutate(a =>
        {
            var last = a.MatchHistory.OrderByDescending(m => m.RecordedAt).ThenByDescending(m => m.Id).FirstOrDefault();
            if (last == null) return false;
            var bp = a.Online.BattlePass;
            uint bit = 1u << (int)Math.Min(rewardType, 31);
            if (bp.ExtraRewardMatchId != last.Id) { bp.ExtraRewardMatchId = last.Id; bp.ExtraRewardTypes = 0; }
            if ((bp.ExtraRewardTypes & bit) != 0) { why = "already taken for this match"; return true; }
            bp.ExtraRewardTypes |= bit;
            uint coins = ResultCodec.Coins(new ResultCodec.MatchResult(last.IsWin, last.Kills, last.Assists));
            res = Grants.Apply(ctx, a, [new Reward(RewardEngine.Coin, coins)]);
            return true;
        });
        if (res == null) return Grants.RefuseCode(CompetitionExtra, ExtraInvalid, why);
        return Grants.Rewards(CompetitionExtra, res, $"extra type {rewardType}");
    }

    // ---- game battle counter, level speed-up, growth fund ------------------------------------------------------------

    /// <summary>ReceiveGameBattleCounterRewardsRequest{1 gameMode, 2 counter} -> {1 isSuccess, 2 rewards = the tier's
    /// reward} when the mode's count reached the tier and it was not claimed.</summary>
    private static CommonReply CounterReward(CommonCtx ctx, uint mode, uint counter)
    {
        if (!Progression.CounterTiers.TryGetValue(counter, out var tier)) return Grants.Refuse(CounterRewards, $"no tier {counter}");
        AppliedRewards? res = null;
        string why = "no account";
        ctx.Mutate(a =>
        {
            var bp = a.Online.BattlePass;
            uint have = bp.CounterValues.GetValueOrDefault(mode);
            if (have < counter) { why = $"mode {mode} at {have}/{counter}"; return false; }
            if (!bp.CounterReceived.TryGetValue(mode, out var got)) bp.CounterReceived[mode] = got = [];
            if (got.Contains(counter)) { why = $"tier {counter} already claimed"; return false; }
            got.Add(counter);
            res = Grants.Apply(ctx, a, [tier.Copy()]);
            return true;
        });
        return res == null ? Grants.Refuse(CounterRewards, why) : Grants.Rewards(CounterRewards, res, $"mode {mode} tier {counter}");
    }

    /// <summary>LevelSpeedUpReceiveRewardsRequest{1 key, 2 count} -> {1 isSuccess, 2 rewards = Exp x (exp per claim x
    /// count)} when that many claims are open.</summary>
    private static CommonReply LevelSpeedUpRewards(CommonCtx ctx, uint key, uint count)
    {
        if (!Progression.Elite.TryGetValue(key, out var e) || count == 0) return Grants.Refuse(LevelSpeedUp, $"key {key} count {count}");
        AppliedRewards? res = null;
        uint open = 0;
        ctx.Mutate(a =>
        {
            var bp = a.Online.BattlePass;
            open = Progression.EliteClaimable(bp, key);
            if (open < count) return false;
            bp.LevelSpeedUp[key].Received += count;
            res = Grants.Apply(ctx, a, [new Reward(RewardEngine.Exp, e.Exp * count)]);
            return true;
        });
        return res == null ? Grants.Refuse(LevelSpeedUp, $"key {key}: {open} claim(s) open, {count} asked")
                           : Grants.Rewards(LevelSpeedUp, res, $"key {key} x{count}");
    }

    /// <summary>GetGrowthFundRewardsRequest{1 level} -> {1 isSuccess, 2 rewards = Gem x 100} once per level, for an
    /// account that owns the fund (<see cref="Progression.OwnsGrowthFund"/>).</summary>
    private static CommonReply GrowthFundRewards(CommonCtx ctx, uint level)
    {
        if (level == 0 || level > Progression.GrowthFundMaxLevel) return Grants.Refuse(GrowthFund, $"level {level}");
        AppliedRewards? res = null;
        string why = "no account";
        ctx.Mutate(a =>
        {
            if (!Progression.OwnsGrowthFund(a, ctx.Settings)) { why = "growth fund not owned"; return false; }
            var g = a.Online.BattlePass.GrowthFund;
            if (g.ContainsKey(level)) { why = $"level {level} already claimed"; return false; }
            g[level] = Progression.GrowthFundGems;
            res = Grants.Apply(ctx, a, [new Reward(RewardEngine.Gem, Progression.GrowthFundGems)]);
            return true;
        });
        return res == null ? Grants.Refuse(GrowthFund, why) : Grants.Rewards(GrowthFund, res, $"level {level}");
    }

    // ---- handbook (OnlineSettings.Handbook) ------------------------------------------------------------------------

    /// <summary>HandbookPurchaseRequest{1 kind (Unlock 1, Upgrade 2), 2 costCoupons} -> {1 isSuccess, 2 coupons (new
    /// balance), 3 exps (new total)}: unlock costs 300 coupons, an upgrade adds 10 exp per 10 coupons. Every coupon
    /// spent fills the cumulative recharge counter (as the other coupon spenders).</summary>
    private static CommonReply Purchase(CommonCtx ctx, uint kind, int costCoupons)
    {
        if (!ctx.Settings.Handbook) return Grants.Refuse(HandbookPurchase, "handbook off");
        int coupons = 0; uint exps = 0, recharge = 0;
        string why = "";
        bool ok = false;
        ctx.Mutate(a =>
        {
            var h = a.Online.BattlePass.Handbook;
            var p = a.Online.Props;
            int cost;
            if (kind == 1)
            {
                if (h.ExtrasUnlocked) { why = "extras already unlocked"; return false; }
                cost = Progression.HandbookUnlockCoupons;
            }
            else if (kind == 2)
            {
                int units = Math.Max(0, costCoupons) / Progression.HandbookCouponsPerUnit;
                if (units == 0) { why = $"cost {costCoupons} buys nothing"; return false; }
                cost = units * Progression.HandbookCouponsPerUnit;
            }
            else { why = $"kind {kind}"; return false; }
            if (p.Coupons < cost) { why = $"coupons {p.Coupons} < {cost}"; return false; }
            p.Coupons -= cost;
            if (kind == 1) h.ExtrasUnlocked = true;
            else h.Exp += (uint)(cost / Progression.HandbookCouponsPerUnit * Progression.HandbookExpUnit);
            recharge = CouponHandlers.AddRecharge(a.Online.Events, (uint)cost);
            coupons = p.Coupons;
            exps = h.Exp;
            ok = true;
            return true;
        });
        if (!ok) return Grants.Refuse(HandbookPurchase, why);
        var w = CommonCodec.Ok();
        CommonCodec.WriteInt32(w, 2, coupons);
        w.OptVarint(3, exps);
        var reply = new CommonReply(CommonCodec.ResponseFor(HandbookPurchase), w.ToArray(), $"kind {kind}: coupons {coupons}, exps {exps}");
        if (ctx.Settings.EventsAlwaysOn) reply.After.AddRange(CouponHandlers.RechargeCounterPush(recharge));
        return reply;
    }

    /// <summary>HandbookReceiveRewardsRequest{1 extras, 2 level, 3 index} -> {1 isSuccess, 2 rewards} for a reached,
    /// unclaimed level (extras need the unlock); the level table is not extracted, so the rewards are the fallback.</summary>
    private static CommonReply HandbookLevel(CommonCtx ctx, bool extras, uint level)
    {
        if (!ctx.Settings.Handbook) return Grants.Refuse(HandbookRewards, "handbook off");
        AppliedRewards? res = null;
        string why = "no account";
        ctx.Mutate(a =>
        {
            var h = a.Online.BattlePass.Handbook;
            uint reached = h.Exp / Progression.HandbookExpPerLevel;
            if (level == 0 || level > reached) { why = $"level {level} not reached ({reached})"; return false; }
            if (extras && !h.ExtrasUnlocked) { why = "extras locked"; return false; }
            var list = extras ? h.Extras : h.Normals;
            if (list.Contains(level)) { why = $"level {level} already claimed"; return false; }
            list.Add(level);
            res = Grants.Apply(ctx, a, Progression.HandbookLevelRewards(extras));
            return true;
        });
        return res == null ? Grants.Refuse(HandbookRewards, why) : Grants.Rewards(HandbookRewards, res, $"level {level}{(extras ? " extras" : "")}");
    }

    /// <summary>HandbookReceiveTaskRequest{1 daily, 2 index, 3 receiveCount} -> {1 isSuccess, 2 addExps = exp per claim x
    /// count} for the daily tasks' open claims (the anniversary tasks cannot be done offline).</summary>
    private static CommonReply HandbookTaskExp(CommonCtx ctx, bool daily, uint index, uint count)
    {
        if (!ctx.Settings.Handbook) return Grants.Refuse(HandbookTask, "handbook off");
        if (!daily || !Progression.HandbookDailyExp.TryGetValue(index, out var per) || count == 0)
            return Grants.Refuse(HandbookTask, $"task {(daily ? "daily" : "anniversary")} {index} x{count}");
        uint add = 0;
        ctx.Mutate(a =>
        {
            var h = a.Online.BattlePass.Handbook;
            Progression.HandbookRoll(h, ctx.UnixNow);
            uint open = h.DailyCounters.GetValueOrDefault(index) - Math.Min(h.DailyCounters.GetValueOrDefault(index), h.DailyReceived.GetValueOrDefault(index));
            if (open < count) return true;
            h.DailyReceived[index] = h.DailyReceived.GetValueOrDefault(index) + count;
            add = per * count;
            h.Exp += add;
            return true;
        });
        if (add == 0) return Grants.Refuse(HandbookTask, $"daily {index}: fewer than {count} claim(s) open");
        var w = CommonCodec.Ok();
        w.OptVarint(2, add);
        return new CommonReply(CommonCodec.ResponseFor(HandbookTask), w.ToArray(), $"daily {index} x{count} -> +{add} exp");
    }
}
