using System.Net.Sockets;
using System.Text;
using Cnr.Core;
using Cnr.Services.Account;
using Cnr.Services.Kbe;

namespace Cnr.Tests;

/// <summary>
/// Avatar profile traffic (design "avatar track", Waves 1-2): the alias/utype pins, the UNICODE reader and clamp, every
/// new outgoing frame byte for byte (frame = uint16 id, uint16 length, payload; eid 1), the persisted profile state,
/// the AvatarData fragments, and an end-to-end socket run. Names are synthetic. Expected client behaviour comes from
/// the client's disassembly; to be confirmed on a device.
/// </summary>
public sealed class AvatarProfileTests
{
    private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();
    private static byte[] Bytes(string hex) => Convert.FromHexString(hex);

    /// <summary>Collects what a handler sends, framed exactly as KbeListener frames it.</summary>
    private sealed class Capture : IKbeOut
    {
        public readonly List<string> Frames = [];
        public Task Send(ushort msgId, byte[] payload)
        {
            var w = new KbeWriter(); w.U16(msgId); w.U16((ushort)payload.Length); w.Raw(payload);
            Frames.Add(Hex(w.ToArray()));
            return Task.CompletedTask;
        }
    }

    private static (AccountStore store, LocalAccount acc) NewStore()
    {
        var store = new AccountStore(TestData.TempDir(), new SystemClock());
        return (store, store.ForWorld("tester"));
    }

    /// <summary>Feed one incoming Base::onRemoteMethodCall body (eid, utype, args) to the handlers, as the listener does.</summary>
    private static async Task<List<string>> Call(AvatarProfileHandlers h, ulong accountId, string bodyHex)
    {
        var body = Bytes(bodyHex);
        var r = new KbeReader(body, 0, body.Length);
        int eid = r.I32();
        ushort utype = r.U16();
        Assert.True(AvatarProfileHandlers.Handles(utype));
        var cap = new Capture();
        await h.Handle(cap, accountId, eid, utype, r);
        return cap.Frames;
    }

    // ---- ids: every alias/utype here was read from kbe-extract/avatar_table.txt; this pins them ---------------

    [Fact]
    public void Profile_ids_are_pinned_to_the_extracted_entitydef()
    {
        // (name, value in code, value in the extracted table). Editing a constant without the table makes this fail.
        (string, long, long)[] pins =
        [
            ("Prop_icon", AvatarDef.Prop_icon, 8),
            ("Prop_iconFrameId", AvatarDef.Prop_iconFrameId, 9),
            ("Prop_iconId", AvatarDef.Prop_iconId, 10),
            ("Prop_introduction", AvatarDef.Prop_introduction, 11),
            ("Prop_name", AvatarDef.Prop_name, 13),
            ("Prop_secret", AvatarDef.Prop_secret, 14),
            ("notifyAvatarRecord", AvatarDef.Method_notifyAvatarRecord, 0),
            ("onCustomActionResultNew", AvatarDef.Method_onCustomActionResultNew, 25),
            ("onModeAchievementUpdate", AvatarDef.Method_onModeAchievementUpdate, 42),
            ("onModifyAvatarNickNameResult", AvatarDef.Method_onModifyAvatarNickNameResult, 43),
            ("onReqGetSlotBroadcastMessages", AvatarDef.Method_onReqGetSlotBroadcastMessages, 63),
            ("onReqModifyAvatarIconFrame", AvatarDef.Method_onReqModifyAvatarIconFrame, 65),
            ("onReqModifyChatBubble", AvatarDef.Method_onReqModifyChatBubble, 66),
            ("onReqReceivePlayerLoginsRewards", AvatarDef.Method_onReqReceivePlayerLoginsRewards, 70),
            ("onSendMessageResult", AvatarDef.Method_onSendMessageResult, 78),
            ("onServerNotifyList", AvatarDef.Method_onServerNotifyList, 79),
            ("onSyncPlayerLogins", AvatarDef.Method_onSyncPlayerLogins, 87),          // avatar_table.txt:192
            ("onUnlockWeaponSlotsResult", AvatarDef.Method_onUnlockWeaponSlotsResult, 92),
            ("onUpdateAvatarRecordResult", AvatarDef.Method_onUpdateAvatarRecordResult, 93),
            ("onWeaponEquippedSlotLimitChanged", AvatarDef.Method_onWeaponEquippedSlotLimitChanged, 98),
            ("onCommonResponse", AvatarDef.Method_onCommonResponse, 21),
            ("reqModifyAvatarNickName", AvatarDef.Req.ModifyAvatarNickName, 1),
            ("reqModifyAvatarIconFrame", AvatarDef.Req.ModifyAvatarIconFrame, 2),
            ("reqModifyChatBubble", AvatarDef.Req.ModifyChatBubble, 3),
            ("reqModifyIntroduction", AvatarDef.Req.ModifyIntroduction, 4),
            ("updateAvatarStateNew", AvatarDef.Req.UpdateAvatarStateNew, 5),
            ("reqSendMessage", AvatarDef.Req.SendMessage, 8),
            ("reqUnlockWeaponSlots", AvatarDef.Req.UnlockWeaponSlots, 46),
            ("notifyPropsExpired", AvatarDef.Req.NotifyPropsExpired, 53),
            ("notifyCustomAction", AvatarDef.Req.NotifyCustomAction, 54),
            ("reqExtendUgcItemLimit", AvatarDef.Req.ExtendUgcItemLimit, 65),
            ("reqAddProps", AvatarDef.Req.AddProps, 77),
            ("reqReceivePlayerLoginsRewards", AvatarDef.Req.ReceivePlayerLoginsRewards, 117),
            ("reqGetSlotBroadcastMessages", AvatarDef.Req.GetSlotBroadcastMessages, 119),
            ("reqUpdateAvatarRecord", AvatarDef.Req.UpdateAvatarRecord, 125),
            ("reqCommonRequest", AvatarDef.Req.ReqCommonRequest, 126),
        ];
        foreach (var (name, actual, expected) in pins) Assert.True(actual == expected, $"{name}: {actual} != table {expected}");
        Assert.Equal(10u, AvatarDef.PinnedRecordKey);
        Assert.Equal(new byte[] { 13, 8, 11, 14 }, AvatarDef.StringProps.Select(p => p.Alias).ToArray());
        // utype 117 (daily login reward claim, R-4) is answered by the profile handlers.
        Assert.True(AvatarProfileHandlers.Handles(AvatarDef.Req.ReceivePlayerLoginsRewards));
    }

