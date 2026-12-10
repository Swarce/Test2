using System.Text;
using Cnr.Core;
using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Notify;

namespace Cnr.Services.Online.Events;

/// <summary>
/// The events group's LoginExtraData fields (design §2.6): 18 specialBossStorage and 22 lightEventRecord while the
/// events are on (the getters return null without them and the handlers then skip their counter writes), 23
/// couponLimitCounter when an item was bought, 24 rechargeEventRecord while the events are on. An account that was never
/// migrated (SchemaVersion 0: no world login since this wave) emits nothing, like every other untouched feature. The ServerSwitches event
/// fields are written by <see cref="ServerSwitchesBuilder"/> (the single owner). Field numbers from the client's
/// descriptors. Expected; to be confirmed on a device.
/// </summary>
public sealed class EventLoginContributor : ILoginExtraContributor
{
    public const int FSpecialBossStorage = 18, FLightEventRecord = 22, FCouponLimitCounter = 23, FRechargeEventRecord = 24;

    public void Contribute(LocalAccount a, LoginContext ctx, FieldChunks fields)
    {
        var e = a.Online.Events;
        bool on = ctx.Settings.EventsAlwaysOn && a.Online.SchemaVersion >= 1;   // a never-migrated account emits nothing
        if (on)
        {
            fields.Len(FSpecialBossStorage, SpecialBossStorage(e.SpecialBoss, ctx.Now));
            fields.Len(FLightEventRecord, LightEventRecord(e.Light));
        }
        var limits = CouponLimitCounter(a, ctx);
        if (limits != null) fields.Len(FCouponLimitCounter, limits);
        if (on) fields.Len(FRechargeEventRecord, RechargeEventRecord(e));
    }

    /// <summary>SpecialBossStorage{1 name, 6 recordDay = today, 10 dailyItems, 11 dailyReceiveds map&lt;uint32, bool&gt;}
    /// (today's values; a stored record of another day reads as empty).</summary>
    public static byte[] SpecialBossStorage(SpecialBossState b, ulong now)
    {
        ulong today = Periods.DayStart(now);
        bool current = b.RecordDay == today;
        var w = new ProtoWriter();
        w.LenField(1, Encoding.UTF8.GetBytes(ServerSwitchesBuilder.SpecialBossName));
        w.OptVarint(6, today);
        if (current)
        {
            w.OptVarint(10, b.DailyItems);
            foreach (var t in b.DailyReceived.Distinct().OrderBy(x => x))
            {
                var en = new ProtoWriter();
                en.VarintField(1, t);
                en.VarintField(2, 1);
                w.LenField(11, en.ToArray());
            }
        }
        return w.ToArray();
    }

    /// <summary>LightEventRecord{1 name, 2 lighted, 3 hasSlotedCount, 4 lightedRewards packed, 5 limitedSlotedCount,
    /// 6 exchangeCounters map, 7 firstItems (pumpkins), 8 secondItems (crystals)}.</summary>
    public static byte[] LightEventRecord(LightEventState l)
    {
        var w = new ProtoWriter();
        w.LenField(1, Encoding.UTF8.GetBytes(ServerSwitchesBuilder.LightEventName));
        w.OptVarint(2, l.Lighted);
        w.OptVarint(3, l.HasSlotedCount);
        w.PackedUInt32(4, l.LightedRewards.Distinct().OrderBy(x => x).ToList());
        w.OptVarint(5, l.LimitedSlotedCount);
        CommonCodec.WriteU32Map(w, 6, l.ExchangeCounters);
        w.OptVarint(7, l.FirstItems);
        w.OptVarint(8, l.SecondItems);
        return w.ToArray();
    }

    /// <summary>
    /// CouponLimitCounter{1 refreshTime = DayStart(now), 2 limits map&lt;group, CouponGroupLimit{1 counters map&lt;name,
    /// uint32&gt;}&gt;}: per bought item with a limit, the count its limit compares with (all time, or the current day /
    /// week / month). Null when nothing counts.
    /// </summary>
    public static byte[]? CouponLimitCounter(LocalAccount a, LoginContext ctx)
    {
        var byGroup = new SortedDictionary<string, SortedDictionary<string, uint>>(StringComparer.Ordinal);
        foreach (var item in ctx.Config.CouponItems)
        {
            if (item.LimitType == CouponHandlers.LimitNone) continue;
            if (!a.Online.Events.CouponCounts.TryGetValue(CouponHandlers.CouponKey(item.Group, item.Name), out var c)) continue;
            uint n = CouponHandlers.CountFor(c, item.LimitType, ctx.Now);
            if (n == 0) continue;
            if (!byGroup.TryGetValue(item.Group, out var g)) byGroup[item.Group] = g = new(StringComparer.Ordinal);
            g[item.Name] = n;
        }
        if (byGroup.Count == 0) return null;
        var w = new ProtoWriter();
        w.OptVarint(1, Periods.DayStart(ctx.Now));
        foreach (var (group, names) in byGroup)
        {
            var gl = new ProtoWriter();
            foreach (var (name, n) in names)
            {
                var ce = new ProtoWriter();
                ce.LenField(1, Encoding.UTF8.GetBytes(name));
                ce.VarintField(2, n);
                gl.LenField(1, ce.ToArray());
            }
            var le = new ProtoWriter();
            le.LenField(1, Encoding.UTF8.GetBytes(group));
            le.LenField(2, gl.ToArray());
            w.LenField(2, le.ToArray());
        }
        return w.ToArray();
    }

