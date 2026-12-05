namespace Cnr.Services.Kbe;

/// <summary>
/// KBEngine message IDs and the bootstrap handshake payloads. The five fixed IDs (hello, importClientMessages,
/// onHelloCB, onImportClientMessages for loginapp/baseapp) are hardcoded in the Unity client
/// (KBEngine Message.bindFixedMessage); every other ID below is one we choose and declare to the client in the
/// onImportClientMessages(518) blob, after which the client uses our IDs. See docs/research/04-kbengine.md.
/// </summary>
public static class KbeMsg
{
    // --- client -> server, fixed in the client ---
    public const ushort Loginapp_hello = 4;
    public const ushort Loginapp_importClientMessages = 5;
    public const ushort Baseapp_hello = 200;
    public const ushort Baseapp_importClientMessages = 207;
    public const ushort Baseapp_importClientEntityDef = 208;

    // --- client -> server, chosen by us (declared in the import blob) ---
    public const ushort Loginapp_login = 3;
    public const ushort Loginapp_importServerErrorsDescr = 6;
    public const ushort Loginapp_onClientActiveTick = 7;
    public const ushort Baseapp_loginBaseapp = 21;
    public const ushort Baseapp_onClientActiveTick = 22;

    // --- server -> client, fixed in the client ---
    public const ushort Client_onImportClientMessages = 518;
    public const ushort Client_onHelloCB = 521;

    // --- server -> client, chosen by us ---
    public const ushort Client_onLoginSuccessfully = 10;
    public const ushort Client_onLoginFailed = 11;
    public const ushort Client_onImportServerErrorsDescr = 12;
    public const ushort Client_onAppActiveTickCB = 13;

    /// <summary>
    /// Body framing for each client->server ID: -1 = a uint16 length precedes the body; 0 = no body.
    /// The reader needs this to frame an incoming message. Covers the fixed IDs plus the ones we declared.
    /// </summary>
    public static readonly Dictionary<ushort, short> IncomingLen = new()
    {
        [Loginapp_hello] = -1,
        [Loginapp_importClientMessages] = 0,
        [Loginapp_login] = -1,
        [Loginapp_importServerErrorsDescr] = 0,
        [Loginapp_onClientActiveTick] = 0,
        [Baseapp_hello] = -1,
        [Baseapp_importClientMessages] = 0,
        [Baseapp_importClientEntityDef] = 0,
        [Baseapp_loginBaseapp] = -1,
        [Baseapp_onClientActiveTick] = 0,
    };

    private readonly record struct Decl(ushort Id, string Name, short MsgLen, sbyte ArgsType);

    // The messages the loginapp phase needs. Client_* names must match KBEngineApp methods (bound by reflection);
    // Loginapp_* names must match what the client looks up to send. msglen -1 = variable; argstype -1 = the
    // handler reads the stream itself (all our loginapp replies are manual-stream, so no datatype IDs are needed).
    private static readonly Decl[] LoginappDecls =
    {
        new(Loginapp_login, "Loginapp_login", -1, -1),
        new(Loginapp_importServerErrorsDescr, "Loginapp_importServerErrorsDescr", 0, 0),
        new(Loginapp_onClientActiveTick, "Loginapp_onClientActiveTick", 0, 0),
        new(Client_onLoginSuccessfully, "Client_onLoginSuccessfully", -1, -1),
        new(Client_onLoginFailed, "Client_onLoginFailed", -1, -1),
        new(Client_onImportServerErrorsDescr, "Client_onImportServerErrorsDescr", -1, -1),
        new(Client_onAppActiveTickCB, "Client_onAppActiveTickCB", 0, 0),
    };

    /// <summary>onImportClientMessages(518) body for the loginapp phase.</summary>
    public static byte[] LoginappImportBlob() => BuildImportBlob(LoginappDecls);

    private static byte[] BuildImportBlob(Decl[] decls)
    {
        var w = new KbeWriter();
        w.U16((ushort)decls.Length);
        foreach (var d in decls)
        {
            w.U16(d.Id);
            w.I16(d.MsgLen);
            w.Str(d.Name);
            w.I8(d.ArgsType);
            w.U8(0); // argsize: 0 argument-type bytes follow
        }
        return w.ToArray();
    }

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

    /// <summary>Client_onImportServerErrorsDescr(12): uint16 count; we send zero errors.</summary>
    public static byte[] ServerErrorsDescr()
    {
        var w = new KbeWriter();
        w.U16(0);
        return w.ToArray();
    }

    /// <summary>Client_onLoginSuccessfully(10): accountName, baseappIP, uint16 port, uint16 udpPort, blob datas.</summary>
    public static byte[] LoginSuccess(string account, string baseappIp, ushort baseappPort)
    {
        var w = new KbeWriter();
        w.Str(account);
        w.Str(baseappIp);
        w.U16(baseappPort);
        w.U16(0);             // baseapp UDP port (unused)
        w.Blob(Array.Empty<byte>());
        return w.ToArray();
    }
}
