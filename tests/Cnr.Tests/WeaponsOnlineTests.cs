using Cnr.Core;
using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Config;
using Cnr.Services.Online.Rewards;
using Cnr.Services.Online.Weapons;

namespace Cnr.Tests;

/// <summary>
/// Step 2, online-full.md §3.2: weapon-skin chests, rebuild, inlay cards (decompose, KBE 99/101, 103/104 bag moves), relations
/// (TryAddWeaponRelation totals, level rewards), promotion buys, monster retrofit, KBE 53 / 108 and the weapon login
/// fields. Vectors from the design tables; synthetic config rows only. Expected; to be confirmed on a device.
/// </summary>
public sealed class WeaponsOnlineTests
{
    private static string Hex(byte[] b) => OnlineKit.Hex(b);

    private static void Weapons(OnlineKit k, params SystemWeaponRow[] rows)
        => k.Config.Preload<IReadOnlyDictionary<uint, SystemWeaponRow>>("system_weapon", rows.ToDictionary(r => r.Id));

    private static SystemWeaponRow Yoyo => new(512, 13, 1, 4,
    [
        new WeaponRelationLevel(1, 100, [new Reward(RewardEngine.Gem, 50)]),
        new WeaponRelationLevel(2, 5500, [new Reward(RewardEngine.BackgroundFrame, 1, 10)]),
    ]);

    // ---- skin chests -------------------------------------------------------------------------------------------

    [Fact]
    public void Skin_chest_A_single_draw_grants_one_skin_of_list_A()
    {
        var k = new OnlineKit();
        var r = k.Common("SlotSystemWeaponSkinOrDebrisRequest", w => { w.VarintField(1, 0); w.VarintField(3, 1); });
        var v = Hex(r.Value);
        Assert.StartsWith("0801" + "12", v);
        uint skin = Assert.Single(new ProtoReaderList(OnlineKit.Field(r.Value, 2)).Values);
        Assert.Contains(skin, WeaponTables.SkinChestFallback[0]);
        Assert.Contains(skin, k.Acc.SystemWeaponSkins);
        Assert.Empty(r.After);                                                             // no debris, no alias 46
        // chestNum is 0-based: 4 is out of range -> errorCode 0 (empty value), nothing granted.
        Assert.Empty(k.Common("SlotSystemWeaponSkinOrDebrisRequest", w => { w.VarintField(1, 4); w.VarintField(3, 1); }).Value);
    }

    [Fact]
    public void Skin_chest_duplicates_become_weapon_debris_with_an_absolute_alias_46()
    {
        var k = new OnlineKit();
        k.Config.Preload<IReadOnlyDictionary<uint, WeaponSkinRow>>("system_weapon_skin", new Dictionary<uint, WeaponSkinRow>
        {
            [7001] = new(7001, 45, 4, "ChestOnly#2"),                                     // the runtime pool replaces list B
        });
        k.Edit(a => { a.SystemWeaponSkins.Add(7001); a.Online.Props.WeaponDebris = 5; });
        var r = k.Common("SlotSystemWeaponSkinOrDebrisRequest", w => { w.VarintField(1, 1); w.VarintField(3, 10); });
        Assert.Equal("0801" + "18" + "a006", Hex(r.Value));                               // no new skin, debris 10 x 80 = 800
        Assert.Equal(805u, k.Acc.Online.Props.WeaponDebris);
        var p = Assert.Single(r.After);
        Assert.Equal(AvatarDef.Method_onPropsChanged, p.Alias);
        Assert.Equal("11000000" + "25030000", OnlineKit.Args(p));                          // (17, 805)
        Assert.Contains("28a506", k.Props());                                              // props 5 = 805
    }

    // ---- rebuild -----------------------------------------------------------------------------------------------

