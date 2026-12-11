using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Benefit;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Config;
using Cnr.Services.Online.Equip;
using Cnr.Services.Online.Notify;
using Cnr.Services.Online.Rewards;

namespace Cnr.Services.Online.Tasks;

/// <summary>
/// The task / achievement system (online-full.md §3.4, onl_battlepass §5): the client's <c>task</c> table (read at runtime) holds
/// every daily task and achievement with its processName; the state reaches the client only through TaskNotify (alias 79
/// ServerNotify case 7): the full list at login, one task after each change. Progress is stored per task (daily tasks
/// reset at 00:00 UTC) and moved by finished matches (<see cref="Progress"/>, mapping INFERRED from the processNames);
/// a few tasks are derived from the account (level, owned weapons, achievement points, pinned coins). Expected; to be
/// confirmed on a device.
/// </summary>
public static class TaskRules
{
    // TaskType (riovox.protocol.common.enum.TaskType).
    public const uint TypeDaily = 0, TypeVip = 2, TypeDailyCombatReward = 10;
    /// <summary>The achievement families (ACH_UGC 3, ACH_Classic 4, ACH_Adventure 5, ACH_BattleSeason 6, ACH_Common 7,
    /// ACH_Mutation 12), counted in TaskNotify.achievementCount.</summary>
    public static readonly IReadOnlySet<uint> AchievementTypes = new HashSet<uint> { 3, 4, 5, 6, 7, 12 };
    // TaskDetail.RefreshType: ResetDaily 4, ResetFinishDaily 5.
    private const uint ResetDaily = 4, ResetFinishDaily = 5;

    /// <summary>The player level the KBE properties pin (KbeEntityDef).</summary>
    public const int PinnedLevel = 100;

    public static bool IsDaily(TaskRow r) => r.Type is TypeDaily or TypeDailyCombatReward || r.RefreshType is ResetDaily or ResetFinishDaily;

    /// <summary>Drop yesterday's daily progress; true when it rolled.</summary>
    public static bool Roll(TaskState t, ulong now)
    {
        ulong today = Periods.DayStart(now);
        if (t.DailyStamp == today) return false;
        bool had = t.DailyProgress.Count > 0 || t.DailyReceived.Count > 0;
        t.DailyStamp = today;
        t.DailyProgress.Clear();
        t.DailyReceived.Clear();
        return had;
    }

    /// <summary>A task whose progress is the account's state rather than a counter (null = a stored counter).</summary>
    public static int? Derived(LocalAccount a, TaskRow r) => r.ProcessName switch
    {
        "procLvChanged" => PinnedLevel,
        "procOwnWeaponNum" => a.SystemWeapons.Count,
        "procAchievementPointChanged" => a.Online.Tasks.AchievementPoint,
        "procGetCoinsTotal" or "procGetGuildCoinsTotal" => (int)Math.Min(r.TargetNum, int.MaxValue),   // pinned at 2e9
        _ => null,
    };

    /// <summary>
    /// VIP daily rewards (polish tier 1, A3): a VIP-type task without a processName is done while its VIP is active
    /// (expiry after now). Only the tasks whose VIP type is known are listed: 7001, the crafting VIP's daily reward
    /// (<c>VIPDailyRewardWindow::RefreshCraftVipRewardInfo</c> 0x40F2C28 enables the button on IsVIP(1);
    /// <c>GetCraftVipReward</c> 0x40F2FE8 claims task 7001). 7002 (targetNum 3) has no caller in that window and stays a
    /// stored counter until its UI is found.
    /// </summary>
    public static readonly IReadOnlyDictionary<uint, uint> VipTaskType = new Dictionary<uint, uint> { [7001] = 1 };

    /// <summary>The VIP type behind <paramref name="r"/> when it is a VIP-derived task, else null.</summary>
    public static uint? VipOf(TaskRow r)
        => r.Type == TypeVip && string.IsNullOrEmpty(r.ProcessName) && VipTaskType.TryGetValue(r.Id, out var v) ? v : null;

