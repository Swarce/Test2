namespace Cnr.Services.Kbe;

/// <summary>
/// Avatar entitydef facts recovered from the LIVE client at runtime (device extraction 2026-12-05, a rooted
/// S22 with frida-il2cpp-bridge reading KBEngine.EntityDef managed objects; see docs/research/04-kbengine.md).
/// These are the baked ids we could not read statically (the generating code is HTProtect-encrypted). The
/// client puts both properties and methods on the wire as a <b>uint8 alias id</b> (both alias flags are true),
/// and looks each id up in idpropertys/idmethods — an unknown id throws on the client, so only the ids below
/// are safe to send.
/// </summary>
public static class AvatarDef
{
    /// <summary>Avatar module id (key in idmoduledefs) — the uint8 onEntityEnterWorld carries.</summary>
    public const byte ModuleId = 1;

    public const bool UsePropertyAlias = true; // properties -> uint8 aliasID on the wire
    public const bool UseMethodAlias = true;   // client methods -> uint8 aliasID on the wire

    /// <summary>
    /// onConnectInitSuccessNew(avatarId: uint64, now: uint64, datas: blob, extra: blob) — the Avatar base
    /// method the server calls to finish login; its handler is what makes the game leave the login screen.
    /// The two blobs carry the avatar's initial state and their format is not yet known (the handler body is
    /// in the HTProtect-decrypted segment, kept from the extraction for analysis). Alias id 23, methodUtype 146.
    /// </summary>
    public const byte Method_onConnectInitSuccessNew = 23;

    /// <summary>
    /// The base-and-client INT32 stat properties (properFlags 32), by their wire alias id. These are the values
    /// the lobby shows. INT32 serialization is unambiguous, so these are safe to send. The four string
    /// properties (icon=8, introduction=11, name=13, secret=14) are deliberately left out until we confirm each
    /// is KBEngine STRING vs UNICODE (this client's Property carries no datatype field to read, and the two
    /// encode differently on the wire). position/direction/spaceID are cell/own-client, not base, so the
    /// baseapp proxy does not send them.
    /// </summary>
    public static readonly (byte Alias, string Name, int Default)[] Int32Props =
    {
        // "Infinite" currency: a huge value that still fits int32 (max 2,147,483,647) so the client never sees
        // a negative. 2,000,000,000 reads as effectively unlimited in the HUD and survives a lot of spending.
        (3,  "coins", 2_000_000_000),
        (4,  "exp", 0),
        (5,  "gems", 2_000_000_000),
        (6,  "giftBoxes", 2_000_000_000),
        (7,  "guildCoin", 2_000_000_000),
        (9,  "iconFrameId", 0),
        (10, "iconId", 0),
        // Level 100 clears most level-gated store entries; subscription set to a high tier with a far-future
        // (still int32) expiry to light up VIP/subscription store sections. All synthetic and easily tuned.
        (12, "level", 100),
        (15, "subscriptionExpiryTime", 2_000_000_000), // ~2033-05 in unix seconds; int32-safe
        (16, "subscriptionLevel", 10),
    };

    /// <summary>
    /// Every buy-result handler in the client branches on <c>result == 200</c> (confirmed by disassembling the
    /// decrypted libil2cpp.so: each onBuy*Result begins with <c>cmp wN, #0xc8</c>). 200 is the KBEngine success
    /// code; on it the client adds the purchased id to its local owned-collection, so an offline buy needs only
    /// a 200 reply echoing the id(s) — no server-side ownership store. See docs/research/04-kbengine.md.
    /// </summary>
    public const int SuccessCode = 200;

