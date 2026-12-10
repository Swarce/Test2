using Cnr.Core;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Config;
using Cnr.Services.Online.Notify;
using Cnr.Services.Online.Rewards;

namespace Cnr.Services.Online.BattlePass;

/// <summary>
/// Battle-pass levels and the progression side features of online-full.md §3.4: the game battle counter ("Complete {0}
/// Match-started games"), level speed-up ("elite training"), the growth fund and the handbook. The small numeric tables
/// are transcribed from the client's code (constructors named per table); the handbook claim exp, its exp per level and
/// the growth-fund gems are INFERRED. Expected; to be confirmed on a device.
/// </summary>
public static class Progression
{
    /// <summary>Exp per battle-pass level (CalculateLevelByExp: level = exp / 100 + 1).</summary>
    public const uint ExpPerLevel = 100;
    /// <summary>Highest tier when the generated tier table is absent (the client's tables have 90).</summary>
    public const uint DefaultMaxLevel = 90;

    public static uint Level(uint exp) => exp / ExpPerLevel + 1;

    /// <summary>The season's highest tier: from the generated tier table when present, else 90.</summary>
    public static uint MaxLevel(uint season)
        => BattlePassTiers.Seasons.TryGetValue(season, out var s) && s.MaxLevel > 0 ? s.MaxLevel : DefaultMaxLevel;

    // ---- game battle counter ----------------------------------------------------------------------------------------

    /// <summary>The counter tiers (GameModeCompeleteEventCtrl constructor): counter -> reward.</summary>
    public static readonly IReadOnlyDictionary<uint, Reward> CounterTiers = new Dictionary<uint, Reward>
    {
        [5] = new(RewardEngine.Coin, 5000),
        [10] = new(RewardEngine.Spray, 1, 57),
        [15] = new(RewardEngine.Gem, 100),
        [20] = new(RewardEngine.Armor, 1, 417),
        [30] = new(RewardEngine.GiftBox, 30),
    };

    public const string CounterChangedName = "GameBattleCounterChanged";

    /// <summary>GameBattleCounter.id: the window start (INFERRED; the client's use of the id is not traced).</summary>
    public static uint CounterId(OnlineState o, ulong now) => (uint)Math.Min(BattlePassTasks.WindowStart(o, now), uint.MaxValue);

    /// <summary>GameBattleCounter{1 id, 2 counters map&lt;mode, count&gt;, 3 receivedRecords map&lt;mode, ReceivedRecord{1 counters}&gt;}.</summary>
    public static byte[] Counter(OnlineState o, ulong now)
    {
        var bp = o.BattlePass;
        var w = new ProtoWriter();
        w.OptVarint(1, CounterId(o, now));
        CommonCodec.WriteU32Map(w, 2, bp.CounterValues);
        CommonCodec.WriteMessageMap(w, 3, bp.CounterReceived, l =>
        {
            var r = new ProtoWriter();
            r.PackedUInt32(1, l.Distinct().OrderBy(x => x).ToList());
            return r.ToArray();
        });
        return w.ToArray();
    }

