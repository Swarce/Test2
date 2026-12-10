using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Config;
using Cnr.Services.Online.Homeland;
using Cnr.Services.Online.Rewards;

namespace Cnr.Tests;

/// <summary>
/// Step 5, online-full.md §3.7: the homeland space seeded at migration and pushed at every login, fishing (try / commit), the
/// rod / bait / prop shops, sell, the crystal exchange, prayers, gifts, the guide, the weapon rack and the Colee shop.
/// Synthetic config rows only (no game data). The client behaviour is expected, to be confirmed on a device.
/// </summary>
public sealed class HomelandTests
{
    private static string Hex(byte[] b) => OnlineKit.Hex(b);

    /// <summary>Monday 00:00 UTC of OnlineKit.T0's week (the feature epoch of a kit account).</summary>
    private const ulong Epoch = 1_796_601_600;

    private static OnlineKit Kit()
    {
        var k = new OnlineKit();
        k.Config.Preload<IReadOnlyDictionary<uint, FishRow>>("AllHomelandFishAttribute", new Dictionary<uint, FishRow>
        {
            [4] = new(4, 0, 20, 1.0f, 2.0f, 3, false, 6, 0),       // B, sells for 6 coins
            [9] = new(9, 0, 20, 3.0f, 3.0f, 4, false, 40, 20),     // A, 40 coins + 20 crystals
            [13] = new(13, 0, 20, 1, 2, 5, true, 320, 100),        // friend homeland only: never drawn
            [14] = new(14, 0, 20, 1, 2, 5, false, 0, 0),           // event fish (no price)
            [18] = new(18, 0, 20, 0.5f, 0.5f, 3, false, 0, 0),     // ice fish
        });
        k.Config.Preload<IReadOnlyDictionary<uint, BaitRow>>("AllHomelandFishingBaitAttribute", new Dictionary<uint, BaitRow>
        {
            [1] = new(1, 1.0f, 0, 15, 60), [2] = new(2, 0.9f, 0.2f, 25, 60), [3] = new(3, 1.0f, 0, 0, 2),
        });
        k.Config.Preload<IReadOnlyDictionary<uint, RodRow>>("AllHomelandFishingRodAttribute", new Dictionary<uint, RodRow>
        {
            [1] = new(1, 20, 200, 60, 3), [2] = new(2, 30, 500, 60, 4), [3] = new(3, 50, 200, 65, 5),
        });
        k.Config.Preload<IReadOnlyDictionary<uint, HomelandPropRow>>("homeland_props", new Dictionary<uint, HomelandPropRow>
        {
            [100] = new(100, 2, 300), [101] = new(101, 0, 500, 1), [102] = new(102, 0, 9999, 0, false, ""),
        });
        return k;
    }

    private static HomelandState H(OnlineKit k) => k.Acc.Online.Homeland;

    [Fact]
    public void Migration_seeds_the_space_and_every_login_pushes_it_as_a_homeland_CommonNotify()
    {
        var k = Kit();
        var h = H(k);
        Assert.True(h.HasGenerated);
        Assert.Equal(2000u, h.Coins);
        Assert.Equal(1u, h.UsingRodId);
        Assert.Equal(20u, h.Rods[1].Persistance);
        Assert.Equal(20u, h.Baits[1]);
        Assert.Equal("IceFish2026", h.Colee.Name);
        Assert.Equal(Epoch, h.Colee.LastAutoFishDay);
        // Idempotent.
        k.Edit(a => Assert.False(new HomelandSeeder().Seed(a, k.Time.Now, k.Settings)));

        // HomelandSpace{1 true, 2 2000, 4 {100: 2} (minCount seed, not yet stored), 5 {1: {1, 20}}, 6 {1: 20}, 9 1, 10 1,
        // 13 ColeeShop{4 true, 5 epoch, 6 "IceFish2026"}}.
        string colee = "2001" + "28" + Varint(Epoch) + "320b" + Hex("IceFish2026"u8.ToArray());
        string space = "0801" + "10d00f" + "2204086410" + "02" + "2a080801120408011014" + "320408011014" + "4801" + "5001"
                       + "6a" + Len(colee) + colee;
        Assert.Equal(space, Hex(HomelandCodec.Space(h, k.Config)));
        var plan = LoginPushPlan.Build(k.Acc, k.Settings is var s ? new LoginContext((ulong)OnlineKit.T0, k.Config, s) : null!);
        string any = Hex("type.googleapis.com/riovox.protocol.homeland.client.HomelandSpace"u8.ToArray());
        Assert.Contains(plan, p => p.Alias == AvatarDef.Method_onServerNotifyList && Hex(p.Args).Contains(any) && Hex(p.Args).Contains(space));
        // An unmigrated account pushes nothing of the homeland.
        Assert.Empty(new HomelandLoginSource().Pushes(new LocalAccount(), new LoginContext(0, k.Config, k.Settings), new()));
    }