    /// <summary>
    /// Guild init. A few frames after login-complete the lobby registers a GuildInitStateChanged callback and
    /// then <b>waits</b> for it before it finishes loading; the real server pushes
    /// <c>Avatar.onEnterGuildResult(result, GUILD_INFOS, lastLeftTime)</c> once (~1 s in) to release it. The
    /// client's handler (disassembled from the decrypted libil2cpp.so: <c>SocialService::OnEnterGuildResult</c>
    /// does <c>cmp result,#0xc8; b.ne</c>) treats any <c>result != 200</c> as "not in a guild": it clears the
    /// guild data <b>without reading GUILD_INFOS</b> and sets <c>CurGuildInitState = Inited(2)</c>, firing the
    /// callback. The real server sends <b>-105</b> (its "no guild" code — seen in the GOOD trace as
    /// <c>OnEnterGuildResult(-105)</c>), so we mirror it. Alias id 29, methodUtype 135. The trailing uint64 is
    /// passed to <c>NewUserDataPrefs::SetLastLeftGuildTime</c>; 0 (never left a guild) is correct for a fresh
    /// offline avatar. See docs/research/04-kbengine.md.
    /// </summary>
    public const byte Method_onEnterGuildResult = 29;

    /// <summary>onCommonResponse(blob) — the ack for the generic reqCommonRequest channel (equip/unequip, ...),
    /// correlated by the CommonRequest.CallId echoed in the CommonResponse. Alias 21 (methodUtype 227), from the
    /// recovered Avatar idmethods table (same source as the ids above).</summary>
    public const byte Method_onCommonResponse = 21;

    /// <summary>onEquippedListChanged(int32 itemType, blob data) — pushes a loadout change in-session. itemType is
    /// a PropsType (Weapon=4); data is a bare EquippedList that replaces the equipped list for that type. Alias 30.</summary>
    public const byte Method_onEquippedListChanged = 30;

    /// <summary>The real server's "avatar is not in any guild" result code for onEnterGuildResult.</summary>
    public const int GuildNotInAnyResult = -105;

    /// <summary>
    /// Avatar <b>base</b> method utypes the client sends in Base::onRemoteMethodCall(301). Base methods carry
    /// no alias (all aliasID = -1), so the wire method id is the full uint16 utype. Values recovered from the
    /// live entitydef (idbase_methods).
    /// </summary>
    public static class Req
    {
        public const ushort BuyGuildItem       = 33;  // (uint32 id)
        public const ushort BuySystemWeapon    = 36;  // (uint32 weaponId, int32, uint8, uint8)
        public const ushort BuySystemSkin      = 37;  // (uint32 skinId)
        public const ushort BuySystemArmor     = 38;  // (uint32 armorId)
        public const ushort BuySystemItemGroup = 39;  // (uint32[] a, uint32[] b, uint32[] c, uint32[] d)
        public const ushort BuyTexturePkg      = 44;  // (uint32 id)
        public const ushort BuyWeaponEffect    = 71;  // (uint32 id, int32)
        public const ushort AddProps           = 77;  // (int32, int32, int32, int32) — admin/debug add
        public const ushort BuyLimitedPurchase = 88;  // (uint32 id)
        public const ushort BuySpecialStoreItem = 124; // (uint32 id, uint8)
        public const ushort ReqCommonRequest   = 126; // (blob CommonRequest) — generic request RPC (equip/unequip)
    }

    /// <summary>
    /// The matching server-&gt;client result methods, by their <b>client-method alias id</b> (idmethods), sent
    /// back through onRemoteMethodCall(506). Recovered from the live entitydef.
    /// </summary>
    public static class Res
    {
        public const byte BuyGuildItemResult       = 11; // (int32 result, uint32 id, blob)
        public const byte BuyLimitedPurchase       = 12; // (int32 result, uint32 id, blob)
        public const byte BuySpecialStoreItemResult = 13; // (int32 result, uint32 id, uint8 flag)
        public const byte BuySystemArmorResult     = 14; // (int32 result, uint32 id, blob)
        public const byte BuySystemItemGroupResult = 15; // (int32 result, uint32[]x4, blobList)
        public const byte BuySystemSkinResult      = 16; // (int32 result, uint32 id)
        public const byte BuySystemWeaponResult    = 17; // (int32 result, uint32 id, int32)
        public const byte BuyTexturePkgResult      = 18; // (int32 result, uint32 id)
        public const byte BuyWeaponEffectResult    = 19; // (int32 result, uint32 id, int32)
        public const byte PropsChanged             = 46; // (int32 key, int32 value)
    }
}