    /// <summary>True while the VIP of <paramref name="vipType"/> has not expired (BenefitState.Vips: type -> expiry).</summary>
    public static bool VipActive(LocalAccount a, uint vipType, ulong now) => a.Online.Benefit.Vips.GetValueOrDefault(vipType) > now;

    /// <summary>Current progress of <paramref name="r"/> (today's for a daily task).</summary>
    public static int CurNum(LocalAccount a, TaskRow r, ulong now)
    {
        if (Derived(a, r) is { } d) return d;
        if (VipOf(r) is { } vip) return VipActive(a, vip, now) ? (int)Math.Min(r.TargetNum, int.MaxValue) : 0;
        var t = a.Online.Tasks;
        if (IsDaily(r)) return t.DailyStamp == Periods.DayStart(now) ? (int)Math.Min(t.DailyProgress.GetValueOrDefault(r.Id), int.MaxValue) : 0;
        return (int)Math.Min(t.Progress.GetValueOrDefault(r.Id), int.MaxValue);
    }

    public static bool IsReceived(LocalAccount a, TaskRow r, ulong now)
    {
        var t = a.Online.Tasks;
        return IsDaily(r) ? t.DailyStamp == Periods.DayStart(now) && t.DailyReceived.Contains(r.Id) : t.Received.Contains(r.Id);
    }

    // GameMode / WeaponType values.
    private const uint Stronghold = 1, TeamMode = 2, PersonalMode = 3, Custom = 11, ArmRace = 14;
    private const uint Melee = 1, Pistol = 2, Sniper = 3, Throw = 8;

    private static bool Classic(uint mode) => mode is Stronghold or TeamMode or PersonalMode or ArmRace;

    /// <summary>What a newly recorded match adds to a task with <paramref name="processName"/>; 0 for every other
    /// process (INFERRED from the names).</summary>
    public static uint Progress(string processName, ResultCodec.MatchResult m)
    {
        bool classic = Classic(m.Mode);
        return processName switch
        {
            "procKillInClassicMode" => classic ? m.Kills : 0,
            "procKillWithHeadShootInClassicMode" => classic ? m.HeadShots : 0,
            "procWinInClassicMode" => classic && m.IsWin ? 1u : 0u,
            "procWinInStrongholdMode" => m.Mode == Stronghold && m.IsWin ? 1u : 0u,
            "procWinInTeamMode" => m.Mode == TeamMode && m.IsWin ? 1u : 0u,
            "procWinInPersonalMode" => m.Mode == PersonalMode && m.IsWin ? 1u : 0u,
            "procFinishTimesInStrongholdMode" => m.Mode == Stronghold ? 1u : 0u,
            "procFinishTimesInTeamMode" => m.Mode == TeamMode ? 1u : 0u,
            "procFinishTimesInPersonalMode" => m.Mode == PersonalMode ? 1u : 0u,
            "procKillUseSniperInClassicMode" => classic ? m.KillsWith(Sniper) : 0,
            "procKillUsePistolInClassicMode" => classic ? m.KillsWith(Pistol) : 0,
            "procKillUseMeleeInClassicMode" => classic ? m.KillsWith(Melee) : 0,
            "procKillUseThrowInClassicMode" => classic ? m.KillsWith(Throw) : 0,
            "procKillInSystemMapClassicMode" => classic && !m.IsCustomMap ? m.Kills : 0,
            "procKillInCustomMapClassicMode" => classic && m.IsCustomMap ? m.Kills : 0,
            "procPlaySecInCustomMode" => m.Mode == Custom || m.IsCustomMap ? m.LastTime : 0,
            "procRatingSInClassicMode" => classic && m.Rating == 1 ? 1u : 0u,
            "procDeathInClassicMode" => classic ? m.Deaths : 0,
            _ => 0,
        };
    }

    // ---- TaskNotify ------------------------------------------------------------------------------------------------

