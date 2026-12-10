using Cnr.Core;
using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Notify;

namespace Cnr.Services.Online.BattlePass;

/// <summary>
/// Login alias 79 state of the battle pass (online-full.md §1.5 / §3.4): CommonNotify <c>BattlePassTaskCollection</c> (the setter
/// path starts the client's one-minute online timer; the collection has no login field) while the ServerSwitches push
/// is on, and CommonNotify <c>Handbook</c> while <see cref="OnlineSettings.Handbook"/> is on. The collection is brought to
/// today on the login snapshot; generation is deterministic, so the first request that persists it stores the same set.
/// An account never migrated (SchemaVersion 0) gets nothing. Expected; to be confirmed on a device.
/// </summary>
public sealed class BattlePassLoginSource : ILoginPushSource
{
    public LoginPushSlot Slot => LoginPushSlot.CommonNotifyState;

    public List<KbePush> Pushes(LocalAccount a, LoginContext ctx, ServerNotifyBuilder notify)
    {
        if (a.Online.SchemaVersion < 1) return [];
        if (ctx.Settings.PushServerSwitches)
        {
            BattlePassTasks.Ensure(a.Online, ctx.Config, ctx.Now);          // on the snapshot
            notify.Common(BattlePassTasks.CollectionName, CommonCodec.Common(BattlePassTasks.CollectionName),
                BattlePassTasks.Collection(a.Online.BattlePass));
        }
        if (ctx.Settings.Handbook)
        {
            Progression.HandbookRoll(a.Online.BattlePass.Handbook, ctx.Now);
            notify.Common(Progression.HandbookName, CommonCodec.Common(Progression.HandbookName),
                Progression.Handbook(a.Online.BattlePass.Handbook, ctx.Now));
        }
        return [];
    }
}

/// <summary>
/// LoginExtraData 16 gameBattleCounter and 26 levelSpeedUpRecords (all four keys) while the events are on, for a migrated
/// account (the receive handlers write into these records in place).
/// </summary>
public sealed class BattlePassLoginContributor : ILoginExtraContributor
{
    public const int FGameBattleCounter = 16, FLevelSpeedUpRecords = 26;

    public void Contribute(LocalAccount a, LoginContext ctx, FieldChunks fields)
    {
        if (!ctx.Settings.EventsAlwaysOn || a.Online.SchemaVersion < 1) return;
        var bp = a.Online.BattlePass;
        fields.Len(FGameBattleCounter, Progression.Counter(a.Online, ctx.Now));
        fields.Write(FLevelSpeedUpRecords, w => CommonCodec.WriteMessageMap(w, FLevelSpeedUpRecords,
            Progression.Elite.Keys.Select(k => KeyValuePair.Create(k, bp.LevelSpeedUp.GetValueOrDefault(k) ?? new LevelSpeedUpState())),
            Progression.EliteRecord));
    }
}

/// <summary>AvatarData 30 growthFundRewards map&lt;level, gems&gt; (the claimed growth-fund levels), and the growth fund
/// itself (AvatarData 4 records[32] = 1, IsGrowthFundVip) for a migrated account while the premium pass is on and the
/// fund is not already stored (bought with coupons). Not persisted, so the records store and its cap are untouched.</summary>
public sealed class GrowthFundContributor : IAvatarDataContributor
{
    public const int FRecords = 4, FGrowthFundRewards = 30;

    public void Contribute(LocalAccount a, AvatarDataParts parts)
    {
        if (Progression.OwnsGrowthFund(a, parts.Context.Settings) && a.Records.GetValueOrDefault(Progression.RecordGrowthFund) == 0)
            parts.Top.Write(FRecords, w => CommonCodec.WriteU32Map(w, FRecords, new Dictionary<uint, uint> { [Progression.RecordGrowthFund] = 1 }));
        var g = a.Online.BattlePass.GrowthFund;
        if (g.Count > 0) parts.Top.Write(FGrowthFundRewards, w => CommonCodec.WriteU32Map(w, FGrowthFundRewards, g, skipZero: false));
    }
}