    // ---- UNICODE reader and clamp -------------------------------------------------------------------------

    [Fact]
    public void Incoming_rename_and_record_bodies_parse()
    {
        var v6 = Bytes("01000000010003000000426f6200");          // utype 1 ("Bob", 0)
        var r = new KbeReader(v6, 0, v6.Length);
        Assert.Equal(1, r.I32()); Assert.Equal(AvatarDef.Req.ModifyAvatarNickName, r.U16());
        Assert.Equal("Bob", r.Unicode()); Assert.Equal(0, r.U8()); Assert.Equal(r.End, r.Pos);

        var v7 = Bytes("010000007d000a00000001000000");          // utype 125 (10, 1), the device-seen payload
        r = new KbeReader(v7, 0, v7.Length);
        Assert.Equal(1, r.I32()); Assert.Equal(AvatarDef.Req.UpdateAvatarRecord, r.U16());
        Assert.Equal(10u, r.U32()); Assert.Equal(1u, r.U32()); Assert.Equal(r.End, r.Pos);

        var f = Bytes("01000000040002000000" + "6869");            // utype 4 ("hi")
        r = new KbeReader(f, 0, f.Length);
        r.I32(); Assert.Equal(AvatarDef.Req.ModifyIntroduction, r.U16()); Assert.Equal("hi", r.Unicode());
    }

    [Fact]
    public void Unicode_length_is_in_utf8_bytes_both_ways()
    {
        var w = new KbeWriter(); w.Unicode("Ünï");      // 3 chars, 5 bytes
        Assert.Equal("05000000c39c6ec3af", Hex(w.ToArray()));
        var b = w.ToArray();
        Assert.Equal("Ünï", new KbeReader(b, 0, b.Length).Unicode());
        var empty = Bytes("00000000");
        Assert.Equal("", new KbeReader(empty, 0, empty.Length).Unicode());
    }

    [Fact]
    public void Unicode_length_past_the_frame_is_malformed_not_an_allocation()
    {
        var huge = Bytes("f0ffffff" + "4142");
        Assert.Throws<FormatException>(() => new KbeReader(huge, 0, huge.Length).Unicode());
        var over = Bytes("03000000" + "4142");
        Assert.Throws<FormatException>(() => new KbeReader(over, 0, over.Length).Unicode());
        // Blob and U32List with an absurd length are a short read, not a wrapped Need() or a 16 GB array.
        Assert.Throws<KbeShort>(() => new KbeReader(huge, 0, huge.Length).Blob());
        Assert.Throws<KbeShort>(() => new KbeReader(huge, 0, huge.Length).U32List());
    }

    [Fact]
    public void Clamp_cuts_on_a_code_point_boundary()
    {
        Assert.Equal("abc", KbeMsg.ClampUtf8("abc", 3));
        Assert.Equal("ab", KbeMsg.ClampUtf8("abc", 2));
        Assert.Equal("é", KbeMsg.ClampUtf8("éé", 3));          // 2-byte chars: 3 bytes keep one
        Assert.Equal("a", KbeMsg.ClampUtf8("a世", 3));                   // 3-byte char does not fit in 2
        Assert.Equal("", KbeMsg.ClampUtf8("\U0001F600", 3));                 // 4-byte emoji (surrogate pair) dropped whole
        Assert.Equal("\U0001F600", KbeMsg.ClampUtf8("\U0001F600x", 4));
        var longName = new string('é', 40);                              // 80 bytes
        var c = KbeMsg.ClampUtf8(longName, AvatarProfileCodec.NameMaxBytes);
        Assert.Equal(32, c.Length);
        Assert.Equal("40000000", Hex(KbeMsg.StringProp(longName, 64))[..8]);     // u32 length 64
    }

    // ---- login properties ---------------------------------------------------------------------------------

    [Fact]
    public void V1_login_string_props_frame()
    {
        var a = new LocalAccount { AvatarId = 10_000_001, Nickname = "Player" };
        var payload = KbeMsg.UpdatePropertys(1, true, AvatarProfileCodec.StringProps(a));
        var w = new KbeWriter(); w.U16(KbeMsg.Client_onUpdatePropertys); w.U16((ushort)payload.Length); w.Raw(payload);
        Assert.Equal("ff012e00010000000d06000000506c6179657208000000000b000000000e1000000034373066623262346237616431383263", Hex(w.ToArray()));
    }

