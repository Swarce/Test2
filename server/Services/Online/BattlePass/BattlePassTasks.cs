using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Config;
using Cnr.Services.Online.Notify;

namespace Cnr.Services.Online.BattlePass;

/// <summary>
/// The battle-pass task collection (design §2.4 "Task generation", onl_battlepass §3.2): which tasks a day / week holds,
/// how a finished match moves them, and the <c>BattlePassTaskCollection</c> message. Task ids, grades and targets come
/// from the player's <c>AllBattlePassTaskConfigs</c> at runtime; without that table the collection stays valid but
/// empty. The ids named here are identifiers (the client's task numbering), the progress mapping is INFERRED from the
/// English task texts. Generation is deterministic per account and day / week (seeded from the account RNG seed, without
/// advancing its counter), so the set pushed at login and the set a later request persists are the same.
/// Expected; to be confirmed on a device.
/// </summary>
public static class BattlePassTasks
{
    // BattlePassTaskConfig.TaskType (client descriptor): Fixed 0, Daily 1, Weekly 2.
    public const uint TypeFixed = 0, TypeDaily = 1, TypeWeekly = 2;
    // BattlePassTask.TaskGrade: C 1, B 2, A 3, S 4.
    public const uint GradeC = 1, GradeB = 2, GradeA = 3, GradeS = 4;

    /// <summary>Daily "Online {0} mins" and weekly "Online {0} mins": counted by BattlePassTaskForTimer (one per minute).</summary>
    public const uint DailyOnlineMinutes = 26, WeeklyOnlineMinutes = 72;
    /// <summary>Daily "Log in to the game".</summary>
    public const uint DailyLogin = 77;

    /// <summary>Daily tasks every day holds: login, online minutes, defeat players, win Classic games, B or higher grade.</summary>
    public static readonly uint[] DailyCore = [77, 26, 25, 27, 28];
    /// <summary>Weekly tasks every week holds (defeat players, online minutes, win Classic, B+ grade, spend coins / gems).</summary>
    public static readonly uint[] WeeklyCore = [71, 72, 73, 74, 75, 76];
    /// <summary>Fixed (season) tasks, each listed once per grade.</summary>
    public static readonly uint[] FixedIds = [78, 79];
    /// <summary>Random picks per day (from 9-22) and per week (from 29-67), among the tasks a match can move.</summary>
    public const int DailyRandom = 2, WeeklyRandom = 6;

    /// <summary>Tasks that cannot be done offline (legion, home-land wish, workshop, spending infinite coins / gems)
    /// and the login task: complete when generated, so the tab is never dead.</summary>
    public static readonly IReadOnlySet<uint> AutoComplete = new HashSet<uint> { 1, 2, 5, 7, 8, 70, 75, 76, 77 };

    // GameMode values (riovox.protocol.common.enum.GameMode).
    private const uint Stronghold = 1, TeamMatch = 2, DeathMatch = 3, Ghost = 5, HideNSeek = 7, Mutation = 17, Mutation2 = 18, ArmRace = 14;
    // WeaponType values (riovox.protocol.common.enum.WeaponType).
    private const uint Pistol = 2, Sniper = 3, ShotGun = 4, Rifle = 5, Machine = 6, SubMachine = 7, Throw = 8;

    /// <summary>The "Classic" modes of the task texts (INFERRED: Stronghold, Team Match, Death Match, Arms Race).</summary>
    public static bool IsClassic(uint mode) => mode is Stronghold or TeamMatch or DeathMatch or ArmRace;

    /// <summary>GameRatingTag S 1, A 2, B 3 ("B or higher"); Nil 0 and C..F are not (research corr. 5).</summary>
    public static bool IsBOrHigher(uint rating) => rating is >= 1 and <= 3;

