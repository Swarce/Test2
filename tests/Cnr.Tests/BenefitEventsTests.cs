using Cnr.Core;
using Cnr.Services;
using Cnr.Services.Account;
using Cnr.Services.Frontend;
using Cnr.Services.Kbe;
using Cnr.Services.Online.BattlePass;
using Cnr.Services.Online.Benefit;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Equip;
using Cnr.Services.Online.Config;
using Cnr.Services.Online.Events;
using Cnr.Services.Online.Notify;
using Cnr.Services.Online.Rewards;
using Xunit;

namespace Cnr.Tests;

/// <summary>
/// Step 3, online-full.md §3.5 / §3.6: the benefit (ads, free gifts, newbie, weekly retain, codes) and event (chests, coupons,
/// special offers, EventVIP, recharge; the removed Halloween light / special-boss events refused) handlers, the benefit / recall /api services and the
/// events' login state. Synthetic config rows only. The tests hold with or without the generated baked tables (they
/// compare against the same table accessors the handlers use, or check invariants). The client behaviour is expected,
/// to be confirmed on a device.
/// </summary>
public sealed class BenefitEventsTests
{
    private static string Hex(byte[] b) => OnlineKit.Hex(b);
    private const ulong Day = 86_400;
    private static readonly ulong Day0 = (ulong)OnlineKit.T0 / Day * Day;          // Tuesday 2026-12-08 00:00 UTC
    private static readonly ulong Monday = Day0 - Day;

    /// <summary>Field <paramref name="field"/> as a RewardList, always written (hex of tag + length + list).</summary>
    private static string RewardsField(int field, params Reward[] r)
    {
        var w = new ProtoWriter();
        CommonCodec.WriteRewards(w, field, r);
        return Hex(w.ToArray());
    }

    /// <summary>The rewards of a reply value (RewardList in <paramref name="field"/>).</summary>
    private static List<Reward> RewardsOf(byte[] value, int field = 2)
        => CommonCodec.ReadFields(value).Where(f => f.Field == field && f.Wire == 2).SelectMany(f => RewardList.Decode(f.Bytes)).ToList();

    private static ulong VarintOf(byte[] value, int field)
        => CommonCodec.ReadFields(value).Where(f => f.Field == field && f.Wire == 0).Select(f => f.Varint).LastOrDefault();

    private static byte[] Extra(OnlineKit k) => LoginExtraDataBuilder.Build(k.Acc, new LoginContext(Periods.Unix(k.Time.Now), k.Config, k.Settings));

    private static void NextDay(OnlineKit k, int days = 1) => k.Time.Now = k.Time.Now.AddDays(days);

    // ---- ads, free gifts -----------------------------------------------------------------------------------------

    [Fact]
    public void SkipAds_with_a_coupon_answers_the_record_and_the_balance_after_one_coupon()
    {
        var k = new OnlineKit();
        k.Common("EquipSprayRequest", w => w.VarintField(1, 5));                 // any handler: migrates the account
        var r = k.Common("SkipAdsRequest", w => { w.VarintField(1, 1); w.LenField(2, "SkipAds"u8.ToArray()); w.LenField(3, "21"u8.ToArray()); });
        // isSuccess, record{2 weeklyCounter 9999, 3 weekTime Monday}, coupons 999,999.
        string record = "108f4e18" + TestData.Varint(Monday);
        Assert.Equal("0801" + "12" + TestData.Varint((ulong)record.Length / 2) + record + "18bf843d", Hex(r.Value));
        Assert.Equal(999_999, k.Acc.Online.Props.Coupons);
        // Never 0: a balance of 1 refills to the starting value before the charge; kind Default charges nothing.
        k.Edit(a => a.Online.Props.Coupons = 1);
        Assert.EndsWith("18bf843d", Hex(k.Common("SkipAdsRequest", w => w.VarintField(1, 1)).Value));
        Assert.EndsWith("18bf843d", Hex(k.Common("SkipAdsRequest").Value));
        Assert.Equal(999_999, k.Acc.Online.Props.Coupons);
    }

    [Fact]
    public void Newbie_levels_grant_once_up_to_level_100_and_come_back_in_alias_86()
    {
        var k = new OnlineKit();
        var expected = BenefitHandlers.NewbieRewardsFor(5);
        var r = k.Common("ReceiveNewbieRewardsRequest", w => w.VarintField(1, 5));
        Assert.Equal("0801" + RewardsField(2, [.. expected]), Hex(r.Value));
        Assert.Empty(k.Common("ReceiveNewbieRewardsRequest", w => w.VarintField(1, 5)).Value);              // already received
        Assert.Empty(k.Common("ReceiveNewbieRewardsRequest", w => w.VarintField(1, 101)).Value);            // above level 100
        // The ad button doubles the nums.
        var doubled = Grants.Doubled(BenefitHandlers.NewbieRewardsFor(6));
        Assert.Equal("0801" + RewardsField(2, [.. doubled]), Hex(k.Common("ReceiveNewbieRewardsRequest", w => { w.VarintField(1, 6); w.VarintField(2, 1); }).Value));
        Assert.Equal([5u, 6u], k.Acc.Online.Benefit.NewbieReceived);
        // alias 86 NewbieGiftPacks{4 version 11, 5 hasReceived {5: true}, {6: true}}.
        Assert.Equal("200b" + "2a0408051001" + "2a0408061001", Hex(LoginPushPlan.NewbieGiftPacks(k.Acc.Online)));
    }

    [Fact]
    public void Newbie_fallback_without_the_generated_table_is_grade_stones()
    {
        if (NewbieRewards.IsAvailable) Assert.NotEmpty(BenefitHandlers.NewbieRewardsFor(10));
        else Assert.Equal("{type 28, num 50}", Assert.Single(BenefitHandlers.NewbieRewardsFor(10)).ToString());
    }

    [Fact]
    public void Daily_free_gift_is_one_bundle_per_key_per_day_and_mirrors_the_skin_debris()
    {
        var k = new OnlineKit();
        var r = k.Common("ReceiveDailyFreeGiftPackageRequest", w => w.VarintField(2, 59));
        Assert.Equal("0801" + RewardsField(2, [.. BenefitHandlers.DailyFreeGiftBundle()]), Hex(r.Value));
        Assert.Equal(30u, k.Acc.Online.Props.SkinDebris);
        // Skin debris (skipped by the client's AddRewards) refreshes through alias 46 onPropsChanged(19, 30) after the reply.
        var p = Assert.Single(r.After);
        Assert.Equal((AvatarDef.Method_onPropsChanged, "130000001e000000"), (p.Alias, Hex(p.Args)));
        Assert.Empty(k.Common("ReceiveDailyFreeGiftPackageRequest", w => w.VarintField(2, 59)).Value);      // same key, same day
        Assert.Equal("0801", Hex(k.Common("ReceiveDailyFreeGiftPackageRequest").Value)[..4]);               // key 0 counts as 50
        Assert.Equal(1, k.Acc.Online.Daily.Values[DailyKeys.FreeSupply]);
        Assert.Empty(k.Common("ReceiveDailyFreeGiftPackageRequest", w => w.VarintField(2, 50)).Value);
        NextDay(k);
        Assert.Equal("0801", Hex(k.Common("ReceiveDailyFreeGiftPackageRequest", w => w.VarintField(2, 59)).Value)[..4]);
    }

