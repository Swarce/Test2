using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Notify;

namespace Cnr.Services.Online.Common;

/// <summary>The places in the login push order a feature can fill (online-full.md §1.5).</summary>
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
/// The delayed login task's pushes, in the exact order of online-full.md §1.5 (unit-testable; KbeListener only sends them):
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

    /// <summary>The whole plan: <see cref="GuildPushes"/>, <see cref="WeaponReplay"/>, then <see cref="StatePushes"/>.
    /// KbeListener sends the three parts separately (the guild release first, before any feature source runs).</summary>
    public static List<KbePush> Build(LocalAccount a, LoginContext ctx, IReadOnlyList<ILoginPushSource> sources)
    {
        var pushes = GuildPushes(a, ctx, sources);
        pushes.AddRange(WeaponReplay(a));
        pushes.AddRange(StatePushes(a, ctx, sources));
        return pushes;
    }

    /// <summary>The device-confirmed guild-init release: onEnterGuildResult(-105 "no guild", lastLeftGuildTime).</summary>
    public static KbePush DefaultGuildPush(LocalAccount a)
        => new(AvatarDef.Method_onEnterGuildResult,
            KbeMsg.EnterGuildResultArgs(AvatarDef.GuildNotInAnyResult, a.Online?.LastLeftGuildTime ?? 0));

    /// <summary>
    /// Step 1: the guild-init release (alias 29 [+ 35]). Each guild source is isolated (review LOGIN-1 / F2 / RT-1): one
    /// that throws is logged and skipped, and when no source supplies a push the -105 default goes out, so alias 29 is
    /// ALWAYS sent (it is what stops the lobby's ~30 s GuildInitStateChanged watchdog). A source's push list is taken
    /// only when it holds an alias 29, so a failed or half-built guild state can never leave the lobby waiting.
    /// </summary>
    public static List<KbePush> GuildPushes(LocalAccount a, LoginContext ctx, IReadOnlyList<ILoginPushSource> sources)
    {
        var guild = new List<KbePush>();
        foreach (var s in sources.Where(s => s.Slot == LoginPushSlot.Guild))
        {
            var got = FeatureGuard.Run($"login push source {FeatureGuard.Name(s)}",
                () => s.Pushes(a, ctx, new ServerNotifyBuilder()), null);
            if (got != null) guild.AddRange(got);
        }
        if (!guild.Any(p => p.Alias == AvatarDef.Method_onEnterGuildResult))
            guild.Insert(0, DefaultGuildPush(a));
        return guild;
    }

    /// <summary>Step 2: the weapon replay (warehouse refresh; see KbeListener for why): onBuySystemWeaponResult(200, id,
    /// storedLevel) per owned weapon.</summary>
    public static List<KbePush> WeaponReplay(LocalAccount a)
        => a.SystemWeapons.Select(wid => new KbePush(AvatarDef.Res.BuySystemWeaponResult,
            KbeListener.BuySystemWeaponArgs(AvatarDef.SuccessCode, wid, a.WeaponLevels.GetValueOrDefault(wid)).ToArray())).ToList();

    /// <summary>
    /// Steps 3-6: alias 87, 26, 86, then the alias 79 state batch and the BattleSeason removal last. Every step and every
    /// source is isolated (a throw is logged and only that step / source is skipped; a source's half-written notifies are
    /// discarded), and the BattleSeason removal (R-6) always goes out.
    /// </summary>
    public static List<KbePush> StatePushes(LocalAccount a, LoginContext ctx, IReadOnlyList<ILoginPushSource> sources)
    {
        var pushes = new List<KbePush>();
        void Step(string what, Func<KbePush> push)
        {
            var p = FeatureGuard.Run(what, push, null);
            if (p != null) pushes.Add(p);
        }

        // 3. daily login state (R-4)
        Step("login push alias 87 onSyncPlayerLogins", () => new KbePush(AvatarDef.Method_onSyncPlayerLogins, PlayerLogins.SyncArgs(a)));
        // 4. daily limits
        Step("login push alias 26 onDailyContent", () => DailyContentPush(a.Online, ctx.Now));
        // 5. newbie gift packs (growth bonus)
        Step("login push alias 86 onSyncNewbieGiftPacks", () => new KbePush(AvatarDef.Method_onSyncNewbieGiftPacks, Blob(NewbieGiftPacks(a.Online))));

        // 6. alias 79: state batch, then the BattleSeason removal last (R-6)
        var notify = new ServerNotifyBuilder();
        if (ctx.Settings.PushServerSwitches)
            FeatureGuard.Run("login push ServerSwitches",
                () => { var sw = ServerSwitchesBuilder.Build(a.Online.FeatureEpoch, ctx.Now, ctx.Settings); notify.ServerSwitches(sw); });
        foreach (var slot in new[] { LoginPushSlot.CommonNotifyState, LoginPushSlot.Tasks, LoginPushSlot.RechargeConfig })
            foreach (var s in sources.Where(s => s.Slot == slot))
            {
                // The source writes into its own builder; its notifies are kept only when it returns normally.
                var own = new ServerNotifyBuilder();
                var got = FeatureGuard.Run($"login push source {FeatureGuard.Name(s)}", () => s.Pushes(a, ctx, own), null);
                if (got == null) continue;
                pushes.AddRange(got);
                notify.AddFrom(own);
            }
        pushes.AddRange(FeatureGuard.Run("login push alias 79 state batch", () => notify.Pushes(), []));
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