    [Fact]
    public void Rebuild_use_apply_reset_and_its_refusals()
    {
        var k = new OnlineKit();
        Weapons(k, new SystemWeaponRow(80, WeaponTables.WeaponTypeSniper, 1, 2, []));
        Assert.Equal("0802", Hex(k.Common("UseWeaponModifierRequest", w => w.VarintField(1, 80)).Value));   // not owned
        k.Edit(a => a.SystemWeapons.Add(80));
        Assert.Equal(99u, k.Acc.Online.Weapons.Modifiers[3]);                             // the daily top-up
        var r = k.Common("UseWeaponModifierRequest", w => w.VarintField(1, 80));
        Assert.StartsWith("0801" + "12", Hex(r.Value));
        var rec = k.Acc.Online.Weapons.ModifiedRecords[80];
        Assert.NotEqual(rec.WaitingAdd, rec.WaitingSub);
        Assert.InRange(rec.WaitingAdd, 1u, 8u);
        Assert.InRange(rec.WaitingSub, 1u, 8u);
        Assert.NotEqual(WeaponTables.PropertyAccuracy, rec.WaitingAdd);                   // a sniper never rolls Accuracy
        Assert.NotEqual(WeaponTables.PropertyAccuracy, rec.WaitingSub);
        Assert.Equal(98u, k.Acc.Online.Weapons.Modifiers[3]);
        uint add = rec.WaitingAdd, sub = rec.WaitingSub;
        var applied = k.Common("ApplyWeaponModifierRequest", w => { w.VarintField(1, 80); w.VarintField(2, 1); });
        // Whole record, nothing pending: {add: 1, sub: -1 (10-byte sign extension)}.
        var entries = new SortedDictionary<uint, string> { [add] = $"08{add:x2}1001", [sub] = $"08{sub:x2}10ffffffffffffffffff01" };
        string map = string.Concat(entries.Values.Select(e => $"0a{e.Length / 2:x2}{e}"));
        Assert.Equal("0801" + "12" + (map.Length / 2).ToString("x2") + map, Hex(applied.Value));
        Assert.Equal("0802", Hex(k.Common("ApplyWeaponModifierRequest", w => w.VarintField(1, 80)).Value));   // nothing pending
        Assert.Contains("ba02", Hex(k.Login()));                                           // AvatarData 39 present
        Assert.Equal("0801", Hex(k.Common("ResetWeaponModifyRecordRequest", w => w.VarintField(1, 80)).Value));
        Assert.Empty(k.Acc.Online.Weapons.ModifiedRecords);
        k.Edit(a => a.Online.Weapons.Modifiers[3] = 0);
        Assert.Equal("0804", Hex(k.Common("UseWeaponModifierRequest", w => w.VarintField(1, 80)).Value));   // no modifier
    }

    [Fact]
    public void Modifier_top_up_runs_once_per_utc_day_and_never_lowers()
    {
        var a = new LocalAccount();
        var s = new OnlineSettings();
        var t = DateTimeOffset.FromUnixTimeSeconds(OnlineKit.T0);
        a.Online.Weapons.Modifiers[5] = 150;
        Assert.True(new ModifierTopUpSeeder().Seed(a, t, s));
        Assert.Equal(18, a.Online.Weapons.Modifiers.Count);
        Assert.Equal(150u, a.Online.Weapons.Modifiers[5]);
        a.Online.Weapons.Modifiers[1] = 3;
        Assert.False(new ModifierTopUpSeeder().Seed(a, t.AddHours(1), s));               // same day
        Assert.True(new ModifierTopUpSeeder().Seed(a, t.AddDays(1), s));
        Assert.Equal(99u, a.Online.Weapons.Modifiers[1]);
        Assert.False(new ModifierTopUpSeeder().Seed(new LocalAccount(), t, new OnlineSettings { RebuildModifierTopUp = 0 }));
    }

    // ---- inlay cards -------------------------------------------------------------------------------------------

    private static void Cards(OnlineKit k) =>
        k.Config.Preload<IReadOnlyDictionary<uint, WeaponInlayRow>>("weapon_inlay", new Dictionary<uint, WeaponInlayRow>
        {
            [10] = new(10, 4, true), [11] = new(11, 1, false),
        });

    [Fact]
    public void Destroying_cards_clamps_to_the_bag_and_pays_debris_by_grade()
    {
        var k = new OnlineKit();
        Cards(k);
        k.Edit(a => a.Online.Props.WeaponInlayCards[10] = 3);
        var r = k.Common("DestroyWeaponInlayCardsForDebrisRequest", w => w.LenField(1, [0x08, 0x0a, 0x10, 0x05]));   // {10: 5}
        Assert.Equal("0801" + "101e", Hex(r.Value));                                      // 3 x 10 (grade A)
        Assert.Empty(k.Acc.Online.Props.WeaponInlayCards);
        Assert.Equal(30u, k.Acc.Online.Props.WeaponInlayDebris);
    }