    [Fact]
    public void Ads_rewards_cap_at_five_a_day_and_slot_ads_grant_gift_boxes()
    {
        var k = new OnlineKit();
        for (int i = 0; i < BenefitHandlers.VideoSlotDailyCap; i++)
        {
            var r = k.Common("AdsRewardsRequest", w => w.VarintField(1, 31));
            Assert.Equal("0801", Hex(r.Value)[..4]);
            Assert.Single(RewardsOf(r.Value));
        }
        Assert.Equal("0802", Hex(k.Common("AdsRewardsRequest", w => w.VarintField(1, 31)).Value));          // UpLimit
        Assert.Equal("0803", Hex(k.Common("AdsRewardsRequest").Value));                                      // InvalidKey
        Assert.True(k.Acc.WeaponGradeStones >= 250);                                                         // no cards in the config: stones

        // isSuccess, rewards {GiftBox x5}, giftboxInBank 0 (absent).
        Assert.Equal("0801" + "1206" + "0a0408031005", Hex(k.Common("ReceiveAdsRewardsRequest").Value));
        k.Edit(a => a.Online.Props.GiftboxInBank = 7);
        Assert.Equal("0801" + "1206" + "0a0408031005" + "1807", Hex(k.Common("ReceiveAdsRewardsRequest", w => w.VarintField(1, 1)).Value));
    }

    [Fact]
    public void Free_vip_extends_social_vip_by_30_days_and_refuses_other_types()
    {
        var k = new OnlineKit();
        ulong t0 = (ulong)OnlineKit.T0, d30 = 30 * Day;
        Assert.Equal("0801" + "10" + TestData.Varint(d30) + "18" + TestData.Varint(t0 + d30),
            Hex(k.Common("FreeVipRequest", w => { w.VarintField(1, 2); w.VarintField(2, 2); }).Value));
        Assert.EndsWith("18" + TestData.Varint(t0 + 2 * d30), Hex(k.Common("FreeVipRequest", w => w.VarintField(1, 2)).Value));
        Assert.Equal("0802", Hex(k.Common("FreeVipRequest", w => w.VarintField(1, 1)).Value));
        // AvatarData 17 vips {2: expire}.
        Assert.Contains("8a01" + "08" + "0802" + "10" + TestData.Varint(t0 + 2 * d30), Hex(k.Login()));
    }

    [Fact]
    public void Rookie_free_gifts_grant_the_weapons_once_and_come_back_in_login_extra_11()
    {
        var k = new OnlineKit();
        var r = k.Common("ReceiveFreeGiftsRequest", w => w.VarintField(1, 3));
        Assert.Equal("0801" + RewardsField(2, new Reward(4, 1, 292, 1), new Reward(4, 1, 125, 1)), Hex(r.Value));
        Assert.Contains(292u, k.Acc.SystemWeapons);
        Assert.Contains(125u, k.Acc.SystemWeapons);
        Assert.Empty(k.Common("ReceiveFreeGiftsRequest", w => w.VarintField(1, 3)).Value);
        Assert.Empty(k.Common("ReceiveFreeGiftsRequest", w => w.VarintField(1, 4)).Value);
        Assert.Equal("5a0103", OnlineKit.Chunks(Extra(k), 11));
    }

    [Fact]
    public void Acknowledgements_and_the_time_fixer()
    {
        var k = new OnlineKit();
        Assert.Equal("1007", Hex(k.Common("RefreshTimeFixerRequest", w => w.VarintField(1, 7)).Value));    // enabled=false
        Assert.Equal("0801", Hex(k.Common("ReadXsollaPurchaseRequest").Value));
        Assert.Equal("0801", Hex(k.Common("AddAntiAddictionRechargedAmountRequest").Value));
        Assert.Equal("0801", Hex(k.Common("CompleteTimeLimitedGameRequest").Value));
        Assert.Empty(k.Common("MoonLightEventGetGlobalLightsRequest").Value);                                // value 0
    }

    [Fact]
    public void Watch_ads_for_gem_becomes_a_grant_with_a_reward_list_and_other_actions_keep_200()
    {
        var k = new OnlineKit();
        Action<KbeWriter> call(int action) => w => { w.I32(action); w.Unicode(""); w.I32(5); w.I32(0); w.I32(0); };
        // onCustomActionResultNew(200, 1, 5, RewardList{Gem x50}).
        var r = k.Method(AvatarDef.Req.NotifyCustomAction, call(1));
        var p = Assert.Single(r.Pushes);
        Assert.Equal((AvatarDef.Method_onCustomActionResultNew, "c8000000" + "01000000" + "05000000" + "06000000" + "0a0408021032"), (p.Alias, Hex(p.Args)));
        for (int i = 1; i < CustomActionMethod.WatchAdsForGemDailyCap; i++) k.Method(AvatarDef.Req.NotifyCustomAction, call(1));
        Assert.StartsWith("ffffffff", Hex(k.Method(AvatarDef.Req.NotifyCustomAction, call(1)).Pushes[0].Args));   // daily cap
        // Action 3 keeps its 200 with no rewards and persists records[6] = 1, as before.
        Assert.Equal("c8000000" + "03000000" + "05000000" + "00000000", Hex(k.Method(AvatarDef.Req.NotifyCustomAction, call(3)).Pushes[0].Args));
        Assert.Equal(1u, k.Acc.Records[6]);
    }

    /// <summary>The non-ad custom actions (moved here from the old AvatarProfileHandlers case): 200 with no rewards, and
    /// the record the client writes for the action is persisted (none for 27).</summary>
    [Fact]
    public void Custom_actions_reply_200_and_persist_the_client_record()
    {
        var k = new OnlineKit();
        // action 27 (FinishCustomBtnLayout), str "", extra 0 -> no record
        var p = Assert.Single(k.Method(AvatarDef.Req.NotifyCustomAction, w => { w.I32(27); w.Unicode(""); w.I32(0); w.I32(0); w.I32(0); }).Pushes);
        Assert.Equal((AvatarDef.Method_onCustomActionResultNew, "c8000000" + "1b000000" + "00000000" + "00000000"), (p.Alias, Hex(p.Args)));
        Assert.Empty(k.Acc.Records);
        // action 0 (rookie guide) -> records[3] = extra; action 31 -> records[0x13] = 1
        k.Method(AvatarDef.Req.NotifyCustomAction, w => { w.I32(0); w.Unicode(""); w.I32(5); w.I32(0); w.I32(0); });
        k.Method(AvatarDef.Req.NotifyCustomAction, w => { w.I32(31); w.Unicode("hi"); w.I32(0); w.I32(0); w.I32(0); });
        Assert.Equal(5u, k.Acc.Records[3]);
        Assert.Equal(1u, k.Acc.Records[0x13]);
    }

    // ---- chests ----------------------------------------------------------------------------------------------------

