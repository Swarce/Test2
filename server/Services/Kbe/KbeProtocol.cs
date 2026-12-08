namespace Cnr.Services.Kbe;

/// <summary>
/// KBEngine message ids and handshake payloads. This client (KBEngine 1.1.10) ships a **baked local message
/// map** — it never sends importClientMessages/importClientEntityDef and never adopts server-sent ids; it uses
/// KBEngine's canonical fixed ids (res/server/messages_fixed_defaults.xml). So every id below is the engine
/// default, confirmed against a device log (login arrived as id 3, onHelloCB at 521 was accepted) and the
/// client dump (KBEngineApp has baseappIP/baseappPort but no udp field; the proxy entity type is Avatar). See
/// docs/research/04-kbengine.md.
/// </summary>
public static class KbeMsg
{
    // client -> server
    public const ushort Loginapp_login = 3;
    public const ushort Loginapp_hello = 4;
    public const ushort Loginapp_importClientMessages = 5;
    public const ushort Loginapp_onClientActiveTick = 10;   // observed from the device (this build's id)
    public const ushort Baseapp_hello = 200;
    public const ushort Baseapp_loginBaseapp = 202;
    public const ushort Baseapp_onClientActiveTick = 206;
    public const ushort Baseapp_importClientMessages = 207;
    public const ushort Baseapp_importClientEntityDef = 208;
    public const ushort Base_onRemoteMethodCall = 301;      // client -> base entity method call (reqBuy*, etc.)
    // The client also calls base methods through the "optimized" entity-message id (302). On this build it
    // carries the same int32 entityID + uint16 methodUtype + args layout as 301 — e.g. once in the hall the
    // client periodically reports its version ("CNRFPS_v18.6.0") as a base method call over 302. We frame and
    // dispatch it exactly like 301; an unmodelled method (the version report) is logged and ignored, and the
    // connection stays up. Before this was registered, 302 fell through to the unknown-id branch and the server
    // closed the socket, which the client answered with data_server_reconnect — a ~3 s reconnect loop in the
    // hall (device-seen in the emb13b log). See docs/research/04-kbengine.md.
    public const ushort Base_onRemoteMethodCallOptimized = 302;

    // server -> client (engine fixed defaults)
    public const ushort Client_onLoginSuccessfully = 502;
    public const ushort Client_onLoginFailed = 503;
    public const ushort Client_onCreatedProxies = 504;
    public const ushort Client_onRemoteMethodCall = 506;
    public const ushort Client_onEntityEnterWorld = 507;
    public const ushort Client_onEntityLeaveWorld = 508;
    public const ushort Client_onEntityEnterSpace = 509;
    public const ushort Client_onUpdatePropertys = 511;
    public const ushort Client_onEntityDestroyed = 512;
    public const ushort Client_onImportClientMessages = 518;
    public const ushort Client_onHelloCB = 521;

    /// <summary>
    /// Client_onAppActiveTickCB(47): the server's heartbeat reply. Read from the live baked message map on a
    /// device (frida dump of KBEngine.Messages.clientMessages). It is an auto-assigned id (the engine packs the
    /// non-fixed Client messages into 7..47), NOT an engine fixed default, so it is specific to this build. Its
    /// msglen is 0: on the wire it is the 2-byte id ALONE — no uint16 length, no body. The client's reader keys
    /// straight off clientMessages[47].msglen==0 and dispatches immediately; sending a length after it would be
    /// read as the next message id and throw. See docs/research/04-kbengine.md.
    /// </summary>
    public const ushort Client_onAppActiveTickCB = 47;

    /// <summary>Body framing for each client->server id: -1 = a uint16 length precedes the body; 0 = no body.</summary>
    public static readonly Dictionary<ushort, short> IncomingLen = new()
    {
        [Loginapp_hello] = -1,
        [Loginapp_login] = -1,
        [Loginapp_importClientMessages] = 0,
        [Loginapp_onClientActiveTick] = 0,
        [Baseapp_hello] = -1,
        [Baseapp_loginBaseapp] = -1,
        [Baseapp_onClientActiveTick] = 0,
        [Baseapp_importClientMessages] = 0,
        [Baseapp_importClientEntityDef] = 0,
        // Base::onRemoteMethodCall carries int32 entityID + uint16 methodID + the serialized args, so its body
        // is variable-length (a uint16 length follows the id, like every other variable message here).
        [Base_onRemoteMethodCall] = -1,
        [Base_onRemoteMethodCallOptimized] = -1,
    };