    [Fact]
    public void Login_511_carries_int32_stats_then_the_four_strings()
    {
        var a = new LocalAccount { AvatarId = 10_000_001 };              // never renamed -> "Player1"
        var payload = KbeMsg.UpdatePropertys(1, true, AvatarProfileCodec.LoginProps(a));
        var w = new KbeWriter(); w.U16(KbeMsg.Client_onUpdatePropertys); w.U16((ushort)payload.Length); w.Raw(payload);
        Assert.Equal("ff016100010000000300943577040000000005009435770600943577070094357709000000000a000000000c640000000f00943577100a0000000d07000000506c617965723108000000000b000000000e1000000034373066623262346237616431383263",
            Hex(w.ToArray()));

        // iconFrameId (9) and iconId (10) come from the account; the name from Nickname.
        a.IconFrameId = 1001; a.IconId = 5; a.Nickname = "Bob"; a.Introduction = "hi";
        var props = AvatarProfileCodec.LoginProps(a).ToDictionary(p => p.Item1, p => Hex(p.Item2));
        Assert.Equal("e9030000", props[AvatarDef.Prop_iconFrameId]);
        Assert.Equal("05000000", props[AvatarDef.Prop_iconId]);
        Assert.Equal("03000000426f62", props[AvatarDef.Prop_name]);
        Assert.Equal("020000006869", props[AvatarDef.Prop_introduction]);
    }

    [Fact]
    public void Default_name_is_synthetic_from_the_avatar_id()
    {
        var a = new LocalAccount { AvatarId = 10_000_001, AccountName = "someone", DeviceId = "device-xyz" };
        Assert.Equal("Player1", AvatarProfileCodec.DisplayName(a));
        a.AvatarId = 10_123_456;
        Assert.Equal("Player23456", AvatarProfileCodec.DisplayName(a));
        a.Nickname = "Bob";
        Assert.Equal("Bob", AvatarProfileCodec.DisplayName(a));
    }

    // ---- Wave 1 handlers: byte-exact frames -----------------------------------------------------------------

    [Fact]
    public async Task Rename_pushes_name_first_then_alias_43_and_persists()
    {
        var (store, acc) = NewStore();
        var h = new AvatarProfileHandlers(store);
        var frames = await Call(h, acc.AccountId, "01000000010003000000426f6200");
        Assert.Equal(
        [
            "ff010c00010000000d03000000426f62",                      // V2: 511 {13: "Bob"}
            "fa011100010000002bc800000003000000426f6200",            // V3: 506 alias 43 (200, "Bob", 0)
        ], frames);
        var now = store.Get(acc.AccountId)!;
        Assert.Equal("Bob", now.Nickname);
        Assert.Equal(1u, now.Records[4]);                            // mirrors the client's records[4] += 1

        // Non-ASCII name: UTF-8 byte length.
        frames = await Call(h, acc.AccountId, "01000000010004000000" + "5a6fc3ab" + "00");
        Assert.Equal(["ff010d00010000000d040000005a6fc3ab", "fa011200010000002bc8000000040000005a6fc3ab00"], frames);
        Assert.Equal(2u, store.Get(acc.AccountId)!.Records[4]);
    }

    [Fact]
    public async Task Rename_with_a_card_spends_one_and_blank_name_is_refused()
    {
        var (store, acc) = NewStore();
        store.Mutate(acc.AccountId, a => a.NickNameCards = 2);
        var h = new AvatarProfileHandlers(store);
        await Call(h, acc.AccountId, "01000000010003000000426f6201");
        Assert.Equal(1u, store.Get(acc.AccountId)!.NickNameCards);

        var frames = await Call(h, acc.AccountId, "0100000001000000000000");   // "" -> -1, no 511
        Assert.Equal(["fa010e00010000002bffffffff0000000000"], frames);
        Assert.Equal("Bob", store.Get(acc.AccountId)!.Nickname);
    }

    [Fact]
    public async Task Signature_is_answered_by_property_11_only()
    {
        var (store, acc) = NewStore();
        var frames = await Call(new AvatarProfileHandlers(store), acc.AccountId, "01000000040002000000" + "6869");
        Assert.Equal(["ff010b00010000000b020000006869"], frames);   // V4
        Assert.Equal("hi", store.Get(acc.AccountId)!.Introduction);
    }

    [Fact]
    public async Task Record_10_is_pinned_no_reply_no_store()
    {
        var (store, acc) = NewStore();
        var frames = await Call(new AvatarProfileHandlers(store), acc.AccountId, "010000007d000a00000001000000"); // (10, 1)
        Assert.Empty(frames);
        Assert.False(store.Get(acc.AccountId)!.Records.ContainsKey(10));
    }

    [Fact]
    public async Task Other_records_persist_and_reply_alias_93()
    {
        var (store, acc) = NewStore();
        var frames = await Call(new AvatarProfileHandlers(store), acc.AccountId, "010000007d000400000002000000"); // (4, 2)
        Assert.Equal(["fa011100010000005dc80000000400000002000000"], frames);
        Assert.Equal(2u, store.Get(acc.AccountId)!.Records[4]);
    }

    [Fact]
    public async Task Fire_and_forget_utypes_send_nothing()
    {
        var (store, acc) = NewStore();
        var h = new AvatarProfileHandlers(store);
        Assert.Empty(await Call(h, acc.AccountId, "010000000500" + "12000000" + "08011a0e434e524650535f7631382e362e30")); // 5
        Assert.Empty(await Call(h, acc.AccountId, "010000003500" + "06000000" + "07000000"));                              // 53
        Assert.Empty(await Call(h, acc.AccountId, "010000004100" + "01000000"));                                           // 65
        Assert.Empty(await Call(h, acc.AccountId, "010000004d00" + "00000000000000000100000002000000"));                   // 77
    }