    [Fact]
    public void Common_slots_draw_count_items_persist_them_and_count_the_opens()
    {
        var k = new OnlineKit();
        k.Config.Preload<IReadOnlyDictionary<uint, SystemWeaponRow>>("system_weapon", new Dictionary<uint, SystemWeaponRow>
        {
            [45] = new(45, 1, 1, 1, []), [46] = new(46, 1, 1, 1, []),
        });
        var r = k.Common("CommonSlotsRequest", w => w.VarintField(2, 10));
        Assert.Equal(1UL, VarintOf(r.Value, 1));
        var got = RewardsOf(r.Value);
        Assert.Equal(10, got.Count);
        var a = k.Acc;
        foreach (var x in got.Where(x => x.Type == RewardEngine.Weapon)) Assert.Contains(x.ItemId, a.SystemWeapons);
        foreach (var x in got.Where(x => x.Type == RewardEngine.Armor)) Assert.Contains(x.ItemId, a.SystemArmors);
        Assert.Equal(1u, a.Records[ChestHandlers.RecordChestOpens]);
        // slotsIndexes: one pool position per draw.
        var idx = CommonCodec.ReadFields(r.Value).Single(f => f.Field == 5).Bytes;
        Assert.Equal(10, idx.Length);   // positions < 128 here (one byte each)
        // The free single draw: once a day (TimesLimit 3), records[1] unchanged, daily key 7 counted.
        Assert.Single(RewardsOf(k.Common("CommonSlotsRequest", w => { w.VarintField(1, 1); w.VarintField(2, 10); }).Value));
        Assert.Equal("0803", Hex(k.Common("CommonSlotsRequest", w => w.VarintField(1, 1)).Value));
        Assert.Equal(1u, k.Acc.Records[ChestHandlers.RecordChestOpens]);
        Assert.Equal(1, k.Acc.Online.Daily.Values[DailyKeys.FreeChest]);
    }

    [Fact]
    public void Chest_pool_skips_unrecovered_entries_and_prefers_unowned_items()
    {
        var pool = ChestPool.Usable([new Reward(4, 1, 0, 1), new Reward(4, 1, 45, 1), new Reward(28, 0)]);
        Assert.Equal(["{type 4, num 1, item 45, lv 1}", "{type 28, num 1}"], pool.Select(r => r.ToString()));
        var a = new LocalAccount();
        a.SystemWeapons.Add(45);
        int weapons = ChestPool.Draw(a, pool, 200).Count(p => p.Reward.Type == 4);
        Assert.InRange(weapons, 1, 60);                      // weight 1 vs 10: about 18 of 200
        Assert.Empty(ChestPool.Draw(a, [], 3));
    }

    [Fact]
    public void Custom_skin_entry_reward_grants_once_and_sets_record_21()
    {
        var k = new OnlineKit();
        uint stones = k.Acc.WeaponGradeStones;
        Assert.Equal("0801" + "1207" + "0a05081c10c801", Hex(k.Common("GetCustomSkinEntryRewardRequest").Value));
        Assert.Equal(1u, k.Acc.Records[ChestHandlers.RecordCustomSkinEntry]);
        Assert.Equal(stones + 200, k.Acc.WeaponGradeStones);
        Assert.Empty(k.Common("GetCustomSkinEntryRewardRequest").Value);
        Assert.Equal(stones + 200, k.Acc.WeaponGradeStones);
        Assert.Contains("22040815" + "1001", Hex(k.Login()));            // AvatarData 4 records {21: 1}
    }

    // ---- coupons ----------------------------------------------------------------------------------------------------

    private static OnlineKit CouponKit()
    {
        var k = new OnlineKit();
        k.Config.Preload<IReadOnlyList<CouponItemRow>>("AllCouponItemGroups",
        [
            new("FestivalPack/Test", "1", 60, [new Reward(44, 100)], 0, 0),
            new("FestivalPack/Test", "4", 600, [new Reward(44, 2500)], 1, 1),
            new("LimitedIAPPack/Test", "2", 60, [new Reward(3, 20), new Reward(2, 60)], 2, 3),
        ]);
        k.Common("EquipSprayRequest", w => w.VarintField(1, 5));                 // migrate: coupons 1,000,000, Xmas event items 1000
        return k;
    }

    private static Action<ProtoWriter> Buy(string group, string name, ulong gift = 0) => w =>
    {
        w.LenField(1, System.Text.Encoding.UTF8.GetBytes(group));
        w.LenField(2, System.Text.Encoding.UTF8.GetBytes(name));
        w.OptVarint(6, gift);
    };

    [Fact]
    public void Buy_item_with_coupon_charges_the_table_price_grants_and_enforces_limits()
    {
        var k = CouponKit();
        var r = k.Common("BuyItemWithCouponRequest", Buy("FestivalPack/Test", "1"));
        // code 1, coupons 999,940, rewards {EventVipItem 100}.
        Assert.Equal("0801" + "10" + TestData.Varint(999_940) + RewardsField(3, new Reward(44, 100)), Hex(r.Value));
        Assert.Equal(1100u, k.Acc.Online.Events.Vip.ItemCount);
        Assert.Equal(60u, k.Acc.Online.Events.RechargeCounter);
        // The recharge counter change goes out After the reply: CommonNotify OnRechargeEventCounterChanged{1 60}.
        var push = Assert.Single(r.After);
        Assert.Equal(AvatarDef.Method_onServerNotifyList, push.Alias);
        Assert.Contains(Hex("OnRechargeEventCounterChanged"u8.ToArray()), Hex(push.Args));
        Assert.EndsWith("1202083c", Hex(push.Args));

        Assert.Equal("0801", Hex(k.Common("BuyItemWithCouponRequest", Buy("FestivalPack/Test", "4")).Value)[..4]);
        Assert.Equal("0805", Hex(k.Common("BuyItemWithCouponRequest", Buy("FestivalPack/Test", "4")).Value));       // AllTime 1
        Assert.Equal("0802", Hex(k.Common("BuyItemWithCouponRequest", Buy("Nope", "1")).Value));
        Assert.Equal("0803", Hex(k.Common("BuyItemWithCouponRequest", Buy("FestivalPack/Test", "9")).Value));
        Assert.Equal("0807", Hex(k.Common("BuyItemWithCouponRequest", Buy("FestivalPack/Test", "1", gift: 42)).Value));
        // Daily 3: three buys, then CountLimited until the next day.
        for (int i = 0; i < 3; i++) Assert.Equal("0801", Hex(k.Common("BuyItemWithCouponRequest", Buy("LimitedIAPPack/Test", "2")).Value)[..4]);
        Assert.Equal("0805", Hex(k.Common("BuyItemWithCouponRequest", Buy("LimitedIAPPack/Test", "2")).Value));
        // LoginExtraData 23 CouponLimitCounter{1 refreshTime today, 2 {FestivalPack/Test: {4: 1}}, {LimitedIAPPack/Test: {2: 3}}}.
        string Entry(string g, string n, int c)
        {
            var ce = new ProtoWriter(); ce.LenField(1, System.Text.Encoding.UTF8.GetBytes(n)); ce.VarintField(2, (ulong)c);
            var gl = new ProtoWriter(); gl.LenField(1, ce.ToArray());
            var le = new ProtoWriter(); le.LenField(1, System.Text.Encoding.UTF8.GetBytes(g)); le.LenField(2, gl.ToArray());
            var w = new ProtoWriter(); w.LenField(2, le.ToArray()); return Hex(w.ToArray());
        }
        string limits = "08" + TestData.Varint(Day0) + Entry("FestivalPack/Test", "4", 1) + Entry("LimitedIAPPack/Test", "2", 3);
        Assert.Equal("ba01" + TestData.Varint((ulong)limits.Length / 2) + limits, OnlineKit.Chunks(Extra(k), 23));
        NextDay(k);
        Assert.Equal("0801", Hex(k.Common("BuyItemWithCouponRequest", Buy("LimitedIAPPack/Test", "2")).Value)[..4]);
        Assert.Equal("0805", Hex(k.Common("BuyItemWithCouponRequest", Buy("FestivalPack/Test", "4")).Value));
        // A short balance: NoEnoughCoupons, nothing charged.
        k.Edit(a => a.Online.Props.Coupons = 59);
        Assert.Equal("0804", Hex(k.Common("BuyItemWithCouponRequest", Buy("FestivalPack/Test", "1")).Value));
        Assert.Equal(59, k.Acc.Online.Props.Coupons);
    }

