using System.Net.Sockets;
using Cnr.Services.Account;
using Cnr.Core;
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
        await using var kbe = new KbeListener(new AccountStore(TestData.TempDir(), new SystemClock()));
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
        KbeListener.GuildInitDelayMs = 60_000; // keep the delayed guild-init push out of this test's frames
        await using var kbe = new KbeListener(new AccountStore(TestData.TempDir(), new SystemClock()));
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

        // base properties: int32 eid, then (uint8 alias, int32 value) pairs, then the four UNICODE string props
        // (uint8 alias, uint32 byte length, UTF-8) in the order name, icon, introduction, secret.
        var (upId, up) = await ReadVar(s);
        Assert.Equal(KbeMsg.Client_onUpdatePropertys, upId);
        Assert.Equal(eid, up.I32());
        foreach (var (alias, _, _) in AvatarDef.Int32Props) { Assert.Equal(alias, up.U8()); up.I32(); }
        Assert.Equal(AvatarDef.Prop_name, up.U8());
        Assert.Equal("Player1", up.Unicode());     // synthetic default: "Player" + (10000001 % 100000)
        Assert.Equal(AvatarDef.Prop_icon, up.U8()); Assert.Equal("", up.Unicode());
        Assert.Equal(AvatarDef.Prop_introduction, up.U8()); Assert.Equal("", up.Unicode());
        Assert.Equal(AvatarDef.Prop_secret, up.U8());
        Assert.Equal(Cnr.Services.Online.Common.AccountRng.Secret(10_000_001), up.Unicode()); // stable per-account token
        Assert.Equal(up.End, up.Pos);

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
        ulong now = rm.U64();                      // now
        // datas (AvatarData): a fresh account owns nothing, but AvatarData always carries an empty props (field 3)
        // and the default equipped loadout (field 6 = EquippedData{weaponLimitNum=8, weapons=[], skins=[]}) so the
        // client knows its unlocked weapon slots and never meets a null list. The online wave's migration adds the starting
        // coupon balance (props 34).
        Assert.Equal(TestData.MigratedHead + "320f080812001a009001019a01009a0100" + TestData.UgcSeed, Convert.ToHexString(rm.Blob()).ToLowerInvariant());
        // extra (LoginExtraData): only the always-on event fields of step 3 (no flags, no other feature state).
        Assert.Equal(TestData.EventsExtra(now), Convert.ToHexString(rm.Blob()).ToLowerInvariant());
        Assert.Equal(rm.End, rm.Pos);
    }

    [Fact]
    public async Task Guild_init_is_pushed_after_login_to_release_the_lobby()
    {
        // The lobby registers a GuildInitStateChanged callback after login-complete and waits on it; the server
        // must push Avatar.onEnterGuildResult(result, GUILD_INFOS, lastLeftTime) to release it. A non-200 result
        // (-105, "no guild") makes the client clear guild data and mark init done. Shorten the push delay so the
        // test does not wait the production 1.5 s.
        KbeListener.GuildInitDelayMs = 50;
        await using var kbe = new KbeListener(new AccountStore(TestData.TempDir(), new SystemClock()));
        int port = kbe.Start("127.0.0.1", 0);
        using var c = new TcpClient();
        await c.ConnectAsync("127.0.0.1", port);
        var s = c.GetStream();

        await SendVar(s, KbeMsg.Baseapp_hello, b => { b.Str("1.1.10"); b.Str("0.1.0"); b.Blob(Array.Empty<byte>()); });
        await ReadVar(s);                                   // onHelloCB
        await SendVar(s, KbeMsg.Baseapp_loginBaseapp, b => { b.Str("Riovox"); b.Str(""); });
        for (int i = 0; i < 4; i++) await ReadVar(s);       // proxies, propertys, enterWorld, onConnectInitSuccessNew
        const int eid = 1;

        // The 5th frame is the delayed guild-init release.
        var (gId, g) = await ReadVar(s);
        Assert.Equal(KbeMsg.Client_onRemoteMethodCall, gId);
        Assert.Equal(eid, g.I32());
        Assert.Equal(AvatarDef.Method_onEnterGuildResult, g.U8());  // uint8 method alias 29
        Assert.Equal(AvatarDef.GuildNotInAnyResult, g.I32());       // result = -105 (not in any guild)

        // GUILD_INFOS, in the exact wire order of DATATYPE_GUILD_INFOS::addToStreamEx. Every string field is a
        // KBEngine UNICODE (uint32 length + UTF-8) — same framing as Blob — so an empty one is a uint32 zero.
        Assert.Equal(0ul, g.U64());                                 // dbid
        Assert.Empty(g.Blob());                                     // name
        Assert.Equal(0, g.I32()); Assert.Equal(0, g.I32()); Assert.Equal(0, g.I32()); // lv, avatarNum, iconId
        Assert.Empty(g.Blob());                                     // icon
        Assert.Empty(g.Blob());                                     // declaration
        Assert.Empty(g.Blob());                                     // bulletin
        Assert.Equal(0ul, g.U64());                                 // regtime
        Assert.Equal(0, g.I32()); Assert.Equal(0, g.I32());         // atp, coins
        Assert.Empty(g.Blob());                                     // captain
        Assert.Equal(0, g.I32());                                   // state
        Assert.Equal(0ul, g.U64()); Assert.Equal(0ul, g.U64()); Assert.Equal(0ul, g.U64()); // last, extraId, extraId2
        Assert.Equal(0, g.I32());                                   // renameCount
        Assert.Equal(0u, g.U32());                                  // lockTime

        Assert.Equal(0ul, g.U64());                                 // lastLeftTime (trailing uint64)
        Assert.Equal(g.End, g.Pos);                                 // consumed exactly
    }

    [Fact]
    public async Task Single_mode_entry_is_answered_so_the_client_loads_the_local_scene()
    {
        KbeListener.GuildInitDelayMs = 60_000; // keep the delayed guild-init push out of this test's frames
        await using var kbe = new KbeListener(new AccountStore(TestData.TempDir(), new SystemClock()));
        int port = kbe.Start("127.0.0.1", 0);
        using var c = new TcpClient();
        await c.ConnectAsync("127.0.0.1", port);
        var s = c.GetStream();
        await SendVar(s, KbeMsg.Baseapp_hello, b => { b.Str("1.1.10"); b.Str("0.1.0"); b.Blob(Array.Empty<byte>()); });
        await ReadVar(s);                                   // onHelloCB
        await SendVar(s, KbeMsg.Baseapp_loginBaseapp, b => { b.Str("Riovox"); b.Str(""); });
        for (int i = 0; i < 4; i++) await ReadVar(s);       // proxies, propertys, enterWorld, onConnectInitSuccessNew
        const int eid = 1;

        // reqLoadSingleGame(uint8 useRecord, int32 level) [base utype 80] -> onLoadSingleGameResult(200, useRecord,
        // level) [client alias 39]. This is the ENTIRE single/story-mode handshake: on 200 the client sets the jump
        // map and loads the fully local PvE scene. Ids come from the runtime EntityDef extraction; device logs had
        // shown utype 80 arriving and being dropped as unhandled, which is why single mode silently never started.
        await SendVar(s, KbeMsg.Base_onRemoteMethodCall, b =>
        {
            b.I32(eid); b.U16(AvatarDef.Req.ReqLoadSingleGame); b.U8(1); b.I32(2);
        });
        var (id, r) = await ReadVar(s);
        Assert.Equal(KbeMsg.Client_onRemoteMethodCall, id);
        Assert.Equal(eid, r.I32());
        Assert.Equal(AvatarDef.Method_onLoadSingleGameResult, r.U8()); // alias 39
        Assert.Equal(AvatarDef.SuccessCode, r.I32());                  // 200
        Assert.Equal((byte)1, r.U8());                                  // useRecord echoed
        Assert.Equal(2, r.I32());                                       // level/difficulty echoed
        Assert.Equal(r.End, r.Pos);
    }

    [Fact]
    public async Task Store_buys_are_answered_with_success_so_the_client_grants_offline()
    {
        KbeListener.GuildInitDelayMs = 60_000; // keep the delayed guild-init push out of this test's frames
        await using var kbe = new KbeListener(new AccountStore(TestData.TempDir(), new SystemClock()));
        int port = kbe.Start("127.0.0.1", 0);
        using var c = new TcpClient();
        await c.ConnectAsync("127.0.0.1", port);
        var s = c.GetStream();

        // Get into the world, then drop the four login-complete messages.
        await SendVar(s, KbeMsg.Baseapp_hello, b => { b.Str("1.1.10"); b.Str("0.1.0"); b.Blob(Array.Empty<byte>()); });
        await ReadVar(s);                                   // onHelloCB
        await SendVar(s, KbeMsg.Baseapp_loginBaseapp, b => { b.Str("Riovox"); b.Str(""); });
        for (int i = 0; i < 4; i++) await ReadVar(s);       // proxies, propertys, enterWorld, onConnectInitSuccessNew
        const int eid = 1;

        // reqBuySystemWeapon(weaponId, int32, uint8, uint8) -> onBuySystemWeaponResult(200, weaponId, int32), alias 17.
        await SendVar(s, KbeMsg.Base_onRemoteMethodCall, b =>
        {
            b.I32(eid); b.U16(AvatarDef.Req.BuySystemWeapon);
            b.U32(10123u); b.I32(0); b.U8(0); b.U8(0);
        });
        var (wId, w) = await ReadVar(s);
        Assert.Equal(KbeMsg.Client_onRemoteMethodCall, wId);
        Assert.Equal(eid, w.I32());
        Assert.Equal(AvatarDef.Res.BuySystemWeaponResult, w.U8());
        Assert.Equal(AvatarDef.SuccessCode, w.I32());       // 200
        Assert.Equal(10123u, w.U32());                      // weaponId echoed
        w.I32();                                             // trailing int32
        Assert.Equal(w.End, w.Pos);

        // reqBuySpecialStoreItem(id, uint8) -> onBuySpecialStoreItemResult(200, id, flag!=0), alias 13.
        await SendVar(s, KbeMsg.Base_onRemoteMethodCall, b =>
        {
            b.I32(eid); b.U16(AvatarDef.Req.BuySpecialStoreItem); b.U32(77u); b.U8(0);
        });
        var (spId, sp) = await ReadVar(s);
        Assert.Equal(KbeMsg.Client_onRemoteMethodCall, spId);
        Assert.Equal(eid, sp.I32());
        Assert.Equal(AvatarDef.Res.BuySpecialStoreItemResult, sp.U8());
        Assert.Equal(AvatarDef.SuccessCode, sp.I32());
        Assert.Equal(77u, sp.U32());
        Assert.NotEqual(0, sp.U8());                        // flag must be non-zero or the client skips the grant
        Assert.Equal(sp.End, sp.Pos);

        // reqBuySystemItemGroup(u32[]x4) -> onBuySystemItemGroupResult(200, same four lists, blobList), alias 15.
        await SendVar(s, KbeMsg.Base_onRemoteMethodCall, b =>
        {
            b.I32(eid); b.U16(AvatarDef.Req.BuySystemItemGroup);
            b.U32List(new uint[] { 1, 2 }); b.U32List(new uint[] { 3 });
            b.U32List(Array.Empty<uint>()); b.U32List(new uint[] { 4, 5, 6 });
        });
        var (gId, g) = await ReadVar(s);
        Assert.Equal(KbeMsg.Client_onRemoteMethodCall, gId);
        Assert.Equal(eid, g.I32());
        Assert.Equal(AvatarDef.Res.BuySystemItemGroupResult, g.U8());
        Assert.Equal(AvatarDef.SuccessCode, g.I32());
        Assert.Equal(new uint[] { 1, 2 }, g.U32List());
        Assert.Equal(new uint[] { 3 }, g.U32List());
        Assert.Equal(Array.Empty<uint>(), g.U32List());
        Assert.Equal(new uint[] { 4, 5, 6 }, g.U32List());
        Assert.Equal(0u, g.U32());                          // empty blob list (count 0)
        Assert.Equal(g.End, g.Pos);

        // An unmodelled base call (reqAddProps) is swallowed, not answered, and the connection stays usable:
        // a following weapon buy still gets its reply.
        await SendVar(s, KbeMsg.Base_onRemoteMethodCall, b =>
        {
            b.I32(eid); b.U16(AvatarDef.Req.AddProps); b.I32(1); b.I32(2); b.I32(3); b.I32(4);
        });
        await SendVar(s, KbeMsg.Base_onRemoteMethodCall, b =>
        {
            b.I32(eid); b.U16(AvatarDef.Req.BuySystemSkin); b.U32(555u);
        });
        var (skId, sk) = await ReadVar(s);
        Assert.Equal(KbeMsg.Client_onRemoteMethodCall, skId);
        sk.I32();
        Assert.Equal(AvatarDef.Res.BuySystemSkinResult, sk.U8());
        Assert.Equal(AvatarDef.SuccessCode, sk.I32());
        Assert.Equal(555u, sk.U32());
    }

    /// <summary>Log into the world on a fresh listener; returns the stream after the four login-complete messages.</summary>
    private static async Task<NetworkStream> EnterWorld(TcpClient c, int port, string account)
    {
        await c.ConnectAsync("127.0.0.1", port);
        var s = c.GetStream();
        await SendVar(s, KbeMsg.Baseapp_hello, b => { b.Str("1.1.10"); b.Str("0.1.0"); b.Blob(Array.Empty<byte>()); });
        await ReadVar(s);                                   // onHelloCB
        await SendVar(s, KbeMsg.Baseapp_loginBaseapp, b => { b.Str(account); b.Str(""); });
        for (int i = 0; i < 4; i++) await ReadVar(s);       // proxies, propertys, enterWorld, onConnectInitSuccessNew
        return s;
    }

    /// <summary>reqBuyTexturePkg persists the grant before it replies, like the other buys: while the save is held, no
    /// reply goes out; once it completes, the reply arrives and the package is owned.</summary>
    [Fact]
    public async Task Texture_pack_buy_is_persisted_before_the_reply()
    {
        KbeListener.GuildInitDelayMs = 60_000; // keep the delayed guild-init push out of this test's frames
        var store = new AccountStore(TestData.TempDir(), new SystemClock());
        await using var kbe = new KbeListener(store);
        int port = kbe.Start("127.0.0.1", 0);
        using var c = new TcpClient();
        var s = await EnterWorld(c, port, "Riovox");
        ulong accountId = store.ForWorld("Riovox").AccountId;

        using var saving = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        Cnr.Services.Storage.AtomicFile.BeforeFlushForTests = _ => { saving.Set(); release.Wait(TimeSpan.FromSeconds(10)); };
        try
        {
            await SendVar(s, KbeMsg.Base_onRemoteMethodCall, b => { b.I32(1); b.U16(AvatarDef.Req.BuyTexturePkg); b.U32(31u); });
            var reply = ReadVar(s);
            Assert.True(saving.Wait(TimeSpan.FromSeconds(10)), "the buy was not saved");
            await Task.Delay(200);
            Assert.False(reply.IsCompleted, "the reply went out before the purchase was saved");
            release.Set();
            var (id, r) = await reply.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(KbeMsg.Client_onRemoteMethodCall, id);
            r.I32();
            Assert.Equal(AvatarDef.Res.BuyTexturePkgResult, r.U8());
            Assert.Equal(AvatarDef.SuccessCode, r.I32());
            Assert.Equal(31u, r.U32());
        }
        finally
        {
            Cnr.Services.Storage.AtomicFile.BeforeFlushForTests = null;
            release.Set();
        }
        Assert.Contains(31u, store.Get(accountId)!.TexturePkgs);
    }

    /// <summary>A message id we cannot frame closes the connection, and the closed connection leaves the live-session
    /// registry (it used to stay registered until the next login).</summary>
    [Fact]
    public async Task Unknown_id_after_login_closes_and_unregisters_the_session()
    {
        KbeListener.GuildInitDelayMs = 60_000;
        var store = new AccountStore(TestData.TempDir(), new SystemClock());
        await using var kbe = new KbeListener(store);
        int port = kbe.Start("127.0.0.1", 0);
        using var c = new TcpClient();
        var s = await EnterWorld(c, port, "Riovox");
        ulong accountId = store.ForWorld("Riovox").AccountId;
        Assert.True(kbe.IsLive(accountId));

        await s.WriteAsync(new byte[] { 0xff, 0xff, 0x01, 0x00, 0x00 });  // id 65535: no framing rule
        var buf = new byte[16];
        int n;
        try { n = await s.ReadAsync(buf).AsTask().WaitAsync(TimeSpan.FromSeconds(10)); }
        catch (IOException) { n = 0; }
        Assert.Equal(0, n);                                                // the server closed the connection
        Assert.False(kbe.IsLive(accountId));
    }

    [Fact]
    public async Task Heartbeat_tick_is_answered_with_a_bare_onAppActiveTickCB()
    {
        KbeListener.GuildInitDelayMs = 60_000; // keep the delayed guild-init push out of this test's frames
        await using var kbe = new KbeListener(new AccountStore(TestData.TempDir(), new SystemClock()));
        int port = kbe.Start("127.0.0.1", 0);
        using var c = new TcpClient();
        await c.ConnectAsync("127.0.0.1", port);
        var s = c.GetStream();

        // Loginapp-phase tick (id 10, no body) -> bare onAppActiveTickCB(47): exactly 2 bytes, no length/body.
        await SendBare(s, KbeMsg.Loginapp_onClientActiveTick);
        Assert.Equal(KbeMsg.Client_onAppActiveTickCB, await ReadBareId(s));

        // Get into the world, then a baseapp-phase tick (id 206) -> the same bare callback.
        await SendVar(s, KbeMsg.Baseapp_hello, b => { b.Str("1.1.10"); b.Str("0.1.0"); b.Blob(Array.Empty<byte>()); });
        await ReadVar(s);                                   // onHelloCB
        await SendVar(s, KbeMsg.Baseapp_loginBaseapp, b => { b.Str("Riovox"); b.Str(""); });
        for (int i = 0; i < 4; i++) await ReadVar(s);       // login-complete burst
        const int eid = 1;

        await SendBare(s, KbeMsg.Baseapp_onClientActiveTick);
        Assert.Equal(KbeMsg.Client_onAppActiveTickCB, await ReadBareId(s));

        // The bare reply must not desync the stream: a following variable message still frames correctly.
        await SendVar(s, KbeMsg.Base_onRemoteMethodCall, b =>
        {
            b.I32(eid); b.U16(AvatarDef.Req.BuySystemSkin); b.U32(555u);
        });
        var (skId, sk) = await ReadVar(s);
        Assert.Equal(KbeMsg.Client_onRemoteMethodCall, skId);
        sk.I32();
        Assert.Equal(AvatarDef.Res.BuySystemSkinResult, sk.U8());
        Assert.Equal(AvatarDef.SuccessCode, sk.I32());
        Assert.Equal(555u, sk.U32());
    }

    // ---- client-side wire helpers (mirror KBEngine Bundle/MessageReader) --------------------------
    internal static async Task SendBare(NetworkStream s, ushort id)
    {
        // A msglen-0 message is the 2-byte id alone (no length field), both directions.
        var bytes = new[] { (byte)(id & 0xff), (byte)(id >> 8) };
        await s.WriteAsync(bytes);
    }

    internal static async Task<ushort> ReadBareId(NetworkStream s)
    {
        var head = await ReadN(s, 2);
        return (ushort)(head[0] | head[1] << 8);
    }

    internal static async Task SendVar(NetworkStream s, ushort id, Action<KbeWriter> body)
    {
        var bw = new KbeWriter(); body(bw); var payload = bw.ToArray();
        var f = new KbeWriter(); f.U16(id); f.U16((ushort)payload.Length); f.Raw(payload);
        var bytes = f.ToArray();
        await s.WriteAsync(bytes);
    }

    internal static async Task<(ushort id, KbeReader body)> ReadVar(NetworkStream s)
    {
        var head = await ReadN(s, 4);              // id(2) + len(2) — all server replies here are variable
        ushort id = (ushort)(head[0] | head[1] << 8);
        int len = head[2] | head[3] << 8;
        var body = await ReadN(s, len);
        return (id, new KbeReader(body, 0, body.Length));
    }

    internal static async Task<byte[]> ReadN(NetworkStream s, int n)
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