    [Fact]
    public void Ugc_limit_refusals_are_well_formed_not_permitted()
    {
        Assert.Equal("0802", Hex(AvatarProfileCodec.ExtendUgcItemLimitNotPermitted()));        // V8
        var (store, acc) = NewStore();
        var h = new AvatarProfileHandlers(store);
        var req = new ProtoWriter(); req.VarintField(1, 8);                                     // type = Suit: not seeded
        var value = h.ExtendUgcItemLimit(acc.AccountId, 6, req.ToArray());
        var blob = EquipCodec.CommonResponse(6, AvatarProfileCodec.ExtendUgcItemLimitResponseType, value);
        Assert.Equal("080610011a520a4c747970652e676f6f676c65617069732e636f6d2f72696f766f782e70726f746f636f6c2e6b62652e636c69656e742e4e6577457874656e645567634974656d4c696d6974526573706f6e736512020802",
            Hex(blob));
        // A malformed request (truncated varint) and a request without a type still get the same well-formed answer
        // (the client would NRE on anything else), and nothing is stored.
        Assert.Equal("0802", Hex(h.ExtendUgcItemLimit(acc.AccountId, 7, [0x08])));
        Assert.Equal("0802", Hex(h.ExtendUgcItemLimit(acc.AccountId, 8, [])));
        Assert.Empty(store.Get(acc.AccountId)!.UgcLimits);
    }

    [Fact]
    public void Operate_user_flags_persist_upsert_and_remove()
    {
        var (store, acc) = NewStore();
        var h = new AvatarProfileHandlers(store);
        static byte[] Req(int op, int flag, int key, long value)
        {
            var w = new ProtoWriter();
            w.VarintField(1, (ulong)op); w.VarintField(2, (ulong)flag); w.VarintField(3, (ulong)key); w.VarintField(4, (ulong)value);
            return w.ToArray();
        }
        h.OperateUserFlags(acc.AccountId, 1, Req(1, 2, 20, 1));
        h.OperateUserFlags(acc.AccountId, 2, Req(1, 2, 20, 3));      // same (flagType, key): upsert
        h.OperateUserFlags(acc.AccountId, 3, Req(1, 0, 1, -1));      // int64 negative
        var flags = store.Get(acc.AccountId)!.UserFlags;
        Assert.Equal(2, flags.Count);
        Assert.Equal(3, flags.Single(f => f.FlagType == 2 && f.Key == 20).Value);
        Assert.Equal(-1, flags.Single(f => f.FlagType == 0 && f.Key == 1).Value);
        h.OperateUserFlags(acc.AccountId, 4, Req(2, 2, 20, 0));      // Remove
        Assert.Single(store.Get(acc.AccountId)!.UserFlags);
        h.OperateUserFlags(acc.AccountId, 5, [0x0a, 0x05]);          // malformed: ignored, nothing thrown
    }

    // ---- Wave 2 handlers ----------------------------------------------------------------------------------

    [Fact]
    public async Task Icon_frame_pushes_property_9_then_alias_65_and_lists_the_frame()
    {
        var (store, acc) = NewStore();
        var frames = await Call(new AvatarProfileHandlers(store), acc.AccountId, "010000000200" + "e9030000");
        Assert.Equal(["ff0109000100000009e9030000", "fa010d000100000041c8000000e9030000"], frames); // V9, V10
        var now = store.Get(acc.AccountId)!;
        Assert.Equal(1001, now.IconFrameId);
        Assert.Equal([1001u], now.UserIconFrames);
    }

    [Fact]
    public async Task Chat_bubble_replies_alias_66_and_persists()
    {
        var (store, acc) = NewStore();
        var frames = await Call(new AvatarProfileHandlers(store), acc.AccountId, "010000000300" + "07000000");
        Assert.Equal(["fa010d000100000042c800000007000000"], frames); // V11
        Assert.Equal(7, store.Get(acc.AccountId)!.ChatBubbleId);
    }

    [Fact]
    public async Task Custom_action_replies_alias_25_and_persists_the_client_record()
    {
        var (store, acc) = NewStore();
        var h = new AvatarProfileHandlers(store);
        // action 27 (FinishCustomBtnLayout), str "", extra 0, 0, 0 -> no record
        var frames = await Call(h, acc.AccountId, "010000003600" + "1b000000" + "00000000" + "00000000" + "00000000" + "00000000");
        Assert.Equal(["fa0115000100000019c80000001b0000000000000000000000"], frames); // V12
        Assert.Empty(store.Get(acc.AccountId)!.Records);
        // action 0 (rookie guide) -> records[3] = extra; action 31 -> records[0x13] = 1
        await Call(h, acc.AccountId, "010000003600" + "00000000" + "00000000" + "05000000" + "00000000" + "00000000");
        await Call(h, acc.AccountId, "010000003600" + "1f000000" + "02000000" + "6869" + "00000000" + "00000000" + "00000000");
        var rec = store.Get(acc.AccountId)!.Records;
        Assert.Equal(5u, rec[3]);
        Assert.Equal(1u, rec[0x13]);
    }

