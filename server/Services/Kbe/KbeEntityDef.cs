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
        (3,  "coins", 0),
        (4,  "exp", 0),
        (5,  "gems", 0),
        (6,  "giftBoxes", 0),
        (7,  "guildCoin", 0),
        (9,  "iconFrameId", 0),
        (10, "iconId", 0),
        (12, "level", 1),
        (15, "subscriptionExpiryTime", 0),
        (16, "subscriptionLevel", 0),
    };
}
