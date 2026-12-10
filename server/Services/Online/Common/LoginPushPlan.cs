using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Notify;

namespace Cnr.Services.Online.Common;

/// <summary>The places in the login push order a feature can fill (design §1.8).</summary>
public enum LoginPushSlot
{
    /// <summary>Step 1: alias 29 onEnterGuildResult (+ alias 35 member list). Empty = today's -105 "no guild".</summary>
    Guild,
    /// <summary>CommonNotify state notifies (BattlePassTaskCollection, Handbook, EventVIPNotice, CandyTreasureBoxes,
    /// HomelandSpace), added to the alias 79 state batch after ServerSwitches.</summary>
    CommonNotifyState,
    /// <summary>TaskNotify, after the CommonNotify state.</summary>
    Tasks,
    /// <summary>ConfigNotify 23 rechargeEventConfig, after the TaskNotify.</summary>
    RechargeConfig,
}

/// <summary>
/// A feature's login pushes. For <see cref="LoginPushSlot.Guild"/> it returns the KBE pushes; for the alias 79 slots it
/// adds its notifies to the given builder (and returns nothing).
/// </summary>
public interface ILoginPushSource
{
    LoginPushSlot Slot { get; }
    List<KbePush> Pushes(LocalAccount a, LoginContext ctx, ServerNotifyBuilder notify);
}

/// <summary>
/// The delayed login task's pushes, in the exact order of design §1.8 (unit-testable; KbeListener only sends them):
/// 1. guild (alias 29 [+ 35]); 2. weapon replay (alias 17 per owned weapon); 3. alias 87 onSyncPlayerLogins;
/// 4. alias 26 onDailyContent; 5. alias 86 onSyncNewbieGiftPacks; 6. alias 79: one state batch (ServerSwitches,
/// CommonNotify state, TaskNotify, recharge config; split by size), then RemoveConfig "BattleSeason" last, in its own push
/// exactly as before this wave. The account passed in is the snapshot after the player-logins normalization.
/// Expected; to be confirmed on a device.
/// </summary>
public static class LoginPushPlan
{
    /// <summary>NewbieGiftPacks.version the client's growth-bonus table uses (baked tables 10 and 11; 11 is current).</summary>
    public const uint NewbieVersion = 11;

    /// <summary>Feature login sources. Each feature step appends ONE line here.</summary>
    public static readonly List<ILoginPushSource> Sources =
    [
        new BattlePass.BattlePassLoginSource(),
        new Events.EventVipNoticeSource(),
        new Events.RechargeConfigSource(),
        new Tasks.TaskLoginSource(),
        new Homeland.HomelandLoginSource(),
        new Guild.GuildLoginSource(),
    ];

    public static List<KbePush> Build(LocalAccount a, LoginContext ctx) => Build(a, ctx, Sources);

    public static List<KbePush> Build(LocalAccount a, LoginContext ctx, IReadOnlyList<ILoginPushSource> sources)
    {
        var pushes = new List<KbePush>();
        var scratch = new ServerNotifyBuilder();

        // 1. guild
        var guild = new List<KbePush>();
        foreach (var s in sources.Where(s => s.Slot == LoginPushSlot.Guild)) guild.AddRange(s.Pushes(a, ctx, scratch));
        if (guild.Count == 0)
            guild.Add(new KbePush(AvatarDef.Method_onEnterGuildResult,
                KbeMsg.EnterGuildResultArgs(AvatarDef.GuildNotInAnyResult, a.Online.LastLeftGuildTime)));
        pushes.AddRange(guild);

        // 2. weapon replay (warehouse refresh; see KbeListener for why)
        foreach (var wid in a.SystemWeapons)
            pushes.Add(new KbePush(AvatarDef.Res.BuySystemWeaponResult,
                KbeListener.BuySystemWeaponArgs(AvatarDef.SuccessCode, wid, a.WeaponLevels.GetValueOrDefault(wid)).ToArray()));

        // 3. daily login state (R-4)
        pushes.Add(new KbePush(AvatarDef.Method_onSyncPlayerLogins, PlayerLogins.SyncArgs(a)));

        // 4. daily limits
        pushes.Add(DailyContentPush(a.Online, ctx.Now));

        // 5. newbie gift packs (growth bonus)
        pushes.Add(new KbePush(AvatarDef.Method_onSyncNewbieGiftPacks, Blob(NewbieGiftPacks(a.Online))));

        // 6. alias 79: state batch, then the BattleSeason removal last (R-6)
        var notify = new ServerNotifyBuilder();
        if (ctx.Settings.PushServerSwitches)
            notify.ServerSwitches(ServerSwitchesBuilder.Build(a.Online.FeatureEpoch, ctx.Now, ctx.Settings));
        foreach (var slot in new[] { LoginPushSlot.CommonNotifyState, LoginPushSlot.Tasks, LoginPushSlot.RechargeConfig })
            foreach (var s in sources.Where(s => s.Slot == slot)) pushes.AddRange(s.Pushes(a, ctx, notify));
        pushes.AddRange(notify.Pushes());
        pushes.Add(new KbePush(AvatarDef.Method_onServerNotifyList, ServerNotifyCodec.BattleSeasonRemovedArgs()));
        return pushes;
    }

    /// <summary>DailyContent{1 createTime = DayStart(now), 4 dailyLimit map&lt;uint32, int32&gt;}: today's counters (none
    /// when the stored period is another day). 3 adsReward stays unset.</summary>
    public static byte[] DailyContent(OnlineState o, ulong now)
    {
        ulong day = Periods.DayStart(now);
        var w = new ProtoWriter();
        w.OptVarint(1, day);
        if (o.Daily.Stamp == day) CommonCodec.WriteI32Map(w, 4, o.Daily.Values);
        return w.ToArray();
    }

    /// <summary>Alias 26 onDailyContent(BLOB DailyContent).</summary>
    public static KbePush DailyContentPush(OnlineState o, ulong now)
        => new(AvatarDef.Method_onDailyContent, Blob(DailyContent(o, now)));

    /// <summary>NewbieGiftPacks{4 version, 5 hasReceived map&lt;uint32, bool&gt;} (packs 1 left empty: the newbie
    /// purchase window shows nothing).</summary>
    public static byte[] NewbieGiftPacks(OnlineState o)
    {
        var w = new ProtoWriter();
        w.VarintField(4, NewbieVersion);
        foreach (var level in o.Benefit.NewbieReceived.Distinct().OrderBy(x => x))
        {
            var e = new ProtoWriter();
            e.VarintField(1, level);
            e.VarintField(2, 1);
            w.LenField(5, e.ToArray());
        }
        return w.ToArray();
    }

    private static byte[] Blob(byte[] b)
    {
        var w = new KbeWriter();
        w.Blob(b);
        return w.ToArray();
    }
}