    [Fact]
    public void Custom_action_record_map_matches_the_client_switch()
    {
        Assert.Equal((3u, 9u), AvatarProfileCodec.CustomActionRecord(0, 9));
        Assert.Null(AvatarProfileCodec.CustomActionRecord(1, 9));
        Assert.Null(AvatarProfileCodec.CustomActionRecord(2, 9));
        Assert.Equal((6u, 1u), AvatarProfileCodec.CustomActionRecord(3, 9));
        Assert.Equal((5u, 1u), AvatarProfileCodec.CustomActionRecord(4, 9));
        uint[] keys = [0x13, 0x1C, 0x1D, 0x1E, 0x1F, 0x21, 0x22, 0x23];
        for (int i = 0; i < 8; i++) Assert.Equal((keys[i], 1u), AvatarProfileCodec.CustomActionRecord(31 + i, 0));
        Assert.Null(AvatarProfileCodec.CustomActionRecord(30, 0));
        Assert.Null(AvatarProfileCodec.CustomActionRecord(39, 0));
        for (int a = -1; a < 64; a++) Assert.NotEqual(AvatarDef.PinnedRecordKey, AvatarProfileCodec.CustomActionRecord(a, 10)?.Key);
    }

    [Fact]
    public async Task Slot_messages_reply_an_empty_list()
    {
        var (store, acc) = NewStore();
        Assert.Equal(["fa010900010000003f00000000"], await Call(new AvatarProfileHandlers(store), acc.AccountId, "010000007700")); // V13
    }

    [Fact]
    public async Task Private_chat_is_echoed_other_types_are_dropped()
    {
        var (store, acc) = NewStore();
        var h = new AvatarProfileHandlers(store);
        var frames = await Call(h, acc.AccountId, "010000000800" + "03000000" + "2a00000000000000" + "02000000" + "6869");
        Assert.Equal(["fa012300010000004ec8000000030000002a000000000000000200000068690100000000000000"], frames); // V14
        Assert.Empty(await Call(h, acc.AccountId, "010000000800" + "04000000" + "2a00000000000000" + "02000000" + "6869"));
        frames = await Call(h, acc.AccountId, "010000000800" + "03000000" + "2a00000000000000" + "02000000" + "6869");
        Assert.EndsWith("0200000000000000", frames.Single());                // msgId is monotonic: 2
    }

    [Fact]
    public async Task Weapon_slot_unlock_is_capped_at_the_client_maximum()
    {
        var (store, acc) = NewStore();
        var h = new AvatarProfileHandlers(store);
        // Default is already the maximum (8): idempotent 200 with 8.
        Assert.Equal(["fa010d00010000005cc800000008000000"], await Call(h, acc.AccountId, "010000002e00"));
        Assert.Equal(8u, store.Get(acc.AccountId)!.WeaponLimitNum);
        // A legacy account with fewer slots goes up by one.
        store.Mutate(acc.AccountId, a => a.WeaponLimitNum = 3);
        Assert.Equal(["fa010d00010000005cc800000004000000"], await Call(h, acc.AccountId, "010000002e00"));
        Assert.Equal(4u, store.Get(acc.AccountId)!.WeaponLimitNum);
        Assert.Equal(8u, EquipCodec.MaxWeaponSlots);
    }

    [Fact]
    public async Task Short_bodies_throw_before_anything_is_stored_or_sent()
    {
        var (store, acc) = NewStore();
        var h = new AvatarProfileHandlers(store);
        await Assert.ThrowsAsync<KbeShort>(() => Call(h, acc.AccountId, "010000007d000400000002"));        // 125 short
        await Assert.ThrowsAsync<FormatException>(() => Call(h, acc.AccountId, "0100000001" + "00f0ffffff42")); // 1 overflow
        var now = store.Get(acc.AccountId)!;
        Assert.Empty(now.Records);
        Assert.Equal("", now.Nickname);
    }

    // ---- AvatarData fragments -------------------------------------------------------------------------------

    [Fact]
    public void AvatarData_records_skip_the_pinned_key()
    {
        var w = new ProtoWriter();
        AvatarProfileCodec.WriteRecords(w, new Dictionary<uint, uint> { [4] = 3 });
        Assert.Equal("220408041003", Hex(w.ToArray()));                     // V16 with key 4 (key 10 is pinned)
        w = new ProtoWriter();
        AvatarProfileCodec.WriteRecords(w, new Dictionary<uint, uint> { [10] = 3 });
        Assert.Empty(w.ToArray());
    }

    [Fact]
    public void AvatarData_profile_fields_golden()
    {
        // records {3:5, 4:1, 10:9 (pinned, dropped)}, nickNameCard 2, chatBubbleId 7, frame 1001. Parsed back and
        // re-serialised with the reference protobuf library from the client's AvatarData descriptor (equal bytes).
        var a = new LocalAccount { NickNameCards = 2, ChatBubbleId = 7, IconFrameId = 1001 };
        a.Records[4] = 1; a.Records[10] = 9; a.Records[3] = 5;
        Assert.Equal("1a021002" + "220408031005" + "220408041001" + "3211080812001a0030079001019a01009a0100" + TestData.UgcSeed + "820102e907" + "92010107",
            Hex(AvatarDataBuilder.Build(a)));
        // A fresh account is unchanged by the new fields (all omitted when empty).
        Assert.Equal("1a00320f080812001a009001019a01009a0100" + TestData.UgcSeed, Hex(AvatarDataBuilder.Build(new LocalAccount())));
    }