    /// <summary>How much a newly recorded match adds to <paramref name="taskId"/>; null = a match never moves it.
    /// INFERRED from the English task texts (onl_battlepass §6).</summary>
    public static uint? Progress(uint taskId, ResultCodec.MatchResult m)
    {
        bool classic = IsClassic(m.Mode);
        uint Win(uint mode) => m.Mode == mode && m.IsWin ? 1u : 0u;
        uint Done(uint mode) => m.Mode == mode ? 1u : 0u;
        uint ClassicKills(uint weaponType) => classic ? m.KillsWith(weaponType) : 0;
        return taskId switch
        {
            9 or 64 => ClassicKills(SubMachine),
            10 or 65 => ClassicKills(Rifle),
            11 => ClassicKills(Machine),
            12 => ClassicKills(Pistol),
            13 or 66 => ClassicKills(ShotGun),
            14 or 67 => ClassicKills(Sniper),
            15 => classic ? SpecialKills(m) : 0,
            16 => ClassicKills(Throw),
            17 or 30 => Win(TeamMatch),
            18 or 33 => Win(DeathMatch),
            19 or 36 => Win(Stronghold),
            20 or 41 => Win(ArmRace),
            21 => Win(HideNSeek),
            22 => Win(Ghost),
            25 or 71 => m.Kills,
            27 or 73 => classic && m.IsWin ? 1u : 0u,
            28 or 74 => classic && IsBOrHigher(m.Rating) ? 1u : 0u,
            29 => Done(TeamMatch),
            31 => m.Mode == TeamMatch && m.Kills >= 10 ? 1u : 0u,
            32 => Done(DeathMatch),
            34 => m.Mode == DeathMatch ? m.HeadShots : 0,
            35 => Done(Stronghold),
            38 => Done(Ghost),
            40 => Done(ArmRace),
            42 => Done(HideNSeek),
            50 => m.Mode is Mutation or Mutation2 ? 1u : 0u,
            _ => null,
        };
    }

    // "Special gun": every weapon type past the classic families (Bazooka .. MagicCannon, INFERRED).
    private static uint SpecialKills(ResultCodec.MatchResult m)
    {
        uint n = 0;
        for (uint t = 9; t <= 18; t++) n += m.KillsWith(t);
        return n;
    }

    /// <summary>Battle-pass exp of a task claim: the client's own display table (BattlePassTaskItem): daily C/B/A/S
    /// 10/20/30/30, weekly 100/200/300/300, fixed 100/200/300/400.</summary>
    public static uint ExpFor(bool daily, bool isFixed, uint grade)
    {
        uint g = Math.Clamp(grade, GradeC, GradeS);
        if (isFixed) return 100 * g;
        uint e = g == GradeS ? 300u : 100 * g;
        return daily ? e / 10 : e;
    }

    /// <summary>1-based week index of <paramref name="now"/> in a window starting at <paramref name="start"/> (the client's
    /// (now - GetStartWeekTime(battlePassStartTime)) / 604800 + 1).</summary>
    public static uint WeekIndex(ulong start, ulong now)
    {
        ulong ws = Periods.WeekStart(start);
        return now <= ws ? 1 : (uint)((now - ws) / Periods.Week) + 1;
    }

    /// <summary>The battle-pass window start for an account (the ServerSwitches window, rolled when passed).</summary>
    public static ulong WindowStart(OnlineState o, ulong now) => ServerSwitchesBuilder.Window(o.FeatureEpoch, now).Start;

    /// <summary>
    /// Bring the collection to <paramref name="now"/>: a new daily set when the day changed, one weekly entry per week
    /// 1..weekIndex (the current week full, weeks missed while away empty; a past week's online-minutes task is
    /// clamped to its target so the client's one-minute timer stops), and the fixed set once. True when it changed.
    /// </summary>
    public static bool Ensure(OnlineState o, GameConfig cfg, ulong now)
    {
        var c = o.BattlePass.Collection;
        var rows = cfg.BattlePassTasks;
        ulong today = Periods.DayStart(now);
        bool changed = false;
        if (c.DailyTaskRefreshDay != today)
        {
            c.Daily = GenerateDaily(o.RngSeed, rows, today);
            c.DailyTaskRefreshDay = today;
            changed = true;
        }
        uint week = WeekIndex(WindowStart(o, now), now);
        foreach (var (n, list) in c.Weekly)
        {
            if (n >= week) continue;
            foreach (var t in list.Where(t => t.TaskId == WeeklyOnlineMinutes && !t.Complete))
            {
                t.CurrentCount = t.TargetCount;
                changed = true;
            }
        }
        for (uint n = 1; n <= week; n++)
        {
            if (c.Weekly.ContainsKey(n)) continue;
            c.Weekly[n] = n == week ? GenerateWeekly(o.RngSeed, rows, n, Periods.WeekStart(now)) : [];
            changed = true;
        }
        if (c.Fixed.Count == 0 && rows.Count > 0)
        {
            c.Fixed = GenerateFixed(rows, today);
            changed |= c.Fixed.Count > 0;
        }
        return changed;
    }