    /// <summary>CommonNotify GameBattleCounterChanged{1 id, 2 key = mode, 3 value = count}.</summary>
    public static void CounterChanged(ServerNotifyBuilder notify, OnlineState o, uint mode, ulong now)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, CounterId(o, now));
        w.OptVarint(2, mode);
        w.OptVarint(3, o.BattlePass.CounterValues.GetValueOrDefault(mode));
        notify.Common(CounterChangedName, CommonCodec.Common(CounterChangedName), w.ToArray());
    }

    // ---- level speed-up (elite training) ----------------------------------------------------------------------------

    /// <summary>One elite-training task (EliteTrainingEventConfig constructor): counter step per claim, claim cap, exp per claim.</summary>
    public sealed record EliteTask(uint Step, uint Max, uint Exp);

    public const uint EliteLogin = 1, EliteChests = 2, EliteBpLevel = 3, EliteMatches = 4;

    /// <summary>1 daily login, 2 open 10 chests, 3 season pass level +1, 4 complete 5 match battles.</summary>
    public static readonly IReadOnlyDictionary<uint, EliteTask> Elite = new Dictionary<uint, EliteTask>
    {
        [EliteLogin] = new(1, 20, 100),
        [EliteChests] = new(10, 20, 150),
        [EliteBpLevel] = new(1, 40, 200),
        [EliteMatches] = new(5, 20, 200),
    };

    public const string EliteChangedName = "OnLevelSpeedUpCounterChanged";

    /// <summary>Claims still open for <paramref name="key"/>: min(counter / step, cap) - received.</summary>
    public static uint EliteClaimable(BattlePassState bp, uint key)
    {
        if (!Elite.TryGetValue(key, out var e)) return 0;
        var r = bp.LevelSpeedUp.GetValueOrDefault(key);
        if (r == null) return 0;
        uint total = Math.Min(r.Counter / e.Step, e.Max);
        return total > r.Received ? total - r.Received : 0;
    }

    /// <summary>Count <paramref name="n"/> for elite <paramref name="key"/> and add its changed notify; false when nothing counted.</summary>
    public static bool EliteAdd(OnlineState o, uint key, uint n, ulong now, ServerNotifyBuilder? notify)
    {
        if (n == 0 || !Elite.TryGetValue(key, out var e)) return false;
        if (!o.BattlePass.LevelSpeedUp.TryGetValue(key, out var r)) o.BattlePass.LevelSpeedUp[key] = r = new LevelSpeedUpState();
        uint cap = e.Step * e.Max;
        if (r.Counter >= cap) return false;
        r.Counter = (uint)Math.Min((ulong)r.Counter + n, cap);
        r.UpdateTime = now;
        if (notify != null)
        {
            var w = new ProtoWriter();
            w.OptVarint(1, key);
            w.OptVarint(2, (uint)Math.Min(now, uint.MaxValue));
            w.OptVarint(3, r.Counter);
            notify.Common(EliteChangedName, CommonCodec.Common(EliteChangedName), w.ToArray());
        }
        return true;
    }

    /// <summary>LevelSpeedUpRecord{1 updateTime, 2 counter, 3 received}.</summary>
    public static byte[] EliteRecord(LevelSpeedUpState r)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, (uint)Math.Min(r.UpdateTime, uint.MaxValue));
        w.OptVarint(2, r.Counter);
        w.OptVarint(3, r.Received);
        return w.ToArray();
    }

    /// <summary>After battle-pass exp went from <paramref name="before"/> to the current value: count the levels gained
    /// for elite key 3 (when the events are on).</summary>
    public static void BpExpGained(OnlineState o, uint before, ulong now, OnlineSettings settings, ServerNotifyBuilder notify)
    {
        uint gained = Level(o.BattlePass.Exp) > Level(before) ? Level(o.BattlePass.Exp) - Level(before) : 0;
        if (settings.EventsAlwaysOn) EliteAdd(o, EliteBpLevel, gained, now, notify);
    }

    // ---- growth fund --------------------------------------------------------------------------------------------------

    /// <summary>AvatarData.records key of the growth-fund VIP (IsGrowthFundVip: records[32] != 0).</summary>
    public const uint RecordGrowthFund = 32;
    /// <summary>Gems per growth-fund level (INFERRED: the real amounts live in a prefab; gems are pinned anyway).</summary>
    public const uint GrowthFundGems = 100;
    public const uint GrowthFundMaxLevel = 100;

    /// <summary>The growth fund is owned when bought (records[32], coupon purchase) or, for a migrated account, while the
    /// premium pass is on (online-full.md §3.4: the fund is granted so its screen is usable).</summary>
    public static bool OwnsGrowthFund(Account.LocalAccount a, OnlineSettings settings)
        => a.Records.GetValueOrDefault(RecordGrowthFund) != 0 || (settings.BattlePassPremium && a.Online.SchemaVersion >= 1);

    // ---- handbook -----------------------------------------------------------------------------------------------------

    /// <summary>HandbookEventConfig constants: unlock-extras price, exp per upgrade unit, coupons per unit.</summary>
    public const int HandbookUnlockCoupons = 300, HandbookExpUnit = 10, HandbookCouponsPerUnit = 10;
    /// <summary>Handbook exp per level (INFERRED) and the handbook index sent (INFERRED).</summary>
    public const uint HandbookExpPerLevel = 100, HandbookIndex = 1;
    /// <summary>Daily handbook tasks: 1 sign-in, 2 complete a match ("1 match = 5 EXP"), 3 spend lucky points ("1 point =
    /// 2 EXP"); the sign-in exp is INFERRED.</summary>
    public static readonly IReadOnlyDictionary<uint, uint> HandbookDailyExp = new Dictionary<uint, uint> { [1] = 10, [2] = 5, [3] = 2 };
    public const string HandbookName = "Handbook", HandbookTaskChangedName = "OnHandbookTaskChanged";

    /// <summary>Reset the handbook's daily records when the day changed; the sign-in task counts itself. True when changed.</summary>
    public static bool HandbookRoll(HandbookState h, ulong now)
    {
        ulong today = Periods.DayStart(now);
        if (h.DailyStamp == today) return false;
        h.DailyStamp = today;
        h.DailyCounters.Clear();
        h.DailyReceived.Clear();
        h.DailyCounters[1] = 1;
        return true;
    }

    /// <summary>Handbook{1 index, 2 exps, 3 taskRecords{1 dailyRecords{1 createTime, 2 counters, 3 receiveds}}, 4 normals,
    /// 5 unlockExtras, 6 extras} (normals / extras always written: the client adds to them in place).</summary>
    public static byte[] Handbook(HandbookState h, ulong now)
    {
        ulong today = Periods.DayStart(now);
        bool current = h.DailyStamp == today;
        var daily = new ProtoWriter();
        daily.OptVarint(1, (uint)Math.Min(today, uint.MaxValue));
        var counters = current ? h.DailyCounters : new Dictionary<uint, uint> { [1] = 1 };
        CommonCodec.WriteU32Map(daily, 2, counters);
        if (current) CommonCodec.WriteU32Map(daily, 3, h.DailyReceived);
        var records = new ProtoWriter();
        records.LenField(1, daily.ToArray());
        var w = new ProtoWriter();
        w.OptVarint(1, HandbookIndex);
        w.OptVarint(2, h.Exp);
        w.LenField(3, records.ToArray());
        w.LenField(4, Indexes(h.Normals));
        w.OptBool(5, h.ExtrasUnlocked);
        w.LenField(6, Indexes(h.Extras));
        return w.ToArray();
    }

    private static byte[] Indexes(IEnumerable<uint> values)
    {
        var w = new ProtoWriter();
        w.PackedUInt32(1, values.Distinct().OrderBy(x => x).ToList());
        return w.ToArray();
    }

    /// <summary>CommonNotify OnHandbookTaskChanged{1 daily, 2 key, 3 value}.</summary>
    public static void HandbookTaskChanged(ServerNotifyBuilder notify, bool daily, uint key, uint value)
    {
        var w = new ProtoWriter();
        w.OptBool(1, daily);
        w.OptVarint(2, key);
        w.OptVarint(3, value);
        notify.Common(HandbookTaskChangedName, CommonCodec.Common(HandbookTaskChangedName), w.ToArray());
    }

    /// <summary>A handbook level reward: the handbook's level-reward table is not extracted, so every level grants weapon
    /// grade stones (100; extras 200), INFERRED fallback.</summary>
    public static List<Reward> HandbookLevelRewards(bool extras) => [new(RewardEngine.WeaponGradeStone, extras ? 200u : 100u)];
}
