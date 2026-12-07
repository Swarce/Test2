using Cnr.Services.Account;

namespace Cnr.Services.Kbe;

/// <summary>
/// Serialises a player's owned items into the <c>riovox.protocol.common.client.AvatarData</c> protobuf that
/// the server delivers in <c>onConnectInitSuccessNew(datas)</c>. This is the authoritative inventory the client
/// loads at login: without it the owned lists are empty, so a purchase the client adds locally (on a buy
/// result==200) is lost on the next login. Field numbers and the map-entry layout are from the client's own
/// AvatarData descriptor (recovered proto; see docs/research/04-kbengine.md). Map entries always emit the value
/// field even when the value message is empty, matching canonical protobuf output.
/// </summary>
public static class AvatarDataBuilder
{
    // AvatarData field numbers.
    private const int FSystemWeapons = 1;     // map<uint32, WeaponExtraData>
    private const int FSystemSkins = 2;       // repeated uint32 (packed)
    private const int FProps = 3;             // AvatarPropsData
    private const int FEquippeds = 6;         // EquippedData (equipped loadout)
    private const int FTexturePkgs = 7;       // repeated uint32 (packed)
    private const int FSystemArmors = 10;     // map<uint32, SystemArmorExtraData>
    private const int FSystemWeaponSkins = 14;// repeated uint32 (packed)

    // WeaponExtraData field numbers.
    private const int FWeaponGrade = 1;       // GradeType enum (varint); 0 = Grade_Empty, which the inventory
                                              // treats as not-owned, so a newly-owned weapon MUST carry its
                                              // config grade (defaultGrade), exactly as the client's own buy
                                              // handler sets it from GetSystemWeaponProps.
    private const int FWeaponLevel = 2;       // uint32 (the weapon's minimum level, from GetSystemWeaponMinLv)

    // AvatarPropsData field numbers.
    private const int FWeaponEffects = 8;     // map<uint32, uint32>

    public static byte[] Build(LocalAccount a) => Build(a, WeaponGrades.For);

    /// <param name="weaponInfo">Resolves a weapon id to its (grade, level) as the client would stamp on a
    /// freshly-owned weapon. Injectable for tests; production uses the config table in <see cref="WeaponGrades"/>.</param>
    public static byte[] Build(LocalAccount a, Func<uint, (uint grade, uint level)> weaponInfo)
    {
        var w = new ProtoWriter();

        // field 1: systemWeapons map<uint32 weaponId, WeaponExtraData{grade, level}>
        foreach (var id in a.SystemWeapons)
        {
            var (grade, level) = weaponInfo(id);
            var value = new ProtoWriter();
            value.VarintField(FWeaponGrade, grade);   // non-zero so the inventory counts it as owned
            value.VarintField(FWeaponLevel, level);
            var entry = new ProtoWriter();
            entry.VarintField(1, id);                 // map key
            entry.LenField(2, value.ToArray());       // map value (always present)
            w.LenField(FSystemWeapons, entry.ToArray());
        }

        // field 2: systemSkins (packed uint32)
        w.PackedUInt32(FSystemSkins, a.SystemSkins);

        // field 3: props (AvatarPropsData) — only the parts we grant (weaponEffects map<uint32,uint32=1>).
        // ALWAYS written, even empty: several lobby readers dereference AvatarData.props without a null check
        // (IsHonorMedalActived, GetFlyEffectDebrisCount, GetCharacterItemDebrisCount, the badge and defense-module
        // getters), and AvatarPropsData has no singular message fields, so an empty message is complete. Every other
        // reader treats null and empty alike, so absent and empty differ only in whether those readers crash.
        {
            var props = new ProtoWriter();
            foreach (var id in a.WeaponEffects)
            {
                var entry = new ProtoWriter();
                entry.VarintField(1, id);             // key
                entry.VarintField(2, 1);              // value (count/level = 1)
                props.LenField(FWeaponEffects, entry.ToArray());
            }
            w.LenField(FProps, props.ToArray());
        }

        // field 6: equippeds (EquippedData{weaponLimitNum, weapons=EquippedList{repeated EquippedItem{id,isSystem}},
        // skins=EquippedList}). Always emitted — the real server always carries EquippedData{weaponLimitNum,...}, and
        // a fresh account needs the slot count delivered so it can make its FIRST equip. weapons and skins are always
        // written, empty when there is nothing equipped (see EquipCodec.EquippedData: the client crashes on a null
        // list). The equipped loadout survives relogin (slot = list position; isSystem preserved).
        uint limit = a.WeaponLimitNum != 0 ? a.WeaponLimitNum
                   : Math.Max(EquipCodec.DefaultWeaponSlots, (uint)a.EquippedWeapons.Count);
        w.LenField(FEquippeds, EquipCodec.EquippedData(limit, a.EquippedWeapons));

        // field 7: texturePkgs (packed uint32)
        w.PackedUInt32(FTexturePkgs, a.TexturePkgs);

        // field 10: systemArmors map<uint32 armorId, SystemArmorExtraData{}> (empty value)
        foreach (var id in a.SystemArmors)
        {
            var entry = new ProtoWriter();
            entry.VarintField(1, id);                 // key
            entry.LenField(2, Array.Empty<byte>());   // empty value message (still present)
            w.LenField(FSystemArmors, entry.ToArray());
        }

        // field 14: systemWeaponSkins (packed uint32)
        w.PackedUInt32(FSystemWeaponSkins, a.SystemWeaponSkins);

        return w.ToArray();
    }
}
