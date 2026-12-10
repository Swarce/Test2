using System.Net.Sockets;
using System.Text;
using Cnr.Core;
using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Equip;

namespace Cnr.Tests;

/// <summary>
/// Task 17 (buy skins / BP-only items), server side: the store CommonRequests in <see cref="StoreCommonHandlers"/>, their
/// persistence in <see cref="AccountStore"/>, the login fields (AvatarData 21/23/24/26, EquippedData 7/9) and the
/// reqBuySystemItemGroup (utype 39) BLOB_LIST fix. Every expected byte string was computed by an independent encoder
/// (a Python varint/length-delimited writer, not this code) from the field numbers read from the client's descriptors;
/// the AvatarData vector also parses with the client's own AvatarData descriptor. Ids are synthetic. Client behaviour on
/// these replies is expected from the disassembly; to be confirmed on a device.
/// </summary>
public sealed class StoreCommonTests
{
    private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

    private const string TypePrefixHex = "747970652e676f6f676c65617069732e636f6d2f72696f766f782e70726f746f636f6c2e6b62652e636c69656e742e";

    // ---- CommonResponse frames (callId 1, ErrorCode 1, Any{type_url, 08 01}) -------------------------------------

    public static TheoryData<string, int, string> Replies => new()
    {
        { StoreCommonHandlers.BuyCharacterItemResponseType, 71,
          "080110011a4d0a47" + TypePrefixHex + "4275794368617261637465724974656d526573706f6e736512020801" },
        { StoreCommonHandlers.ModifyEquippedCharacterItemResponseType, 82,
          "080110011a580a52" + TypePrefixHex + "4d6f6469667945717569707065644368617261637465724974656d526573706f6e736512020801" },
        { StoreCommonHandlers.ActiveFlyEffectResponseType, 70,
          "080110011a4c0a46" + TypePrefixHex + "416374697665466c79456666656374526573706f6e736512020801" },
        { StoreCommonHandlers.EquipFlyEffectResponseType, 69,
          "080110011a4b0a45" + TypePrefixHex + "4571756970466c79456666656374526573706f6e736512020801" },
        { StoreCommonHandlers.BuyMutationMonsterResponseType, 73,
          "080110011a4f0a49" + TypePrefixHex + "4275794d75746174696f6e4d6f6e73746572526573706f6e736512020801" },
        { StoreCommonHandlers.ModifyEquippedMutationMonsterResponseType, 84,
          "080110011a5a0a54" + TypePrefixHex + "4d6f6469667945717569707065644d75746174696f6e4d6f6e73746572526573706f6e736512020801" },
        { StoreCommonHandlers.UnlockOrUpgradeSurvivalPropsResponseType, 83,
          "080110011a590a53" + TypePrefixHex + "556e6c6f636b4f7255706772616465537572766976616c50726f7073526573706f6e736512020801" },
        { StoreCommonHandlers.UpdateCollectItemResponseType, 72,
          "080110011a4e0a48" + TypePrefixHex + "557064617465436f6c6c6563744974656d526573706f6e736512020801" },
    };

    [Theory]
    [MemberData(nameof(Replies))]
    public void Common_response_is_exact(string typeUrl, int typeUrlLength, string expected)
    {
        Assert.Equal(typeUrlLength, Encoding.UTF8.GetByteCount(typeUrl));
        Assert.Equal(expected, Hex(EquipCodec.CommonResponseSuccess(1, typeUrl)));
    }

    [Fact]
    public void Every_handled_method_has_its_response_type()
    {
        foreach (var m in new[] { "BuyCharacterItem", "ModifyEquippedCharacterItem", "ActiveFlyEffect", "EquipFlyEffect",
                                  "BuyMutationMonster", "ModifyEquippedMutationMonster", "UnlockOrUpgradeSurvivalProps",
                                  "UpdateCollectItem" })
            Assert.True(StoreCommonHandlers.Handles(m + "Request"));
        Assert.False(StoreCommonHandlers.Handles("UpdateEquippedWeapons_2_Request"));
        Assert.False(StoreCommonHandlers.Handles("BuyCharacterItemResponse"));
    }

    // ---- handlers: state + reply type ---------------------------------------------------------------------------

    private static (AccountStore store, ulong id, StoreCommonHandlers h, string dir) New()
    {
        var dir = TestData.TempDir();
        var store = new AccountStore(dir, new SystemClock());
        return (store, store.ForWorld("tester").AccountId, new StoreCommonHandlers(store), dir);
    }