    private static Action<ProtoWriter> Product(string name, string info = "") => w =>
    {
        w.LenField(1, System.Text.Encoding.UTF8.GetBytes(name));
        w.OptString(2, info);
    };

    [Fact]
    public void Purchase_with_coupon_covers_offers_rebuild_cards_and_the_client_named_products()
    {
        var k = CouponKit();
        k.Config.Preload<IReadOnlyList<SpecialOfferRow>>(GameConfig.SpecialOfferTableName(SpecialOfferKind.Regular),
            [new(1, 8, [new Reward(28, 300)], 10, 0, 0, "specialoffer_a")]);
        var r = k.Common("PurchaseWithCouponRequest", Product("specialoffer_a", "so:1:8"));
        Assert.Equal("0801" + "10" + TestData.Varint(1_000_000 - CouponHandlers.PurchasePrice) + RewardsField(3, new Reward(28, 300)), Hex(r.Value));
        Assert.Equal("0802", Hex(k.Common("PurchaseWithCouponRequest", Product("specialoffer_a", "so:1:8")).Value));   // bought
        Assert.True(SpecialOffers.Purchased(k.Acc.Online.Events, 1, 8, Day0));

        r = k.Common("PurchaseWithCouponRequest", Product("WeaponRebuildCard:3"));
        Assert.EndsWith(RewardsField(3, new Reward(84, 10, 3)), Hex(r.Value));
        uint before = k.Acc.Online.Weapons.Modifiers.GetValueOrDefault(3u);
        k.Common("PurchaseWithCouponRequest", Product("WeaponRebuildCard:3"));
        Assert.Equal(before + 10, k.Acc.Online.Weapons.Modifiers[3]);

        // the client's own (productName, developerInfo) pairs (GemBoostWindow, SocialVipWindow, CraftVipWindow)
        Assert.EndsWith("1a00", Hex(k.Common("PurchaseWithCouponRequest", Product("specialoffer10dollar", "GrowthFund")).Value)); // empty rewards
        Assert.Equal(1u, k.Acc.Records[Progression.RecordGrowthFund]);
        k.Common("PurchaseWithCouponRequest", Product("socialpack"));
        Assert.Equal((uint)(OnlineKit.T0 + 30 * 86400), k.Acc.Online.Benefit.Vips[RewardEngine.VipSocial]);
        k.Common("PurchaseWithCouponRequest", Product("craftingvip7days"));
        k.Common("PurchaseWithCouponRequest", Product("craftingvip30days"));
        Assert.Equal((uint)(OnlineKit.T0 + 37 * 86400), k.Acc.Online.Benefit.Vips[CouponHandlers.VipUgc]);
        k.Common("PurchaseWithCouponRequest", Product("specialoffer3dollar", "GemBoost"));
        Assert.Equal((uint)(OnlineKit.T0 + CouponHandlers.GemBoostDays * 86400), k.Acc.Online.Benefit.Vips[CouponHandlers.VipGemBoost]);
        // substrings no longer match; the novice / rookie packs and unknown names are InvalidProduct, nothing charged
        Assert.Equal("0802", Hex(k.Common("PurchaseWithCouponRequest", Product("com.game.GrowthFund_1")).Value));
        Assert.Equal("0802", Hex(k.Common("PurchaseWithCouponRequest", Product("socialvip_30")).Value));
        Assert.Equal("0802", Hex(k.Common("PurchaseWithCouponRequest", Product("specialoffer3dollar", "Newbie2:2")).Value));
        Assert.Equal("0802", Hex(k.Common("PurchaseWithCouponRequest", Product("specialoffer3dollar", "MARKET_SPECIAL_2")).Value));
        Assert.Equal("0802", Hex(k.Common("PurchaseWithCouponRequest", Product("gems_pack_1")).Value));               // unknown
        // offer 100 + 2 rebuild cards 2x100 + growth fund 600 + social 300 + crafting 180 + 360 + GemBoost 180 (client prices)
        Assert.Equal(3u * CouponHandlers.PurchasePrice + 600 + 300 + 180 + 360 + 180, k.Acc.Online.Events.RechargeCounter);
        k.Edit(a => a.Online.Props.Coupons = 10);
        Assert.Equal("0803", Hex(k.Common("PurchaseWithCouponRequest", Product("WeaponRebuildCard:3")).Value));
    }

    [Fact]
    public void Purchase_with_coupon_sells_the_battle_credit_packs_as_energy_points()
    {
        var k = CouponKit();
        uint energy0 = k.Acc.Online.BattlePass.EnergyPoints;
        int coupons0 = k.Acc.Online.Props.Coupons;
        // the logged request: 'battlecreditsmiddle' with an empty developerInfo -> 2200 EnergyPoint (37) for 600 coupons
        var r = k.Common("PurchaseWithCouponRequest", Product("battlecreditsmiddle"));
        Assert.Equal("0801" + "10" + TestData.Varint((ulong)(coupons0 - 600)) + RewardsField(3, new Reward(37, 2200)), Hex(r.Value));
        Assert.Equal(energy0 + 2200, k.Acc.Online.BattlePass.EnergyPoints);
        Assert.Equal(coupons0 - 600, k.Acc.Online.Props.Coupons);
        Assert.Equal(600u, k.Acc.Online.Events.RechargeCounter);
        Assert.EndsWith(RewardsField(3, new Reward(37, 1000)), Hex(k.Common("PurchaseWithCouponRequest", Product("battlecreditssmall")).Value));
        Assert.EndsWith(RewardsField(3, new Reward(37, 4600)), Hex(k.Common("PurchaseWithCouponRequest", Product("battlecreditsbig")).Value));
        Assert.Equal(energy0 + 7800, k.Acc.Online.BattlePass.EnergyPoints);
        Assert.Equal(coupons0 - 2100, k.Acc.Online.Props.Coupons);
        // the family has exactly these three names; a near miss stays InvalidProduct
        Assert.Equal("0802", Hex(k.Common("PurchaseWithCouponRequest", Product("battlecreditslarge")).Value));
        // a balance below the pack's own price: NoEnoughCoupons, nothing granted or charged
        k.Edit(a => a.Online.Props.Coupons = 1199);
        Assert.Equal("0803", Hex(k.Common("PurchaseWithCouponRequest", Product("battlecreditsbig")).Value));
        Assert.Equal(1199, k.Acc.Online.Props.Coupons);
        Assert.Equal(energy0 + 7800, k.Acc.Online.BattlePass.EnergyPoints);
        Assert.Equal("0801", Hex(k.Common("PurchaseWithCouponRequest", Product("battlecreditsmiddle")).Value)[..4]);
        Assert.Equal(599, k.Acc.Online.Props.Coupons);
    }