    [Fact]
    public void Card_exchange_99_and_card_chest_101_draw_isSlots_cards()
    {
        var k = new OnlineKit();
        Cards(k);
        var p = Assert.Single(k.Method(AvatarDef.Req.ExchangeWeaponInlayDebrisForCards).Pushes);
        Assert.Equal((AvatarDef.Method_onReqExchangeWeaponInlayDebrisForCards, "ffffffff" + "00000000" + "00000000"), (p.Alias, OnlineKit.Args(p)));
        k.Edit(a => a.Online.Props.WeaponInlayDebris = 60);
        p = Assert.Single(k.Method(AvatarDef.Req.ExchangeWeaponInlayDebrisForCards).Pushes);
        Assert.Equal("c8000000" + "0a000000" + "32000000", OnlineKit.Args(p));           // card 10, cost 50
        Assert.Equal(10u, k.Acc.Online.Props.WeaponInlayDebris);
        Assert.Equal(1u, k.Acc.Online.Props.WeaponInlayCards[10]);

        p = Assert.Single(k.Method(AvatarDef.Req.SlotWeaponInlayCardOrDebris, w => { w.I32(3); w.U32(2); w.U8(0); }).Pushes);
        Assert.Equal(AvatarDef.Method_onReqSlotWeaponInlayCardOrDebris, p.Alias);
        string list = Hex(RewardList.Encode([new Reward(30, 1, 10), new Reward(30, 1, 10)]));
        Assert.Equal("c8000000" + "03000000" + "02000000" + "00" + (list.Length / 2).ToString("x2") + "000000" + list, OnlineKit.Args(p));
        Assert.Equal(3u, k.Acc.Online.Props.WeaponInlayCards[10]);
    }

    [Fact]
    public async Task Inlay_equip_103_and_unequip_104_move_the_card_through_the_bag_and_reach_WeaponExtraData_3()
    {
        var k = new OnlineKit();
        k.Edit(a => { a.SystemWeapons.Add(45); a.Online.Props.WeaponInlayCards[7] = 2; });
        var h = new AvatarStoreHandlers(k.Store, _ => (4, 1));
        async Task Call(ushort utype, Action<KbeWriter> args)
        {
            var w = new KbeWriter(); args(w);
            var b = w.ToArray();
            await h.Handle(new Sink(), k.Id, 1, utype, new KbeReader(b, 0, b.Length));
        }
        await Call(103, w => { w.U8(1); w.U32(45); w.U32(7); w.I32(1); });
        Assert.Equal(1u, k.Acc.Online.Props.WeaponInlayCards[7]);
        // Grade 4 weapon -> 2 slots; slot 0 empty, slot 1 = card 7 (positional, zeros written).
        Assert.EndsWith("1a020007", Hex(OnlineKit.Field(OnlineKit.Field(k.Login(), 1), 2)));
        await Call(104, w => { w.U8(1); w.U32(45); w.I32(0); w.I32(1); });
        Assert.Equal(2u, k.Acc.Online.Props.WeaponInlayCards[7]);
    }

    private sealed class Sink : IKbeOut { public Task Send(ushort msgId, byte[] payload) => Task.CompletedTask; }

    [Fact]
    public async Task Component_exchange_108_converts_stored_components()
    {
        var k = new OnlineKit();
        var h = new AvatarStoreHandlers(k.Store, _ => (4, 1));
        var frames = new List<byte[]>();
        async Task<string> Call(uint grade, int num, uint type, uint target)
        {
            var w = new KbeWriter(); w.U32(grade); w.I32(num); w.U32(type); w.U32(target);
            var b = w.ToArray();
            frames.Clear();
            await h.Handle(new Capture(frames), k.Id, 1, 108, new KbeReader(b, 0, b.Length));
            return Hex(frames.Single()[^24..]);
        }
        Assert.StartsWith("ffffffff", await Call(4, 1, 28, 0));                             // no components
        k.Edit(a => a.Online.Props.WeaponComponents[4] = 2);
        Assert.Equal("c8000000" + "04000000" + "01000000" + "1c000000" + "00000000" + "78000000", await Call(4, 1, 28, 0));
        Assert.Equal(120u, k.Acc.WeaponGradeStones);
        Assert.EndsWith("06000000", await Call(4, 1, 32, 5));                               // 6 Grade_S cores
        Assert.Equal(6u, k.Acc.WeaponGradeCores[5]);
        Assert.Empty(k.Acc.Online.Props.WeaponComponents);
        Assert.StartsWith("ffffffff", await Call(3, 1, 28, 0));                             // unknown component grade
    }