    /// <summary>The task list for <paramref name="index"/> (0 = daily, n = week n); null when that week does not exist.</summary>
    public static List<BattlePassTaskState>? TasksOf(BattlePassTaskCollectionState c, uint index)
        => index == 0 ? c.Daily : c.Weekly.GetValueOrDefault(index);

    public static List<BattlePassTaskState> GenerateDaily(ulong seed, IReadOnlyDictionary<uint, BattlePassTaskRow> rows, ulong day)
    {
        var rng = new LocalRng(AccountRng.Mix(seed ^ 0xB9A5_D411_0000_0000UL ^ (day / Periods.Day)));
        var pool = rows.Values.Where(r => r.TaskType == TypeDaily && r.Id is >= 9 and <= 22 && r.RefreshCondition == 0
                                          && Progress(r.Id, default) != null).Select(r => r.Id).OrderBy(x => x).ToList();
        var ids = DailyCore.Concat(rng.Pick(pool, DailyRandom)).ToList();
        return Build(rows, ids, TypeDaily, day, rng);
    }

    public static List<BattlePassTaskState> GenerateWeekly(ulong seed, IReadOnlyDictionary<uint, BattlePassTaskRow> rows, uint week, ulong weekStart)
    {
        var rng = new LocalRng(AccountRng.Mix(seed ^ 0xB9A5_3EE7_0000_0000UL ^ week));
        var pool = rows.Values.Where(r => r.TaskType == TypeWeekly && r.Id is >= 29 and <= 67 && r.RefreshCondition == 0
                                          && Progress(r.Id, default) != null).Select(r => r.Id).OrderBy(x => x).ToList();
        var ids = WeeklyCore.Concat(rng.Pick(pool, WeeklyRandom)).ToList();
        return Build(rows, ids, TypeWeekly, weekStart, rng);
    }

    public static List<BattlePassTaskState> GenerateFixed(IReadOnlyDictionary<uint, BattlePassTaskRow> rows, ulong day)
    {
        var list = new List<BattlePassTaskState>();
        foreach (var id in FixedIds)
        {
            if (!rows.TryGetValue(id, out var r)) continue;
            for (int g = 0; g < r.Targets.Count && g < 4; g++)
                if (r.Targets[g] > 0)
                    list.Add(new BattlePassTaskState { TaskId = id, Grade = (uint)g + 1, TargetCount = r.Targets[g], RefreshDay = day });
        }
        return list;
    }

    private static List<BattlePassTaskState> Build(IReadOnlyDictionary<uint, BattlePassTaskRow> rows, IEnumerable<uint> ids, uint type,
                                                   ulong refreshDay, LocalRng rng)
    {
        var list = new List<BattlePassTaskState>();
        foreach (var id in ids.Distinct())
        {
            if (!rows.TryGetValue(id, out var r) || r.TaskType != type) continue;
            var grades = Enumerable.Range(0, Math.Min(4, r.Targets.Count)).Where(g => r.Targets[g] > 0).ToList();
            if (grades.Count == 0) continue;
            int pick = grades.Count == 1 ? grades[0] : grades[(int)rng.Below((uint)grades.Count)];   // one grade per task (INFERRED)
            var t = new BattlePassTaskState { TaskId = id, Grade = (uint)pick + 1, TargetCount = r.Targets[pick], RefreshDay = refreshDay };
            if (AutoComplete.Contains(id)) t.CurrentCount = t.TargetCount;
            list.Add(t);
        }
        return list;
    }

    /// <summary>A reroll for RefreshBattlePassTask: an unused task of the same type (and pool), or null.</summary>
    public static BattlePassTaskState? Reroll(OnlineState o, GameConfig cfg, List<BattlePassTaskState> tasks, uint taskId, ulong now)
    {
        var rows = cfg.BattlePassTasks;
        if (!rows.TryGetValue(taskId, out var old)) return null;
        var used = tasks.Select(t => t.TaskId).ToHashSet();
        var pool = rows.Values.Where(r => r.TaskType == old.TaskType && !used.Contains(r.Id) && r.RefreshCondition == 0
                                          && Progress(r.Id, default) != null).Select(r => r.Id).OrderBy(x => x).ToList();
        if (pool.Count == 0) return null;
        var id = pool[(int)AccountRng.Below(o, (uint)pool.Count)];
        var rng = new LocalRng(AccountRng.Next(o));
        var built = Build(rows, [id], old.TaskType, Periods.DayStart(now), rng);
        return built.Count == 1 ? built[0] : null;
    }