    /// <summary>Client_onHelloCB(521): serverVer, scriptVer, protocolMD5, entitydefMD5, int32 componentType.</summary>
    public static byte[] HelloCb(string ver, string scriptVer, int componentType)
    {
        var w = new KbeWriter();
        w.Str(ver);
        w.Str(scriptVer);
        w.Str("");            // protocolMD5 — the client does not validate it (onServerDigest only caches)
        w.Str("");            // entitydefMD5
        w.I32(componentType);
        return w.ToArray();
    }

    /// <summary>
    /// Client_onLoginSuccessfully(502): accountName, baseappIP, uint16 baseappPort, blob serverdatas.
    /// This client has no baseappUDPPort field (confirmed in the dump), so there is NO udp port between the
    /// port and the blob — writing one would misalign the blob and the login would fail.
    /// </summary>
    public static byte[] LoginSuccess(string account, string baseappIp, ushort baseappPort)
    {
        var w = new KbeWriter();
        w.Str(account);
        w.Str(baseappIp);
        w.U16(baseappPort);
        w.Blob(Array.Empty<byte>());
        return w.ToArray();
    }

    /// <summary>Client_onCreatedProxies(504): uint64 entityUUID, int32 entityID, string scriptType ("Avatar").</summary>
    public static byte[] CreatedProxies(ulong uuid, int entityId, string scriptType)
    {
        var w = new KbeWriter();
        w.U64(uuid);
        w.I32(entityId);
        w.Str(scriptType);
        return w.ToArray();
    }

    /// <summary>
    /// Client_onEntityEnterWorld(507): int32 entityID, then the entity's module id (uint8 while the client has
    /// &lt;=255 entity modules; this build has 9), then an optional int8 isOnGround. There is NO spaceID here
    /// (space is a separate onEntityEnterSpace(509)/initSpaceData message). The client dereferences
    /// idmoduledefs[moduleId] before it checks whether the entity already exists, so moduleId must be a valid
    /// module id or the read throws; the resolved name is only used when the entity is new (ours already exists
    /// from onCreatedProxies). The Avatar's real module id is baked into the HTProtect-encrypted entitydef and
    /// is not statically known, so <paramref name="moduleId"/> defaults to 1 (always a valid id: module utypes
    /// start at 1) which is enough for our pre-created proxy. See docs/research/04-kbengine.md.
    /// </summary>
    public static byte[] EntityEnterWorld(int entityId, byte moduleId = 1, sbyte isOnGround = 1)
    {
        var w = new KbeWriter();
        w.I32(entityId);
        w.U8(moduleId);
        w.I8(isOnGround);
        return w.ToArray();
    }

    /// <summary>
    /// Client_onUpdatePropertys(511): int32 entityID, then a sequence of (propertyId, value) pairs until the
    /// message ends. propertyId is a uint8 when the module sets usePropertyDescrAlias (a module with &lt;=255
    /// client properties — the Avatar), otherwise a uint16; the value is the property's datatype serialized by
    /// its own writer. The client looks propertyId up in idpropertys and throws if it is absent, so this is only
    /// safe with real baked ids. Sending an empty <paramref name="props"/> is a valid no-op: the client's loop
    /// does not run and the entity keeps its defaults.
    /// </summary>
    public static byte[] UpdatePropertys(int entityId, bool useAlias, IReadOnlyList<(ushort id, byte[] value)> props)
    {
        var w = new KbeWriter();
        w.I32(entityId);
        foreach (var (id, value) in props)
        {
            if (useAlias) w.U8((byte)id); else w.U16(id);
            w.Raw(value);
        }
        return w.ToArray();
    }

    /// <summary>
    /// A string property value for <see cref="UpdatePropertys"/>: KBEngine UNICODE (uint32 byte length + UTF-8),
    /// clamped to <paramref name="maxBytes"/> on a code-point boundary (<see cref="ClampUtf8"/>). Callers clamp at
    /// the server boundary so a 511 stays far below the client's 5840-byte receive MemoryStream.
    /// </summary>
    public static byte[] StringProp(string v, int maxBytes)
    {
        var w = new KbeWriter();
        w.Unicode(ClampUtf8(v, maxBytes));
        return w.ToArray();
    }

