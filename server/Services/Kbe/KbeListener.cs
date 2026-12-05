using System.Net;
using System.Net.Sockets;
using Cnr.Core;

namespace Cnr.Services.Kbe;

/// <summary>
/// KBEngine (KBE) TCP endpoint. After HTTP login the client connects here: first as loginapp, then (after
/// onLoginSuccessfully) it reconnects to baseapp on the same port. We tell the two apart by the hello message
/// id (loginapp=4, baseapp=200). This client bakes its message map locally and never imports, so loginapp is
/// just hello -> onHelloCB and login -> onLoginSuccessfully (engine fixed-default ids). On baseapp we answer
/// hello and, for loginBaseapp, drive the full login-complete sequence: onCreatedProxies, onUpdatePropertys
/// (base stats), onEntityEnterWorld, then onConnectInitSuccessNew via onRemoteMethodCall(506) which fires the
/// client's onLoginSuccessfully. The alias ids come from AvatarDef (recovered at runtime). Heartbeat ticks are
/// answered with onAppActiveTickCB(47) so the client does not time out and close itself. Once in the world, the client's store "buy" requests arrive as Base::onRemoteMethodCall(301); we
/// answer each with result=200 so the client grants the item locally, letting the player spend the (effectively
/// infinite) currency offline with no server-side inventory.
/// Unknown messages are logged as hex and stop that connection's parse (we cannot frame an id whose length rule
/// we do not know). See docs/research/04-kbengine.md.
/// </summary>
public sealed class KbeListener : IAsyncDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private TcpListener? _listener;
    private Task? _loop;

    public int Port { get; private set; }

    public int Start(string bindAddress, int port)
    {
        _listener = new TcpListener(IPAddress.Parse(bindAddress), port);
        if (OperatingSystem.IsWindows()) _listener.ExclusiveAddressUse = true;
        else _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _listener.Start(16);
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Ports.Kbe = (ushort)Port; // advertised to the client as the baseapp address in onLoginSuccessfully
        Log.Info("kbe", $"listening on tcp://{bindAddress}:{Port} (loginapp handshake)");
        _loop = Task.Run(Accept);
        return Port;
    }

    private async Task Accept()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await _listener!.AcceptTcpClientAsync(_cts.Token); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception e) { Log.Warn("kbe", $"accept failed: {e.Message}"); await Task.Delay(200); continue; }
            _ = Task.Run(() => Serve(c));
        }
    }

    private async Task Serve(TcpClient c)
    {
        using var _ = c;
        Stats.Inc("kbe.conn");
        var peer = c.Client.RemoteEndPoint?.ToString() ?? "?";
        Log.Info("kbe", $"client connected from {peer}");
        var conn = new Conn();
        var acc = new List<byte>(8192);
        var rbuf = new byte[8192];
        try
        {
            var s = c.GetStream();
            int n;
            while ((n = await s.ReadAsync(rbuf, _cts.Token)) > 0)
            {
                for (int i = 0; i < n; i++) acc.Add(rbuf[i]);
                while (TryFrame(acc, out var id, out var body, out var consumed))
                {
                    acc.RemoveRange(0, consumed);
                    if (!await Dispatch(s, conn, id, body)) { acc.Clear(); return; }
                }
                if (acc.Count > 64 * 1024) { Log.Warn("kbe", "buffer overflow; closing"); break; }
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or SocketException) { }
        catch (Exception e) { Log.Warn("kbe", $"serve error: {e.Message}"); }
        Log.Info("kbe", $"client disconnected ({conn.App})");
    }

    private sealed class Conn { public string App = "?"; }

    /// <summary>Try to pull one whole message out of the buffer using the per-id length rule.</summary>
    private static bool TryFrame(List<byte> acc, out ushort id, out byte[] body, out int consumed)
    {
        id = 0; body = Array.Empty<byte>(); consumed = 0;
        if (acc.Count < 2) return false;
        id = (ushort)(acc[0] | acc[1] << 8);
        if (!KbeMsg.IncomingLen.TryGetValue(id, out var rule))
        {
            // Unknown id: we cannot know its framing. Signal a frame so Dispatch can log+close.
            body = acc.ToArray();
            consumed = acc.Count;
            return true;
        }
        if (rule == 0) { consumed = 2; return true; }         // no body
        // variable: uint16 length follows the id
        if (acc.Count < 4) return false;
        int len = acc[2] | acc[3] << 8;
        if (acc.Count < 4 + len) return false;
        body = new byte[len];
        for (int i = 0; i < len; i++) body[i] = acc[4 + i];
        consumed = 4 + len;
        return true;
    }

    private static Task Send(NetworkStream s, ushort id, byte[] payload)
    {
        var w = new KbeWriter();
        w.U16(id);
        w.U16((ushort)payload.Length); // our variable-length Client_* replies (msglen -1)
        w.Raw(payload);
        var bytes = w.ToArray();
        return s.WriteAsync(bytes, 0, bytes.Length);
    }

    /// <summary>
    /// Send a fixed-length-0 server-&gt;client message: the 2-byte id ALONE, with no length field and no body.
    /// Used for Client_onAppActiveTickCB (msglen 0). The client's MessageReader dispatches a msglen==0 message
    /// the instant it reads the id, so appending anything (even a zero length) would be parsed as the next id.
    /// </summary>
    private static Task SendBare(NetworkStream s, ushort id)
    {
        var bytes = new[] { (byte)(id & 0xff), (byte)(id >> 8) };
        return s.WriteAsync(bytes, 0, bytes.Length);
    }

    /// <summary>Send a server-&gt;client Avatar method (onRemoteMethodCall 506) carrying a buy result, by alias id.</summary>
    private static Task SendResult(NetworkStream s, int eid, byte aliasId, KbeWriter args)
        => Send(s, KbeMsg.Client_onRemoteMethodCall,
                KbeMsg.RemoteMethodCall(eid, AvatarDef.UseMethodAlias, aliasId, args.ToArray()));

    /// <summary>Handle one framed message. Returns false to close the connection.</summary>
    private static async Task<bool> Dispatch(NetworkStream s, Conn conn, ushort id, byte[] body)
    {
        switch (id)
        {
            case KbeMsg.Loginapp_hello:
            case KbeMsg.Baseapp_hello:
            {
                conn.App = id == KbeMsg.Loginapp_hello ? "loginapp" : "baseapp";
                var r = new KbeReader(body, 0, body.Length);
                string ver = r.Str(), script = r.Str();
                Log.Info("kbe", $"<- {conn.App} hello ver={ver} script={script}");
                await Send(s, KbeMsg.Client_onHelloCB, KbeMsg.HelloCb(ver, script, conn.App == "loginapp" ? 3 : 5));
                return true;
            }
            case KbeMsg.Loginapp_login:
            {
                var r = new KbeReader(body, 0, body.Length);
                sbyte ctype = r.I8();
                r.Blob();                       // clientdatas (unused)
                string user = r.Str();
                r.Str();                        // password (unused offline)
                var account = string.IsNullOrEmpty(user) ? "10000001" : user;
                Log.Info("kbe", $"<- loginapp login ctype={ctype} user={account} -> onLoginSuccessfully baseapp=127.0.0.1:{Ports.Kbe}");
                await Send(s, KbeMsg.Client_onLoginSuccessfully, KbeMsg.LoginSuccess(account, "127.0.0.1", Ports.Kbe));
                return true;
            }
            case KbeMsg.Baseapp_loginBaseapp:
            {
                // Fresh baseapp connection: the client logs in with (account, password). We now drive the full
                // login-complete sequence, using the Avatar entitydef ids recovered at runtime (AvatarDef) and
                // the login-complete method body recovered by disassembling the decrypted libil2cpp.so:
                //   1. onCreatedProxies    — create the Avatar proxy (eid).
                //   2. onUpdatePropertys   — base INT32 stat properties (coins/level/...), uint8 alias ids.
                //   3. onEntityEnterWorld  — module id 1.
                //   4. onConnectInitSuccessNew(avatarId, now, datas, extra) via onRemoteMethodCall(506), alias 23.
                //      Its handler parses datas/extra as AvatarData/LoginExtraData protobufs (empty = valid
                //      defaults, no exception), stores them, inits the friend/guild controllers, and fires
                //      KBEngine onLoginSuccessfully — the event that leaves the login screen. See
                //      docs/research/04-kbengine.md. (Expected to pass login; to be confirmed on a device.)
                var r = new KbeReader(body, 0, body.Length);
                string account = r.Str();
                const ulong uuid = 0x1000_0001UL; const int eid = 1;
                const ulong avatarId = 10_000_001UL;
                var now = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

                await Send(s, KbeMsg.Client_onCreatedProxies, KbeMsg.CreatedProxies(uuid, eid, "Avatar"));

                var props = new List<(ushort, byte[])>(AvatarDef.Int32Props.Length);
                foreach (var (alias, _, def) in AvatarDef.Int32Props)
                {
                    var vw = new KbeWriter(); vw.I32(def); props.Add((alias, vw.ToArray()));
                }
                await Send(s, KbeMsg.Client_onUpdatePropertys, KbeMsg.UpdatePropertys(eid, AvatarDef.UsePropertyAlias, props));

                await Send(s, KbeMsg.Client_onEntityEnterWorld, KbeMsg.EntityEnterWorld(eid, AvatarDef.ModuleId));

                var a = new KbeWriter();
                a.U64(avatarId);                 // avatarId -> MineAvatarId
                a.U64(now);                      // now (server time, unix seconds) -> TimeFixer
                a.Blob(Array.Empty<byte>());     // datas:  AvatarData protobuf (empty = defaults)
                a.Blob(Array.Empty<byte>());     // extra:  LoginExtraData protobuf (empty = defaults)
                await Send(s, KbeMsg.Client_onRemoteMethodCall,
                    KbeMsg.RemoteMethodCall(eid, AvatarDef.UseMethodAlias, AvatarDef.Method_onConnectInitSuccessNew, a.ToArray()));

                Log.Info("kbe", $"<- baseapp loginBaseapp account={account} -> Avatar eid={eid} props={props.Count} onConnectInitSuccessNew(avatarId={avatarId},now={now})");
                return true;
            }
            case KbeMsg.Loginapp_onClientActiveTick:
            case KbeMsg.Baseapp_onClientActiveTick:
                // Heartbeat. The client (KBEngineApp.sendTick) closes its own connection if no onAppActiveTickCB
                // refreshes _lastTickCBTime within the interval, so we must answer. The callback id (47) was read
                // from the live baked message map on a device; it is a bare 2-byte message (msglen 0, no body).
                // The same Client_ callback answers both the loginapp and baseapp tick. See docs/research/04.
                await SendBare(s, KbeMsg.Client_onAppActiveTickCB);
                return true;
            case KbeMsg.Base_onRemoteMethodCall:
            {
                // A base entity method call from the client: int32 entityID, uint16 methodUtype, then the args.
                // We answer the store "buy" requests so the player can spend the (effectively infinite) currency
                // offline. Every onBuy*Result in the client treats result==200 as success and then adds the id
                // to its own owned-collection, so we reply 200 and echo the id(s); there is no server-side
                // inventory to keep. Arg layouts and result method aliases are in AvatarDef (recovered from the
                // live entitydef; success code confirmed by disassembly). A call we do not model, or a short/
                // malformed body, is logged and ignored — the connection stays up. See docs/research/04-kbengine.md.
                try
                {
                    var r = new KbeReader(body, 0, body.Length);
                    int eid = r.I32();
                    ushort utype = r.U16();
                    const int ok = AvatarDef.SuccessCode;
                    switch (utype)
                    {
                        case AvatarDef.Req.BuySystemWeapon:
                        {
                            uint itemId = r.U32();              // weaponId (remaining int32,uint8,uint8 unused here)
                            var a = new KbeWriter(); a.I32(ok); a.U32(itemId); a.I32(0);
                            await SendResult(s, eid, AvatarDef.Res.BuySystemWeaponResult, a);
                            Log.Info("kbe", $"<- reqBuySystemWeapon(weaponId={itemId}) -> result=200 granted");
                            break;
                        }
                        case AvatarDef.Req.BuySystemSkin:
                        {
                            uint itemId = r.U32();
                            var a = new KbeWriter(); a.I32(ok); a.U32(itemId);
                            await SendResult(s, eid, AvatarDef.Res.BuySystemSkinResult, a);
                            Log.Info("kbe", $"<- reqBuySystemSkin(skinId={itemId}) -> result=200 granted");
                            break;
                        }
                        case AvatarDef.Req.BuySystemArmor:
                        {
                            uint itemId = r.U32();
                            var a = new KbeWriter(); a.I32(ok); a.U32(itemId); a.Blob(Array.Empty<byte>());
                            await SendResult(s, eid, AvatarDef.Res.BuySystemArmorResult, a);
                            Log.Info("kbe", $"<- reqBuySystemArmor(armorId={itemId}) -> result=200 granted");
                            break;
                        }
                        case AvatarDef.Req.BuySystemItemGroup:
                        {
                            uint[] l1 = r.U32List(), l2 = r.U32List(), l3 = r.U32List(), l4 = r.U32List();
                            var a = new KbeWriter();
                            a.I32(ok); a.U32List(l1); a.U32List(l2); a.U32List(l3); a.U32List(l4);
                            a.BlobList(Array.Empty<byte[]>());
                            await SendResult(s, eid, AvatarDef.Res.BuySystemItemGroupResult, a);
                            Log.Info("kbe", $"<- reqBuySystemItemGroup({l1.Length},{l2.Length},{l3.Length},{l4.Length}) -> result=200 granted");
                            break;
                        }
                        case AvatarDef.Req.BuySpecialStoreItem:
                        {
                            uint itemId = r.U32();              // itemId (trailing uint8 flag unused)
                            var a = new KbeWriter(); a.I32(ok); a.U32(itemId); a.U8(1); // flag must be non-zero
                            await SendResult(s, eid, AvatarDef.Res.BuySpecialStoreItemResult, a);
                            Log.Info("kbe", $"<- reqBuySpecialStoreItem(id={itemId}) -> result=200 granted");
                            break;
                        }
                        case AvatarDef.Req.BuyWeaponEffect:
                        {
                            uint itemId = r.U32();
                            var a = new KbeWriter(); a.I32(ok); a.U32(itemId); a.I32(0);
                            await SendResult(s, eid, AvatarDef.Res.BuyWeaponEffectResult, a);
                            Log.Info("kbe", $"<- reqBuyWeaponEffect(id={itemId}) -> result=200 granted");
                            break;
                        }
                        case AvatarDef.Req.BuyTexturePkg:
                        {
                            uint itemId = r.U32();
                            var a = new KbeWriter(); a.I32(ok); a.U32(itemId);
                            await SendResult(s, eid, AvatarDef.Res.BuyTexturePkgResult, a);
                            Log.Info("kbe", $"<- reqBuyTexturePkg(id={itemId}) -> result=200 granted");
                            break;
                        }
                        case AvatarDef.Req.BuyGuildItem:
                        {
                            uint itemId = r.U32();
                            var a = new KbeWriter(); a.I32(ok); a.U32(itemId); a.Blob(Array.Empty<byte>());
                            await SendResult(s, eid, AvatarDef.Res.BuyGuildItemResult, a);
                            Log.Info("kbe", $"<- reqBuyGuildItem(id={itemId}) -> result=200 granted");
                            break;
                        }
                        case AvatarDef.Req.BuyLimitedPurchase:
                        {
                            uint itemId = r.U32();
                            var a = new KbeWriter(); a.I32(ok); a.U32(itemId); a.Blob(Array.Empty<byte>());
                            await SendResult(s, eid, AvatarDef.Res.BuyLimitedPurchase, a);
                            Log.Info("kbe", $"<- reqBuyLimitedPurchase(id={itemId}) -> result=200 granted");
                            break;
                        }
                        default:
                            // AddProps and anything else we have not modelled: log (with the body) and ignore.
                            Log.Info("kbe", $"<- Base::onRemoteMethodCall eid={eid} utype={utype} (unhandled) " +
                                            $"len={body.Length} hex={Convert.ToHexString(body, 0, Math.Min(body.Length, 48))}");
                            break;
                    }
                }
                catch (KbeShort) { Log.Warn("kbe", $"<- Base::onRemoteMethodCall short body len={body.Length}; ignored"); }
                return true;
            }
            case KbeMsg.Loginapp_importClientMessages:
            case KbeMsg.Baseapp_importClientMessages:
            case KbeMsg.Baseapp_importClientEntityDef:
                // This client bakes its message/entity map locally and does not import; if a build ever does,
                // record it so the next step can serve it. Keeping the connection open is safe (0-length body).
                Log.Info("kbe", $"<- import request id={id} (client uses local messages; ignored)");
                return true;
            default:
                Log.Warn("kbe", $"<- unknown id={id} len={body.Length} hex={Convert.ToHexString(body, 0, Math.Min(body.Length, 64))}; closing");
                return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener?.Stop();
        if (_loop != null) { try { await _loop; } catch { } }
        _cts.Dispose();
    }
}

/// <summary>Where the KBE listener advertises baseapp. Set by the host when the listener binds.</summary>
public static class Ports { public static ushort Kbe = 20013; }
