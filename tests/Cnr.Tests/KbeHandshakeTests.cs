using System.Net.Sockets;
using Cnr.Services.Kbe;

namespace Cnr.Tests;

/// <summary>
/// Drives the KBE handshake end to end against <see cref="KbeListener"/>, speaking the client wire by hand
/// (little-endian ints, NUL-terminated ASCII, uint32-length blobs; message = uint16 id, then for a variable
/// message a uint16 length and the body). This client (KBEngine 1.1.10) uses baked local messages with the
/// engine's fixed-default ids and never imports, so loginapp is hello + login only. Layouts and ids are those
/// confirmed from the device log and the client dump (no udp port in onLoginSuccessfully; proxy type Avatar).
/// No game files are needed — the client side is synthesised here.
/// </summary>
public sealed class KbeHandshakeTests
{
    [Fact]
    public async Task Loginapp_login_redirects_to_baseapp_without_a_udp_port()
    {
        await using var kbe = new KbeListener();
        int port = kbe.Start("127.0.0.1", 0);
        Assert.True(port > 0);

        using var c = new TcpClient();
        await c.ConnectAsync("127.0.0.1", port);
        var s = c.GetStream();

        // hello(4) -> onHelloCB(521): echoes versions; ctype informational.
        await SendVar(s, KbeMsg.Loginapp_hello, b => { b.Str("1.1.10"); b.Str("0.1.0"); b.Blob(Array.Empty<byte>()); });
        var (helloId, hello) = await ReadVar(s);
        Assert.Equal(KbeMsg.Client_onHelloCB, helloId);
        Assert.Equal("1.1.10", hello.Str());
        Assert.Equal("0.1.0", hello.Str());

        // login(3) -> onLoginSuccessfully(502): account, ip, port, blob — NO udp port.
        await SendVar(s, KbeMsg.Loginapp_login, b =>
        {
            b.I8(7);                              // clientType (as seen on device)
            b.Blob(Array.Empty<byte>());          // clientdatas
            b.Str("Riovox");                      // username
            b.Str("");                            // password
        });
        var (okId, ok) = await ReadVar(s);
        Assert.Equal(KbeMsg.Client_onLoginSuccessfully, okId);
        Assert.Equal("Riovox", ok.Str());         // accountName echoed
        Assert.Equal("127.0.0.1", ok.Str());      // baseappIP
        Assert.Equal((ushort)port, ok.U16());     // baseappPort == our listener
        Assert.Empty(ok.Blob());                   // serverdatas; and nothing between port and blob (no udp)
        Assert.Equal(ok.Pos, ok.End);              // the body ends exactly here
    }

    [Fact]
    public async Task Baseapp_login_puts_the_avatar_into_the_world()
    {
        await using var kbe = new KbeListener();
        int port = kbe.Start("127.0.0.1", 0);
        using var c = new TcpClient();
        await c.ConnectAsync("127.0.0.1", port);
        var s = c.GetStream();

        // Fresh baseapp connection: hello id 200 (not 4).
        await SendVar(s, KbeMsg.Baseapp_hello, b => { b.Str("1.1.10"); b.Str("0.1.0"); b.Blob(Array.Empty<byte>()); });
        var (hid, _) = await ReadVar(s);
        Assert.Equal(KbeMsg.Client_onHelloCB, hid);

        // loginBaseapp(202) -> onCreatedProxies(504) + onUpdatePropertys(511) + onEntityEnterWorld(507) + onRemoteMethodCall(506).
        await SendVar(s, KbeMsg.Baseapp_loginBaseapp, b => { b.Str("Riovox"); b.Str(""); });

        var (proxId, prox) = await ReadVar(s);
        Assert.Equal(KbeMsg.Client_onCreatedProxies, proxId);
        prox.U64();                                // entity uuid
        int eid = prox.I32();
        Assert.Equal("Avatar", prox.Str());        // proxy script type

        // base stat properties: int32 eid, then (uint8 alias, int32 value) pairs
        var (upId, up) = await ReadVar(s);
        Assert.Equal(KbeMsg.Client_onUpdatePropertys, upId);
        Assert.Equal(eid, up.I32());
        int pairs = 0;
        while (up.Pos < up.End) { up.U8(); up.I32(); pairs++; }
        Assert.Equal(AvatarDef.Int32Props.Length, pairs);

        var (ewId, ew) = await ReadVar(s);
        Assert.Equal(KbeMsg.Client_onEntityEnterWorld, ewId);
        Assert.Equal(eid, ew.I32());               // same entity id
        Assert.Equal(AvatarDef.ModuleId, ew.U8()); // module id 1 (uint8; read before the exists check)
        Assert.Equal(1, ew.I8());                  // isOnGround; no spaceID follows
        Assert.Equal(ew.End, ew.Pos);

        // login-complete: onConnectInitSuccessNew(avatarId, now, datas, extra) via onRemoteMethodCall(506)
        var (rmId, rm) = await ReadVar(s);
        Assert.Equal(KbeMsg.Client_onRemoteMethodCall, rmId);
        Assert.Equal(eid, rm.I32());
        Assert.Equal(AvatarDef.Method_onConnectInitSuccessNew, rm.U8()); // uint8 method alias 23
        rm.U64();                                  // avatarId
        rm.U64();                                  // now
        Assert.Empty(rm.Blob());                   // datas (empty AvatarData)
        Assert.Empty(rm.Blob());                   // extra (empty LoginExtraData)
        Assert.Equal(rm.End, rm.Pos);
    }

    // ---- client-side wire helpers (mirror KBEngine Bundle/MessageReader) --------------------------
    private static async Task SendVar(NetworkStream s, ushort id, Action<KbeWriter> body)
    {
        var bw = new KbeWriter(); body(bw); var payload = bw.ToArray();
        var f = new KbeWriter(); f.U16(id); f.U16((ushort)payload.Length); f.Raw(payload);
        var bytes = f.ToArray();
        await s.WriteAsync(bytes);
    }

    private static async Task<(ushort id, KbeReader body)> ReadVar(NetworkStream s)
    {
        var head = await ReadN(s, 4);              // id(2) + len(2) — all server replies here are variable
        ushort id = (ushort)(head[0] | head[1] << 8);
        int len = head[2] | head[3] << 8;
        var body = await ReadN(s, len);
        return (id, new KbeReader(body, 0, body.Length));
    }

    private static async Task<byte[]> ReadN(NetworkStream s, int n)
    {
        var buf = new byte[n]; int off = 0;
        while (off < n)
        {
            int r = await s.ReadAsync(buf.AsMemory(off, n - off));
            if (r <= 0) throw new IOException($"closed with {off}/{n} bytes");
            off += r;
        }
        return buf;
    }
}