    private static byte[] B(string hex) => Convert.FromHexString(hex);

    [Fact]
    public void Handlers_persist_and_answer_success()
    {
        var (store, id, h, dir) = New();
        Assert.Equal(StoreCommonHandlers.BuyCharacterItemResponseType, h.Handle(id, "BuyCharacterItemRequest", B("084b")));     // itemId 75
        Assert.Equal(StoreCommonHandlers.BuyCharacterItemResponseType, h.Handle(id, "BuyCharacterItemRequest", B("084b")));     // again: idempotent
        Assert.Equal(StoreCommonHandlers.ModifyEquippedCharacterItemResponseType, h.Handle(id, "ModifyEquippedCharacterItemRequest", B("084b")));
        Assert.Equal(StoreCommonHandlers.ActiveFlyEffectResponseType, h.Handle(id, "ActiveFlyEffectRequest", B("08451001")));   // 69, isFree
        Assert.Equal(StoreCommonHandlers.EquipFlyEffectResponseType, h.Handle(id, "EquipFlyEffectRequest", B("0845")));
        Assert.Equal(StoreCommonHandlers.BuyMutationMonsterResponseType, h.Handle(id, "BuyMutationMonsterRequest", B("0803")));
        string u = StoreCommonHandlers.UnlockOrUpgradeSurvivalPropsResponseType;
        Assert.Equal(u, h.Handle(id, "UnlockOrUpgradeSurvivalPropsRequest", B("083f1012")));   // glider 18
        Assert.Equal(u, h.Handle(id, "UnlockOrUpgradeSurvivalPropsRequest", B("083e1002")));   // guard 2
        Assert.Equal(u, h.Handle(id, "UnlockOrUpgradeSurvivalPropsRequest", B("08401004")));   // dive effect 4
        Assert.Equal(u, h.Handle(id, "UnlockOrUpgradeSurvivalPropsRequest", B("083b1005")));   // strategy tool 5: lv 1
        Assert.Equal(u, h.Handle(id, "UnlockOrUpgradeSurvivalPropsRequest", B("083b1009")));   // strategy tool 9: lv 1
        Assert.Equal(u, h.Handle(id, "UnlockOrUpgradeSurvivalPropsRequest", B("083b1009")));   // ... upgraded: lv 2
        Assert.Equal(u, h.Handle(id, "UnlockOrUpgradeSurvivalPropsRequest", B("08051007")));   // unknown propsType 5: answered, not stored
        Assert.Equal(StoreCommonHandlers.UpdateCollectItemResponseType, h.Handle(id, "UpdateCollectItemRequest", B("0801101f1801204b")));

        var a = new AccountStore(dir, new SystemClock()).Get(id)!;   // reloaded from disk
        Assert.Equal([75u], a.CharacterItems);
        Assert.Equal(75u, a.CharacterItemId);
        Assert.Equal([69u], a.FlyEffects);
        Assert.Equal(69u, a.FlyEffectId);
        Assert.Equal([3u], a.MutationMonsterItems);
        Assert.Equal([2u], a.SurvivalGuards);
        Assert.Equal([18u], a.SurvivalGliders);
        Assert.Equal([4u], a.SurvivalDiveEffects);
        Assert.Equal(new Dictionary<uint, uint> { [5] = 1, [9] = 2 }, a.SurvivalStrategyTools);
        Assert.Equal(TestData.MigratedHead + "3213080812001a003845484b" + TestData.ArmorPlans + TestData.UgcSeed +
                     "aa010145ba010103c201014bd201190a060805120208010a060809120208021a01022201122a0104", Hex(AvatarDataBuilder.Build(a)));
    }