    [Fact]
    public void Icon_frames_always_include_the_current_frame()
    {
        var w = new ProtoWriter();
        AvatarProfileCodec.WriteUserIconFrames(w, new LocalAccount { IconFrameId = 1001 });
        Assert.Equal("820102e907", Hex(w.ToArray()));                       // V17
        w = new ProtoWriter();
        AvatarProfileCodec.WriteUserIconFrames(w, new LocalAccount { IconFrameId = 1001, UserIconFrames = [1001, 5] });
        Assert.Equal("820103e90705", Hex(w.ToArray()));
    }

    [Fact]
    public void EquippedData_chat_bubble_field_6()
    {
        Assert.Equal("080812001a003007", Hex(EquipCodec.EquippedData(8, [], 7)));   // ... + V19
        Assert.Equal("080812001a0030ffffffffffffffffff01", Hex(EquipCodec.EquippedData(8, [], -1)));
        Assert.Equal("080812001a00", Hex(EquipCodec.EquippedData(8, [])));
    }

    // ---- persistence ------------------------------------------------------------------------------------

    [Fact]
    public void Snapshot_deep_copies_the_profile_collections()
    {
        var a = new LocalAccount();
        a.Records[4] = 1; a.UserIconFrames.Add(1); a.ChatBubbles.Add(2);
        a.UserFlags.Add(new UserFlag { FlagType = 1, Key = 2, Value = 3 });
        var c = a.Snapshot();
        c.Records[4] = 9; c.UserIconFrames.Add(7); c.ChatBubbles.Clear(); c.UserFlags[0].Value = 99;
        Assert.Equal(1u, a.Records[4]);
        Assert.Equal([1u], a.UserIconFrames);
        Assert.Equal([2u], a.ChatBubbles);
        Assert.Equal(3, a.UserFlags[0].Value);
    }

    [Fact]
    public void Save_written_before_the_profile_fields_loads_with_defaults()
    {
        // A synthetic accounts.json in the pre-profile format (no Nickname/Records/... keys at all).
        const string oldSave = """
        {
          "Version": 1,
          "NextId": 10000002,
          "Accounts": [
            {
              "AccountId": 10000001,
              "AvatarId": 10000001,
              "AccountName": "tester",
              "DeviceId": "",
              "Token": "",
              "Idp": 0,
              "CountryCode": 0,
              "CreateTime": 1,
              "LastLoginTime": 2,
              "SystemWeapons": [ 483 ],
              "SystemSkins": [],
              "SystemArmors": [],
              "SystemWeaponSkins": [],
              "TexturePkgs": [],
              "WeaponEffects": [],
              "EquippedWeapons": [ { "Slot": 0, "WeaponId": 483, "IsSystem": true } ],
              "WeaponLimitNum": 0
            }
          ]
        }
        """;
        var dir = TestData.TempDir();
        File.WriteAllText(Path.Combine(dir, "accounts.json"), oldSave);
        var store = new AccountStore(dir, new SystemClock());
        var a = store.Get(10_000_001)!;
        Assert.Equal([483u], a.SystemWeapons);
        Assert.Equal("", a.Nickname);
        Assert.Equal("", a.Introduction);
        Assert.Equal(0, a.IconFrameId);
        Assert.NotNull(a.Records); Assert.Empty(a.Records);
        Assert.NotNull(a.UserIconFrames); Assert.NotNull(a.ChatBubbles); Assert.NotNull(a.UserFlags);
        Assert.Equal("Player1", AvatarProfileCodec.DisplayName(a));

        // ...and the new fields round-trip through a save.
        store.Mutate(a.AccountId, x => { x.Nickname = "Zoë"; x.Records[4] = 2; x.UserFlags.Add(new UserFlag { FlagType = 2, Key = 20, Value = 1 }); });
        var again = new AccountStore(dir, new SystemClock()).Get(a.AccountId)!;
        Assert.Equal("Zoë", again.Nickname);
        Assert.Equal(2u, again.Records[4]);
        Assert.Equal(20, again.UserFlags.Single().Key);
    }

    // ---- end to end over a socket -------------------------------------------------------------------------

    private static async Task<(TcpClient c, NetworkStream s, KbeReader props)> Login(int port)
    {
        var c = new TcpClient();
        await c.ConnectAsync("127.0.0.1", port);
        var s = c.GetStream();
        await KbeHandshakeTests.SendVar(s, KbeMsg.Baseapp_hello, b => { b.Str("1.1.10"); b.Str("0.1.0"); b.Blob(Array.Empty<byte>()); });
        await KbeHandshakeTests.ReadVar(s);                                       // onHelloCB
        await KbeHandshakeTests.SendVar(s, KbeMsg.Baseapp_loginBaseapp, b => { b.Str("tester"); b.Str(""); });
        await KbeHandshakeTests.ReadVar(s);                                       // onCreatedProxies
        var (id, props) = await KbeHandshakeTests.ReadVar(s);                     // onUpdatePropertys
        Assert.Equal(KbeMsg.Client_onUpdatePropertys, id);
        await KbeHandshakeTests.ReadVar(s);                                       // onEntityEnterWorld
        await KbeHandshakeTests.ReadVar(s);                                       // onConnectInitSuccessNew
        return (c, s, props);
    }

    private static string NameIn(KbeReader up)
    {
        up.I32();
        foreach (var _ in AvatarDef.Int32Props) { up.U8(); up.I32(); }
        Assert.Equal(AvatarDef.Prop_name, up.U8());
        var name = up.Unicode();
        Assert.Equal(AvatarDef.Prop_icon, up.U8()); up.Unicode();
        Assert.Equal(AvatarDef.Prop_introduction, up.U8()); up.Unicode();
        Assert.Equal(AvatarDef.Prop_secret, up.U8()); up.Unicode();
        Assert.Equal(up.End, up.Pos);
        return name;
    }