/// <summary>
/// Battle-pass upkeep at every migration call: stamps the season window and resets the season state when the window
/// rolled forward (one year later); counts the daily login for level speed-up key 1 while the events are on (once per UTC day).
/// </summary>
public sealed class BattlePassSeeder : IOnlineSeeder
{
    public bool Seed(LocalAccount a, DateTimeOffset now, OnlineSettings settings)
    {
        var o = a.Online;
        ulong t = Periods.Unix(now);
        bool changed = false;
        ulong start = BattlePassTasks.WindowStart(o, t);
        if (o.BattlePass.SeasonStart != start)
        {
            if (o.BattlePass.SeasonStart != 0) o.BattlePass = NewSeason(o.BattlePass, settings);
            o.BattlePass.SeasonStart = start;
            changed = true;
        }
        if (settings.EventsAlwaysOn)
        {
            var r = o.BattlePass.LevelSpeedUp.GetValueOrDefault(Progression.EliteLogin);
            if (r == null || Periods.DayStart(r.UpdateTime) != Periods.DayStart(t))
                changed |= Progression.EliteAdd(o, Progression.EliteLogin, 1, Periods.DayStart(t), null);   // stamped with the login day
        }
        return changed;
    }

    /// <summary>A fresh season: exp, tiers, extra gifts, tasks, counter and handbook start over; energy points, the growth
    /// fund and level speed-up are kept.</summary>
    public static BattlePassState NewSeason(BattlePassState old, OnlineSettings settings) => new()
    {
        SeasonId = old.SeasonId,
        Exp = settings.BattlePassStartExp,
        GoldenUnlocked = settings.BattlePassPremium,
        EnergyPoints = old.EnergyPoints,
        GrowthFund = old.GrowthFund,
        LevelSpeedUp = old.LevelSpeedUp,
    };
}

/// <summary>
/// The battle-pass match hook (online-full.md §3.4): a newly recorded match moves today's and this week's tasks it
/// maps to (the fixed season tasks 78 / 79 have no offline source) (<see cref="BattlePassTasks.Progress"/>; one BattlePassTaskValueChanged each, absolute counts;
/// only while the ServerSwitches push is on, since the client needs the collection), the game battle counter of its
/// mode and level speed-up key 4 (while the events are on), and handbook daily task 2 (while the handbook is on).
/// </summary>
public sealed class BattlePassMatchHook : IMatchHook
{
    public List<KbePush> OnMatchRecorded(MatchCtx ctx, ResultCodec.MatchResult match)
    {
        var notify = new ServerNotifyBuilder();
        var s = ctx.Settings;
        ctx.Mutate(a =>
        {
            var o = a.Online;
            ulong now = ctx.UnixNow;
            bool changed = false;
            if (s.PushServerSwitches)
            {
                changed |= BattlePassTasks.Ensure(o, ctx.Config, now);
                var c = o.BattlePass.Collection;
                uint week = BattlePassTasks.WeekIndex(BattlePassTasks.WindowStart(o, now), now);
                foreach (var (index, list) in new[] { (0u, c.Daily), (week, c.Weekly.GetValueOrDefault(week) ?? []) })
                    foreach (var t in list)
                    {
                        if (t.Complete || BattlePassTasks.Progress(t.TaskId, match) is not { } p || p == 0) continue;
                        t.CurrentCount = (uint)Math.Min((ulong)t.CurrentCount + p, uint.MaxValue);
                        BattlePassTasks.ValueChanged(notify, index, t);
                        changed = true;
                    }
            }
            if (s.EventsAlwaysOn && match.Mode != 0)
            {
                var bp = o.BattlePass;
                bp.CounterValues[match.Mode] = bp.CounterValues.GetValueOrDefault(match.Mode) + 1;
                Progression.CounterChanged(notify, o, match.Mode, now);
                Progression.EliteAdd(o, Progression.EliteMatches, 1, now, notify);
                changed = true;
            }
            if (s.Handbook)
            {
                var h = o.BattlePass.Handbook;
                Progression.HandbookRoll(h, now);
                h.DailyCounters[2] = h.DailyCounters.GetValueOrDefault(2u) + 1;
                Progression.HandbookTaskChanged(notify, true, 2, h.DailyCounters[2]);
                changed = true;
            }
            return changed;
        });
        return notify.Pushes();
    }
}