    [Fact]
    public void Monster_equip_list_is_stored_packed_or_unpacked_and_comes_back_in_EquippedData()
    {
        // The store follows a monster buy with ModifyEquippedMutationMonsterRequest{itemIds=1 repeated uint32}; the
        // overlay it raises closes only on this reply.
        var (store, id, h, dir) = New();
        string t = StoreCommonHandlers.ModifyEquippedMutationMonsterResponseType;
        Assert.Equal(t, h.Handle(id, "ModifyEquippedMutationMonsterRequest", B("0a020305")));   // packed [3,5]
        Assert.Equal([3u, 5u], new AccountStore(dir, new SystemClock()).Get(id)!.EquippedMutationMonsters);
        Assert.Equal(TestData.MigratedHead + "3213080812001a0042020305" + TestData.ArmorPlans + TestData.UgcSeed, Hex(AvatarDataBuilder.Build(store.Get(id)!)));
        Assert.Equal(t, h.Handle(id, "ModifyEquippedMutationMonsterRequest", B("08050803")));   // unpacked [5,3]: replaces
        Assert.Equal([5u, 3u], store.Get(id)!.EquippedMutationMonsters);
        Assert.Equal(t, h.Handle(id, "ModifyEquippedMutationMonsterRequest", []));             // empty list: none equipped
        Assert.Empty(store.Get(id)!.EquippedMutationMonsters);
        Assert.Equal(TestData.MigratedHead + "320f080812001a009001019a01009a0100" + TestData.UgcSeed, Hex(AvatarDataBuilder.Build(store.Get(id)!)));
        Assert.Null(h.Handle(id, "ModifyEquippedMutationMonsterRequest", B("0a0283")));        // truncated packed varint
        Assert.Empty(store.Get(id)!.EquippedMutationMonsters);
    }

    [Fact]
    public void Malformed_request_gets_no_reply_and_stores_nothing()
    {
        var (store, id, h, _) = New();
        Assert.Null(h.Handle(id, "BuyCharacterItemRequest", B("0a05")));          // length 5 with nothing after it
        Assert.Null(h.Handle(id, "UnlockOrUpgradeSurvivalPropsRequest", B("08"))); // truncated varint
        Assert.Null(h.Handle(id, "ActiveFlyEffectRequest", B("0f")));             // wire type 7
        var a = store.Get(id)!;
        Assert.Empty(a.CharacterItems);
        Assert.Empty(a.SurvivalStrategyTools);
        Assert.Empty(a.FlyEffects);
    }

    [Fact]
    public void Empty_request_means_id_0_and_unknown_fields_are_skipped()
    {
        var (store, id, h, _) = New();
        Assert.NotNull(h.Handle(id, "BuyMutationMonsterRequest", []));
        Assert.NotNull(h.Handle(id, "BuyCharacterItemRequest", B("1203616263084c")));   // unknown string field 2, then itemId 76
        var a = store.Get(id)!;
        Assert.Equal([0u], a.MutationMonsterItems);
        Assert.Equal([76u], a.CharacterItems);
    }

    // ---- AccountStore -------------------------------------------------------------------------------------------

    [Fact]
    public void AddOwned_is_idempotent_for_every_new_kind()
    {
        var (store, id, _, _) = New();
        foreach (var k in new[] { OwnedKind.CharacterItem, OwnedKind.FlyEffect, OwnedKind.MutationMonster, OwnedKind.SurvivalStrategyTool,
                                  OwnedKind.SurvivalGuard, OwnedKind.SurvivalGlider, OwnedKind.SurvivalDiveEffect })
        {
            Assert.True(store.AddOwned(id, k, 7));
            Assert.False(store.AddOwned(id, k, 7));
        }
        var a = store.Get(id)!;
        foreach (var l in new[] { a.CharacterItems, a.FlyEffects, a.MutationMonsterItems, a.SurvivalGuards, a.SurvivalGliders, a.SurvivalDiveEffects })
            Assert.Equal([7u], l);
        Assert.Equal(1u, a.SurvivalStrategyTools[7]);
        // An owned tool keeps its level through AddOwned; AddOrUpgradeStrategyTool raises it.
        Assert.Equal(2u, store.AddOrUpgradeStrategyTool(id, 7));
        Assert.False(store.AddOwned(id, OwnedKind.SurvivalStrategyTool, 7));
        Assert.Equal(2u, store.Get(id)!.SurvivalStrategyTools[7]);
        Assert.Equal(0u, store.AddOrUpgradeStrategyTool(999, 7));                  // unknown account
        // The appended values keep the old ones' numbers.
        Assert.Equal(5, (int)OwnedKind.WeaponEffect);
        Assert.Equal(6, (int)OwnedKind.CharacterItem);
        Assert.Equal(12, (int)OwnedKind.SurvivalDiveEffect);
    }

    [Fact]
    public void Strategy_tool_level_saturates()
    {
        var (store, id, _, _) = New();
        store.Mutate(id, a => a.SurvivalStrategyTools[3] = uint.MaxValue);
        Assert.Equal(uint.MaxValue, store.AddOrUpgradeStrategyTool(id, 3));
    }