    private static string Varint(ulong v)
    {
        var w = new ProtoWriter(); w.Varint(v); return Hex(w.ToArray());
    }

    private static string Len(string hex) => (hex.Length / 2).ToString("x2");

    [Fact]
    public void Try_fish_consumes_rod_and_bait_and_commit_takes_only_the_pending_fish()
    {
        var k = Kit();
        var r = k.Common("HomelandTryFishRequest", w => { w.VarintField(1, 1); w.VarintField(2, 1); w.LenField(0, []); });
        // isSuccess, fishId (4 or 9: the non-event, non-friend fish), usingRod 1, usingBait 1.
        var v = CommonCodec.Varints(r.Value);
        Assert.Equal(1ul, v[1]);
        uint fish = (uint)v[2];
        Assert.Contains(fish, new uint[] { 4, 9 });
        Assert.Equal(1ul, v[3]);
        Assert.Equal(1ul, v[4]);
        Assert.Equal(19u, H(k).Rods[1].Persistance);
        Assert.Equal(19u, H(k).Baits[1]);
        Assert.Equal(fish, H(k).PendingFish);

        // A wrong fish is refused (empty value = isSuccess false).
        Assert.Empty(k.Common("HomelandCommitFishRequest", w => w.VarintField(1, 13)).Value);
        var c = k.Common("HomelandCommitFishRequest", w => w.VarintField(1, fish));
        Assert.StartsWith("080115", Hex(c.Value));                      // isSuccess + float weight
        float weight = BitConverter.ToSingle(c.Value, 3);
        Assert.InRange(weight, fish == 4 ? 1.0f : 3.0f, fish == 4 ? 2.0f : 3.0f);
        Assert.Equal(1u, H(k).Fishes[fish]);
        Assert.Equal(1u, H(k).FishingRecords[fish].Count);
        Assert.Equal(0u, H(k).PendingFish);
        // OnFishingRecordChanged After.
        Assert.Contains(Hex("homeland.client.OnFishingRecordChanged"u8.ToArray()), Hex(Assert.Single(c.After).Args));
        // Committing it twice is refused.
        Assert.Empty(k.Common("HomelandCommitFishRequest", w => w.VarintField(1, fish)).Value);
    }

    [Fact]
    public void Try_fish_refuses_a_missing_rod_or_bait_and_removes_a_worn_out_rod()
    {
        var k = Kit();
        Assert.Empty(k.Common("HomelandTryFishRequest", w => { w.VarintField(1, 7); w.VarintField(2, 1); }).Value);
        Assert.Empty(k.Common("HomelandTryFishRequest", w => { w.VarintField(1, 1); w.VarintField(2, 2); }).Value);
        k.Edit(a =>
        {
            a.Online.Homeland.Rods[1].Persistance = 1;
            a.Online.Homeland.Rods[2] = new HomelandRod { RodId = 2, Persistance = 5 };
            a.Online.Homeland.Baits[1] = 1;
        });
        var v = CommonCodec.Varints(k.Common("HomelandTryFishRequest", w => { w.VarintField(1, 1); w.VarintField(2, 1); }).Value);
        Assert.Equal(2ul, v[3]);                                        // the remaining rod is picked
        Assert.False(v.ContainsKey(4));                                 // no bait left: usingBaitId 0
        Assert.False(H(k).Rods.ContainsKey(1));
        Assert.False(H(k).Baits.ContainsKey(1));
    }

    [Fact]
    public void Christmas_bait_catches_event_fish()
    {
        var k = Kit();
        k.Edit(a => a.Online.Homeland.Baits[3] = 10);
        for (int i = 0; i < 5; i++)
        {
            var v = CommonCodec.Varints(k.Common("HomelandTryFishRequest", w => { w.VarintField(1, 1); w.VarintField(2, 3); }).Value);
            Assert.Contains((uint)v[2], new uint[] { 14, 18 });
        }
    }