    /// <summary>common.client.Task{1 curNum int32, 2 isReceived}.</summary>
    public static byte[] Task(int curNum, bool received)
    {
        var w = new ProtoWriter();
        w.OptInt32(1, curNum);
        w.OptBool(2, received);
        return w.ToArray();
    }

    /// <summary>TaskNotify.achievementCount: received achievements.</summary>
    public static uint AchievementCount(LocalAccount a, GameConfig cfg)
        => (uint)a.Online.Tasks.Received.Distinct().Count(id => cfg.Tasks.TryGetValue(id, out var r) && AchievementTypes.Contains(r.Type));

    /// <summary>The full TaskNotify{3 tasks AllTasks{1 dailyTimestamp, 2 dailyTasks map, 3 permanentTasks map}, 4
    /// achievementPoint, 5 achievementCount}: every task of the table. Null when the table is absent and no point was earned.</summary>
    public static byte[]? FullNotify(LocalAccount a, GameConfig cfg, ulong now)
    {
        var rows = cfg.Tasks;
        if (rows.Count == 0 && a.Online.Tasks.AchievementPoint == 0) return null;
        var all = new ProtoWriter();
        all.OptVarint(1, (uint)Math.Min(Periods.DayStart(now), uint.MaxValue));
        var ordered = rows.Values.OrderBy(r => r.Id).ToList();
        CommonCodec.WriteMessageMap(all, 2, ordered.Where(IsDaily).Select(r => KeyValuePair.Create(r.Id, r)),
            r => Task(CurNum(a, r, now), IsReceived(a, r, now)));
        CommonCodec.WriteMessageMap(all, 3, ordered.Where(r => !IsDaily(r)).Select(r => KeyValuePair.Create(r.Id, r)),
            r => Task(CurNum(a, r, now), IsReceived(a, r, now)));
        var w = new ProtoWriter();
        w.LenField(3, all.ToArray());
        Points(w, a, cfg);
        return w.ToArray();
    }

    /// <summary>A one-task TaskNotify{1 taskId, 2 task, 4 achievementPoint, 5 achievementCount} (the point fields are
    /// always the totals: the client overwrites its value).</summary>
    public static byte[] OneNotify(LocalAccount a, GameConfig cfg, TaskRow r, ulong now)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, r.Id);
        w.LenField(2, Task(CurNum(a, r, now), IsReceived(a, r, now)));
        Points(w, a, cfg);
        return w.ToArray();
    }

    private static void Points(ProtoWriter w, LocalAccount a, GameConfig cfg)
    {
        w.OptInt32(4, a.Online.Tasks.AchievementPoint);
        w.OptVarint(5, AchievementCount(a, cfg));
    }
}

/// <summary>
/// ReceiveTaskRewardsRequest{1 taskId, 2 ads, 3 multiple} -> <c>riovox.protocol.task.client.ReceiveTaskRewardsResponse</c>
/// {1 taskId, 2 code (Success 1, TaskNotFound 2, TaskNotFinish 3, RewardReceived 4), 3 rewards}: the task's
/// PriorityReward groups resolved like the client (first reward not owned per group), x multiple (1..3), then a
/// one-task TaskNotify After the reply. Note the type_url package: task.client, not kbe.client.
/// </summary>
public sealed class TaskHandlers : ICommonHandler
{
    public const string Kind = "ReceiveTaskRewardsRequest";
    public static readonly string ResponseTypeUrl = CommonCodec.Task("ReceiveTaskRewardsResponse");
    public const int Success = 1, NotFound = 2, NotFinished = 3, AlreadyReceived = 4;
    public const int MaxMultiple = 3;

    public IEnumerable<string> Kinds => [Kind];