    [Fact]
    public void Snapshot_does_not_share_the_new_collections()
    {
        var (store, id, _, _) = New();
        store.Mutate(id, a =>
        {
            a.CharacterItems.Add(1); a.FlyEffects.Add(2); a.MutationMonsterItems.Add(3); a.SurvivalGuards.Add(4);
            a.SurvivalGliders.Add(5); a.SurvivalDiveEffects.Add(6); a.SurvivalStrategyTools[7] = 1;
            a.EquippedMutationMonsters.Add(8);
        });
        var snap = store.Get(id)!;
        store.Mutate(id, a =>
        {
            a.CharacterItems.Add(11); a.FlyEffects.Add(12); a.MutationMonsterItems.Add(13); a.SurvivalGuards.Add(14);
            a.SurvivalGliders.Add(15); a.SurvivalDiveEffects.Add(16); a.SurvivalStrategyTools[7] = 2; a.SurvivalStrategyTools[17] = 1;
            a.EquippedMutationMonsters.Add(18);
        });
        Assert.Equal([1u], snap.CharacterItems);
        Assert.Equal([2u], snap.FlyEffects);
        Assert.Equal([3u], snap.MutationMonsterItems);
        Assert.Equal([4u], snap.SurvivalGuards);
        Assert.Equal([5u], snap.SurvivalGliders);
        Assert.Equal([6u], snap.SurvivalDiveEffects);
        Assert.Equal(new Dictionary<uint, uint> { [7] = 1 }, snap.SurvivalStrategyTools);
        Assert.Equal([8u], snap.EquippedMutationMonsters);
        snap.CharacterItems.Clear(); snap.SurvivalStrategyTools.Clear();      // and the other way round
        Assert.Equal([1u, 11u], store.Get(id)!.CharacterItems);
        Assert.Equal(2, store.Get(id)!.SurvivalStrategyTools.Count);
    }

    [Fact]
    public void Equipped_setters_persist_and_skip_no_op_saves()
    {
        var (store, id, _, dir) = New();
        Assert.True(store.SetEquippedCharacterItem(id, 75));
        Assert.True(store.SetEquippedFlyEffect(id, 69));
        Assert.True(store.SetEquippedFlyEffect(id, 69));                         // same value: still true, nothing to write
        Assert.False(store.SetEquippedCharacterItem(999, 1));
        var a = new AccountStore(dir, new SystemClock()).Get(id)!;
        Assert.Equal((75u, 69u), (a.CharacterItemId, a.FlyEffectId));
    }

    [Fact]
    public void Old_save_without_the_new_fields_loads_and_logs_in_with_unchanged_bytes()
    {
        var dir = TestData.TempDir();
        File.WriteAllText(Path.Combine(dir, "accounts.json"),
            """{"Version":1,"NextId":10000002,"Accounts":[{"AccountId":10000001,"AvatarId":10000001,"AccountName":"tester","SystemSkins":[4]}]}""");
        var a = new AccountStore(dir, new SystemClock()).Get(10_000_001)!;
        Assert.Empty(a.CharacterItems);
        Assert.Empty(a.FlyEffects);
        Assert.Empty(a.MutationMonsterItems);
        Assert.Empty(a.SurvivalGuards);
        Assert.Empty(a.SurvivalGliders);
        Assert.Empty(a.SurvivalDiveEffects);
        Assert.Empty(a.SurvivalStrategyTools);
        Assert.Equal((0u, 0u), (a.CharacterItemId, a.FlyEffectId));
        Assert.Empty(a.EquippedMutationMonsters);
        // Exactly the bytes this account had before the new fields existed (empty-account golden + systemSkins [4]).
        Assert.Equal("1201041a00320f080812001a009001019a01009a0100" + TestData.UgcSeed, Hex(AvatarDataBuilder.Build(a)));
    }

    // ---- login encoders -----------------------------------------------------------------------------------------

