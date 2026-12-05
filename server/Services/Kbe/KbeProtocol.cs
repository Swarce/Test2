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

    // server -> client (engine fixed defaults)
    public const ushort Client_onLoginSuccessfully = 502;
    public const ushort Client_onLoginFailed = 503;
    public const ushort Client_onCreatedProxies = 504;
    public const ushort Client_onEntityEnterWorld = 507;
    public const ushort Client_onUpdatePropertys = 511;
    public const ushort Client_onImportClientMessages = 518;
    public const ushort Client_onHelloCB = 521;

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

    /// <summary>Client_onEntityEnterWorld(507): int32 entityID, uint32 spaceID.</summary>
    public static byte[] EntityEnterWorld(int entityId, uint spaceId)
    {
        var w = new KbeWriter();
        w.I32(entityId);
        w.U32(spaceId);
        return w.ToArray();
    }
}
