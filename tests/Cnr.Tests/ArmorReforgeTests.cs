using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Equip;

namespace Cnr.Tests;

/// <summary>
/// System-armor attributes and the reforge window (Online/Equip/ArmorReforge): the client's attribute pool, the initial
/// draw, ReforgeArmorRequest, KBE 41 (save / discard), 42 (exchange) and 43 (card inlay), the login / buy / reward
/// carriers, and a model of the window's lock-button code that threw on the device (ArgumentOutOfRangeException in
/// ArmorReforgeWindow.OnLockBtnClick). Synthetic accounts and ids only. Expected; to be confirmed on a device.
/// </summary>
public class ArmorReforgeTests
{
    private const ulong Avatar = 10_000_001;
    private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

    // ---- decoding helpers (independent of the encoder) --------------------------------------------------------------

    private static (uint Type, uint Weapon, int Value) DecodeItem(byte[] b)
    {
        var r = new ProtoReader(b);
        uint t = 0, wpn = 0; int v = 0;
        while (r.ReadTag(out int f, out int wire))
        {
            if (f == 1 && wire == 0) t = (uint)r.Varint();
            else if (f == 2 && wire == 0) wpn = (uint)r.Varint();
            else if (f == 3 && wire == 0) v = unchecked((int)r.Varint());
            else r.Skip(wire);
        }
        return (t, wpn, v);
    }

    private static (List<(uint Type, uint Weapon, int Value)> Props, List<(uint Type, uint Weapon, int Value)> Temp) DecodeExtra(byte[] b)
    {
        var props = new List<(uint, uint, int)>();
        var temp = new List<(uint, uint, int)>();
        var r = new ProtoReader(b);
        while (r.ReadTag(out int f, out int wire))
        {
            if (f == 1 && wire == 2) props.Add(DecodeItem(r.Bytes()));
            else if (f == 2 && wire == 2) temp.Add(DecodeItem(r.Bytes()));
            else r.Skip(wire);
        }
        return (props, temp);
    }

    private static bool InPool((uint Type, uint Weapon, int Value) x)
        => ArmorReforge.Pool.Any(p => p.Type == x.Type && p.Weapon == x.Weapon && x.Value >= p.Min && x.Value <= p.Max);

    private static LocalAccount Acc(ulong avatar = Avatar) => new() { AvatarId = avatar };

    // ---- the pool --------------------------------------------------------------------------------------------------

    [Fact]
    public void Pool_is_the_clients_61_row_table_with_distinct_keys()
    {
        var pool = ArmorReforge.Pool;
        Assert.Equal(61, pool.Length);
        Assert.Equal(61, pool.Select(p => (p.Type, p.Weapon)).Distinct().Count());
        Assert.All(pool, p => Assert.Equal(1, p.Min));
        Assert.All(pool, p => Assert.InRange(p.Max, 1, 16));
        Assert.DoesNotContain(pool, p => ArmorReforge.IsSpecial(p.Type));
        // Spot rows (ArmorAttributeToolClass .cctor 0x37BC388).
        Assert.Equal(new ArmorReforge.PoolRow(0, 0, 1, 10), pool[0]);
        Assert.Contains(new ArmorReforge.PoolRow(6, 4, 1, 16), pool);
        Assert.Contains(new ArmorReforge.PoolRow(5, 6, 1, 10), pool);
        Assert.Contains(new ArmorReforge.PoolRow(9, 18, 1, 1), pool);
        Assert.Equal(new[] { 1, 7, 6, 7, 8, 7, 7, 8, 7, 3 }, Enumerable.Range(0, 10).Select(t => pool.Count(p => p.Type == t)).ToArray());
    }

    // ---- the initial draw ---------------------------------------------------------------------------------------------