    [Fact]
    public void AvatarData_new_fields_each_give_the_design_bytes()
    {
        const string head = "1a00320f080812001a009001019a01009a0100";
        var a = new LocalAccount(); a.FlyEffects.Add(69);
        Assert.Equal(head + TestData.UgcSeed + "aa010145", Hex(AvatarDataBuilder.Build(a)));
        a = new LocalAccount(); a.MutationMonsterItems.Add(3);
        Assert.Equal(head + TestData.UgcSeed + "ba010103", Hex(AvatarDataBuilder.Build(a)));
        a = new LocalAccount(); a.CharacterItems.AddRange([75, 76]);
        Assert.Equal(head + TestData.UgcSeed + "c201024b4c", Hex(AvatarDataBuilder.Build(a)));
        a = new LocalAccount(); a.SurvivalStrategyTools[5] = 1; a.SurvivalGuards.Add(2); a.SurvivalGliders.Add(18); a.SurvivalDiveEffects.Add(4);
        Assert.Equal(head + TestData.UgcSeed + "d201110a060805120208011a01022201122a0104", Hex(AvatarDataBuilder.Build(a)));
        a = new LocalAccount(); a.SurvivalStrategyTools[9] = 2;
        Assert.Equal("d201080a06080912020802", Hex(AvatarDataBuilder.Build(a))[^22..]);
        // Strategy tools go out in ascending id order whatever the insertion order.
        a = new LocalAccount(); a.SurvivalStrategyTools[9] = 2; a.SurvivalStrategyTools[5] = 1;
        Assert.Equal("0a060805120208010a06080912020802", Hex(AvatarDataBuilder.SurvivalModeProps(a)));
        Assert.Empty(AvatarDataBuilder.SurvivalModeProps(new LocalAccount()));
    }

    [Fact]
    public void EquippedData_fly_effect_and_character_item()
    {
        Assert.Equal("080812001a003845484b", Hex(EquipCodec.EquippedData(8, [], 0, 69, 75)));
        Assert.Equal("080812001a0030033845", Hex(EquipCodec.EquippedData(8, [], 3, 69)));
        // mutationMonsterIds (8, packed) sits between 7 and 9; an empty list writes nothing.
        Assert.Equal("080812001a003845420103484b", Hex(EquipCodec.EquippedData(8, [], 0, 69, 75, [3])));
        Assert.Equal("080812001a0042020305", Hex(EquipCodec.EquippedData(8, [], 0, 0, 0, [3, 5])));
        Assert.Equal("080812001a00", Hex(EquipCodec.EquippedData(8, [], 0, 0, 0, [])));
        // The defaults keep the old bytes.
        Assert.Equal("080812001a00", Hex(EquipCodec.EquippedData(8, [])));
        Assert.Equal("080812001a00", Hex(EquipCodec.EquippedData(8, [], 0, 0, 0)));
    }

    // ---- utype 39 BLOB_LIST ---------------------------------------------------------------------------------------

    [Theory]
    [InlineData(new uint[0], "00000000")]
    [InlineData(new uint[] { 427 }, "0100000000000000")]
    [InlineData(new uint[] { 427, 428 }, "020000000000000000000000")]
    public void Group_blob_list_has_one_empty_blob_per_armor_without_an_account(uint[] armors, string expected)
    {
        var w = new KbeWriter();
        w.BlobList(KbeListener.GroupArmorBlobs(null, armors));
        Assert.Equal(expected, Hex(w.ToArray()));
    }

    [Fact]
    public void Group_blob_list_carries_each_armors_attributes()
    {
        var a = new LocalAccount { AvatarId = 10_000_001 };
        var blobs = KbeListener.GroupArmorBlobs(a, [427, 428]);
        Assert.Equal(2, blobs.Length);
        Assert.Equal(Hex(Cnr.Services.Online.Equip.ArmorReforge.ExtraDataFor(a, 427)), Hex(blobs[0]));
        Assert.Equal(Hex(Cnr.Services.Online.Equip.ArmorReforge.ExtraDataFor(a, 428)), Hex(blobs[1]));
        Assert.Equal(Hex(blobs[0]), Hex(KbeListener.ArmorBlob(a, 427)));
        Assert.NotEmpty(blobs[0]);
    }

    // ---- end to end over the socket -----------------------------------------------------------------------------

    private static async Task<string> Next(NetworkStream s)
    {
        var (id, r) = await KbeHandshakeTests.ReadVar(s);
        var w = new KbeWriter(); w.U16(id); w.U16((ushort)(r.End - r.Pos));
        while (r.Pos < r.End) w.U8(r.U8());
        return Hex(w.ToArray());
    }

