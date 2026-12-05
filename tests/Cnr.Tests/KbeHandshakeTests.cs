using System.Net.Sockets;
using System.Text;
using Cnr.Services.Kbe;

namespace Cnr.Tests;

/// <summary>
/// Drives the KBE login handshake end to end against <see cref="KbeListener"/>, speaking the Unity client's
/// wire format by hand (little-endian ints, NUL-terminated ASCII, uint32-length blobs; message = uint16 id,
/// then for a variable message a uint16 length and the body). The field layouts asserted here are the ones
/// the open-source KBEngine Unity plugin reads (verified against its source; see docs/research/04-kbengine.md).
/// No game files are needed — the client side is synthesised here.
/// </summary>
public sealed class KbeHandshakeTests
{
    [Fact]
    public async Task Loginapp_handshake_completes_and_redirects_to_baseapp()
    {
        await using var kbe = new KbeListener();
        int port = kbe.Start("127.0.0.1", 0);
        Assert.True(port > 0);

        using var c = new TcpClient();
        await c.ConnectAsync("127.0.0.1", port);
        var s = c.GetStream();

        // 1) hello -> onHelloCB(521): server echoes the client's versions; ctype is informational.
        await SendVar(s, KbeMsg.Loginapp_hello, b => { b.Str("1.3.13"); b.Str("0.1.0"); b.Blob(Array.Empty<byte>()); });
        var (helloId, hello) = await ReadVar(s);
        Assert.Equal(KbeMsg.Client_onHelloCB, helloId);
        Assert.Equal("1.3.13", hello.Str());
        Assert.Equal("0.1.0", hello.Str());
        Assert.Equal("", hello.Str());      // protocolMD5 (not validated by the client)
        Assert.Equal("", hello.Str());      // entitydefMD5
        hello.I32();                          // componentType

        // 2) importClientMessages(5, no body) -> onImportClientMessages(518): the message dictionary.
        await SendNoBody(s, KbeMsg.Loginapp_importClientMessages);
        var (impId, imp) = await ReadVar(s);
        Assert.Equal(KbeMsg.Client_onImportClientMessages, impId);
        var decls = ParseImportBlob(imp);
        // The client learns our ids from this blob; the ones the login phase needs must be present.
        Assert.Equal(KbeMsg.Loginapp_login, decls["Loginapp_login"]);
        Assert.Equal(KbeMsg.Client_onLoginSuccessfully, decls["Client_onLoginSuccessfully"]);
        Assert.Equal(KbeMsg.Client_onImportServerErrorsDescr, decls["Client_onImportServerErrorsDescr"]);

        // 3) importServerErrorsDescr(6, no body) -> onImportServerErrorsDescr(12): zero errors.
        await SendNoBody(s, KbeMsg.Loginapp_importServerErrorsDescr);
        var (errId, err) = await ReadVar(s);
        Assert.Equal(KbeMsg.Client_onImportServerErrorsDescr, errId);
        Assert.Equal(0, err.U16());

        // 4) login -> onLoginSuccessfully(10): account echoed, redirected to the baseapp (same listener).
        await SendVar(s, KbeMsg.Loginapp_login, b =>
        {
            b.I8(5);                              // clientType
            b.Blob(Array.Empty<byte>());          // clientdatas
            b.Str("player1");                     // username
            b.Str("");                            // password (ignored offline)
        });
        var (okId, ok) = await ReadVar(s);
        Assert.Equal(KbeMsg.Client_onLoginSuccessfully, okId);
        Assert.Equal("player1", ok.Str());        // accountName
        Assert.Equal("127.0.0.1", ok.Str());      // baseappIP
        Assert.Equal((ushort)port, ok.U16());     // baseappPort == our listener
        ok.U16();                                  // udp port
        Assert.Empty(ok.Blob());                   // serverdatas
    }

    [Fact]
    public async Task Baseapp_hello_is_answered_so_the_client_can_reconnect()
    {
        await using var kbe = new KbeListener();
        int port = kbe.Start("127.0.0.1", 0);

        using var c = new TcpClient();
        await c.ConnectAsync("127.0.0.1", port);
        var s = c.GetStream();

        // The reconnect to baseapp is a fresh TCP connection whose first message is hello id 200, not 4.
        await SendVar(s, KbeMsg.Baseapp_hello, b => { b.Str("1.3.13"); b.Str("0.1.0"); b.Blob(Array.Empty<byte>()); });
        var (id, body) = await ReadVar(s);
        Assert.Equal(KbeMsg.Client_onHelloCB, id);
        Assert.Equal("1.3.13", body.Str());
    }

    // ---- client-side wire helpers (mirror KBEngine Bundle/MessageReader) --------------------------
    private static async Task SendVar(NetworkStream s, ushort id, Action<KbeWriter> body)
    {
        var bw = new KbeWriter(); body(bw); var payload = bw.ToArray();
        var f = new KbeWriter(); f.U16(id); f.U16((ushort)payload.Length); f.Raw(payload);
        var bytes = f.ToArray();
        await s.WriteAsync(bytes);
    }

    private static async Task SendNoBody(NetworkStream s, ushort id)
    {
        var f = new KbeWriter(); f.U16(id);
        var bytes = f.ToArray();
        await s.WriteAsync(bytes);
    }

    private static async Task<(ushort id, KbeReader body)> ReadVar(NetworkStream s)
    {
        var head = await ReadN(s, 4);                       // id(2) + len(2) — all server replies here are variable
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

    private static Dictionary<string, ushort> ParseImportBlob(KbeReader r)
    {
        var map = new Dictionary<string, ushort>();
        int count = r.U16();
        for (int i = 0; i < count; i++)
        {
            ushort id = r.U16();
            r.I16();                 // msglen
            string name = r.Str();
            r.I8();                  // argstype
            int argsize = r.U8();
            for (int a = 0; a < argsize; a++) r.U8();
            map[name] = id;
        }
        return map;
    }
}