    [Fact]
    public void Initial_attributes_are_three_distinct_pool_rows_and_deterministic()
    {
        for (uint id = 1; id <= 500; id++)
        {
            var a = ArmorReforge.Initial(Avatar, id);
            Assert.Equal(ArmorReforge.NormalCount, a.Count);
            Assert.Equal(3, a.Select(x => (x.Type, x.Weapon)).Distinct().Count());
            Assert.All(a, x => Assert.True(InPool((x.Type, x.Weapon, x.Value)), $"armor {id}: {x.Type}/{x.Weapon}={x.Value}"));
            Assert.Equal(ArmorReforge.Describe(a), ArmorReforge.Describe(ArmorReforge.Initial(Avatar, id)));
        }
        // Different armors and different players draw differently (not one fixed triple).
        var distinct = Enumerable.Range(1, 50).Select(i => ArmorReforge.Describe(ArmorReforge.Initial(Avatar, (uint)i))).Distinct().Count();
        Assert.True(distinct > 40, $"{distinct} distinct draws of 50");
        Assert.NotEqual(ArmorReforge.Describe(ArmorReforge.Initial(Avatar, 7)), ArmorReforge.Describe(ArmorReforge.Initial(Avatar + 1, 7)));
    }

    [Fact]
    public void Extra_data_wire_shape_is_properties_then_temp_with_proto3_defaults_omitted()
    {
        List<ArmorAttribute> props = [new() { Type = 0, Weapon = 0, Value = 7 }, new() { Type = 6, Weapon = 4, Value = 16 }];
        List<ArmorAttribute> temp = [new() { Type = 10, Weapon = 0, Value = 3001 }];
        // 0a02 1807 | 0a06 0806 1004 1810 | 12 05 080a 18b917
        Assert.Equal("0a0218070a06080610041810120508" + "0a18b917", Hex(ArmorReforge.ExtraData(props, temp)));
        Assert.Equal("", Hex(ArmorReforge.ExtraData([], [])));
    }

    // ---- reforge / save / discard -------------------------------------------------------------------------------------

    [Fact]
    public void Reforge_keeps_locked_attributes_redraws_the_others_and_leaves_the_own_ones_pending()
    {
        var a = Acc();
        var before = ArmorReforge.Initial(Avatar, 300);
        for (int round = 0; round < 200; round++)
        {
            var e = ArmorReforge.Reforge(a, 300, [0u, 2u])!;
            Assert.Equal(ArmorReforge.Describe(before), ArmorReforge.Describe(e.Properties));    // own attributes unchanged
            Assert.Equal(3, e.Temp.Count);
            Assert.Equal(ArmorReforge.Describe([before[0]]), ArmorReforge.Describe([e.Temp[0]])); // locked 0 and 2 kept
            Assert.Equal(ArmorReforge.Describe([before[2]]), ArmorReforge.Describe([e.Temp[2]]));
            Assert.True(InPool((e.Temp[1].Type, e.Temp[1].Weapon, e.Temp[1].Value)));
            Assert.Equal(3, e.Temp.Select(x => (x.Type, x.Weapon)).Distinct().Count());
        }
        // Unlocked draws vary (the account RNG advances).
        var seen = new HashSet<string>();
        for (int i = 0; i < 30; i++) seen.Add(ArmorReforge.Describe(ArmorReforge.Reforge(a, 300, [])!.Temp));
        Assert.True(seen.Count > 20);
    }

    [Fact]
    public void Lock_indices_count_normal_attributes_only_and_specials_are_never_redrawn()
    {
        var a = Acc();
        ArmorReforge.Inlay(a, 5, 4242);                                     // [n0, n1, n2, special]
        var props = a.Online.Equip.SystemArmorAttributes[5].Properties;
        props.Insert(1, props[3]); props.RemoveAt(4);                       // [n0, special, n1, n2]
        var snapshot = props.Select(x => x.Copy()).ToList();
        for (int round = 0; round < 100; round++)
        {
            var e = ArmorReforge.Reforge(a, 5, [1u])!;                      // lock the second NORMAL attribute (n1)
            Assert.Equal(ArmorReforge.Describe([snapshot[1]]), ArmorReforge.Describe([e.Temp[1]]));   // the card stays in place
            Assert.Equal(ArmorReforge.Describe([snapshot[2]]), ArmorReforge.Describe([e.Temp[2]]));   // n1 locked
            Assert.False(ArmorReforge.IsSpecial(e.Temp[0].Type));
            Assert.False(ArmorReforge.IsSpecial(e.Temp[3].Type));
        }
    }