    [Fact]
    public void Buying_a_rod_pushes_AddFishingRodsNotice_before_the_reply_with_both_totals()
    {
        var k = Kit();
        var r = k.Common("HomelandBuyFishingRodRequest", w => { w.VarintField(1, 2); w.VarintField(2, 2); });
        Assert.Equal("0801" + "10e807", Hex(r.Value));                  // 2000 - 2 x 500 = 1000 coins, 0 crystals
        string notice = "0802" + "101e" + "1a020203";                  // rodId 2, persistance 30, seqIds [2, 3]
        Assert.Contains(Hex("AddFishingRodsNotice"u8.ToArray()), Hex(Assert.Single(r.Before).Args));
        Assert.EndsWith(notice, Hex(r.Before[0].Args));
        Assert.Equal(2u, H(k).Rods[3].RodId);
        Assert.Equal(4u, H(k).NextRodSeq);
        // Not enough coins: refused, the unchanged totals still written; nothing pushed.
        r = k.Common("HomelandBuyFishingRodRequest", w => { w.VarintField(1, 2); w.VarintField(2, 3); });
        Assert.Equal("10e807", Hex(r.Value));
        Assert.Empty(r.Before);
        // The crystal rod costs crystals.
        k.Edit(a => a.Online.Homeland.Crystals = 250);
        Assert.Equal("0801" + "10e807" + "1832", Hex(k.Common("HomelandBuyFishingRodRequest", w => { w.VarintField(1, 3); w.VarintField(2, 1); }).Value));
    }

    [Fact]
    public void Baits_are_bought_with_coins_and_gem_baits_are_refused()
    {
        var k = Kit();
        Assert.Equal("0801" + "109e0f", Hex(k.Common("HomelandBuyFishingBaitRequest", w => { w.VarintField(1, 2); w.VarintField(2, 2); }).Value));
        Assert.Equal(2u, H(k).Baits[2]);
        Assert.Equal("109e0f", Hex(k.Common("HomelandBuyFishingBaitRequest", w => { w.VarintField(1, 3); w.VarintField(2, 1); }).Value));
    }

    [Fact]
    public void Selling_fish_grants_coins_and_crystals_and_removes_them()
    {
        var k = Kit();
        k.Edit(a => { a.Online.Homeland.Fishes[4] = 3; a.Online.Homeland.Fishes[9] = 1; });
        var r = k.Common("HomelandSellFishRequest", w =>
        {
            w.LenField(1, [0x08, 0x04, 0x10, 0x02]);
            w.LenField(1, [0x08, 0x09, 0x10, 0x01]);
        });
        // isSuccess, rewards {60 x52} {65 x20}.
        Assert.Equal("0801" + "120c" + "0a04083c1034" + "0a0408411014", Hex(r.Value));
        Assert.Equal(2052u, H(k).Coins);
        Assert.Equal(20u, H(k).Crystals);
        Assert.Equal(1u, H(k).Fishes[4]);
        Assert.False(H(k).Fishes.ContainsKey(9));
        // More than owned: refused.
        Assert.Empty(k.Common("HomelandSellFishRequest", w => w.LenField(1, [0x08, 0x04, 0x10, 0x05])).Value);
    }

    [Fact]
    public void Exchange_counts_weekly_and_always_sends_the_week_start()
    {
        var k = Kit();
        k.Edit(a => a.Online.Homeland.Crystals = 6000);
        var r = k.Common("HomelandExchangeItemRequest", w => { w.VarintField(1, 4); w.VarintField(2, 2); });
        // isSuccess, rewards {30 x2 item 86}, crystals 5000, weekTime, counter 2.
        Assert.Equal("0801" + "1208" + "0a06081e10021856" + "18882720" + Varint(Epoch) + "2802", Hex(r.Value));
        Assert.Equal(2u, k.Acc.Online.Props.WeaponInlayCards[86]);
        // Cap 3 a week: 2 more are refused (crystals unchanged, counter 2).
        r = k.Common("HomelandExchangeItemRequest", w => { w.VarintField(1, 4); w.VarintField(2, 2); });
        Assert.Equal("18882720" + Varint(Epoch) + "2802", Hex(r.Value));
        // Index 5 (crystal rod) arrives as AddFishingRodsNotice before the reply.
        r = k.Common("HomelandExchangeItemRequest", w => { w.VarintField(1, 5); w.VarintField(2, 1); });
        Assert.Single(r.Before);
        Assert.Equal(3u, H(k).Rods[2].RodId);
        // A new week resets the counters.
        k.Time.Now = k.Time.Now.AddDays(7);
        r = k.Common("HomelandExchangeItemRequest", w => { w.VarintField(1, 4); w.VarintField(2, 1); });
        Assert.EndsWith("20" + Varint(Epoch + 7 * 86400) + "2801", Hex(r.Value));
    }