    /// <summary>
    /// <paramref name="v"/> cut to at most <paramref name="maxBytes"/> UTF-8 bytes without splitting a code point
    /// (a cut never lands on a continuation byte 10xxxxxx, so no partial sequence and no lone surrogate half is
    /// produced). A string that already fits is returned unchanged.
    /// </summary>
    public static string ClampUtf8(string v, int maxBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        if (System.Text.Encoding.UTF8.GetMaxByteCount(v.Length) <= maxBytes) return v;
        var b = System.Text.Encoding.UTF8.GetBytes(v);
        if (b.Length <= maxBytes) return v;
        int cut = maxBytes;
        while (cut > 0 && (b[cut] & 0xC0) == 0x80) cut--; // b[cut] is the first byte NOT kept; back off to a lead byte
        return System.Text.Encoding.UTF8.GetString(b, 0, cut);
    }

    /// <summary>
    /// Client_onRemoteMethodCall(506): int32 entityID, then the method id (uint8 when the module sets
    /// useMethodDescrAlias — a module with &lt;=255 client methods, as the Avatar is — otherwise uint16), then
    /// each argument serialized by its datatype. The client looks the method id up in idmethods and throws if it
    /// is absent, so this needs the real baked id. This is the shape the game's login-complete callback
    /// (onLoginSuccessfully(rndUUID, eid, Avatar, now)) is delivered through; the method's baked alias is not
    /// statically known (see docs/research/04-kbengine.md).
    /// </summary>
    public static byte[] RemoteMethodCall(int entityId, bool useAlias, ushort methodId, byte[] args)
    {
        var w = new KbeWriter();
        w.I32(entityId);
        if (useAlias) w.U8((byte)methodId); else w.U16(methodId);
        w.Raw(args);
        return w.ToArray();
    }

    /// <summary>
    /// A default (empty) KBEngine GUILD_INFOS FIXED_DICT. The 18 fields and their wire order/types are taken
    /// from the client's own serializer, <c>DATATYPE_GUILD_INFOS::addToStreamEx</c>, disassembled from the
    /// decrypted libil2cpp.so (every string field is a KBEngine <b>UNICODE</b>, i.e. uint32 length + UTF-8 —
    /// NOT a NUL-terminated STRING — confirmed against the matching createFromStreamEx reader). KBEngine reads
    /// the whole dict off the wire even when onEnterGuildResult's result says "no guild" and the values are
    /// then ignored, so this must be present and correctly framed to keep the stream aligned.
    /// Order: u64 dbid, unicode name, i32 lv/avatarNum/iconId, unicode icon/declaration/bulletin, u64 regtime,
    /// i32 atp/coins, unicode captain, i32 state, u64 last/extraId/extraId2, i32 renameCount, u32 lockTime.
    /// </summary>
    public static void GuildInfosEmpty(KbeWriter w)
    {
        w.U64(0);                                  // dbid
        w.Unicode("");                             // name
        w.I32(0); w.I32(0); w.I32(0);              // lv, avatarNum, iconId
        w.Unicode(""); w.Unicode(""); w.Unicode(""); // icon, declaration, bulletin
        w.U64(0);                                  // regtime
        w.I32(0); w.I32(0);                        // atp, coins
        w.Unicode("");                             // captain
        w.I32(0);                                  // state
        w.U64(0); w.U64(0); w.U64(0);              // last, extraId, extraId2
        w.I32(0);                                  // renameCount
        w.U32(0);                                  // lockTime
    }

    /// <summary>
    /// Args for <c>Avatar.onEnterGuildResult(int result, GUILD_INFOS infos, uint64 lastLeftTime)</c>. With a
    /// non-200 <paramref name="result"/> the client ignores <c>infos</c> (it marks guild-init done), but the
    /// FIXED_DICT is still read off the wire, so a well-formed empty one is written between the two integers.
    /// </summary>
    public static byte[] EnterGuildResultArgs(int result, ulong lastLeftTime)
    {
        var w = new KbeWriter();
        w.I32(result);
        GuildInfosEmpty(w);
        w.U64(lastLeftTime);
        return w.ToArray();
    }
}