    [Fact]
    public void Save_makes_the_pending_attributes_the_armors_own_and_discard_drops_them()
    {
        var a = Acc();
        var temp = ArmorReforge.Reforge(a, 9, [])!.Temp.Select(x => x.Copy()).ToList();
        var saved = ArmorReforge.Replace(a, 9, save: true)!;
        Assert.Equal(ArmorReforge.Describe(temp), ArmorReforge.Describe(saved.Properties));
        Assert.Empty(saved.Temp);
        Assert.Equal(ArmorReforge.Describe(temp), ArmorReforge.Describe(ArmorReforge.Current(a, 9)));

        ArmorReforge.Reforge(a, 9, []);
        var kept = ArmorReforge.Replace(a, 9, save: false)!;
        Assert.Equal(ArmorReforge.Describe(temp), ArmorReforge.Describe(kept.Properties));
        Assert.Empty(kept.Temp);
        // A save with nothing pending changes nothing.
        Assert.Equal(ArmorReforge.Describe(temp), ArmorReforge.Describe(ArmorReforge.Replace(a, 9, save: true)!.Properties));
    }

    // ---- inlay / exchange --------------------------------------------------------------------------------------------

    [Fact]
    public void Inlay_appends_or_overwrites_the_special_card_attribute_like_the_client()
    {
        var a = Acc();
        var e = ArmorReforge.Inlay(a, 11, 3001)!;
        Assert.Equal(4, e.Properties.Count);
        Assert.Equal((10u, 0u, 3001), (e.Properties[3].Type, e.Properties[3].Weapon, e.Properties[3].Value));
        e = ArmorReforge.Inlay(a, 11, 3002)!;
        Assert.Equal(4, e.Properties.Count);
        Assert.Equal(3002, e.Properties[3].Value);
        Assert.Equal(ArmorReforge.Describe(ArmorReforge.Initial(Avatar, 11)), ArmorReforge.Describe(e.Properties.Take(3)));
    }

    [Fact]
    public void Exchange_swaps_the_normal_attributes_and_keeps_each_armors_card()
    {
        var a = Acc();
        ArmorReforge.Inlay(a, 21, 5001);
        ArmorReforge.Reforge(a, 22, []);                                     // pending attributes are dropped by the exchange
        var n21 = ArmorReforge.Initial(Avatar, 21);
        var n22 = ArmorReforge.Initial(Avatar, 22);
        Assert.True(ArmorReforge.Exchange(a, 21, 22));
        var m = a.Online.Equip.SystemArmorAttributes;
        Assert.Equal(ArmorReforge.Describe(n22) + "[10/0=5001]", ArmorReforge.Describe(m[21].Properties.Take(3)) + ArmorReforge.Describe(m[21].Properties.Skip(3)));
        Assert.Equal(ArmorReforge.Describe(n21), ArmorReforge.Describe(m[22].Properties));
        Assert.Empty(m[21].Temp);
        Assert.Empty(m[22].Temp);
        Assert.True(ArmorReforge.Exchange(a, 21, 21));
    }

    // ---- the window's lock-button code (model of OnLockBtnClick / InitLockState) ---------------------------------------

    /// <summary>InitLockState (0x4522100): canLockCount from the number of non-special attributes (1 -> 0, 2 -> 1,
    /// 3 -> 2; any other count leaves the previous value, 0 on a fresh window).</summary>
    private static int CanLockCount(IEnumerable<(uint Type, uint Weapon, int Value)> props)
        => props.Count(x => x.Type != 10) switch { 1 => 0, 2 => 1, 3 => 2, _ => 0 };