    private sealed class Capture(List<byte[]> frames) : IKbeOut
    {
        public Task Send(ushort msgId, byte[] payload) { frames.Add(payload); return Task.CompletedTask; }
    }

    // ---- relations ---------------------------------------------------------------------------------------------

    [Fact]
    public void Try_add_weapon_relation_returns_new_totals_for_relation_weapons_only()
    {
        var k = new OnlineKit();
        Weapons(k, Yoyo, new SystemWeaponRow(45, 5, 1, 2, []));
        k.Edit(a => a.Online.Weapons.Relations[512] = new WeaponRelation { Value = 100 });
        var r = k.Common("TryAddWeaponRelationRequest", w =>
        {
            w.VarintField(1, 2);
            w.LenField(2, [0x08, 0x80, 0x04, 0x10, 0x28]);                                  // {512: +40}
            w.LenField(2, [0x08, 0x2d, 0x10, 0x05]);                                        // {45: +5}: no relations
        });
        Assert.Equal("0a06" + "088004" + "108c01", Hex(r.Value));                          // {512: 140}
        Assert.Equal("type.googleapis.com/riovox.protocol.kbe.client.TryAddWeaponRelationResponse", r.TypeUrl);
        k.Common("TryAddWeaponRelationRequest", w => w.LenField(2, [0x08, 0x80, 0x04, 0x10, 0xff, 0xff, 0x03]));
        Assert.Equal(5500u, k.Acc.Online.Weapons.Relations[512].Value);                   // clamped at the top threshold
        // No relation table at all: an empty map (the answer before this step).
        var empty = new OnlineKit();
        Assert.Empty(empty.Common("TryAddWeaponRelationRequest", w => w.LenField(2, [0x08, 0x80, 0x04, 0x10, 0x28])).Value);
    }

    [Fact]
    public void Relation_rewards_are_granted_once_when_the_threshold_is_reached()
    {
        var k = new OnlineKit();
        Weapons(k, Yoyo);
        Assert.Empty(k.Common("ReceiveWeaponRelationRewardsRequest", w => { w.VarintField(1, 512); w.VarintField(2, 1); }).Value);
        k.Edit(a => a.Online.Weapons.Relations[512] = new WeaponRelation { Value = 140 });
        var r = k.Common("ReceiveWeaponRelationRewardsRequest", w => { w.VarintField(1, 512); w.VarintField(2, 1); });
        Assert.Equal("0801" + "1206" + "0a04" + "08021032", Hex(r.Value));                // Gem x50
        Assert.Equal([1u], k.Acc.Online.Weapons.Relations[512].Received);
        Assert.Empty(k.Common("ReceiveWeaponRelationRewardsRequest", w => { w.VarintField(1, 512); w.VarintField(2, 1); }).Value);
        Assert.Empty(k.Common("ReceiveWeaponRelationRewardsRequest", w => { w.VarintField(1, 512); w.VarintField(2, 2); }).Value);
        Assert.Equal("b2020b" + "088004" + "1206" + "088c01" + "120101", OnlineKit.Chunks(k.Login(), 38));   // {512: {140, [1]}}
    }

    // ---- promotion, try cards ----------------------------------------------------------------------------------

    [Fact]
    public void Promotion_buy_owns_the_weapon_and_retires_its_cards()
    {
        var k = new OnlineKit();
        Weapons(k, new SystemWeaponRow(90, 5, 3, 2, []));
        k.Edit(a => { a.Online.Props.TryCards[90] = new TryCard { Level = 5, Expire = 9 }; a.Online.Props.CutCards[90] = new CutCard { Cut = 0.5f }; });
        Assert.Equal("0801", Hex(k.Common("BuyPromotionWeaponRequest", w => { w.VarintField(1, 90); w.VarintField(2, 7); }).Value));
        var a = k.Acc;
        Assert.Contains(90u, a.SystemWeapons);
        Assert.Equal(7u, a.WeaponLevels[90]);
        Assert.Empty(a.Online.Props.TryCards);
        Assert.Empty(a.Online.Props.CutCards);
        Assert.Equal("0803", Hex(k.Common("BuyPromotionWeaponRequest", w => w.VarintField(1, 90)).Value));   // Owned
    }