    [Fact]
    public void Props_coins_and_prayers_answer_their_codes_with_the_coin_total()
    {
        var k = Kit();
        // Prop 100: 300 coins each; the minCount seed (2) is stored at the first prop call.
        Assert.Equal("0801" + "10a40d" + "1803", Hex(k.Common("BuyHomelandPropsRequest", w => { w.VarintField(1, 100); w.VarintField(2, 1); }).Value));
        Assert.True(H(k).PropsSeeded);
        Assert.Equal("0802" + "10a40d", Hex(k.Common("BuyHomelandPropsRequest", w => { w.VarintField(1, 999); w.VarintField(2, 1); }).Value));
        Assert.Equal("0804" + "10a40d", Hex(k.Common("BuyHomelandPropsRequest", w => { w.VarintField(1, 101); w.VarintField(2, 2); }).Value));
        Assert.Equal("0803" + "10a40d", Hex(k.Common("BuyHomelandPropsRequest", w => { w.VarintField(1, 102); w.VarintField(2, 1); }).Value));
        // 3 gems -> +300 coins (2000 - 300 + 300).
        Assert.Equal("0801" + "10d00f", Hex(k.Common("ExchangeHomelandCoinsRequest", w => { w.VarintField(1, 2); w.VarintField(2, 3); }).Value));
        Assert.Equal("0802" + "10d00f", Hex(k.Common("ExchangeHomelandCoinsRequest", w => { w.VarintField(1, 1); w.VarintField(2, 3); }).Value));
        // Pray once: 1000 coins; the reply's total is before the drawn rewards.
        var r = k.Common("PrayHomelandRequest", w => w.VarintField(1, 2));
        Assert.StartsWith("0801" + "10e807" + "1a", Hex(r.Value));
        Assert.Single(RewardList.Decode(OnlineKit.Field(r.Value, 3)));
        // Ten needs 10000.
        var coins = new ProtoWriter();
        coins.VarintField(2, H(k).Coins);
        Assert.True(H(k).Coins < 10_000);
        Assert.Equal("0803" + Hex(coins.ToArray()), Hex(k.Common("PrayHomelandRequest", w => w.VarintField(1, 3)).Value));
        // An unknown prayer type: VersionTooOld (2).
        Assert.StartsWith("0802", Hex(k.Common("PrayHomelandRequest", w => w.VarintField(1, 1)).Value));
    }

    [Fact]
    public void Gifts_collection_and_guide_are_claimed_once()
    {
        var k = Kit();
        Assert.Equal("0801" + "1207" + "0a05083c10c801", Hex(k.Common("GetHomelandFreeGiftRequest").Value));
        Assert.Empty(k.Common("GetHomelandFreeGiftRequest").Value);
        Assert.Equal(1, k.Acc.Online.Daily.Values[DailyKeys.HomelandFreeGift]);
        k.Time.Now = k.Time.Now.AddDays(1);
        Assert.NotEmpty(k.Common("GetHomelandFreeGiftRequest").Value);

        Assert.Empty(k.Common("ReceiveHomelandRewardsRequest", w => w.VarintField(1, 100)).Value);
        Assert.Equal("0801" + "1207" + "0a05083c10f403", Hex(k.Common("ReceiveHomelandRewardsRequest", w => w.VarintField(1, 50)).Value));
        Assert.Equal("0801" + "1207" + "0a05083c10e807", Hex(k.Common("ReceiveHomelandRewardsRequest", w => w.VarintField(1, 100)).Value));
        Assert.Equal(100u, k.Acc.Records[16]);

        Assert.Equal("0801" + "120f" + "0a05083c10e807" + "0a060843101418" + "01", Hex(k.Common("CompleteHomelandGuideRequest").Value));
        Assert.Empty(k.Common("CompleteHomelandGuideRequest").Value);
        Assert.Equal(1u, k.Acc.Records[17]);
    }

