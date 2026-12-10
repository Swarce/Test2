using Cnr.Services.Account;

namespace Cnr.Services.Kbe;

/// <summary>
/// Encoders for the weapon-equip RPC. Equipping goes through the client's generic request channel: the client
/// sends <c>reqCommonRequest</c> (base method utype 126) carrying a <c>CommonRequest{CallId, Method, Content:Any}</c>
/// whose Method is "EquipWeaponRequest"/"UnEquipWeaponRequest" and whose Any wraps the typed request. It then
/// waits for <c>onCommonResponse(CommonResponse{CallId, ErrorCode, Content:Any})</c>, matched by CallId, and the
/// success lambda requires ErrorCode==Success(1) AND the unpacked response's Code==Success(1). Separately the
/// equipped loadout the client reads lives in <c>AvatarData.equippeds</c> (EquippedData.weapons = EquippedList of
/// EquippedItem{id,isSystem}); an in-session change is pushed via <c>onEquippedListChanged(itemType, data)</c>
/// where data is a bare EquippedList that replaces weapons wholesale. All field numbers, the Success=1 values,
/// and the type_url package (riovox.protocol.kbe.client) were recovered from the client (workflow wf_a14d5917-8be,
/// cross-validated against the captured request wire). See docs/research/04-kbengine.md.
/// </summary>
public static class EquipCodec
{
    /// <summary>Weapon slots we report as unlocked at login (EquippedData.weaponLimitNum). The game has 8 slots
    /// (4 free + 4 coin-unlocked); since this is an offline build and the coin slot-unlock RPC is not modelled, we
    /// unlock all 8 so the player can use every loadout slot. The client drives its unlocked-slot count directly
    /// from this value (device-confirmed: weaponLimitNum=3 gave exactly 3 usable slots).</summary>
    public const uint DefaultWeaponSlots = MaxWeaponSlots;

    /// <summary>The most weapon slots the client can show: the warehouse builds exactly 8 loadout columns
    /// (WarehouseWeaponController::SetEquipedWeaponFields loops <c>cmp x23,#8</c> at 0x3736D94 and marks column i
    /// locked when i &gt;= GetCurWeaponSlotLimitNum() = EquippedData.weaponLimitNum). reqUnlockWeaponSlots replies are
    /// capped here. A locked column is the only way into the unlock window (UIStoreAssemblyColumn::EquipedWeaponPressed
    /// -&gt; UnlockWeaponSlotCtrl.Enter), so with 8 slots reported it is unreachable; the two utype 46 calls in the
    /// device logs date from the builds that reported 3 slots.</summary>
    public const uint MaxWeaponSlots = 8;

    /// <summary>PropsType.Weapon — the itemType arg of onEquippedListChanged for a weapon-list change.</summary>
    public const int PropsTypeWeapon = 4;

    internal const string TypeUrlPrefix = "type.googleapis.com/riovox.protocol.kbe.client.";
    public const string EquipResponseType = TypeUrlPrefix + "EquipWeaponResponse";
    public const string UnEquipResponseType = TypeUrlPrefix + "UnEquipWeaponResponse";

    // EquippedItem field numbers / EquippedList field number.
    private const int FItemId = 1;        // uint32
    private const int FItemIsSystem = 2;  // bool
    private const int FListItems = 1;     // repeated EquippedItem
    // EquippedData field numbers.
    private const int FEqLimit = 1;       // uint32 weaponLimitNum
    private const int FEqWeapons = 2;     // EquippedList
    private const int FEqSkins = 3;       // EquippedList (equipped character skin)
    private const int FEqChatBubbleId = 6; // int32 chatBubbleId (written only when non-zero, proto3)
    private const int FEqFlyEffectId = 7;  // uint32 flyEffectId (written only when non-zero)
    private const int FEqMutationMonsterIds = 8; // repeated uint32 mutationMonsterIds (packed; written only when non-empty)
    private const int FEqCharacterItemId = 9; // uint32 characterItemId (written only when non-zero)

    /// <summary>EquippedList{ repeated EquippedItem{ id, isSystem } equippeds=1 }. The payload of
    /// onEquippedListChanged and the inner message of EquippedData.weapons. Slot = position (ascending by Slot).</summary>
    public static byte[] EquippedList(IEnumerable<EquippedWeapon> weapons)
    {
        var list = new ProtoWriter();
        foreach (var ew in weapons.OrderBy(x => x.Slot))
        {
            var item = new ProtoWriter();
            item.VarintField(FItemId, ew.WeaponId);
            if (ew.IsSystem) item.VarintField(FItemIsSystem, 1); // proto3 omits a false bool
            list.LenField(FListItems, item.ToArray());
        }
        return list.ToArray();
    }

    /// <summary>One EquippedItem{1 id, 2 isSystem} (isSystem omitted when false, proto3).</summary>
    public static byte[] EquippedItem(uint id, bool isSystem)
    {
        var item = new ProtoWriter();
        item.VarintField(FItemId, id);
        if (isSystem) item.VarintField(FItemIsSystem, 1);
        return item.ToArray();
    }

