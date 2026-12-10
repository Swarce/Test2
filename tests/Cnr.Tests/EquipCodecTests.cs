using System.Text;
using Cnr.Services.Account;
using Cnr.Services.Kbe;

namespace Cnr.Tests;

/// <summary>
/// Byte-exact checks on the weapon-equip wire encoders (<see cref="EquipCodec"/>) and the <see cref="ProtoReader"/>
/// used to parse the client's CommonRequest. The expected bytes were cross-validated against the client
/// (workflow wf_a14d5917-8be): a wrong tag, length, or the Success value (which is 1, not 0) makes the client's
/// equip callback treat the response as a failure, or the loadout parse reject the weapon.
/// </summary>
public sealed class EquipCodecTests
{
    private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

    private static EquippedWeapon Sys(int slot, uint id) => new() { Slot = slot, WeaponId = id, IsSystem = true };

    [Fact]
    public void EquippedList_one_system_weapon_is_exact()
        // EquippedList{ EquippedItem{ id=4542, isSystem=true } } ; 4542 varint = BE 23.
        => Assert.Equal("0a0508be231001", Hex(EquipCodec.EquippedList(new[] { Sys(0, 4542) })));

    [Fact]
    public void EquippedList_omits_isSystem_when_false()
        // proto3 omits a false bool: EquippedItem{ id=4542 } = 08 BE 23 only.
        => Assert.Equal("0a0308be23", Hex(EquipCodec.EquippedList(new[] { new EquippedWeapon { Slot = 0, WeaponId = 4542, IsSystem = false } })));

    [Fact]
    public void EquippedList_orders_by_slot()
    {
        var outOfOrder = new[] { Sys(2, 20), Sys(0, 10), Sys(1, 15) };
        var inOrder = new[] { Sys(0, 10), Sys(1, 15), Sys(2, 20) };
        Assert.Equal(Hex(EquipCodec.EquippedList(inOrder)), Hex(EquipCodec.EquippedList(outOfOrder)));
    }

    [Fact]
    public void EquippedData_limit_and_weapons_is_exact()
        // EquippedData{ weaponLimitNum=3, weapons=EquippedList{4542 sys}, skins=EquippedList{} }.
        => Assert.Equal("080312070a0508be2310011a00", Hex(EquipCodec.EquippedData(3, new[] { Sys(0, 4542) })));

    [Fact]
    public void EquippedData_empty_still_writes_weapons_and_skins()
        // An empty weapons AND skins list are always written (12 00, 1a 00): the client dereferences both.
        => Assert.Equal("080312001a00", Hex(EquipCodec.EquippedData(3, Array.Empty<EquippedWeapon>())));

    [Fact]
    public void CommonResponseSuccess_equip_callId1_is_exact()
    {
        const string expected =
            "080110011a480a42747970652e676f6f676c65617069732e636f6d2f72696f766f782e70" +
            "726f746f636f6c2e6b62652e636c69656e742e4571756970576561706f6e526573706f6e736512020801";
        Assert.Equal(expected, Hex(EquipCodec.CommonResponseSuccess(1, EquipCodec.EquipResponseType)));
    }

    [Fact]
    public void CommonResponse_echoes_callId_varint()
    {
        // CallId=300 -> varint AC 02; the rest is unchanged. Only the leading 08<callId> differs.
        var b = EquipCodec.CommonResponseSuccess(300, EquipCodec.EquipResponseType);
        Assert.StartsWith("08ac02" + "1001", Hex(b));   // CallId then ErrorCode=Success(1)
    }

    [Fact]
    public void Response_type_urls_have_the_recovered_lengths()
    {
        Assert.Equal(66, Encoding.UTF8.GetByteCount(EquipCodec.EquipResponseType));
        Assert.Equal(68, Encoding.UTF8.GetByteCount(EquipCodec.UnEquipResponseType));
        Assert.EndsWith(".EquipWeaponResponse", EquipCodec.EquipResponseType);
        Assert.EndsWith(".UnEquipWeaponResponse", EquipCodec.UnEquipResponseType);
    }

    // ---- ProtoReader: parse a CommonRequest the way the server handler does ----