    [Fact]
    public void Weapon_rack_is_echoed_and_comes_back_as_AvatarData_36()
    {
        var k = Kit();
        Assert.DoesNotContain(FieldChunks.Split(k.Login()).Items, c => c.Field == 36);
        var r = k.Common("UpdateHomelandWeaponRackItemsRequest", w => { w.LenField(1, [0x10, 0x07]); w.LenField(1, [0x08, 0x01, 0x10, 0x09, 0x18, 0x05]); });
        Assert.Equal("0801" + "12021007" + "1206080110091805", Hex(r.Value));
        Assert.Equal("a2020c" + "0a021007" + "0a06080110091805", OnlineKit.Chunks(k.Login(), 36));
    }

    [Fact]
    public void Colee_gifts_draws_hire_and_auto_fish()
    {
        var k = Kit();
        Assert.Equal("0801" + "1208" + "0a060843103218" + "03", Hex(k.Common("ColeeShopReceiveWelcomeGiftRequest").Value));
        Assert.Empty(k.Common("ColeeShopReceiveWelcomeGiftRequest").Value);
        Assert.Equal(50u, H(k).Baits[3]);
        var free = k.Common("ColeeShopReceiveFreeGiftRequest");
        Assert.Equal("0801" + "1210" + "0a060843101918" + "03" + "0a06084410011812", Hex(free.Value));
        Assert.Empty(k.Common("ColeeShopReceiveFreeGiftRequest").Value);
        Assert.Equal(1u, H(k).Fishes[18]);

        // Draws need ice fish.
        Assert.Empty(k.Common("ColeeShopSlotRequest", w => w.VarintField(1, 2)).Value);
        k.Edit(a => a.Online.Homeland.Fishes[18] = 60);
        var slot = k.Common("ColeeShopSlotRequest", w => w.VarintField(1, 10));
        Assert.Equal(10, RewardList.Decode(OnlineKit.Field(slot.Value, 2)).Count);
        Assert.Equal(10ul, CommonCodec.Varints(slot.Value)[3]);
        Assert.Equal(50u, H(k).Fishes[18]);
        // The 50th draw is a limited item (pity).
        for (int i = 0; i < 3; i++) k.Common("ColeeShopSlotRequest", w => w.VarintField(1, 10));
        var last = RewardList.Decode(OnlineKit.Field(k.Common("ColeeShopSlotRequest", w => w.VarintField(1, 10)).Value, 2));
        Assert.Equal(1u, last[^1].Limit);

        // Hire: one ice fish per Christmas bait, all bait consumed.
        var hire = k.Common("ColeeShopHireFishingRequest");
        Assert.Equal("0801" + "1208" + "0a060844104b1812", Hex(hire.Value));
        Assert.False(H(k).Baits.ContainsKey(3));
        Assert.Empty(k.Common("ColeeShopHireFishingRequest").Value);

        // Auto fish: 3 per whole day since the epoch day (Monday -> Tuesday = 1 day).
        var auto = k.Common("ColeeShopAutoFishRequest");
        Assert.Equal("0801" + "1208" + "0a0608441003181" + "2" + "18" + Varint(Epoch + 86400), Hex(auto.Value));
        Assert.Empty(k.Common("ColeeShopAutoFishRequest").Value);
    }

    [Fact]
    public void A_granted_prop_adds_to_the_min_count_seed()
    {
        var k = Kit();
        k.Config.Preload<IReadOnlyDictionary<uint, HomelandPropRow>>("homeland_props", new Dictionary<uint, HomelandPropRow>
        {
            [3030] = new(3030, 2, 300),
        });
        k.Edit(a => a.Online.Homeland.Crystals = 1000);
        Assert.StartsWith("0801", Hex(k.Common("HomelandExchangeItemRequest", w => { w.VarintField(1, 6); w.VarintField(2, 1); }).Value));
        Assert.True(H(k).PropsSeeded);
        Assert.Equal(3u, H(k).Props[3030]);
        Assert.Equal(3u, HomelandCodec.EffectiveProps(H(k), k.Config)[3030]);
    }

    [Fact]
    public void Use_rod_and_bait_accept_owned_ids_only()
    {
        var k = Kit();
        Assert.Equal("0801", Hex(k.Common("HomelandUseFishingRodRequest", w => w.VarintField(1, 1)).Value));
        Assert.Empty(k.Common("HomelandUseFishingRodRequest", w => w.VarintField(1, 9)).Value);
        Assert.Equal("0801", Hex(k.Common("HomelandUseFishingBaitRequest").Value));       // 0 = none, allowed
        Assert.Equal(0u, H(k).UsingBaitId);
        Assert.Empty(k.Common("HomelandUseFishingBaitRequest", w => w.VarintField(1, 4)).Value);
    }
}