    /// <summary>EquippedList{1 repeated EquippedItem} of (id, isSystem) items in the given order: the skins list
    /// (EquippedData 3, onEquippedListChanged(5, ..)) and weapons_2 (EquippedData 17).</summary>
    public static byte[] EquippedItems(IEnumerable<(uint Id, bool IsSystem)> items)
    {
        var list = new ProtoWriter();
        foreach (var (id, sys) in items) list.LenField(FListItems, EquippedItem(id, sys));
        return list.ToArray();
    }

    /// <summary>EquippedMap{1 map&lt;int32 ArmorType, EquippedItem&gt;} (keys ascending, value always present): an armor
    /// plan (EquippedData 19, EquipPlannedArmorResponse.armors), the equipped armor cards (23) and defense modules (24).
    /// An empty map is a zero-length message, which still makes the client construct it.</summary>
    public static byte[] EquippedMap(IEnumerable<(uint ArmorType, uint Id, bool IsSystem)> slots)
    {
        var map = new ProtoWriter();
        foreach (var (type, id, sys) in slots.OrderBy(x => x.ArmorType))
        {
            var entry = new ProtoWriter();
            entry.VarintField(1, type);                   // int32 key (ArmorType values are small and positive)
            entry.LenField(2, EquippedItem(id, sys));     // value always present
            map.LenField(FListItems, entry.ToArray());
        }
        return map.ToArray();
    }

    /// <summary>EquippedData{ weaponLimitNum, weapons=EquippedList, skins=EquippedList }. The AvatarData.equippeds
    /// sub-message. weapons and skins are ALWAYS written, even when empty (a zero-length field still makes the client
    /// construct the list): the client dereferences both without a null check. A null skins list made
    /// NewUserDataPrefs.GetEquippedSkin throw a NullReferenceException at every login (home-screen preview) and in
    /// NetworkLogic.InitPlayer, which aborted the offline battle's spawn (embMATCH3 device log). A null weapons list
    /// throws in GetEquippedWeapons (reached from InitPlayer via WeaponLimitConfigManager, and others) and directly in
    /// the first-equip response handler. An empty
    /// skins list makes the client fall back to its own SystemConfig default skin (the first free skin in the local
    /// system_skin config), so the server need not know any skin id. An equipped skin (reqEquippedSkin, utype 48) replaces this
    /// empty list at login through the Equip contributor (AvatarDataParts.EquippedSkins).</summary>
    /// <param name="chatBubbleId">EquippedData.chatBubbleId (field 6), the equipped chat bubble; 0 = none (omitted).</param>
    /// <param name="flyEffectId">EquippedData.flyEffectId (field 7), the equipped fly effect; 0 = none (omitted).</param>
    /// <param name="characterItemId">EquippedData.characterItemId (field 9), the equipped character item; 0 = none (omitted).</param>
    /// <param name="mutationMonsterIds">EquippedData.mutationMonsterIds (field 8, packed), the equipped monster items;
    /// null or empty = none (omitted).</param>
    public static byte[] EquippedData(uint weaponLimitNum, IReadOnlyCollection<EquippedWeapon> weapons, int chatBubbleId = 0,
                                      uint flyEffectId = 0, uint characterItemId = 0, IReadOnlyList<uint>? mutationMonsterIds = null)
    {
        var eq = new ProtoWriter();
        eq.VarintField(FEqLimit, weaponLimitNum);
        eq.LenField(FEqWeapons, EquippedList(weapons));
        eq.LenField(FEqSkins, Array.Empty<byte>());
        if (chatBubbleId != 0) eq.VarintField(FEqChatBubbleId, unchecked((ulong)(long)chatBubbleId)); // int32: sign-extended varint
        eq.OptVarint(FEqFlyEffectId, flyEffectId);
        if (mutationMonsterIds != null) eq.PackedUInt32(FEqMutationMonsterIds, mutationMonsterIds); // nothing when empty
        eq.OptVarint(FEqCharacterItemId, characterItemId);
        return eq.ToArray();
    }

    /// <summary>CommonResponse{ CallId(echo), ErrorCode=Success(1), Content=Any{type_url, (Un)EquipWeaponResponse{Code=Success(1)}} }.
    /// Both the transport ErrorCode and the unpacked response Code must read Success(1), and Content is mandatory
    /// (the client downgrades to failure if the Any is missing or its type_url does not match).</summary>
    public static byte[] CommonResponseSuccess(ulong callId, string responseTypeUrl)
    {
        var code = new ProtoWriter();
        code.VarintField(1, 1);                       // (Un)EquipWeaponResponse.Code = Success(1)
        return CommonResponse(callId, responseTypeUrl, code.ToArray());
    }

    /// <summary>CommonResponse{ CallId=1, ErrorCode=2 Success, Content=3 Any{type_url=1, value=2} } around an
    /// already-serialized response message.</summary>
    public static byte[] CommonResponse(ulong callId, string responseTypeUrl, byte[] value)
    {
        var any = new ProtoWriter();
        any.LenField(1, System.Text.Encoding.UTF8.GetBytes(responseTypeUrl)); // Any.type_url
        any.LenField(2, value);                       // Any.value = serialized response
        var resp = new ProtoWriter();
        resp.VarintField(1, callId);                  // CommonResponse.CallId
        resp.VarintField(2, 1);                        // CommonResponse.ErrorCode = Success(1)
        resp.LenField(3, any.ToArray());              // CommonResponse.Content
        return resp.ToArray();
    }
}
