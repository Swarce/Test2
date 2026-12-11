using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Cnr.Core;
using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Config;
using Cnr.Services.Online.Notify;
using Cnr.Services.Online.Rewards;
using Cnr.Services.Online.Social;
using Cnr.Services.Online.Weapons;

namespace Cnr.Tests;

/// <summary>
/// The online wave's shared infrastructure (online-full.md §1): periods and counters with a fake clock across a UTC midnight and
/// a Monday, the account RNG, the state migration and its idempotence, the login bytes of an untouched account, the
/// login frame budget, the refusal-table shape, the login push order, the ServerSwitches field set, the alias 79
/// splitting, the codec helpers and the listener wiring (registries, rollover push, match hooks). Synthetic data only;
/// the client behaviour these encode is expected, to be confirmed on a device.
/// </summary>
public sealed class OnlineFoundationTests
{
    private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

    /// <summary>Tuesday 2026-12-08 10:00:00 UTC.</summary>
    private const long T0 = 1_796_724_000;
    private const ulong Day0 = 1_796_688_000;    // its UTC midnight
    private const ulong Monday0 = 1_796_601_600;  // its week's Monday 00:00 UTC

    private sealed class TestClock(long unix) : IClock
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.FromUnixTimeSeconds(unix);
        public void Set(long unix) => Now = DateTimeOffset.FromUnixTimeSeconds(unix);
    }

    // ---- periods and counters ------------------------------------------------------------------------------

    [Fact]
    public void Periods_match_the_client_day_and_monday_week()
    {
        Assert.Equal(Day0, Periods.DayStart((ulong)T0));
        Assert.Equal(Monday0, Periods.WeekStart((ulong)T0));
        Assert.Equal(DayOfWeek.Monday, DateTimeOffset.FromUnixTimeSeconds((long)Monday0).DayOfWeek);
        Assert.Equal(Monday0 + Periods.Week, Periods.WeekStart(Monday0 + Periods.Week));         // Monday 00:00 starts a week
        Assert.Equal(Monday0, Periods.WeekStart(Monday0 + Periods.Week - 1));                     // Sunday 23:59:59 does not
    }

    [Fact]
    public void Daily_counters_reset_across_midnight_and_weekly_counters_across_monday()
    {
        var c = new PeriodCounters();
        ulong t = (ulong)T0;
        Assert.Equal(1, c.Add(DailyKeys.GuildSignIn, 1, t));
        Assert.Equal(0, c.TakeUpTo(DailyKeys.GuildSignIn, 1, 1, t));                    // cap 1 reached today
        Assert.Equal(30, c.TakeUpTo(DailyKeys.BattlePassPostMatchExp, 30, 50, t));
        Assert.Equal(20, c.TakeUpTo(DailyKeys.BattlePassPostMatchExp, 30, 50, t));      // only the remainder
        ulong beforeMidnight = Day0 + Periods.Day - 1, afterMidnight = Day0 + Periods.Day;
        Assert.Equal(50, c.Get(DailyKeys.BattlePassPostMatchExp, beforeMidnight));
        Assert.Equal(0, c.Get(DailyKeys.BattlePassPostMatchExp, afterMidnight));        // a new UTC day
        Assert.Equal(afterMidnight, c.Stamp);
        Assert.False(c.Roll(afterMidnight + 5));                                          // same day: nothing to drop

        var w = new PeriodCounters();
        Assert.Equal(3, w.Add(1, 3, (ulong)T0, weekly: true));
        Assert.Equal(3, w.Get(1, Monday0 + Periods.Week - 1, weekly: true));             // Sunday night: same week
        Assert.Equal(0, w.Get(1, Monday0 + Periods.Week, weekly: true));                 // Monday 00:00: reset
    }

    // ---- RNG -----------------------------------------------------------------------------------------------

    [Fact]
    public void Account_rng_is_splitmix64_over_seed_plus_counter_and_never_replays()
    {
        Assert.Equal(0xE220A8397B1DCDAFUL, AccountRng.Mix(0));                            // SplitMix64 reference output for state 0
        var s = new OnlineState { RngSeed = 42 };
        var first = AccountRng.Next(s);
        Assert.Equal(1UL, s.RngCounter);
        Assert.Equal(AccountRng.Mix(42), first);
        var s2 = new OnlineState { RngSeed = 42 };
        var seq1 = Enumerable.Range(0, 50).Select(_ => AccountRng.Below(s2, 7)).ToList();
        var s3 = new OnlineState { RngSeed = 42 };
        Assert.Equal(seq1, Enumerable.Range(0, 50).Select(_ => AccountRng.Below(s3, 7)).ToList());
        Assert.All(seq1, x => Assert.InRange(x, 0u, 6u));
        Assert.Equal(-1, AccountRng.Weighted(s3, [0, -3]));
        Assert.Equal(1, AccountRng.Weighted(s3, [0, 5, 0]));
        Assert.InRange(AccountRng.Range(s3, 9, 3), 3u, 9u);
        Assert.Matches("^[0-9a-f]{16}$", AccountRng.Secret(10_000_001));
        Assert.Equal(AccountRng.Secret(10_000_001), AccountRng.Secret(10_000_001));
        Assert.NotEqual(AccountRng.Secret(10_000_001), AccountRng.Secret(10_000_002));
    }

    // ---- migration and persistence ---------------------------------------------------------------------------

    [Fact]
    public void Migration_v0_to_v1_seeds_the_state_once_and_is_idempotent()
    {
        var a = new LocalAccount { AvatarId = 10_000_001, CreateTime = 1_790_000_000 };
        var settings = new OnlineSettings { RebuildModifierTopUp = 0, EventsAlwaysOn = false };   // daily seeders: WeaponsOnlineTests, BenefitEventsTests
        var now = DateTimeOffset.FromUnixTimeSeconds(T0);
        Assert.True(OnlineMigration.Run(a, now, settings));
        var o = a.Online;
        Assert.Equal(OnlineMigration.Current, o.SchemaVersion);
        Assert.Equal(AccountRng.SeedFor(10_000_001, 1_790_000_000), o.RngSeed);
        Assert.Equal(Monday0, o.FeatureEpoch);
        Assert.Equal(Day0, o.Benefit.RetainStart);
        Assert.Equal(8900u, o.BattlePass.Exp);
        Assert.True(o.BattlePass.GoldenUnlocked);
        Assert.Equal(1_000_000, o.Props.Coupons);

        var json = JsonSerializer.Serialize(o, AccountJson.Default.OnlineState);
        Assert.False(OnlineMigration.Run(a, now.AddDays(3), settings));                   // second run: nothing
        Assert.Equal(json, JsonSerializer.Serialize(a.Online, AccountJson.Default.OnlineState));

        // Per-login upkeep: the coupon refill below the threshold, and the epoch roll after one year.
        a.Online.Props.Coupons = 9_999;
        Assert.True(OnlineMigration.Login(a, now, settings));
        Assert.Equal(1_000_000, a.Online.Props.Coupons);
        Assert.False(OnlineMigration.Login(a, now, settings));
        Assert.True(OnlineMigration.Login(a, now.AddDays(400), settings));
        Assert.Equal(Periods.WeekStart((ulong)now.AddDays(400).ToUnixTimeSeconds()), a.Online.FeatureEpoch);
    }

    [Fact]
    public void Setting_the_date_back_before_the_epoch_and_restoring_it_keeps_the_battle_pass()
    {
        var a = new LocalAccount { AvatarId = 10_000_001, CreateTime = 1_790_000_000 };
        var settings = new OnlineSettings { RebuildModifierTopUp = 0, EventsAlwaysOn = false };
        var now = DateTimeOffset.FromUnixTimeSeconds(T0);
        Assert.True(OnlineMigration.Run(a, now, settings));
        a.Online.BattlePass.Exp = 12_345;
        a.Online.BattlePass.Received[2] = [1, 2];
        ulong epoch = a.Online.FeatureEpoch, season = a.Online.BattlePass.SeasonStart;
        Assert.Equal(Monday0, epoch);

        foreach (var t in new[] { now.AddDays(-30), now })   // the date set back past the epoch, then restored
        {
            OnlineMigration.Run(a, t, settings);
            OnlineMigration.Login(a, t, settings);
            Assert.Equal((epoch, season), (a.Online.FeatureEpoch, a.Online.BattlePass.SeasonStart));
            Assert.Equal(12_345u, a.Online.BattlePass.Exp);
            Assert.Equal([1u, 2u], a.Online.BattlePass.Received[2]);
        }
    }

    private sealed class FlagSeeder : IOnlineSeeder
    {
        public int Calls;
        public bool Seed(LocalAccount a, DateTimeOffset now, OnlineSettings settings)
        {
            Calls++;
            if (a.Online.Mail.SeededKeys.Contains("test-1")) return false;
            a.Online.Mail.SeededKeys.Add("test-1");
            return true;
        }
    }

    [Fact]
    public void A_seeder_added_later_reaches_an_already_migrated_account_once()
    {
        var a = new LocalAccount();
        var now = DateTimeOffset.FromUnixTimeSeconds(T0);
        OnlineMigration.Run(a, now, new OnlineSettings());
        var seeder = new FlagSeeder();
        OnlineMigration.Seeders.Add(seeder);
        try
        {
            Assert.True(OnlineMigration.Run(a, now, new OnlineSettings()));
            Assert.False(OnlineMigration.Run(a, now, new OnlineSettings()));
            Assert.Equal(2, seeder.Calls);
            Assert.Single(a.Online.Mail.SeededKeys, k => k == "test-1");
        }
        finally { OnlineMigration.Seeders.Remove(seeder); }
    }

    [Fact]
    public void Snapshot_deep_copies_the_online_state()
    {
        var a = new LocalAccount();
        a.Online.Weapons.Plates[45] = [7];
        a.Online.Props.TryCards[45] = new TryCard { Level = 2, Expire = 5 };
        a.Online.Guild = new Cnr.Services.Online.Guild.GuildState { Name = "Local" };
        var c = a.Snapshot();
        c.Online.Weapons.Plates[45].Add(9);
        c.Online.Props.TryCards[45].Level = 9;
        c.Online.Guild!.Name = "Other";
        Assert.Equal([7u], a.Online.Weapons.Plates[45]);
        Assert.Equal(2u, a.Online.Props.TryCards[45].Level);
        Assert.Equal("Local", a.Online.Guild.Name);
    }

    [Fact]
    public void A_save_without_the_online_object_loads_and_migrates_at_world_login()
    {
        var dir = TestData.TempDir();
        // A save as written before this wave: no "Online" member at all.
        File.WriteAllText(Path.Combine(dir, "accounts.json"),
            """{"Version":1,"NextId":10000002,"Accounts":[{"AccountId":10000001,"AvatarId":10000001,"AccountName":"tester","CreateTime":1790000000,"LastLoginTime":1790000000,"SystemSkins":[100]}]}""");
        var store = new AccountStore(dir, new TestClock(T0));
        Assert.Equal(0, store.Get(10_000_001)!.Online.SchemaVersion);
        var acc = store.ForWorld("tester");
        Assert.Equal(1, acc.Online.SchemaVersion);
        Assert.Equal([100u], acc.SystemSkins);
        Assert.Equal(1, new AccountStore(dir, new TestClock(T0)).Get(10_000_001)!.Online.SchemaVersion);   // persisted
    }

    [Fact]
    public void Untouched_account_login_bytes_change_only_by_the_listed_always_on_fields()
    {
        // A save written by this build and reloaded: the AvatarData of an account that never touched an online feature is
        // the base builder's bytes plus exactly the always-on fields: AvatarPropsData 34 coupons = 1,000,000 (the
        // migration's starting balance) and 35 rebuild modifiers (the daily top-up), and EquippedData 18 armorPlanInUse = 1
        // + 19 two empty armor plans (step 2: without them every armor equip is a client no-op); LoginExtraData gains only the step-3 event fields (TestData.EventsExtra).
        var dir = TestData.TempDir();
        var store = new AccountStore(dir, new TestClock(T0));
        var id = store.ForWorld("tester").AccountId;
        store.Mutate(id, a => { a.SystemWeapons.Add(45); a.SystemSkins.Add(100); a.UgcLimits[1] = 5; });
        var acc = new AccountStore(dir, new TestClock(T0)).ForWorld("tester");
        var ctx = LoginContext.Default((ulong)T0);
        byte[] full = AvatarDataBuilder.Build(acc, _ => (1, 1), ctx), baseBytes = AvatarDataBuilder.BuildBase(acc, _ => (1, 1));
        var expected = string.Concat(FieldChunks.Split(baseBytes).Items.Select(c =>
            c.Field == 3 ? TestData.MigratedHead : c.Field == 6 ? WithPlans(c.Raw) : Hex(c.Raw)));
        Assert.Equal(expected, Hex(full));
        Assert.Equal(Hex(LoginExtraDataBuilder.BuildClientRecord(acc, (ulong)T0)) + TestData.EventsExtra((ulong)T0), Hex(LoginExtraDataBuilder.Build(acc, ctx)));
        // An account that was never migrated (new LocalAccount) keeps the base bytes except the two armor-plan fields.
        var fresh = new LocalAccount();
        Assert.Equal(string.Concat(FieldChunks.Split(AvatarDataBuilder.BuildBase(fresh, WeaponGrades.For)).Items.Select(c => c.Field == 6 ? WithPlans(c.Raw) : Hex(c.Raw))),
            Hex(AvatarDataBuilder.Build(fresh)));
    }

    /// <summary>An EquippedData chunk (field 6) with the always-on 18/19 armor-plan fields appended.</summary>
    private static string WithPlans(byte[] raw)
    {
        var w = new ProtoWriter();
        w.LenField(6, [.. FieldChunks.Payload(raw), .. Convert.FromHexString(TestData.ArmorPlans)]);
        return Hex(w.ToArray());
    }

    [Fact]
    public void Login_frame_stays_under_56_KB_on_a_fully_populated_account()
    {
        var a = new LocalAccount { AvatarId = 10_000_001 };
        OnlineMigration.Run(a, DateTimeOffset.FromUnixTimeSeconds(T0), new OnlineSettings());
        var o = a.Online;
        for (uint i = 1; i <= 600; i++) { a.SystemWeapons.Add(i); a.WeaponLevels[i] = 30; o.Weapons.Plates[i] = [i, i + 1]; o.Weapons.Modifiers[i % 19] = 99; }
        for (uint i = 1; i <= 800; i++) { a.SystemSkins.Add(i); a.SystemWeaponSkins.Add(5000 + i); }
        for (uint i = 1; i <= 500; i++) { a.SystemArmors.Add(i); o.Props.ArmorInlayCards[1000 + i] = 3; o.Props.NewArmorInlayCards[1000 + i] = false; }
        for (uint i = 1; i <= 300; i++) { o.Props.WeaponInlayCards[i] = 5; o.Props.TryCards[i] = new TryCard { Level = 3, Expire = 1_800_000_000 }; }
        for (uint i = 1; i <= 200; i++) { a.UserIconFrames.Add(i); a.ChatBubbles.Add(i); o.Cosmetics.ChatPhizs.Add(i); o.Cosmetics.SystemMoulds.Add(i); }
        for (uint i = 1; i <= 100; i++) { o.Cosmetics.Sprays.Add(i); o.Cosmetics.HonorMedals.Add(i); o.Badges.Owned[i] = new() { Grade = 3, Durability = 100, Debris = 9 }; o.Props.DefenseModules[i] = 50; }
        for (uint i = 1; i <= 50; i++) { o.Weapons.Relations[i] = new WeaponRelation { Value = 5500, Received = [1, 2, 3, 4, 5] }; a.Records[i] = i; }
        foreach (var t in AvatarProfileCodec.UgcSeededTypes) a.UgcLimits[t] = 50;
        var datas = AvatarDataBuilder.Build(a, LoginContext.Default((ulong)T0));
        var extra = LoginExtraDataBuilder.Build(a, (ulong)T0);
        var args = new KbeWriter(); args.U64(a.AvatarId); args.U64((ulong)T0); args.Blob(datas); args.Blob(extra);
        var frame = KbeMsg.RemoteMethodCall(KbeListener.AvatarEid, true, AvatarDef.Method_onConnectInitSuccessNew, args.ToArray());
        // 56 KB: each system armor carries its three attributes (about 26 B, Online/Equip/ArmorReforge); the game has
        // fewer than 500 armors, and the frame limit is 64 KB.
        Assert.True(frame.Length < 56 * 1024, $"login frame {frame.Length} B");
        Assert.True(frame.Length > 20_000, "the synthetic account should be large");
    }

    [Fact]
    public void Login_frame_stays_under_the_KBE_limit_with_large_UGC_properties_and_a_config_backed_seed()
    {
        // The same populated account plus: every UGC slot used with properties at the per-file cap (online-full.md §1.5), and a
        // runtime config whose cosmetic tables make the ownership seed emit hundreds of ids per family (synthetic ids).
        var a = new LocalAccount { AvatarId = 10_000_001 };
        OnlineMigration.Run(a, DateTimeOffset.FromUnixTimeSeconds(T0), new OnlineSettings());
        var o = a.Online;
        for (uint i = 1; i <= 600; i++) { a.SystemWeapons.Add(i); a.WeaponLevels[i] = 30; o.Weapons.Plates[i] = [i, i + 1]; }
        for (uint i = 1; i <= 800; i++) { a.SystemSkins.Add(i); a.SystemWeaponSkins.Add(5000 + i); }
        for (uint i = 1; i <= 300; i++) a.SystemArmors.Add(i);
        foreach (var t in AvatarProfileCodec.UgcSeededTypes) a.UgcLimits[t] = 150;
        var big = new byte[Cnr.Services.Online.Ugc.UgcRules.MaxPropertyBytes];
        big[0] = 0xa2; big[1] = 0x01;                                   // field 20, length-delimited (synthetic)
        foreach (var t in new uint[] { 1, 2, 3, 7, 9, 12, 5, 8 })
            for (uint i = 1; i <= 40; i++)
                o.Ugc.Files.Add(new Cnr.Services.Online.Ugc.UgcFile { Type = t, Index = i, Property = big });
        var cfg = new GameConfig(null);
        foreach (var table in Enum.GetValues<CosmeticTable>())
            cfg.Preload<IReadOnlyList<IdRow>>(GameConfig.CosmeticTableName(table),
                Enumerable.Range(1, 400).Select(i => new IdRow((uint)(20_000 + i), false)).ToList());
        cfg.Preload<IReadOnlyDictionary<uint, ArmorInlayRow>>("armor_inlay",
            Enumerable.Range(1, 400).ToDictionary(i => (uint)(30_000 + i), i => new ArmorInlayRow((uint)(30_000 + i), 1)));
        cfg.Preload<IReadOnlyDictionary<uint, ChatPhizRow>>("chat_phiz",
            Enumerable.Range(1, 200).ToDictionary(i => (uint)(40_000 + i), i => new ChatPhizRow((uint)(40_000 + i), "pkg", true)));
        var ctx = new LoginContext((ulong)T0, cfg, new OnlineSettings());
        var datas = AvatarDataBuilder.Build(a, ctx);
        var extra = LoginExtraDataBuilder.Build(a, ctx);
        var args = new KbeWriter(); args.U64(a.AvatarId); args.U64((ulong)T0); args.Blob(datas); args.Blob(extra);
        var frame = KbeMsg.RemoteMethodCall(KbeListener.AvatarEid, true, AvatarDef.Method_onConnectInitSuccessNew, args.ToArray());
        // The UGC properties stay within their login budget, the seed is really there, and the frame fits with margin.
        var ugc = new ProtoWriter();
        AvatarProfileCodec.WriteUgcItems(ugc, a.UgcLimits, o.Ugc);
        Assert.True(ugc.ToArray().Length < Cnr.Services.Online.Ugc.UgcCodec.LoginPropertyBudget + 1024, $"ugcItems {ugc.ToArray().Length} B");
        Assert.Contains(TestData.Varint(20_400), Hex(datas));
        Assert.True(frame.Length < KbeListener.MaxPayload - 4096, $"login frame {frame.Length} B");
    }

    // ---- refusal table -------------------------------------------------------------------------------------

    /// <summary>The success shape of each refused kind's response (field 1), written by hand from the client's message
    /// classes for this test (not read from game files): "bool" = isSuccess, "enum" = code/errorCode with Success = 1,
    /// "envelope" = the CommonResponse.ErrorCode itself refuses.</summary>
    private static readonly Dictionary<string, string> Shapes = new()
    {
        ["TryEventWeaponRequest"] = "bool",
        ["GetEventWeaponDiscountRequest"] = "bool", ["TryMarketSpecialWeaponRequest"] = "bool", ["GetEventWeaponAfterEventRequest"] = "bool",
        ["SetSlotWeaponSSRequest"] = "enum", ["FreeTryWeaponByAdsRequest"] = "bool", ["BuyWeaponSkinRequest"] = "enum",
        ["ReceiveBattleSeasonProgressRewardsRequest"] = "bool", ["ReceiveBattleSeasonRankRewardsRequest"] = "bool",
        ["ExchangeItemRequest"] = "enum", ["RefreshExchangeItemsRequest"] = "bool", ["AddBattlePassEnergyPointRequest"] = "bool",
        ["WatchBattlePassTaskAdsRequest"] = "bool", ["ReceiveBattleSeasonAdsRewardsRequest"] = "bool", ["CSO_ReceiveBattleSeasonGiftRequest"] = "bool",
        ["BuyNewbieItemsRequest"] = "bool", ["ReceiveHeroBackGiftRequest"] = "bool", ["ReceiveCheckinGiftRequest"] = "bool",
        ["TakeWeekendGiftRequest"] = "bool", ["TakeWeekendFreeRewardsRequest"] = "bool", ["SignInEventVipRequest"] = "bool",
        ["ReceiveRechargeBenefitsRequest"] = "bool", ["GetGemBoostRewardsRequest"] = "bool", ["ReceiveIapPurchaseGiftRequest"] = "bool",
        ["UnlockPaybackEventRequest"] = "bool", ["PaybackReceiveRewardsRequest"] = "bool", ["WatchAdsOfGiftpackEventRequest"] = "bool",
        ["ReceiveWelcomeBackGiftRequest"] = "bool", ["MondayGiftRequest"] = "bool", ["HomeRewardRequest"] = "enum",
        ["FreeTriesRequest"] = "bool", ["ReceiveCostGiftboxRewardsRequest"] = "bool", ["UnsafeAddRewardsRequest"] = "bool",
        ["CSO_ReceiveLoginGiftRequest"] = "bool", ["TSReceiveNextLoginGiftRequest"] = "bool", ["GetEventFreeAssetsRequest"] = "enum",
        ["GetEvent567FreeItemRequest"] = "bool", ["ReceiveDailyFreeGiftsRequest"] = "enum", ["RunLightChaserRequest"] = "bool",
        ["WatchAdsOfLightChaserRequest"] = "bool", ["ExchangeLightChaserPointRequest"] = "bool", ["MoonLightEventReceiveRewardsRequest"] = "bool",
        ["SlotEventEnergyRequest"] = "bool", ["SlotLuckyMoneyRequest"] = "bool", ["RechargeEventEnergyRequest"] = "bool",
        ["GetEventItemByEnergyRequest"] = "bool", ["PurchaseMoonGiftRequest"] = "bool", ["LightEventReceiveTaskRewardsRequest"] = "bool",
        ["ReceiveEventVipTaskRewardsRequest"] = "bool", ["ReceiveEventVipSlotCountGiftRequest"] = "bool", ["BuyTimeLimitedPromotionRequest"] = "enum",
        ["LuckySlotsRequest"] = "enum", ["SlotSpecialBossRequest"] = "bool", ["SpecialBossWatchAdsRequest"] = "bool",
        ["LightEventSlotRequest"] = "bool", ["LightEventReceiveLightedRewardsRequest"] = "bool", ["LightEventExchangeRequest"] = "bool",
        ["LightEventDailyExchangeRequest"] = "bool", ["SpecialBossReceiveDailyRewardsRequest"] = "bool",
        ["ReceiveTimeLimitedGamesCompletionRewardsRequest"] = "bool", ["ReceiveTimeLimitedGamesDailyRewardRequest"] = "bool",
        ["ReceiveElectionRewardsRequest"] = "bool", ["SlotCandyTreasureBoxRequest"] = "enum", ["GuildSignInRequest"] = "enum",
        ["SpringTreeReceiveGuildGiftBoxRequest"] = "bool", ["SetGuildBattleTeamMatchRequest"] = "envelope",
    };

    [Fact]
    public void Refusal_table_entries_all_have_a_success_shaped_response_and_skip_the_excluded_kinds()
    {
        foreach (var e in RefusalTable.Entries)
        {
            Assert.True(Shapes.TryGetValue(e.Kind, out var shape), $"{e.Kind}: no shape in the hand list");
            if (shape == "envelope") Assert.NotEqual(1, e.EnvelopeErrorCode);
            else Assert.True(shape is "bool" or "enum");
            if (shape == "bool") Assert.Equal(0, e.FailureCode);                          // a bool refusal is an empty value
            Assert.DoesNotContain(e.Kind, RefusalTable.Excluded);
            Assert.EndsWith("Request", e.Kind);
            Assert.Equal(CommonCodec.Kbe(e.Kind[..^"Request".Length] + "Response"), e.ResponseTypeUrl);
        }
        Assert.Equal(Shapes.Count, RefusalTable.Entries.Count);
        Assert.Equal(RefusalTable.Entries.Count, RefusalTable.Entries.Select(e => e.Kind).Distinct().Count());
        foreach (var e in RefusalTable.TypedEmpty) Assert.DoesNotContain(e.Kind, Shapes.Keys);
    }

    [Fact]
    public void Every_refusal_table_row_is_reachable_through_the_default_registry()
    {
        // A row whose kind a feature handler claims is shadowed (the table is only the fallback) and dead text.
        var registry = CommonRegistry.Default();
        foreach (var e in RefusalTable.Entries.Concat(RefusalTable.TypedEmpty))
            Assert.True(registry.HandlerOf(e.Kind) is RefusalTable, $"{e.Kind} is claimed by {registry.HandlerOf(e.Kind)?.GetType().Name}");
    }

    [Fact]
    public void Refusal_replies_are_errorcode_1_plus_the_response_type_and_an_empty_or_failure_value()
    {
        var table = new RefusalTable();
        var ctx = new CommonCtx(1, null!, new TestClock(T0), GameConfig.Empty, new OnlineSettings());
        var r = table.Handle(ctx, "MondayGiftRequest", [])!;
        Assert.Equal("08011001" + "1a45" + "0a41" + Hex(Encoding.UTF8.GetBytes("type.googleapis.com/riovox.protocol.kbe.client.MondayGiftResponse")) + "1200",
            Hex(r.Envelope(1)));
        Assert.Null(table.Handle(ctx, "ReforgeArmorRequest", []));                            // answered by EquipHandlers
        Assert.Equal("0803", Hex(table.Handle(ctx, "SlotCandyTreasureBoxRequest", [])!.Value)); // Code.NotInEvent
        var m = table.Handle(ctx, "SetGuildBattleTeamMatchRequest", [])!;
        Assert.Equal(2, m.ErrorCode);
        Assert.StartsWith("08011002", Hex(m.Envelope(1)));
        Assert.Empty(table.Handle(ctx, "GetSystemWeaponPlatesLeftCountRequest", [])!.Value);  // neutral count 0
        Assert.Null(table.Handle(ctx, "EquipWeaponRequest", []));
    }

    private sealed class FakeHandler(string kind) : ICommonHandler
    {
        public IEnumerable<string> Kinds => [kind];
        public CommonReply? Handle(CommonCtx ctx, string k, byte[] body)
            => new(CommonCodec.ResponseFor(k), CommonCodec.OkBytes(), "fake ok")
            {
                Before = [new KbePush(AvatarDef.Method_onPropsChanged, RewardEngine.PropsChangedArgs(17, 1))],
                After = [new KbePush(AvatarDef.Method_onPropsChanged, RewardEngine.PropsChangedArgs(18, 2))],
            };
    }

    [Fact]
    public void A_feature_handler_takes_over_a_refused_kind_without_editing_the_table()
    {
        var reg = new CommonRegistry([new FakeHandler("MondayGiftRequest")], [new RefusalTable()]);
        Assert.IsType<FakeHandler>(reg.HandlerOf("MondayGiftRequest"));
        Assert.IsType<RefusalTable>(reg.HandlerOf("HomeRewardRequest"));
        Assert.Null(reg.HandlerOf("NoSuchRequest"));
        Assert.True(CommonRegistry.Default().Handles("MondayGiftRequest"));
    }

    // ---- codec ---------------------------------------------------------------------------------------------

    [Fact]
    public void Codec_writes_rewards_always_and_sign_extends_int32()
    {
        var w = CommonCodec.Ok();
        CommonCodec.WriteRewards(w, 2, []);
        Assert.Equal("08011200", Hex(w.ToArray()));                                     // empty rewards still present
        var n = new ProtoWriter();
        CommonCodec.WriteInt32(n, 1, -1);
        Assert.Equal("08ffffffffffffffffff01", Hex(n.ToArray()));                       // 10-byte varint
        var m = new ProtoWriter();
        CommonCodec.WriteI32Map(m, 1, new Dictionary<uint, int> { [2] = -1, [1] = 3 });
        Assert.Equal("0a0408011003" + "0a0d080210ffffffffffffffffff01", Hex(m.ToArray()));
        Assert.Equal(CommonCodec.Kbe("SkipAdsResponse"), CommonCodec.ResponseFor("SkipAdsRequest"));
        Assert.Equal("type.googleapis.com/riovox.protocol.task.client.ReceiveTaskRewardsResponse", CommonCodec.Task("ReceiveTaskRewardsResponse"));
        Assert.Equal(Hex(EquipCodec.CommonResponseSuccess(5, EquipCodec.EquipResponseType)),
            Hex(CommonCodec.Envelope(5, 1, EquipCodec.EquipResponseType, CommonCodec.OkBytes())));
    }

    // ---- AvatarData merge ----------------------------------------------------------------------------------

    private sealed class TestContributor : IAvatarDataContributor
    {
        public void Contribute(LocalAccount a, AvatarDataParts parts)
        {
            parts.Top.Varint(30 - 1, 7);                     // a top-level field between 26 and 31
            parts.Top.Varint(5 - 1, 1);                      // field 4 (records) goes before 5
            parts.Props.Varint(1, 3);                        // props 1 before props 2
            parts.Equipped.Varint(4, 9);                     // EquippedData 4 between 3 and 6
            parts.EquippedSkins = [0x0a, 0x04, 0x08, 0x64, 0x10, 0x01];
            parts.Weapon(45).Varint(5, 2);                   // WeaponExtraData 5 plateNumber
        }
    }

    [Fact]
    public void Contributions_merge_in_ascending_field_order_at_every_level()
    {
        var a = new LocalAccount { NickNameCards = 1 };
        a.SystemWeapons.Add(45);
        a.Records[3] = 1;
        OnlineContributors.All.Add(new TestContributor());
        try
        {
            var datas = AvatarDataBuilder.Build(a, _ => (1, 1));
            var top = FieldChunks.Split(datas).Items.Select(c => c.Field).ToList();
            Assert.Equal(top.OrderBy(f => f).ToList(), top);                              // canonical ascending order
            Assert.Contains(4, top); Assert.Contains(29, top);
            var weapon = Hex(FieldChunks.Split(datas).Items.First(c => c.Field == 1).Raw);
            Assert.Equal("0a0a082d1206080110012802", weapon);                             // {45: {grade 1, level 1, plate 2}}
            var props = Hex(FieldChunks.Payload(FieldChunks.Split(datas).Items.First(c => c.Field == 3).Raw));
            Assert.Equal("08031001", props);
            var eq = Hex(FieldChunks.Payload(FieldChunks.Split(datas).Items.First(c => c.Field == 6).Raw));
            Assert.Equal("0808" + "1200" + "1a060a040864100" + "1" + "2009" + TestData.ArmorPlans, eq); // skins replaced, 4 inserted, 18/19 always
        }
        finally { OnlineContributors.All.RemoveAt(OnlineContributors.All.Count - 1); }
    }

    // ---- notify builders -----------------------------------------------------------------------------------

    [Fact]
    public void ServerSwitches_field_set_is_pinned()
    {
        static List<int> Fields(byte[] b) => FieldChunks.Split(b).Items.Select(c => c.Field).ToList();
        var on = ServerSwitchesBuilder.Build(Monday0, (ulong)T0, new OnlineSettings());
        Assert.Equal([8, 9, 10, 11, 12, 22, 26, 27, 37, 59, 80, 81, 83, 84, 89, 90, 91, 92], Fields(on));
        var off = ServerSwitchesBuilder.Build(Monday0, (ulong)T0, new OnlineSettings { EventsAlwaysOn = false });
        Assert.Equal([8, 9, 10, 11, 12, 22], Fields(off));
        var all = ServerSwitchesBuilder.Build(Monday0, (ulong)T0, new OnlineSettings { Handbook = true, ThemeChests = true });
        Assert.Equal([8, 9, 10, 11, 12, 22, 26, 27, 37, 59, 64, 65, 80, 81, 83, 84, 89, 90, 91, 92, 99, 100], Fields(all));
        // 85-88 special boss and 94-97 light event: the Halloween DailyBattle / COCGacha tabs are removed (an unset
        // lightEventName hides both tabs and the home special-mode button).
        foreach (var never in new[] { 7, 16, 61, 71, 73, 74, 85, 86, 87, 88, 94, 95, 96, 97, 101, 102, 103, 104 }) Assert.DoesNotContain(never, Fields(all));

        var v = CommonCodec.Varints(on);
        ulong e = Monday0 + ServerSwitchesBuilder.WindowLength;
        Assert.Equal((32UL, Monday0, e), (v[8], v[9], v[10]));
        Assert.Equal((Monday0, e), (v[11], v[12]));
        Assert.Equal(1UL, v[22]);                                                         // isC2Open (inverted on arrival)
        Assert.Equal(Monday0 - Periods.Day, v[91]);                                       // Colee start strictly before now
        var strings = CommonCodec.ReadFields(on).Where(f => f.Wire == 2).ToDictionary(f => f.Field, f => f.Bytes);
        Assert.Equal("Xmas26Limited", Encoding.UTF8.GetString(strings[37]));
        Assert.Equal("IceFish2026", Encoding.UTF8.GetString(strings[89]));
        Assert.Equal("v18.6.0", Encoding.UTF8.GetString(strings[90]));
        Assert.Equal("0a1d" + Hex("xmas26_special_gift_box_daily"u8.ToArray()) + "1204" + Hex("true"u8.ToArray()), Hex(strings[59]));

        // The window rolls to the current week once it has passed.
        ulong later = Monday0 + ServerSwitchesBuilder.WindowLength + 3 * Periods.Day;
        Assert.Equal(Periods.WeekStart(later), ServerSwitchesBuilder.Window(Monday0, later).Start);

        // A window that starts in the future (the date was set back) stays where it is: moving it would start a new
        // battle-pass season and wipe the progress for good.
        ulong early = Monday0 - 30 * Periods.Day;
        Assert.Equal((Monday0, Monday0 + ServerSwitchesBuilder.WindowLength), ServerSwitchesBuilder.Window(Monday0, early));
        var st = new OnlineState { FeatureEpoch = Monday0 };
        Assert.False(ServerSwitchesBuilder.RollEpoch(st, early));
        Assert.Equal(Monday0, st.FeatureEpoch);
    }

    [Fact]
    public void Alias_79_builder_splits_large_batches_and_keeps_order()
    {
        var b = new ServerNotifyBuilder();
        for (int i = 0; i < 30; i++) b.Common("N" + i, CommonCodec.Common("X"), new byte[5_000]);
        var lists = b.Lists();
        Assert.True(lists.Count >= 3);
        Assert.All(lists, l => Assert.True(l.Length <= ServerNotifyBuilder.MaxListBytes));
        Assert.Equal(30, lists.Sum(l => FieldChunks.Split(l).Count));
        Assert.All(b.Pushes(), p => Assert.Equal(AvatarDef.Method_onServerNotifyList, p.Alias));
        // The existing RemoveConfig encoding is reproduced by the builder.
        Assert.Equal(Hex(ServerNotifyCodec.BattleSeasonRemovedArgs()), Hex(new ServerNotifyBuilder().RemoveConfig("BattleSeason").Pushes()[0].Args));
        Assert.Equal("0a0432020829", Hex(new ServerNotifyBuilder().Props(41).Lists()[0]));
    }

    // ---- login push plan -----------------------------------------------------------------------------------

    private sealed class Source(LoginPushSlot slot, Action<ServerNotifyBuilder>? addNotify = null, KbePush? push = null) : ILoginPushSource
    {
        public LoginPushSlot Slot => slot;
        public List<KbePush> Pushes(LocalAccount a, LoginContext ctx, ServerNotifyBuilder notify)
        {
            addNotify?.Invoke(notify);
            return push != null ? [push] : [];
        }
    }

    [Fact]
    public void Login_push_order_is_guild_weapons_logins_daily_newbie_then_alias_79_with_battle_season_last()
    {
        var a = new LocalAccount { AvatarId = 10_000_001 };
        a.SystemWeapons.AddRange([45, 380]);
        a.Online.Benefit.NewbieReceived.AddRange([3, 2]);
        a.Online.Daily.Add(DailyKeys.GuildSignIn, 1, (ulong)T0);
        var ctx = LoginContext.Default((ulong)T0);
        var plan = LoginPushPlan.Build(a, ctx, []);
        Assert.Equal(new byte[] { 29, 17, 17, 87, 26, 86, 79, 79 }, plan.Select(p => p.Alias).ToArray());
        Assert.Equal(Hex(KbeMsg.EnterGuildResultArgs(-105, 0)), Hex(plan[0].Args));
        Assert.Equal(Hex(ServerNotifyCodec.BattleSeasonRemovedArgs()), Hex(plan[^1].Args));
        // alias 26: DailyContent{1 createTime = Day0, 4 {1: 1}}
        Assert.Equal("0c000000" + "08" + "8091ddd806" + "22040801" + "1001", Hex(plan[4].Args));
        // alias 86: NewbieGiftPacks{4 version 11, 5 {2: true}, 5 {3: true}}
        Assert.Equal("0e000000" + "200b" + "2a0408021001" + "2a0408031001", Hex(plan[5].Args));

        // Feature sources: a guild replaces the -105, CommonNotify state follows ServerSwitches in the same batch.
        var guild = new KbePush(AvatarDef.Method_onEnterGuildResult, [1, 2, 3]);
        plan = LoginPushPlan.Build(a, ctx,
        [
            new Source(LoginPushSlot.Tasks, n => n.Tasks([0x20, 0x05])),
            new Source(LoginPushSlot.CommonNotifyState, n => n.Common("HomelandSpace", CommonCodec.Homeland("HomelandSpace"), [0x08, 0x01])),
            new Source(LoginPushSlot.Guild, push: guild),
        ]);
        Assert.Same(guild, plan[0]);
        var batch = plan[^2].Args;
        var list = FieldChunks.Split(batch[4..]).Items.Select(c => FieldChunks.Split(FieldChunks.Payload(c.Raw)).Items[0].Field).ToList();
        Assert.Equal([ServerNotifyBuilder.CaseConfig, ServerNotifyBuilder.CaseCommon, ServerNotifyBuilder.CaseTasks], list);

        // ServerSwitches off: no state batch at all, the RemoveConfig still last.
        plan = LoginPushPlan.Build(a, new LoginContext((ulong)T0, GameConfig.Empty, new OnlineSettings { PushServerSwitches = false }), []);
        Assert.Equal(new byte[] { 29, 17, 17, 87, 26, 86, 79 }, plan.Select(p => p.Alias).ToArray());
    }

    // ---- bots ----------------------------------------------------------------------------------------------

    [Fact]
    public void Bot_roster_has_16_distinct_neutral_bots()
    {
        Assert.Equal(16, BotRoster.All.Count);
        Assert.Equal(16, BotRoster.All.Select(b => b.Name).Distinct().Count());
        Assert.Equal(5, BotRoster.All[0].Level);
        Assert.Equal(60, BotRoster.All[^1].Level);
        Assert.All(BotRoster.All, b => { Assert.True(BotRoster.IsBot(b.Id)); Assert.Equal("CNRFPS_v18.6.0", b.PhotonVersion); Assert.Equal(1, b.State); });
        Assert.False(BotRoster.IsBot(10_000_001));
        Assert.Equal((ulong)T0 - 3600, BotRoster.All[0].LastLoginTime((ulong)T0));
        Assert.Equal("Bolt Fox", BotRoster.Get(BotRoster.BaseId)!.Name);
    }

    // ---- listener wiring (over the socket) -------------------------------------------------------------------

    private sealed class EchoMethod(ushort utype) : IKbeMethodHandler
    {
        public ushort Utype => utype;
        public KbeMethodResult Handle(KbeMethodCtx ctx, KbeReader args)
        {
            var w = new KbeWriter(); w.I32(AvatarDef.SuccessCode);
            return new KbeMethodResult("echo", new KbePush(AvatarDef.Method_onCancelMatchResult, w.ToArray()));
        }
    }

    private sealed class CountingHook : IMatchHook
    {
        public int Calls;
        public List<KbePush> OnMatchRecorded(MatchCtx ctx, ResultCodec.MatchResult match)
        {
            Calls++;
            ctx.Mutate(a => { a.Online.Daily.Add(99, 1, ctx.UnixNow); return true; });
            return [new KbePush(AvatarDef.Method_onPropsChanged, RewardEngine.PropsChangedArgs(19, (uint)match.Kills))];
        }
    }

    private static async Task<(TcpClient c, NetworkStream s)> Login(int port)
    {
        var c = new TcpClient();
        await c.ConnectAsync("127.0.0.1", port);
        var s = c.GetStream();
        await KbeHandshakeTests.SendVar(s, KbeMsg.Baseapp_hello, b => { b.Str("1.1.10"); b.Str("0.1.0"); b.Blob([]); });
        await KbeHandshakeTests.ReadVar(s);
        await KbeHandshakeTests.SendVar(s, KbeMsg.Baseapp_loginBaseapp, b => { b.Str("tester"); b.Str(""); });
        for (int i = 0; i < 4; i++) await KbeHandshakeTests.ReadVar(s);
        return (c, s);
    }

    private static async Task<byte> NextAlias(NetworkStream s)
    {
        var (id, r) = await KbeHandshakeTests.ReadVar(s);
        Assert.Equal(KbeMsg.Client_onRemoteMethodCall, id);
        r.I32();
        return r.U8();
    }

    private static Task SendCommon(NetworkStream s, ulong callId, string method, byte[] value)
        => KbeHandshakeTests.SendVar(s, KbeMsg.Base_onRemoteMethodCall, b =>
        {
            b.I32(1); b.U16(AvatarDef.Req.ReqCommonRequest);
            b.Blob(AvatarProfileTests.CommonRequest(callId, method, method, value));
        });

    [Fact]
    public async Task Listener_sends_before_reply_after_and_pushes_alias_26_first_after_a_midnight_rollover()
    {
        KbeListener.GuildInitDelayMs = 60_000;               // keep the delayed login task out of these frames
        var clock = new TestClock(T0);
        var store = new AccountStore(TestData.TempDir(), clock);
        var hook = new CountingHook();
        var online = new OnlineServices(GameConfig.Empty, new OnlineSettings(),
            new CommonRegistry([new FakeHandler("FakeKindRequest")], [new RefusalTable()]),
            new KbeMethodRegistry([new EchoMethod(AvatarDef.Req.ReqCancelMatch)]), [hook]);
        await using var kbe = new KbeListener(store, online);
        int port = kbe.Start("127.0.0.1", 0);
        var (c, s) = await Login(port);
        using (c)
        {
            await SendCommon(s, 1, "FakeKindRequest", []);
            Assert.Equal(AvatarDef.Method_onPropsChanged, await NextAlias(s));       // Before
            Assert.Equal(AvatarDef.Method_onCommonResponse, await NextAlias(s));     // the reply
            Assert.Equal(AvatarDef.Method_onPropsChanged, await NextAlias(s));       // After

            await SendCommon(s, 2, "MondayGiftRequest", []);                          // refusal-table kind
            Assert.Equal(AvatarDef.Method_onCommonResponse, await NextAlias(s));

            await KbeHandshakeTests.SendVar(s, KbeMsg.Base_onRemoteMethodCall, b => { b.I32(1); b.U16(AvatarDef.Req.ReqCancelMatch); });
            Assert.Equal(AvatarDef.Method_onCancelMatchResult, await NextAlias(s));  // base-method registry

            // A match: response, alias 42, the hook's push, then the BattleSeason removal; a resend runs no hook.
            var match = new ProtoWriter();
            var r = new ProtoWriter(); r.VarintField(1, 2); r.VarintField(4, 1); r.VarintField(5, 6); r.VarintField(16, 1_796_700_000);
            match.LenField(1, r.ToArray());
            await SendCommon(s, 3, "CompetitionResultRequest", match.ToArray());
            Assert.Equal(AvatarDef.Method_onCommonResponse, await NextAlias(s));
            Assert.Equal(AvatarDef.Method_onModeAchievementUpdate, await NextAlias(s));
            Assert.Equal(AvatarDef.Method_onPropsChanged, await NextAlias(s));
            Assert.Equal(AvatarDef.Method_onServerNotifyList, await NextAlias(s));
            await SendCommon(s, 4, "CompetitionResultRequest", match.ToArray());
            Assert.Equal(AvatarDef.Method_onCommonResponse, await NextAlias(s));
            Assert.Equal(1, hook.Calls);
            Assert.Equal(1, store.Get(10_000_001)!.Online.Daily.Values[99]);

            // Past UTC midnight: the next online request gets a fresh alias 26 (counters reset) before its reply.
            clock.Set((long)(Day0 + Periods.Day + 60));
            await SendCommon(s, 5, "FakeKindRequest", []);
            var (_, dc) = await KbeHandshakeTests.ReadVar(s);
            dc.I32();
            Assert.Equal(AvatarDef.Method_onDailyContent, dc.U8());
            Assert.Equal("08" + "80b4e2d806", Hex(dc.Blob()));                        // createTime = the new day, no counters
            Assert.Equal(AvatarDef.Method_onPropsChanged, await NextAlias(s));
            Assert.Equal(AvatarDef.Method_onCommonResponse, await NextAlias(s));
            Assert.Equal(AvatarDef.Method_onPropsChanged, await NextAlias(s));
            Assert.Empty(store.Get(10_000_001)!.Online.Daily.Values);
            await SendCommon(s, 6, "FakeKindRequest", []);                              // same day again: no alias 26
            Assert.Equal(AvatarDef.Method_onPropsChanged, await NextAlias(s));
        }
    }
}