    private static async Task<(TcpClient c, NetworkStream s, byte[] datas)> Login(int port)
    {
        var c = new TcpClient();
        await c.ConnectAsync("127.0.0.1", port);
        var s = c.GetStream();
        await KbeHandshakeTests.SendVar(s, KbeMsg.Baseapp_hello, b => { b.Str("1.1.10"); b.Str("0.1.0"); b.Blob([]); });
        await KbeHandshakeTests.ReadVar(s);
        await KbeHandshakeTests.SendVar(s, KbeMsg.Baseapp_loginBaseapp, b => { b.Str("tester"); b.Str(""); });
        for (int i = 0; i < 3; i++) await KbeHandshakeTests.ReadVar(s);           // proxies, propertys, enterWorld
        var (_, rm) = await KbeHandshakeTests.ReadVar(s);                          // alias 23 onConnectInitSuccessNew
        rm.I32(); Assert.Equal(AvatarDef.Method_onConnectInitSuccessNew, rm.U8());
        rm.U64(); rm.U64();
        return (c, s, rm.Blob());
    }

    private static Task SendCommon(NetworkStream s, ulong callId, string method, byte[] value)
        => KbeHandshakeTests.SendVar(s, KbeMsg.Base_onRemoteMethodCall, b =>
        {
            b.I32(1); b.U16(AvatarDef.Req.ReqCommonRequest);
            b.Blob(AvatarProfileTests.CommonRequest(callId, method, method, value));
        });

    [Fact]
    public async Task Socket_buys_reply_on_alias_21_and_come_back_at_login()
    {
        KbeListener.GuildInitDelayMs = 60_000; // keep the delayed guild-init push out of this test's frames
        var dir = TestData.TempDir();
        await using var kbe = new KbeListener(new AccountStore(dir, new SystemClock()));
        int port = kbe.Start("127.0.0.1", 0);

        var (c1, s, datas1) = await Login(port);
        using (c1)
        {
            Assert.Equal(TestData.MigratedHead + "320f080812001a009001019a01009a0100" + TestData.UgcSeed, Hex(datas1));   // fresh account: base bytes + coupons
            // A malformed body gets no reply, so the next frame answers the following request.
            await SendCommon(s, 6, "BuyCharacterItemRequest", B("0a05"));
            await SendCommon(s, 7, "BuyCharacterItemRequest", B("084b"));
            Assert.Equal("fa015c00010000001553000000080710011a4d0a47" + TypePrefixHex +
                         "4275794368617261637465724974656d526573706f6e736512020801", await Next(s));
            await SendCommon(s, 8, "UnlockOrUpgradeSurvivalPropsRequest", B("083f1012"));
            Assert.Equal("fa01680001000000155f000000080810011a590a53" + TypePrefixHex +
                         "556e6c6f636b4f7255706772616465537572766976616c50726f7073526573706f6e736512020801", await Next(s));

            // reqBuySystemItemGroup with one armor: one blob in the BLOB_LIST (was an empty list), carrying the armor's
            // attributes (Online/Equip/ArmorReforge; the first local account's avatar id is 10000001).
            static string GroupReply(uint[] skins, uint[] armors)
            {
                var w = new KbeWriter();
                w.I32(200); w.U32List([]); w.U32List(skins); w.U32List(armors); w.U32List([]);
                w.BlobList(armors.Select(id => ArmorReforge.ExtraData(ArmorReforge.Initial(10_000_001, id))).ToArray());
                var body = w.ToArray();
                int len = 5 + body.Length;
                return "fa01" + ((byte)len).ToString("x2") + ((byte)(len >> 8)).ToString("x2") + "01000000" + "0f" + Hex(body);
            }
            await KbeHandshakeTests.SendVar(s, KbeMsg.Base_onRemoteMethodCall, b =>
            {
                b.I32(1); b.U16(AvatarDef.Req.BuySystemItemGroup);
                b.U32List([]); b.U32List([]); b.U32List([427]); b.U32List([]);
            });
            Assert.Equal(GroupReply([], [427]), await Next(s));
            await KbeHandshakeTests.SendVar(s, KbeMsg.Base_onRemoteMethodCall, b =>
            {
                b.I32(1); b.U16(AvatarDef.Req.BuySystemItemGroup);
                b.U32List([]); b.U32List([3]); b.U32List([427, 428]); b.U32List([]);
            });
            Assert.Equal(GroupReply([3], [427, 428]), await Next(s));
        }

        var (c2, _, datas2) = await Login(port);
        using (c2)
        {
            // systemSkins [3], armors 427/428, then characterItems [75] and survivalModeProps{gliders [18]}.
            Assert.Equal("120103" + TestData.MigratedHead + "320f080812001a009001019a01009a0100" + TestData.UgcSeed +
                         TestData.SystemArmorEntry(10_000_001, 427) + TestData.SystemArmorEntry(10_000_001, 428) +
                         "c201014b" + "d20103" + "220112", Hex(datas2));
        }
    }
}