    // ---- messages ---------------------------------------------------------------------------------------------------

    /// <summary>BattlePassTask{1 id, 2 grade, 3 targetCount, 4 currentCount (capped at the target, as the client stores
    /// it), 5 refreshDay, 6 hasReceivedRewards}.</summary>
    public static byte[] Task(BattlePassTaskState t)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, t.TaskId);
        w.OptVarint(2, t.Grade);
        w.OptVarint(3, t.TargetCount);
        w.OptVarint(4, Math.Min(t.CurrentCount, t.TargetCount));
        w.OptVarint(5, (uint)Math.Min(t.RefreshDay, uint.MaxValue));
        w.OptBool(6, t.Received);
        return w.ToArray();
    }

    /// <summary>BattlePassTasks{1 map&lt;uint32 taskId, BattlePassTask&gt;} (ascending ids; the client looks tasks up by id).</summary>
    public static byte[] Tasks(IEnumerable<BattlePassTaskState> tasks)
    {
        var w = new ProtoWriter();
        CommonCodec.WriteMessageMap(w, 1, tasks.GroupBy(t => t.TaskId).Select(g => KeyValuePair.Create(g.Key, g.Last())), Task);
        return w.ToArray();
    }

    /// <summary>BattlePassTaskCollection{1 seasonId, 2 dailyTaskRefreshDay, 3 dailyTasks (always written), 4 weeklyTasks
    /// (one per week 1..n, empty ones included), 5 fixedTasks, 6 weeklyTaskRefreshDay, 7 weeklyTaskRefreshCount}.</summary>
    public static byte[] Collection(BattlePassState bp)
    {
        var c = bp.Collection;
        var w = new ProtoWriter();
        w.OptVarint(1, ServerSwitchesBuilder.BattlePassSeasonId);
        w.OptVarint(2, (uint)Math.Min(c.DailyTaskRefreshDay, uint.MaxValue));
        w.LenField(3, Tasks(c.Daily));
        uint max = c.Weekly.Count == 0 ? 0 : c.Weekly.Keys.Max();
        for (uint n = 1; n <= max; n++) w.LenField(4, Tasks(c.Weekly.GetValueOrDefault(n) ?? []));
        foreach (var t in c.Fixed) w.LenField(5, Task(t));
        w.OptVarint(6, (uint)Math.Min(c.WeeklyRefreshDay, uint.MaxValue));
        w.OptVarint(7, c.WeeklyRefreshCount);
        return w.ToArray();
    }

    public const string CollectionName = "BattlePassTaskCollection", ValueChangedName = "BattlePassTaskValueChanged";

    /// <summary>CommonNotify BattlePassTaskValueChanged{1 seasonId, 2 index, 3 taskId, 4 currentCount (absolute)}.</summary>
    public static void ValueChanged(ServerNotifyBuilder notify, uint index, BattlePassTaskState t)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, ServerSwitchesBuilder.BattlePassSeasonId);
        w.OptVarint(2, index);
        w.OptVarint(3, t.TaskId);
        w.OptVarint(4, Math.Min(t.CurrentCount, t.TargetCount));
        notify.Common(ValueChangedName, CommonCodec.Common(ValueChangedName), w.ToArray());
    }

    /// <summary>A SplitMix64 stream that does not touch the account's draw counter (deterministic per day / week).</summary>
    private sealed class LocalRng(ulong seed)
    {
        private ulong _s = seed;
        public ulong Next() => AccountRng.Mix(_s++);

        public uint Below(uint n)
        {
            if (n <= 1) return 0;
            ulong limit = ulong.MaxValue - ulong.MaxValue % n;
            ulong r;
            do r = Next(); while (r >= limit);
            return (uint)(r % n);
        }

        /// <summary><paramref name="k"/> distinct items of <paramref name="pool"/> (partial Fisher-Yates).</summary>
        public List<uint> Pick(List<uint> pool, int k)
        {
            var a = pool.ToList();
            int n = Math.Min(k, a.Count);
            for (int i = 0; i < n; i++)
            {
                int j = i + (int)Below((uint)(a.Count - i));
                (a[i], a[j]) = (a[j], a[i]);
            }
            return a.Take(n).ToList();
        }
    }
}