    public CommonReply? Handle(CommonCtx ctx, string kind, byte[] body)
    {
        var req = RequestFields.Parse(body);
        uint taskId = req?.U32(1) ?? 0;
        int multiple = Math.Clamp(req?.I32(3) ?? 1, 1, MaxMultiple);
        int code = NotFound;
        AppliedRewards? res = null;
        var notify = new ServerNotifyBuilder();
        if (req != null && ctx.Config.Tasks.TryGetValue(taskId, out var row))
        {
            ctx.Mutate(a =>
            {
                ulong now = ctx.UnixNow;
                var t = a.Online.Tasks;
                bool changed = TaskRules.Roll(t, now);
                if (TaskRules.IsReceived(a, row, now)) { code = AlreadyReceived; return changed; }
                if (TaskRules.CurNum(a, row, now) < (int)Math.Min(row.TargetNum, int.MaxValue)) { code = NotFinished; return changed; }
                if (TaskRules.IsDaily(row)) t.DailyReceived.Add(taskId); else t.Received.Add(taskId);
                var groups = row.RewardGroups is { Count: > 0 } g ? g : row.Rewards.Select(r => (IReadOnlyList<Reward>)[r]).ToList();
                var rewards = Grants.Resolve(a, groups).Select(Grants.Normalized).ToList();
                res = Grants.Apply(ctx, a, Grants.Scaled(rewards, multiple));
                notify.Tasks(TaskRules.OneNotify(a, ctx.Config, row, now));
                code = Success;
                return true;
            });
        }
        var w = new ProtoWriter();
        w.OptVarint(1, taskId);
        CommonCodec.WriteInt32(w, 2, code);
        if (res != null) CommonCodec.WriteRewards(w, 3, res.Granted);
        var reply = new CommonReply(ResponseTypeUrl, w.ToArray(),
            res != null ? $"task {taskId} x{multiple} rewards [{string.Join(" ", res.Granted)}]" : $"task {taskId} refused code={code}");
        if (res != null)
        {
            reply.Before.AddRange(res.Before);
            reply.After.AddRange(res.After);
            reply.After.AddRange(notify.Pushes());
        }
        return reply;
    }
}

/// <summary>Login TaskNotify (alias 79, after the CommonNotify state): the full task list from the persisted progress.</summary>
public sealed class TaskLoginSource : ILoginPushSource
{
    public LoginPushSlot Slot => LoginPushSlot.Tasks;

    public List<KbePush> Pushes(LocalAccount a, LoginContext ctx, ServerNotifyBuilder notify)
    {
        if (a.Online.SchemaVersion < 1) return [];
        if (TaskRules.FullNotify(a, ctx.Config, ctx.Now) is { } n) notify.Tasks(n);
        return [];
    }
}

/// <summary>The achievement match hook: a newly recorded match moves every unclaimed, unfinished task whose processName
/// it maps to, with one TaskNotify per task moved.</summary>
public sealed class TaskMatchHook : IMatchHook
{
    public List<KbePush> OnMatchRecorded(MatchCtx ctx, ResultCodec.MatchResult match)
    {
        var rows = ctx.Config.Tasks;
        if (rows.Count == 0) return [];
        var notify = new ServerNotifyBuilder();
        ctx.Mutate(a =>
        {
            ulong now = ctx.UnixNow;
            var t = a.Online.Tasks;
            bool changed = TaskRules.Roll(t, now);
            foreach (var r in rows.Values.OrderBy(r => r.Id))
            {
                uint p = TaskRules.Progress(r.ProcessName, match);
                if (p == 0 || TaskRules.Derived(a, r) != null || TaskRules.IsReceived(a, r, now)) continue;
                if (TaskRules.CurNum(a, r, now) >= (int)Math.Min(r.TargetNum, int.MaxValue)) continue;
                var map = TaskRules.IsDaily(r) ? t.DailyProgress : t.Progress;
                map[r.Id] = (uint)Math.Min((ulong)map.GetValueOrDefault(r.Id) + p, uint.MaxValue);
                notify.Tasks(TaskRules.OneNotify(a, ctx.Config, r, now));
                changed = true;
            }
            return changed;
        });
        return notify.Pushes();
    }
}