    [Fact]
    public void Special_offers_fill_login_extra_8_per_day_and_mark_purchases()
    {
        var k = CouponKit();
        k.Config.Preload<IReadOnlyList<SpecialOfferRow>>(GameConfig.SpecialOfferTableName(SpecialOfferKind.Regular),
            [new(1, 8, [new Reward(28, 300)], 10, 0, 0, "so_a"), new(1, 9, [new Reward(28, 400)], 10, 0, 0, "so_b"),
             new(1, 10, [new Reward(28, 500)], 10, 101, 0, "so_c")]);                       // level 101+: never offered
        k.Config.Preload<IReadOnlyList<SpecialOfferRow>>(GameConfig.SpecialOfferTableName(SpecialOfferKind.Resupply), []);
        k.Config.Preload<IReadOnlyList<SpecialOfferRow>>(GameConfig.SpecialOfferTableName(SpecialOfferKind.Limited), []);
        var col = FieldChunks.Payload(FieldChunks.Split(Extra(k)).Items.Single(c => c.Field == 8).Raw);
        Assert.Equal(col, FieldChunks.Payload(FieldChunks.Split(Extra(k)).Items.Single(c => c.Field == 8).Raw));   // stable
        var regular = FieldChunks.Split(col).Items.Single();
        Assert.Equal(1, regular.Field);
        var packs = FieldChunks.Split(FieldChunks.Payload(regular.Raw));
        Assert.Equal("08" + TestData.Varint(Day0 + 2 * Day + 3600), Hex(packs.Items[0].Raw));          // expireTime
        var ids = packs.Items.Where(c => c.Field == 2).Select(c => (uint)VarintOf(FieldChunks.Payload(c.Raw), 1)).ToList();
        Assert.NotEmpty(ids);
        Assert.DoesNotContain(10u, ids);
        uint id = ids[0];
        var pack = FieldChunks.Payload(packs.Items.First(c => c.Field == 2).Raw);
        Assert.Contains(Hex(System.Text.Encoding.UTF8.GetBytes($"so:1:{id}")), Hex(pack));
        Assert.Equal(0UL, VarintOf(pack, 3));

        Assert.Equal("0801", Hex(k.Common("PurchaseWithCouponRequest", Product("x", $"so:1:{id}")).Value)[..4]);
        var after = FieldChunks.Split(FieldChunks.Payload(FieldChunks.Split(FieldChunks.Payload(FieldChunks.Split(Extra(k)).Items.Single(c => c.Field == 8).Raw)).Items.Single().Raw));
        Assert.Equal(1UL, VarintOf(FieldChunks.Payload(after.Items.First(c => c.Field == 2).Raw), 3));        // hasPurchased
        // RefreshSpecialOfferCollection answers the same collection in field 1.
        var refresh = k.Common("RefreshSpecialOfferCollectionRequest");
        Assert.Equal(Hex(FieldChunks.Payload(FieldChunks.Split(Extra(k)).Items.Single(c => c.Field == 8).Raw)), Hex(FieldChunks.Payload(refresh.Value)));
        // No config: no field 8.
        var empty = new OnlineKit();
        Assert.False(FieldChunks.Split(Extra(empty)).Has(8));
        Assert.Empty(empty.Common("RefreshSpecialOfferCollectionRequest").Value);
    }

    // ---- removed Halloween events (COCGacha light event, DailyBattle special boss) -------------------------------------

    [Fact]
    public void Removed_halloween_event_kinds_are_clean_refusals_and_touch_nothing()
    {
        var k = CouponKit();
        var before = Hex(Extra(k));
        foreach (var kind in new[]
        {
            "LightEventSlotRequest", "LightEventReceiveLightedRewardsRequest", "LightEventExchangeRequest",
            "LightEventDailyExchangeRequest", "SpecialBossReceiveDailyRewardsRequest",
        })
        {
            var r = k.Common(kind, w => w.VarintField(1, 1));
            Assert.Equal(1, r.ErrorCode);                                             // answered: the spinner closes
            Assert.Equal(CommonCodec.ResponseFor(kind), r.TypeUrl);
            Assert.Empty(r.Value);                                                    // isSuccess = false, no rewards
            Assert.Empty(r.After);
        }
        Assert.Equal(before, Hex(Extra(k)));
        // No match hook counts special-boss daily items any more.
        Assert.DoesNotContain(OnlineHandlers.MatchHooks, h => h.GetType().Name.Contains("SpecialBoss"));
    }

    [Fact]
    public void Login_extra_data_never_carries_the_special_boss_or_light_event_records()
    {
        var k = CouponKit();
        NextDay(k);
        var fields = FieldChunks.Split(Extra(k));
        Assert.False(fields.Has(18));                                                 // specialBossStorage
        Assert.False(fields.Has(22));                                                 // lightEventRecord
        Assert.True(fields.Has(24));                                                  // rechargeEventRecord stays
    }

    [Fact]
    public void Saves_with_the_removed_event_state_still_load()
    {
        // A save written before the removal: Online.Events still holds Light / SpecialBoss (synthetic values).
        var dir = TestData.TempDir();
        File.WriteAllText(Path.Combine(dir, "accounts.json"), """
            {"Version": 1, "NextId": 10000002, "Accounts": [{"AccountId": 10000001, "AccountName": "synthetic",
              "Online": {"Events": {
                "Light": {"FirstItems": 1500, "SecondItems": 30, "Lighted": 12, "LightedRewards": [0], "ExchangeCounters": {"1": 2}, "LastDailyGrant": 1},
                "Vip": {"ItemCount": 777},
                "SpecialBoss": {"RecordDay": 1, "DailyItems": 4, "DailyReceived": [3]},
                "RechargeCounter": 60}}}]}
            """);
        var store = new AccountStore(dir, new SystemClock());
        var acc = store.Get(10000001)!;
        Assert.Equal(777u, acc.Online.Events.Vip.ItemCount);
        Assert.Equal(60u, acc.Online.Events.RechargeCounter);
    }

    // ---- EventVIP (FestivalGacha) ------------------------------------------------------------------------------------