    /// <summary>OnLockBtnClick (0x452386C) for button <paramref name="i"/>: under the cap a new index is added; at the cap
    /// a locked index is removed, otherwise lockItems[0] is read (and replaced) — the read that threw on the device.</summary>
    private static void Click(List<int> lockItems, int canLock, int i)
    {
        bool has = lockItems.Contains(i);
        if (lockItems.Count < canLock && !has) { lockItems.Add(i); return; }
        if (has) { lockItems.Remove(i); return; }
        int first = lockItems[0];                                           // ArgumentOutOfRangeException when empty
        if (lockItems.Contains(first)) lockItems.Remove(first);
        lockItems.Add(i);
    }

    [Fact]
    public void Model_the_old_empty_attributes_threw_on_a_lock_tap()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Click([], CanLockCount([]), 0));
    }

    [Fact]
    public void Model_lock_taps_on_the_login_attributes_never_throw()
    {
        var a = Acc();
        a.SystemArmors.AddRange([3, 4, 5]);
        ArmorReforge.Inlay(a, 4, 77);                                       // one armor with a card too
        var login = AvatarDataBuilder.Build(a);
        foreach (var entry in FieldChunks.Split(login).Items.Where(c => c.Field == 10))
        {
            var map = new ProtoReader(FieldChunks.Payload(entry.Raw));
            byte[] value = [];
            while (map.ReadTag(out int f, out int wire)) { if (f == 2) value = map.Bytes(); else map.Skip(wire); }
            var props = DecodeExtra(value).Props;
            int canLock = CanLockCount(props);
            Assert.Equal(2, canLock);
            var locks = new List<int>();
            var rng = new Random(1);
            for (int tap = 0; tap < 200; tap++)
            {
                Click(locks, canLock, rng.Next(3));
                Assert.InRange(locks.Count, 0, canLock);
            }
        }
    }

    // ---- ReforgeArmorRequest ---------------------------------------------------------------------------------------

    [Fact]
    public void ReforgeArmorRequest_answers_success_with_the_current_and_pending_attributes()
    {
        var k = new OnlineKit();
        k.Edit(a => a.SystemArmors.Add(417));
        var avatar = k.Acc.AvatarId;
        var r = k.Common("ReforgeArmorRequest", w => { w.VarintField(1, 417); w.VarintField(2, 1); w.PackedUInt32(4, [1]); w.VarintField(5, 1); });
        Assert.Equal(1, r.ErrorCode);
        var reader = new ProtoReader(r.Value);
        Assert.True(reader.ReadTag(out int f1, out _)); Assert.Equal(1, f1); Assert.Equal(1UL, reader.Varint());   // code Success
        Assert.True(reader.ReadTag(out int f2, out int w2)); Assert.Equal((2, 2), (f2, w2));                         // systemArmor
        var (props, temp) = DecodeExtra(reader.Bytes());
        Assert.False(reader.ReadTag(out _, out _));
        var initial = ArmorReforge.Initial(avatar, 417);
        Assert.Equal(initial.Select(x => (x.Type, x.Weapon, x.Value)), props);
        Assert.Equal(3, temp.Count);
        Assert.Equal(props[1], temp[1]);                                    // lock index 1 kept
        Assert.All(temp, x => Assert.True(InPool(x)));
        // Stored: the pending attributes come back at login, the own ones are unchanged.
        var stored = k.Acc.Online.Equip.SystemArmorAttributes[417];
        Assert.Equal(temp, stored.Temp.Select(x => (x.Type, x.Weapon, x.Value)));
        Assert.Equal(0, k.Acc.Online.Daily.Get(DailyKeys.FreeReforge, (ulong)OnlineKit.T0));
    }

    [Fact]
    public void A_free_reforge_counts_daily_key_9_and_custom_or_malformed_requests_get_the_empty_failure()
    {
        var k = new OnlineKit();
        k.Common("ReforgeArmorRequest", w => { w.VarintField(1, 417); w.VarintField(2, 1); w.VarintField(3, 1); });
        Assert.Equal(1, k.Acc.Online.Daily.Get(DailyKeys.FreeReforge, (ulong)OnlineKit.T0));

        var custom = k.Common("ReforgeArmorRequest", w => { w.VarintField(1, 3); w.VarintField(3, 0); });
        Assert.Empty(custom.Value);                                         // code Unknown: failure message, no coin shop
        Assert.DoesNotContain(3u, k.Acc.Online.Equip.SystemArmorAttributes.Keys);
        var malformed = k.Common("ReforgeArmorRequest", w => { w.VarintField(1, 417); w.VarintField(2, 1); w.LenField(4, [0xff]); });
        Assert.Empty(malformed.Value);
        var zero = k.Common("ReforgeArmorRequest", w => w.VarintField(2, 1));
        Assert.Empty(zero.Value);
    }

    // ---- KBE 41 / 42 / 43 and the login ----------------------------------------------------------------------------

    private sealed class Capture : IKbeOut
    {
        public readonly List<byte[]> Payloads = [];
        public Task Send(ushort msgId, byte[] payload) { Payloads.Add(payload); return Task.CompletedTask; }
    }

    /// <summary>Run base method <paramref name="utype"/> with <paramref name="args"/> and return the reply arguments
    /// (after the entity id and the alias byte).</summary>
    private static async Task<KbeReader> Base(AvatarStoreHandlers h, ulong accountId, ushort utype, Action<KbeWriter> args)
    {
        var w = new KbeWriter(); args(w);
        var b = w.ToArray();
        var cap = new Capture();
        await h.Handle(cap, accountId, 1, utype, new KbeReader(b, 0, b.Length));
        var p = Assert.Single(cap.Payloads);
        return new KbeReader(p, 5, p.Length);
    }

    [Fact]
    public async Task Save_and_discard_over_kbe_41_answer_the_resulting_attributes_and_reach_the_login()
    {
        var k = new OnlineKit();
        k.Edit(a => a.SystemArmors.Add(417));
        var h = new AvatarStoreHandlers(k.Store);
        var r1 = k.Common("ReforgeArmorRequest", w => { w.VarintField(1, 417); w.VarintField(2, 1); });
        var temp = k.Acc.Online.Equip.SystemArmorAttributes[417].Temp.Select(x => (x.Type, x.Weapon, x.Value)).ToList();

        var r = await Base(h, k.Id, 41, w => { w.U32(417); w.U8(1); w.U8(1); });
        Assert.Equal(AvatarDef.SuccessCode, r.I32());
        Assert.Equal(417u, r.U32());
        Assert.Equal(1, r.U8());
        var (props, pending) = DecodeExtra(r.Blob());
        Assert.Equal(temp, props);
        Assert.Empty(pending);

        // Login: the saved attributes, nothing pending.
        var entry = TestData.SystemArmorEntry(k.Acc.AvatarId, 417);
        var login = Hex(k.Login());
        Assert.DoesNotContain(entry, login);
        var e = new ProtoWriter(); e.VarintField(1, 417); e.LenField(2, ArmorReforge.ExtraData(k.Acc.Online.Equip.SystemArmorAttributes[417], withTemp: true));
        var w10 = new ProtoWriter(); w10.LenField(10, e.ToArray());
        Assert.Contains(Hex(w10.ToArray()), login);
        Assert.Equal(temp, DecodeExtra(ArmorReforge.ExtraDataFor(k.Acc, 417)).Props);

        // Discard after another reforge: the saved attributes stay.
        k.Common("ReforgeArmorRequest", w => { w.VarintField(1, 417); w.VarintField(2, 1); });
        r = await Base(h, k.Id, 41, w => { w.U32(417); w.U8(1); w.U8(0); });
        Assert.Equal(AvatarDef.SuccessCode, r.I32());
        r.U32(); r.U8();
        Assert.Equal(temp, DecodeExtra(r.Blob()).Props);
        Assert.Empty(k.Acc.Online.Equip.SystemArmorAttributes[417].Temp);

        // A custom armor fails closed with an empty blob.
        r = await Base(h, k.Id, 41, w => { w.U32(9); w.U8(0); w.U8(1); });
        Assert.Equal(AvatarStoreHandlers.FailClosedCode, r.I32());
    }

    [Fact]
    public async Task Kbe_42_and_43_echo_and_mirror_the_exchange_and_the_card_on_system_armors()
    {
        var k = new OnlineKit();
        var h = new AvatarStoreHandlers(k.Store);
        ulong avatar = k.Acc.AvatarId;

        var r = await Base(h, k.Id, 43, w => { w.U32(31); w.U8(1); w.U32(6001); w.U8(0); });
        Assert.Equal(AvatarDef.SuccessCode, r.I32());
        Assert.Equal((31u, (byte)1, 6001u, (byte)0), (r.U32(), r.U8(), r.U32(), r.U8()));
        var p31 = k.Acc.Online.Equip.SystemArmorAttributes[31].Properties;
        Assert.Equal((10u, 6001), (p31[3].Type, p31[3].Value));

        r = await Base(h, k.Id, 42, w => { w.U32(31); w.U8(1); w.U32(32); w.U8(1); w.U8(0); });
        Assert.Equal(AvatarDef.SuccessCode, r.I32());
        Assert.Equal((31u, (byte)1, 32u, (byte)1, (byte)0), (r.U32(), r.U8(), r.U32(), r.U8(), r.U8()));
        var m = k.Acc.Online.Equip.SystemArmorAttributes;
        Assert.Equal(ArmorReforge.Describe(ArmorReforge.Initial(avatar, 32)), ArmorReforge.Describe(m[31].Properties.Take(3)));
        Assert.Equal(6001, m[31].Properties[3].Value);
        Assert.Equal(ArmorReforge.Describe(ArmorReforge.Initial(avatar, 31)), ArmorReforge.Describe(m[32].Properties));

        // Custom armors: echo only.
        int before = m.Count;
        r = await Base(h, k.Id, 43, w => { w.U32(40); w.U8(0); w.U32(6002); w.U8(0); });
        Assert.Equal(AvatarDef.SuccessCode, r.I32());
        r = await Base(h, k.Id, 42, w => { w.U32(40); w.U8(0); w.U32(31); w.U8(1); w.U8(0); });
        Assert.Equal(AvatarDef.SuccessCode, r.I32());
        Assert.Equal(before, k.Acc.Online.Equip.SystemArmorAttributes.Count);
    }

    [Fact]
    public void Stored_attributes_survive_a_reload_of_the_save()
    {
        var k = new OnlineKit();
        k.Common("ReforgeArmorRequest", w => { w.VarintField(1, 417); w.VarintField(2, 1); });
        var want = ArmorReforge.Describe(k.Acc.Online.Equip.SystemArmorAttributes[417].Temp);
        var reloaded = new AccountStore(k.Dir, k.Time).Get(k.Id)!;
        Assert.Equal(want, ArmorReforge.Describe(reloaded.Online.Equip.SystemArmorAttributes[417].Temp));
    }

    [Fact]
    public void An_armor_reward_carries_the_attributes_as_extra_data()
    {
        var a = Acc();
        var res = Cnr.Services.Online.Rewards.RewardEngine.Apply(a, [new Cnr.Services.Online.Rewards.Reward(16, 1, 417)],
            Cnr.Services.Online.Rewards.RewardSource.ClientApplies, DateTimeOffset.FromUnixTimeSeconds(OnlineKit.T0),
            Cnr.Services.Online.Config.GameConfig.Empty);
        Assert.Equal(Hex(ArmorReforge.ExtraDataFor(a, 417)), Hex(Assert.Single(res.Granted).ExtraData!));
        Assert.Equal(3, DecodeExtra(res.Granted[0].ExtraData!).Props.Count);
    }
}