    [Fact]
    public void Expired_try_card_is_deleted_and_answered_with_alias_99()
    {
        var k = new OnlineKit();
        k.Edit(a => a.Online.Props.TryCards[90] = new TryCard { Level = 5, Expire = 9 });
        var p = Assert.Single(k.Method(AvatarDef.Req.NotifyPropsExpired, w => { w.I32(6); w.U32(90); }).Pushes);
        Assert.Equal(AvatarDef.Method_onWeaponTryCardExpired, p.Alias);
        Assert.Equal("5a000000" + "05000000" + "00000000", OnlineKit.Args(p));
        Assert.Empty(k.Acc.Online.Props.TryCards);
        Assert.Empty(k.Method(AvatarDef.Req.NotifyPropsExpired, w => { w.I32(6); w.U32(90); }).Pushes);   // already gone
        Assert.Empty(k.Method(AvatarDef.Req.NotifyPropsExpired, w => { w.I32(7); w.U32(90); }).Pushes);
    }

    // ---- monster retrofit ----------------------------------------------------------------------------------------

    [Fact]
    public void Monster_retrofit_modify_reset_and_buy_factors()
    {
        var k = new OnlineKit();
        Assert.Equal("0801", Hex(k.Common("BuyMonsterFactorRequest", w => { w.VarintField(1, 100); w.VarintField(2, 10); }).Value));
        var r = k.Common("ModifyMonsterRetrofitRequest", w => { w.VarintField(1, 3); w.LenField(2, [0x08, 0x01, 0x10, 0x02]); w.VarintField(3, 4); });
        Assert.Equal("0801", Hex(r.Value));
        Assert.Equal(6u, k.Acc.Online.Props.MonsterFactors);
        Assert.Equal("ca010a" + "0803" + "1206" + "12040801" + "1002", OnlineKit.Chunks(k.Login(), 25));   // {3: {2 {1: 2}}}
        Assert.Equal("0803", Hex(k.Common("ModifyMonsterRetrofitRequest", w => { w.VarintField(1, 3); w.VarintField(3, 20); }).Value));
        Assert.Equal("0801", Hex(k.Common("ResetMonsterRetrofitRequest", w => { w.VarintField(1, 3); w.VarintField(3, 4); }).Value));
        Assert.Equal(10u, k.Acc.Online.Props.MonsterFactors);
        Assert.Empty(k.Acc.Online.Weapons.Monsters[3].RetrofitPoints);
        Assert.Equal("", OnlineKit.Chunks(k.Login(), 25));                                 // nothing left to emit
    }

    // ---- login: equipped weapon skin per weapon --------------------------------------------------------------------

    [Fact]
    public void Equipped_weapon_skin_reaches_its_weapon_through_the_skin_table()
    {
        var k = new OnlineKit();
        k.Config.Preload<IReadOnlyDictionary<uint, WeaponSkinRow>>("system_weapon_skin", new Dictionary<uint, WeaponSkinRow>
        {
            [552] = new(552, 45, 3, ""), [553] = new(553, 45, 3, ""),
        });
        k.Edit(a => { a.SystemWeapons.Add(45); a.EquippedWeaponSkins.AddRange([553u, 552u]); });
        Assert.EndsWith("20a804", Hex(OnlineKit.Field(OnlineKit.Field(k.Login(), 1), 2)));   // WeaponExtraData 4 = 552 (most recent)
    }

    /// <summary>A packed uint32 run.</summary>
    private sealed class ProtoReaderList(byte[] b)
    {
        public List<uint> Values { get; } = Read(b);
        private static List<uint> Read(byte[] b)
        {
            var r = new ProtoReader(b);
            var l = new List<uint>();
            while (!r.End) l.Add((uint)r.Varint());
            return l;
        }
    }
}