    /// <summary>RechargeEventRecord{1 name, 2 counter, 3 received map&lt;uint32, bool&gt;}.</summary>
    public static byte[] RechargeEventRecord(EventState e)
    {
        var w = new ProtoWriter();
        w.LenField(1, Encoding.UTF8.GetBytes(EventTables.RechargeEventName));
        w.OptVarint(2, e.RechargeCounter);
        foreach (var t in e.RechargeReceived.Distinct().OrderBy(x => x))
        {
            var en = new ProtoWriter();
            en.VarintField(1, t);
            en.VarintField(2, 1);
            w.LenField(3, en.ToArray());
        }
        return w.ToArray();
    }
}

/// <summary>
/// Login alias 79 state of the FestivalGacha tab: CommonNotify <c>EventVIPNotice{1 startTime, 2 endTime, 3 details
/// EventVIP{1 name, 2 itemCount, 5 dailyRecord{1 createTime, 7 hasReceivedGift}, 42 tasks{10 counters}, 50
/// limitedCollections, 58 eventSlotCounter, 59 receivedGiftCount}, 4 vipTime 0}</c> (SetEventVip). Only while the events
/// are on; the window is the ServerSwitches event window.
/// </summary>
public sealed class EventVipNoticeSource : ILoginPushSource
{
    public const string NoticeName = "EventVIPNotice";

    public LoginPushSlot Slot => LoginPushSlot.CommonNotifyState;

    public List<KbePush> Pushes(LocalAccount a, LoginContext ctx, ServerNotifyBuilder notify)
    {
        if (ctx.Settings.EventsAlwaysOn)
            notify.Common(NoticeName, CommonCodec.Common(NoticeName), Notice(a.Online, ctx.Now));
        return [];
    }

    public static byte[] Notice(OnlineState o, ulong now)
    {
        var (s, e) = ServerSwitchesBuilder.Window(o.FeatureEpoch, now);
        var v = o.Events.Vip;
        ulong today = Periods.DayStart(now);
        var d = new ProtoWriter();
        d.LenField(1, Encoding.UTF8.GetBytes(ServerSwitchesBuilder.EventVipName));
        d.OptVarint(2, v.ItemCount);
        var daily = new ProtoWriter();
        daily.VarintField(1, today);
        daily.OptBool(7, v.DailyRecordDay == today && v.DailyGiftReceived);
        d.LenField(5, daily.ToArray());
        if (v.Tasks.Count > 0)
        {
            var t = new ProtoWriter();
            CommonCodec.WriteU32Map(t, 10, v.Tasks);
            d.LenField(42, t.ToArray());
        }
        CommonCodec.WriteU32Map(d, 50, v.LimitedCollections);
        d.OptVarint(58, v.EventSlotCounter);
        d.OptVarint(59, v.ReceivedGiftCount);
        var w = new ProtoWriter();
        w.VarintField(1, (uint)Math.Min(s, uint.MaxValue));
        w.VarintField(2, (uint)Math.Min(e, uint.MaxValue));
        w.LenField(3, d.ToArray());
        return w.ToArray();
    }
}

/// <summary>Login ConfigNotify 23 rechargeEventConfig{1 name, 2 supportVersion "", 3 startTime, 4 endTime, 5 gifts
/// map&lt;target, RewardList&gt;}: switches on the CumulativeRecharge tab (server-authored tiers). Only while the events
/// are on.</summary>
public sealed class RechargeConfigSource : ILoginPushSource
{
    public LoginPushSlot Slot => LoginPushSlot.RechargeConfig;

    public List<KbePush> Pushes(LocalAccount a, LoginContext ctx, ServerNotifyBuilder notify)
    {
        if (ctx.Settings.EventsAlwaysOn) notify.RechargeEventConfig(Config(a.Online.FeatureEpoch, ctx.Now));
        return [];
    }

    public static byte[] Config(ulong epoch, ulong now)
    {
        var (s, e) = ServerSwitchesBuilder.Window(epoch, now);
        var w = new ProtoWriter();
        w.LenField(1, Encoding.UTF8.GetBytes(EventTables.RechargeEventName));
        w.VarintField(3, (uint)Math.Min(s, uint.MaxValue));
        w.VarintField(4, (uint)Math.Min(e, uint.MaxValue));
        foreach (var (target, rewards) in EventTables.RechargeTiers)
        {
            var en = new ProtoWriter();
            en.VarintField(1, target);
            CommonCodec.WriteRewards(en, 2, rewards);
            w.LenField(5, en.ToArray());
        }
        return w.ToArray();
    }
}

/// <summary>
/// Event currencies (design §1.4): pumpkins (LightEventRecord.firstItems) and the Xmas event items (EventVIP.itemCount)
/// start at 1000 and get +500 at the first migration call of each UTC day, while the events are on. Idempotent by the
/// stored grant days.
/// </summary>
public sealed class EventDailySeeder : IOnlineSeeder
{
    public bool Seed(LocalAccount a, DateTimeOffset now, OnlineSettings settings)
    {
        if (!settings.EventsAlwaysOn) return false;
        ulong today = Periods.DayStart(now);
        var e = a.Online.Events;
        bool changed = false;
        if (e.Light.LastDailyGrant != today)
        {
            e.Light.FirstItems = Sat(e.Light.FirstItems, e.Light.LastDailyGrant == 0 ? EventTables.StartingPumpkins : EventTables.DailyPumpkins);
            e.Light.LastDailyGrant = today;
            changed = true;
        }
        if (e.Vip.LastDailyGrant != today)
        {
            e.Vip.ItemCount = Sat(e.Vip.ItemCount, e.Vip.LastDailyGrant == 0 ? EventTables.StartingEventItems : EventTables.DailyEventItems);
            e.Vip.LastDailyGrant = today;
            changed = true;
        }
        return changed;
    }

    private static uint Sat(uint a, uint b) => a > uint.MaxValue - b ? uint.MaxValue : a + b;
}