    [Fact]
    public void Festival_gacha_counts_draws_and_the_exchange_spends_event_items()
    {
        var k = CouponKit();
        var r = k.Common("SlotEventVipRequest", w => w.VarintField(1, 1));
        Assert.Single(RewardsOf(r.Value));
        Assert.Equal(1UL, VarintOf(r.Value, 3));
        Assert.Equal(1, k.Acc.Online.Daily.Values[DailyKeys.FestivalGachaFree]);
        Assert.Equal(11UL, VarintOf(k.Common("SlotEventVipRequest", w => w.VarintField(1, 10)).Value, 3));
        Assert.Equal(1000u, k.Acc.Online.Events.Vip.ItemCount);                                       // never spent by draws

        r = k.Common("BuyEventVipCollectionRequest", w => w.VarintField(1, 2));
        Assert.Equal("0801" + RewardsField(2, EventTables.CollectionReward(2)) + "18" + TestData.Varint(900), Hex(r.Value));
        for (int i = 1; i < EventTables.CollectionLimit; i++) k.Common("BuyEventVipCollectionRequest", w => w.VarintField(1, 2));
        Assert.Equal("0804", Hex(k.Common("BuyEventVipCollectionRequest", w => w.VarintField(1, 2)).Value));    // CountLimited
        k.Edit(a => a.Online.Events.Vip.ItemCount = 99);
        Assert.Equal("0802", Hex(k.Common("BuyEventVipCollectionRequest", w => w.VarintField(1, 3)).Value));    // PropsNotEnough

        Assert.Equal("0801" + "1007", Hex(k.Common("AddEventVipTaskCounterRequest", w => { w.VarintField(1, 3); w.VarintField(2, 7); }).Value));
        Assert.Equal("0801" + "1009", Hex(k.Common("AddEventVipTaskCounterRequest", w => { w.VarintField(1, 3); w.VarintField(2, 2); }).Value));
    }

    [Fact]
    public void Daily_gift_box_opens_once_a_day()
    {
        var k = CouponKit();
        var r = k.Common("ReceiveEventGiftRecordsRequest");
        Assert.Equal(1UL, VarintOf(r.Value, 1));
        Assert.True(RewardsOf(r.Value).Count >= 2);
        Assert.Empty(k.Common("ReceiveEventGiftRecordsRequest").Value);
        NextDay(k);
        Assert.Equal(1UL, VarintOf(k.Common("ReceiveEventGiftRecordsRequest").Value, 1));
        Assert.Equal(2u, k.Acc.Online.Events.Vip.ReceivedGiftCount);
    }

    [Fact]
    public void Event_items_start_at_1000_and_top_up_500_once_a_day()
    {
        var k = CouponKit();
        var e = k.Acc.Online.Events;
        Assert.Equal(1000u, e.Vip.ItemCount);
        k.Common("EquipSprayRequest", w => w.VarintField(1, 5));
        Assert.Equal(1000u, k.Acc.Online.Events.Vip.ItemCount);
        NextDay(k);
        k.Common("EquipSprayRequest", w => w.VarintField(1, 5));
        k.Common("EquipSprayRequest", w => w.VarintField(1, 5));
        e = k.Acc.Online.Events;
        Assert.Equal(1500u, e.Vip.ItemCount);
        // Events off: no grant.
        var off = new LocalAccount { AvatarId = 7 };
        OnlineMigration.Run(off, k.Time.Now, new OnlineSettings { EventsAlwaysOn = false });
        Assert.Equal(0u, off.Online.Events.Vip.ItemCount);
    }

    // ---- recharge ------------------------------------------------------------------------------------------------

    [Fact]
    public void Recharge_tiers_open_with_coupon_spending()
    {
        var k = CouponKit();
        Assert.Empty(k.Common("RechargeEventReceiveRewardsRequest", w => w.VarintField(1, 60)).Value);
        k.Common("BuyItemWithCouponRequest", Buy("FestivalPack/Test", "1"));                                // 60 coupons
        var tier = EventTables.RechargeTiers[0];
        Assert.Equal("0801" + RewardsField(2, tier.Rewards), Hex(k.Common("RechargeEventReceiveRewardsRequest", w => w.VarintField(1, 60)).Value));
        Assert.Empty(k.Common("RechargeEventReceiveRewardsRequest", w => w.VarintField(1, 60)).Value);
        Assert.Empty(k.Common("RechargeEventReceiveRewardsRequest", w => w.VarintField(1, 61)).Value);    // no such tier
        // LoginExtraData 24 RechargeEventRecord{1 "Recharge26", 2 counter 60, 3 {60: true}}.
        Assert.Equal("c201" + "14" + "0a0a52656368617267653236" + "103c" + "1a04083c1001", OnlineKit.Chunks(Extra(k), 24));
    }

    [Fact]
    public void Recharge_tiers_are_the_clients_six_baked_rows_and_pay_their_items()
    {
        // CumulativeRechargeEventCtrl::CreateTiers / .cctor (polish tier 1, A2): 60 / 300 / 900 / 1600 / 2800 / 3888.
        Assert.Equal([60u, 300u, 900u, 1600u, 2800u, 3888u], EventTables.RechargeTiers.Select(t => t.Target));
        var k = CouponKit();
        // an old save: counter reached, and an old (never-matching) tier 980 already in the received set
        k.Edit(a => { a.Online.Events.RechargeCounter = 3888; a.Online.Events.RechargeReceived.Add(980); });
        Assert.Empty(k.Common("RechargeEventReceiveRewardsRequest", w => w.VarintField(1, 980)).Value);   // no such tier any more
        foreach (var (target, rewards) in EventTables.RechargeTiers)
        {
            var r = k.Common("RechargeEventReceiveRewardsRequest", w => w.VarintField(1, target));
            Assert.StartsWith("0801", Hex(r.Value));
            if (target < 3888) Assert.Equal("0801" + RewardsField(2, rewards), Hex(r.Value));   // the armor also carries its attributes
            Assert.Empty(k.Common("RechargeEventReceiveRewardsRequest", w => w.VarintField(1, target)).Value);   // already received
        }
        var acc = k.Acc;
        Assert.Contains(169u, acc.UserIconFrames);                       // 900: the frame
        Assert.Contains(67u, acc.Online.Cosmetics.Sprays);               // 1600: the spray
        Assert.Contains(17u, acc.Online.Cosmetics.BackgroundFrames);     // 2800: the background frame
        Assert.Contains(446u, acc.SystemArmors);                          // 3888: the armor
        Assert.Equal([60u, 300u, 900u, 980u, 1600u, 2800u, 3888u], acc.Online.Events.RechargeReceived.Order());
        // the pushed ConfigNotify 23 carries the same six targets
        var cfg = RechargeConfigSource.Config(acc.Online.FeatureEpoch, (ulong)OnlineKit.T0);
        var targets = FieldChunks.Split(cfg).Items.Where(c => c.Field == 5)
            .Select(c => CommonCodec.Varints(FieldChunks.Payload(c.Raw)).GetValueOrDefault(1)).ToList();
        Assert.Equal([60ul, 300ul, 900ul, 1600ul, 2800ul, 3888ul], targets);
    }