    private static string Framed(ushort id, KbeReader r)
    {
        var w = new KbeWriter(); w.U16(id); w.U16((ushort)(r.End - r.Pos));
        while (r.Pos < r.End) w.U8(r.U8());
        return Hex(w.ToArray());
    }

    [Fact]
    public async Task Rename_end_to_end_survives_relogin()
    {
        KbeListener.GuildInitDelayMs = 60_000; // keep the delayed guild-init push out of this test's frames
        var dir = TestData.TempDir();
        await using var kbe = new KbeListener(new AccountStore(dir, new SystemClock()));
        int port = kbe.Start("127.0.0.1", 0);
        const int eid = 1;

        var (c1, s, props) = await Login(port);
        using (c1)
        {
            Assert.Equal("Player1", NameIn(props));                                // login 511 carries the string props

            // utype 1 -> 511 {13} THEN 506 {43}
            await KbeHandshakeTests.SendVar(s, KbeMsg.Base_onRemoteMethodCall, b =>
            {
                b.I32(eid); b.U16(AvatarDef.Req.ModifyAvatarNickName); b.Unicode("Zoë"); b.U8(0);
            });
            var (id1, f1) = await KbeHandshakeTests.ReadVar(s);
            Assert.Equal("ff010d00010000000d040000005a6fc3ab", Framed(id1, f1));
            var (id2, f2) = await KbeHandshakeTests.ReadVar(s);
            Assert.Equal("fa011200010000002bc8000000040000005a6fc3ab00", Framed(id2, f2));

            // A UNICODE length past the frame is ignored (no reply) and the connection stays usable.
            await KbeHandshakeTests.SendVar(s, KbeMsg.Base_onRemoteMethodCall, b =>
            {
                b.I32(eid); b.U16(AvatarDef.Req.ModifyAvatarNickName); b.U32(0xFFFFFFF0); b.U8(0x41);
            });
            // record 10 is pinned: no reply at all; OperateUserFlags: no reply at all.
            await KbeHandshakeTests.SendVar(s, KbeMsg.Base_onRemoteMethodCall, b =>
            {
                b.I32(eid); b.U16(AvatarDef.Req.UpdateAvatarRecord); b.U32(10); b.U32(1);
            });
            await KbeHandshakeTests.SendVar(s, KbeMsg.Base_onRemoteMethodCall, b =>
            {
                b.I32(eid); b.U16(AvatarDef.Req.ReqCommonRequest);
                b.Blob(CommonRequest(9, "OperateUserFlagsRequest", "OperateUserFlagsRequest", [0x08, 0x01, 0x10, 0x02, 0x18, 0x14, 0x20, 0x01]));
            });
            // So the very next frame is the answer to this record update.
            await KbeHandshakeTests.SendVar(s, KbeMsg.Base_onRemoteMethodCall, b =>
            {
                b.I32(eid); b.U16(AvatarDef.Req.UpdateAvatarRecord); b.U32(4); b.U32(2);
            });
            var (id3, f3) = await KbeHandshakeTests.ReadVar(s);
            Assert.Equal("fa011100010000005dc80000000400000002000000", Framed(id3, f3));

            // The UGC limit request (Map, a seeded type, fresh account) unlocks it: code=1 limit=10 (vectors R1j/R1k;
            // the value 0801100a does not depend on the type).
            await KbeHandshakeTests.SendVar(s, KbeMsg.Base_onRemoteMethodCall, b =>
            {
                b.I32(eid); b.U16(AvatarDef.Req.ReqCommonRequest);
                b.Blob(CommonRequest(6, "NewExtendUgcItemLimitRequest", "NewExtendUgcItemLimitRequest", [0x08, 0x03]));
            });
            var (id4, f4) = await KbeHandshakeTests.ReadVar(s);
            Assert.Equal("fa01630001000000155a000000" + "080610011a540a4c747970652e676f6f676c65617069732e636f6d2f72696f766f782e70726f746f636f6c2e6b62652e636c69656e742e4e6577457874656e645567634974656d4c696d6974526573706f6e736512040801100a",
                Framed(id4, f4));
        }

        // Relogin (new connection, same store): the new name comes back in the login 511; the store kept the flag and
        // record 4, and never record 10.
        var (c2, _, props2) = await Login(port);
        using (c2) Assert.Equal("Zoë", NameIn(props2));
        var saved = new AccountStore(dir, new SystemClock()).ForWorld("tester");
        Assert.Equal(2u, saved.Records[4]);
        Assert.False(saved.Records.ContainsKey(10));
        Assert.Equal(20, saved.UserFlags.Single().Key);
        Assert.Equal(10u, saved.UgcLimits[3]);
    }

    /// <summary>A synthetic CommonRequest{CallId=1, Method=2, Content=3 Any{type_url=1, value=2}}.</summary>
    internal static byte[] CommonRequest(ulong callId, string method, string typeName, byte[] value)
    {
        var any = new ProtoWriter();
        any.LenField(1, Encoding.UTF8.GetBytes("type.googleapis.com/riovox.protocol.kbe.client." + typeName));
        any.LenField(2, value);
        var w = new ProtoWriter();
        w.VarintField(1, callId);
        w.LenField(2, Encoding.UTF8.GetBytes(method));
        w.LenField(3, any.ToArray());
        return w.ToArray();
    }

    // ---- review fixes: WatchAdsForGem refused, size caps, no nickname in the log ------------------------------