    private static byte[] BuildEquipRequest(ulong callId, int slot, uint weaponId, bool isSystem)
    {
        var req = new ProtoWriter();                               // EquipWeaponRequest
        if (slot != 0) req.VarintField(1, (ulong)slot);
        req.VarintField(2, weaponId);
        if (isSystem) req.VarintField(3, 1);
        var any = new ProtoWriter();                               // Any
        any.LenField(1, Encoding.UTF8.GetBytes("type.googleapis.com/riovox.protocol.kbe.client.EquipWeaponRequest"));
        any.LenField(2, req.ToArray());
        var cr = new ProtoWriter();                                // CommonRequest
        cr.VarintField(1, callId);
        cr.LenField(2, Encoding.UTF8.GetBytes("EquipWeaponRequest"));
        cr.LenField(3, any.ToArray());
        return cr.ToArray();
    }

    [Fact]
    public void ProtoReader_parses_common_request_and_inner_equip()
    {
        byte[] blob = BuildEquipRequest(callId: 7, slot: 1, weaponId: 4542, isSystem: true);

        ulong callId = 0; string method = ""; byte[] anyValue = Array.Empty<byte>();
        var pr = new ProtoReader(blob);
        while (pr.ReadTag(out int f, out int wire))
        {
            if (f == 1 && wire == 0) callId = pr.Varint();
            else if (f == 2 && wire == 2) method = pr.Str();
            else if (f == 3 && wire == 2)
            {
                var any = new ProtoReader(pr.Bytes());
                while (any.ReadTag(out int af, out int aw)) { if (af == 2 && aw == 2) anyValue = any.Bytes(); else any.Skip(aw); }
            }
            else pr.Skip(wire);
        }
        Assert.Equal(7u, callId);
        Assert.Equal("EquipWeaponRequest", method);

        int gotSlot = 0; uint gotWeapon = 0; bool gotSys = false;
        var ir = new ProtoReader(anyValue);
        while (ir.ReadTag(out int f, out int wire))
        {
            if (f == 1 && wire == 0) gotSlot = (int)(long)ir.Varint();
            else if (f == 2 && wire == 0) gotWeapon = (uint)ir.Varint();
            else if (f == 3 && wire == 0) gotSys = ir.Varint() != 0;
            else ir.Skip(wire);
        }
        Assert.Equal(1, gotSlot);
        Assert.Equal(4542u, gotWeapon);
        Assert.True(gotSys);
    }

    [Fact]
    public void ProtoReader_skips_unknown_fields()
    {
        var w = new ProtoWriter();
        w.VarintField(1, 99);                    // known
        w.LenField(2, Encoding.UTF8.GetBytes("hi"));
        w.VarintField(4, 123);                   // unknown field we will skip
        var r = new ProtoReader(w.ToArray());
        ulong a = 0; string b = "";
        while (r.ReadTag(out int f, out int wire))
        {
            if (f == 1 && wire == 0) a = r.Varint();
            else if (f == 2 && wire == 2) b = r.Str();
            else r.Skip(wire);
        }
        Assert.Equal(99u, a);
        Assert.Equal("hi", b);
    }

    [Fact]
    public void ProtoReader_throws_on_truncated_length()
    {
        var bad = new byte[] { 0x12, 0x05, 0x01, 0x02 }; // says len 5 but only 2 bytes follow
        var r = new ProtoReader(bad);
        Assert.True(r.ReadTag(out int f, out int wire));
        Assert.Throws<FormatException>(() => r.Bytes());
    }

    // ---- AvatarDataBuilder: equipped loadout appears at login ----

    [Fact]
    public void AvatarData_includes_equippeds_when_a_weapon_is_equipped()
    {
        var a = new LocalAccount();
        a.SystemWeapons.Add(4542);
        a.EquippedWeapons.Add(Sys(0, 4542));
        var bytes = AvatarDataBuilder.Build(a, _ => (5, 7));
        // field 6 (equippeds) tag = (6<<3)|2 = 0x32; EquippedData{limit=8, weapons=[4542 sys], skins=[]} = 080812070a0508be2310011a00
        Assert.Contains("3216080812070a0508be2310011a009001019a01009a0100", Hex(bytes));
    }

    [Fact]
    public void AvatarData_always_emits_equippeds_with_default_slots()
    {
        var a = new LocalAccount();
        a.SystemWeapons.Add(4542);
        // Even with nothing equipped, field 6 carries EquippedData{weaponLimitNum=8, weapons=[], skins=[]}.
        Assert.Contains("320f080812001a009001019a01009a0100", Hex(AvatarDataBuilder.Build(a, _ => (5, 7))));
    }
}