    [Fact]
    public void Recharge_tier_below_the_counter_is_refused()
    {
        var k = CouponKit();
        k.Edit(a => a.Online.Events.RechargeCounter = 899);
        Assert.Empty(k.Common("RechargeEventReceiveRewardsRequest", w => w.VarintField(1, 900)).Value);
        Assert.Equal("0801" + RewardsField(2, EventTables.RechargeTiers[1].Rewards), Hex(k.Common("RechargeEventReceiveRewardsRequest", w => w.VarintField(1, 300)).Value));
        Assert.DoesNotContain(169u, k.Acc.UserIconFrames);
    }

    // ---- login pushes ------------------------------------------------------------------------------------------------

    [Fact]
    public void Login_pushes_carry_event_vip_notice_and_the_recharge_config()
    {
        var k = CouponKit();
        k.Common("SlotEventVipRequest", w => w.VarintField(1, 1));
        var o = k.Acc.Online;
        ulong now = (ulong)OnlineKit.T0;
        var (s, e) = ServerSwitchesBuilder.Window(o.FeatureEpoch, now);
        // EventVIPNotice{1 S, 2 E, 3 EventVIP{1 "Xmas26Limited", 2 itemCount 1000, 5 dailyRecord{1 today}, 58 counter 1}}.
        string vip = "0a0d" + Hex("Xmas26Limited"u8.ToArray()) + "10e807" + "2a06" + "08" + TestData.Varint(Day0) + "d00301";
        string notice = "08" + TestData.Varint(s) + "10" + TestData.Varint(e) + "1a" + TestData.Varint((ulong)vip.Length / 2) + vip;
        Assert.Equal(notice, Hex(EventVipNoticeSource.Notice(o, now)));
        var cfg = Hex(RechargeConfigSource.Config(o.FeatureEpoch, now));
        Assert.StartsWith("0a0a52656368617267653236" + "18" + TestData.Varint(s) + "20" + TestData.Varint(e) + "2a", cfg);

        var plan = LoginPushPlan.Build(k.Acc, new LoginContext(now, k.Config, k.Settings));
        var batch = plan.Where(p => p.Alias == AvatarDef.Method_onServerNotifyList).Select(p => Hex(p.Args)).ToList();
        Assert.Contains(batch, b => b.Contains(Hex("EventVIPNotice"u8.ToArray())) && b.Contains(notice) && b.Contains(cfg));
        // Events off: neither.
        var off = LoginPushPlan.Build(k.Acc, new LoginContext(now, k.Config, new OnlineSettings { EventsAlwaysOn = false }));
        Assert.DoesNotContain(off.Select(p => Hex(p.Args)), b => b.Contains(Hex("EventVIPNotice"u8.ToArray())) || b.Contains(Hex("Recharge26"u8.ToArray())));
    }

    [Fact]
    public void Every_kind_answers_a_malformed_body_with_its_response_type()
    {
        var k = new OnlineKit();
        var reg = CommonRegistry.Default();
        foreach (var h in new ICommonHandler[] { new BenefitHandlers(), new ChestHandlers(), new CouponHandlers(), new EventHandlers() })
            foreach (var kind in h.Kinds)
            {
                Assert.Same(h.GetType(), reg.HandlerOf(kind)!.GetType());
                var r = reg.Handle(new CommonCtx(k.Id, k.Store, k.Time, k.Config, k.Settings), kind, [0xff]);
                Assert.NotNull(r);
                Assert.Equal(CommonCodec.ResponseFor(kind), r!.TypeUrl);
                Assert.Equal(1, r.ErrorCode);
            }
    }

    // ---- /api benefit, recall --------------------------------------------------------------------------------------

    private static (BenefitApi Api, OnlineKit Kit) Api(OnlineSettings? settings = null)
    {
        var k = new OnlineKit();
        if (settings != null) k.Settings = settings;
        return (new BenefitApi(k.Store, null, new OnlineServices(k.Config, k.Settings, CommonRegistry.Default(),
            new KbeMethodRegistry(OnlineHandlers.KbeMethods), OnlineHandlers.MatchHooks)), k);
    }

    private static ApiCall Call(string method, Action<ProtoWriter>? body = null)
    {
        var w = new ProtoWriter();
        body?.Invoke(w);
        return new ApiCall("benefit", method, "", BenefitApi.Pkg + method + "Request", w.ToArray());
    }

    [Fact]
    public void Weekly_retain_runs_from_the_migration_day_one_claim_per_day()
    {
        var (api, k) = Api();
        var g = api.GetWeeklyRetain(Call("GetWeeklyRetain"));
        Assert.Equal((ApiErrorCode.Success, BenefitApi.Pkg + "GetWeeklyRetainResponse"), (g.Code, g.ResponseType));
        Assert.Equal("10" + TestData.Varint(Day0) + "18" + TestData.Varint(Day0), Hex(g.Response));        // week 0, start = validTime

        var expected = BenefitApi.RetainRewards(k.Acc, 0, 0);
        var r = api.ReceiveWeeklyRetainRewards(Call("ReceiveWeeklyRetainRewards"));
        Assert.Equal("10" + TestData.Varint(Day0) + "18" + TestData.Varint(Day0) + "2001" + "2801" + RewardsField(6, [.. expected]), Hex(r.Response));
        // Day 1 is ahead of today, day 0 is taken: refused, fields 1-4 still there.
        Assert.Equal("10" + TestData.Varint(Day0) + "18" + TestData.Varint(Day0) + "2001", Hex(api.ReceiveWeeklyRetainRewards(Call("ReceiveWeeklyRetainRewards", w => w.VarintField(1, 1))).Response));
        Assert.Equal("10" + TestData.Varint(Day0) + "18" + TestData.Varint(Day0) + "2001", Hex(api.ReceiveWeeklyRetainRewards(Call("ReceiveWeeklyRetainRewards")).Response));
        NextDay(k);
        // An armor reward carries the armor's attributes as its extraData (RewardEngine, Online/Equip/ArmorReforge).
        var day1 = Grants.Doubled(BenefitApi.RetainRewards(k.Acc, 0, 1)).Select(x => x.Copy()).ToList();
        foreach (var x in day1.Where(x => x.Type == RewardEngine.Armor)) x.ExtraData = ArmorReforge.ExtraDataFor(k.Acc, x.ItemId);
        Assert.EndsWith("2003" + "2801" + RewardsField(6, [.. day1]),
            Hex(api.ReceiveWeeklyRetainRewards(Call("ReceiveWeeklyRetainRewards", w => { w.VarintField(1, 1); w.VarintField(2, 1); })).Response));
        // A week later: week 1, empty mask.
        NextDay(k, 6);
        Assert.Equal("0801" + "10" + TestData.Varint(Day0 + 7 * Day) + "18" + TestData.Varint(Day0 + 7 * Day), Hex(api.GetWeeklyRetain(Call("GetWeeklyRetain")).Response));
        // After five weeks the retain is finished: claims refused.
        NextDay(k, 28);
        Assert.DoesNotContain("2801", Hex(api.ReceiveWeeklyRetainRewards(Call("ReceiveWeeklyRetainRewards")).Response));
    }