    [Fact]
    public async Task Custom_action_watch_ads_for_gem_is_refused_non_200()
    {
        var (store, acc) = NewStore();
        var h = new AvatarProfileHandlers(store);
        // action 1 (WatchAdsForGem), str "", extra 5: -1 (a 200 with no RewardList throws in CommonCtrl::OnCustomActionResult).
        var frames = await Call(h, acc.AccountId, "010000003600" + "01000000" + "00000000" + "05000000" + "00000000" + "00000000");
        Assert.Equal(["fa0115000100000019ffffffff010000000500000000000000"], frames);
        Assert.Empty(store.Get(acc.AccountId)!.Records);
        // The other actions keep their 200 (action 2: no record).
        frames = await Call(h, acc.AccountId, "010000003600" + "02000000" + "00000000" + "05000000" + "00000000" + "00000000");
        Assert.Equal(["fa0115000100000019c8000000020000000500000000000000"], frames);
    }

    [Fact]
    public async Task Records_are_capped_new_keys_still_answered_but_not_stored()
    {
        var (store, acc) = NewStore();
        store.Mutate(acc.AccountId, a => { for (uint k = 100; k < 100 + AvatarProfileHandlers.MaxRecords; k++) a.Records[k] = 1; });
        var h = new AvatarProfileHandlers(store);
        // New key 4 over the cap: the reply still goes out (the client applies it in-session) but nothing is stored.
        Assert.Equal(["fa011100010000005dc80000000400000002000000"], await Call(h, acc.AccountId, "010000007d000400000002000000"));
        var rec = store.Get(acc.AccountId)!.Records;
        Assert.Equal(AvatarProfileHandlers.MaxRecords, rec.Count);
        Assert.False(rec.ContainsKey(4));
        // An existing key still updates.
        await Call(h, acc.AccountId, "010000007d006400000007000000");                 // (100, 7)
        Assert.Equal(7u, store.Get(acc.AccountId)!.Records[100]);
        // SetRecord never stores the pinned key.
        var a = new LocalAccount();
        Assert.False(AvatarProfileHandlers.SetRecord(a, AvatarDef.PinnedRecordKey, 1));
        Assert.Empty(a.Records);
    }

    [Fact]
    public async Task Icon_frames_and_chat_bubbles_drop_the_oldest_past_the_cap()
    {
        var (store, acc) = NewStore();
        store.Mutate(acc.AccountId, a =>
        {
            for (uint i = 1; i <= AvatarProfileHandlers.MaxIconFrames; i++) a.UserIconFrames.Add(1000 + i);
            for (uint i = 1; i <= AvatarProfileHandlers.MaxChatBubbles; i++) a.ChatBubbles.Add(2000 + i);
        });
        var h = new AvatarProfileHandlers(store);
        await Call(h, acc.AccountId, "010000000200" + "39050000");                   // frame 1337
        await Call(h, acc.AccountId, "010000000300" + "39050000");                   // bubble 1337
        var now = store.Get(acc.AccountId)!;
        Assert.Equal(AvatarProfileHandlers.MaxIconFrames, now.UserIconFrames.Count);
        Assert.Equal(1337u, now.UserIconFrames[^1]);
        Assert.DoesNotContain(1001u, now.UserIconFrames);
        Assert.Equal(AvatarProfileHandlers.MaxChatBubbles, now.ChatBubbles.Count);
        Assert.Equal(1337u, now.ChatBubbles[^1]);
        Assert.DoesNotContain(2001u, now.ChatBubbles);
    }

    [Fact]
    public void User_flags_are_capped_existing_flags_still_update()
    {
        var (store, acc) = NewStore();
        store.Mutate(acc.AccountId, a =>
        {
            for (int k = 0; k < AvatarProfileHandlers.MaxUserFlags; k++) a.UserFlags.Add(new UserFlag { FlagType = 0, Key = k, Value = 1 });
        });
        var h = new AvatarProfileHandlers(store);
        static byte[] Req(int op, int flag, int key, long value)
        {
            var w = new ProtoWriter();
            w.VarintField(1, (ulong)op); w.VarintField(2, (ulong)flag); w.VarintField(3, (ulong)key); w.VarintField(4, (ulong)value);
            return w.ToArray();
        }
        h.OperateUserFlags(acc.AccountId, 1, Req(1, 1, 9999, 1));                    // new flag over the cap
        h.OperateUserFlags(acc.AccountId, 2, Req(1, 0, 3, 5));                       // existing flag
        var flags = store.Get(acc.AccountId)!.UserFlags;
        Assert.Equal(AvatarProfileHandlers.MaxUserFlags, flags.Count);
        Assert.DoesNotContain(flags, f => f.Key == 9999);
        Assert.Equal(5, flags.Single(f => f.FlagType == 0 && f.Key == 3).Value);
    }

    [Fact]
    public async Task Rename_log_line_carries_the_length_not_the_name()
    {
        var (store, acc) = NewStore();
        // Synthetic name; the handler logs synchronously (Capture completes at once), so the line is in the tail.
        await Call(new AvatarProfileHandlers(store), acc.AccountId, "01000000010009000000" + Convert.ToHexString("Zq7Synthx"u8) + "00");
        var tail = Log.Tail();
        Assert.DoesNotContain(tail, l => l.Contains("Zq7Synthx"));
        Assert.Contains(tail, l => l.Contains("reqModifyAvatarNickName(len=9, useCard=0)"));
        Assert.Equal("Zq7Synthx", store.Get(acc.AccountId)!.Nickname);
    }
}