    [Fact]
    public void Redemption_codes_come_only_from_the_local_table_once_each()
    {
        var (api, k) = Api(new OnlineSettings { RedemptionCodes = new() { ["LOCALCODE"] = "28,100; 32,5,4; bad; 0,1" } });
        k.Common("EquipSprayRequest", w => w.VarintField(1, 5));
        Action<ProtoWriter> code(string c) => w => { w.VarintField(1, 1); w.LenField(2, System.Text.Encoding.UTF8.GetBytes(c)); };
        var r = api.ReceiveRedemptionCode(Call("ReceiveRedemptionCodeRewards", code("LOCALCODE")));
        Assert.Equal("0801" + RewardsField(2, new Reward(28, 100), new Reward(32, 5, 4)), Hex(r.Response));
        Assert.Equal("0804", Hex(api.ReceiveRedemptionCode(Call("ReceiveRedemptionCodeRewards", code("LOCALCODE"))).Response));
        Assert.Equal("0803", Hex(api.ReceiveRedemptionCode(Call("ReceiveRedemptionCodeRewards", code("OTHER"))).Response));
        Assert.Equal(5u, k.Acc.WeaponGradeCores.GetValueOrDefault(4u));
    }

    /// <summary>Records the frames an /api handler pushes (sent from a background task).</summary>
    private sealed class RecordingSessions : IKbeSessions
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<byte[]> Sent = new();
        public Task<bool> TrySend(ulong accountId, ushort msgId, byte[] payload) { Sent.Enqueue(payload); return Task.FromResult(true); }

        public List<string> WaitFor(int count)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (Sent.Count < count && DateTime.UtcNow < deadline) Thread.Sleep(10);
            return Sent.Select(Hex).ToList();
        }
    }

    private static string Frame(KbePush p) => Hex(KbeMsg.RemoteMethodCall(KbeListener.AvatarEid, AvatarDef.UseMethodAlias, p.Alias, p.Args));

    [Fact]
    public void Redemption_code_rod_reaches_the_client_in_session_through_the_before_push()
    {
        var k = new OnlineKit();
        k.Settings = new OnlineSettings { RedemptionCodes = new() { ["RODCODE"] = "66,1,7" } };
        var push = new RecordingSessions();
        var api = new BenefitApi(k.Store, push, new OnlineServices(k.Config, k.Settings, CommonRegistry.Default(),
            new KbeMethodRegistry(OnlineHandlers.KbeMethods), OnlineHandlers.MatchHooks));
        var r = api.ReceiveRedemptionCode(Call("ReceiveRedemptionCodeRewards", w => { w.VarintField(1, 1); w.LenField(2, "RODCODE"u8.ToArray()); }));
        Assert.StartsWith("0801", Hex(r.Response));
        var rod = Assert.Single(k.Acc.Online.Homeland.Rods, x => x.Value.RodId == 7);
        // The AddFishingRodsNotice CommonNotify (the engine's Before list) is the only in-session path for rods.
        var expected = new ServerNotifyBuilder().Common("AddFishingRodsNotice", CommonCodec.Homeland("AddFishingRodsNotice"),
            RewardEngine.AddFishingRodsNotice(7, rod.Value.Persistance, [rod.Key])).Pushes();
        var sent = push.WaitFor(expected.Count);
        Assert.Equal(expected.Select(Frame).ToList(), sent.Take(expected.Count).ToList());
    }

    [Fact]
    public void Weekly_retain_with_the_clock_before_the_retain_start_allows_only_day_0()
    {
        var (api, k) = Api();
        api.GetWeeklyRetain(Call("GetWeeklyRetain"));                    // migration: RetainStart = Day0
        Assert.Equal(Day0, k.Acc.Online.Benefit.RetainStart);
        k.Time.Now = k.Time.Now.AddDays(-1);                              // the device clock moved back a day
        for (uint day = 1; day <= 6; day++)
            Assert.DoesNotContain("2801", Hex(api.ReceiveWeeklyRetainRewards(Call("ReceiveWeeklyRetainRewards", w => w.VarintField(1, day))).Response));
        Assert.Equal(0u, k.Acc.Online.Benefit.RetainReceived.GetValueOrDefault(0u));
        Assert.Contains("2801", Hex(api.ReceiveWeeklyRetainRewards(Call("ReceiveWeeklyRetainRewards")).Response));
        Assert.Equal(1u, k.Acc.Online.Benefit.RetainReceived[0]);
    }

    [Fact]
    public void Video_record_round_trips_and_teams_are_unavailable()
    {
        var (api, k) = Api();
        Assert.Empty(api.GetVideoRecord(Call("GetVideoRecord")).Response);
        Assert.Equal("0801", Hex(api.SetVideoRecord(Call("SetVideoRecord", w => w.LenField(1, "https://example.invalid/v"u8.ToArray()))).Response));
        Assert.Equal("0a19" + Hex("https://example.invalid/v"u8.ToArray()), Hex(api.GetVideoRecord(Call("GetVideoRecord")).Response));

        var fe = new FrontendService();
        BenefitApi.Register(fe, k.Store, null, OnlineServices.Create(k.Config, k.Settings));
        RecallApi.Register(fe);
        foreach (var m in new[] { "GetWeeklyRetain", "GetOfflineRewards", "GetDailyTimeRangeRewards", "ReceiveWeeklyRetainRewards" })
            Assert.Contains("benefit/" + m, fe.Registered);
        var create = fe.Dispatch(new ApiCall("benefit", "CreateAnniversary26Team", "", "", []));
        Assert.Equal((BenefitApi.Pkg + "CreateAnniversary26TeamResponse", "0803"), (create.ResponseType, Hex(create.Response)));
        var join = fe.Dispatch(new ApiCall("benefit", "JoinAnniversary26Team", "", "", []));
        Assert.Equal("0805", Hex(join.Response));
        var offline = fe.Dispatch(new ApiCall("benefit", "GetOfflineRewards", "", "", []));
        Assert.Equal((ApiErrorCode.Success, BenefitApi.Pkg + "GetOfflineRewardsResponse", 0), (offline.Code, offline.ResponseType, offline.Response.Length));

        Assert.Equal(9, fe.Registered.Count(x => x.StartsWith("recall/", StringComparison.Ordinal)));
        var gift = fe.Dispatch(new ApiCall("recall", "ReceiveRecalledGift", "", "", []));
        Assert.Equal((RecallApi.Pkg + "ReceiveRecalledGiftResponse", "0803"), (gift.ResponseType, Hex(gift.Response)));
        Assert.Empty(fe.Dispatch(new ApiCall("recall", "RecallAvatar", "", "", [])).Response);
    }

    [Fact]
    public async Task The_game_server_registers_the_benefit_and_recall_services()
    {
        await using var g = new GameServer(new ServerSettings { DataDir = TestData.TempDir() });
        Assert.Contains("benefit/GetWeeklyRetain", g.Api.Registered);
        Assert.Contains("benefit/GetDailyTimeRangeRewards", g.Api.Registered);
        Assert.Contains("recall/GetCurrentBasicInfos", g.Api.Registered);
    }
}
