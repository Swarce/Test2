using System.Net.Sockets;
using Cnr.Core;
using Cnr.Services;
using Cnr.Services.Account;
using Cnr.Services.Frontend;
using Cnr.Services.Kbe;
using Cnr.Services.Profile;

namespace Cnr.Tests;

/// <summary>
/// Avatar track Waves 3.1, 4 and 5: the weapon-level echo and replay, the typed /api answers behind the profile,
/// record, leaderboard and avatar-icon screens, and the local match history. Every response is checked byte for byte
/// against vectors generated with the reference protobuf library from the client's own descriptors (field numbers
/// re-read there); names and numbers are synthetic. Expected client behaviour is from its disassembly; to be
/// confirmed on a device.
/// </summary>
public sealed class ProfileApiTests
{
    private const long Gen = 1_765_000_000;          // the fixed server-start time the rank answers carry
    private const ulong Aid = 10_000_001;            // the first account's avatar id
    private const string Info = "0881ade2041207506c61796572311864"; // AvatarInfo{id, name "Player1", level 100}

    private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

    private sealed class FixedClock(long unix) : IClock
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.FromUnixTimeSeconds(unix);
    }

    /// <summary>Records what an /api handler pushes to the KBE side.</summary>
    private sealed class FakeSessions(bool live) : IKbeSessions
    {
        public readonly List<(ulong, ushort, string)> Sent = [];
        public Task<bool> TrySend(ulong accountId, ushort msgId, byte[] payload)
        {
            if (!live) return Task.FromResult(false);
            Sent.Add((accountId, msgId, Hex(payload)));
            return Task.FromResult(true);
        }
    }

    private static (AccountStore store, LocalAccount acc, ProfileApiHandlers h, FakeSessions push, FixedClock clock) Setup(bool live = true)
    {
        var clock = new FixedClock(Gen);
        var store = new AccountStore(TestData.TempDir(), clock);
        var acc = store.ForWorld("tester");
        var push = new FakeSessions(live);
        return (store, acc, new ProfileApiHandlers(store, push, clock), push, clock);
    }

    private static ApiCall Call(string service, string method, byte[] req) => new(service, method, "", method + "Request", req);

    private static string Rest(KbeReader r) { var w = new KbeWriter(); while (r.Pos < r.End) w.U8(r.U8()); return Hex(w.ToArray()); }

    private static byte[] Msg(Action<ProtoWriter> build) { var w = new ProtoWriter(); build(w); return w.ToArray(); }

    /// <summary>The two synthetic matches every history test uses: a win in mode 2 and a loss in Survival (8).</summary>
    private static ResultCodec.MatchResult M1 => new(true, 5, 1)
    {
        Mode = 2, MapName = "m_alpha", HeadShots = 2, MaxKill = 3, Deaths = 2, Damage = 1234, Hurt = 456,
        CreateTime = 1_765_000_000, LastTime = 300, Rating = 1, IsAIBattle = true, IsMvp = true,
    };

    private static ResultCodec.MatchResult M2 => new(false, 2, 0)
    {
        Mode = 8, MapName = "m_beta", MaxKill = 1, Deaths = 2, Damage = 300, Hurt = 800,
        CreateTime = 1_765_000_600, LastTime = 240, Rating = 4,
    };

    private static void TwoMatches(AccountStore store, LocalAccount acc)
    {
        Assert.True(MatchHistory.Record(store, acc.AccountId, M1));
        Assert.True(MatchHistory.Record(store, acc.AccountId, M2));
    }

    // ---- Wave 3.1: reqBuySystemWeapon level -----------------------------------------------------------------

    [Fact]
    public void Buy_reply_args_carry_the_level_V15()
    {
        var w = KbeListener.BuySystemWeaponArgs(200, 5, 3);
        var frame = new KbeWriter();
        var payload = KbeMsg.RemoteMethodCall(1, AvatarDef.UseMethodAlias, AvatarDef.Res.BuySystemWeaponResult, w.ToArray());
        frame.U16(KbeMsg.Client_onRemoteMethodCall); frame.U16((ushort)payload.Length); frame.Raw(payload);
        Assert.Equal("fa0111000100000011c80000000500000003000000", Hex(frame.ToArray()));
    }

    [Fact]
    public void AvatarData_weapon_level_is_the_max_of_config_minimum_and_the_stored_level()
    {
        var a = new LocalAccount { AvatarId = Aid, SystemWeapons = [5] };
        a.WeaponLevels[5] = 3;
        var bytes = AvatarDataBuilder.Build(a, _ => (2, 1));
        Assert.StartsWith("0a080805120408021003", Hex(bytes));     // systemWeapons {5: {grade 2, level 3}}
        a.WeaponLevels[5] = 0;                                     // never upgraded: the config minimum
        Assert.StartsWith("0a080805120408021001", Hex(AvatarDataBuilder.Build(a, _ => (2, 1))));
        a.WeaponLevels.Clear();
        Assert.StartsWith("0a080805120408021007", Hex(AvatarDataBuilder.Build(a, _ => (2, 7)))); // min above stored
    }

    [Fact]
    public async Task Weapon_upgrade_level_is_echoed_persisted_and_replayed_at_login()
    {
        KbeListener.GuildInitDelayMs = 60_000;
        var dir = TestData.TempDir();
        await using var kbe = new KbeListener(new AccountStore(dir, new SystemClock()));
        int port = kbe.Start("127.0.0.1", 0);

        using (var c = new TcpClient())
        {
            await c.ConnectAsync("127.0.0.1", port);
            var s = c.GetStream();
            await KbeHandshakeTests.SendVar(s, KbeMsg.Baseapp_hello, b => { b.Str("1.1.10"); b.Str("0.1.0"); b.Blob([]); });
            await KbeHandshakeTests.ReadVar(s);
            await KbeHandshakeTests.SendVar(s, KbeMsg.Baseapp_loginBaseapp, b => { b.Str("tester"); b.Str(""); });
            for (int i = 0; i < 4; i++) await KbeHandshakeTests.ReadVar(s);

            async Task<string> Buy(uint id, int lv)
            {
                await KbeHandshakeTests.SendVar(s, KbeMsg.Base_onRemoteMethodCall, b =>
                {
                    b.I32(1); b.U16(AvatarDef.Req.BuySystemWeapon); b.U32(id); b.I32(lv); b.U8(0); b.U8(0);
                });
                var (fid, f) = await KbeHandshakeTests.ReadVar(s);
                var w = new KbeWriter(); w.U16(fid); w.U16((ushort)(f.End - f.Pos));
                while (f.Pos < f.End) w.U8(f.U8());
                return Hex(w.ToArray());
            }
            Assert.Equal("fa0111000100000011c80000000500000001000000", await Buy(5, 1));  // fresh buy, lv 1
            Assert.Equal("fa0111000100000011c80000000500000003000000", await Buy(5, 3));  // upgrade to 3 (V15)
            Assert.Equal("fa0111000100000011c80000000500000003000000", await Buy(5, 2));  // never lowered
        }

        var saved = new AccountStore(dir, new SystemClock()).ForWorld("tester");
        Assert.Equal(3u, saved.WeaponLevels[5]);
        Assert.Equal([5u], saved.SystemWeapons);

        // Relogin: the delayed inventory replay carries the stored level.
        KbeListener.GuildInitDelayMs = 50;
        using var c2 = new TcpClient();
        await c2.ConnectAsync("127.0.0.1", port);
        var s2 = c2.GetStream();
        await KbeHandshakeTests.SendVar(s2, KbeMsg.Baseapp_hello, b => { b.Str("1.1.10"); b.Str("0.1.0"); b.Blob([]); });
        await KbeHandshakeTests.ReadVar(s2);
        await KbeHandshakeTests.SendVar(s2, KbeMsg.Baseapp_loginBaseapp, b => { b.Str("tester"); b.Str(""); });
        for (int i = 0; i < 5; i++) await KbeHandshakeTests.ReadVar(s2);   // login burst + guild-init release
        var (rid, r) = await KbeHandshakeTests.ReadVar(s2);
        Assert.Equal(KbeMsg.Client_onRemoteMethodCall, rid);
        Assert.Equal("0100000011c80000000500000003000000", Rest(r));
        KbeListener.GuildInitDelayMs = 60_000;
    }

    [Fact]
    public async Task Fresh_buy_is_replayed_at_login_with_its_stored_level_1()
    {
        KbeListener.GuildInitDelayMs = 60_000;
        var dir = TestData.TempDir();
        await using var kbe = new KbeListener(new AccountStore(dir, new SystemClock()));
        int port = kbe.Start("127.0.0.1", 0);

        using (var c = new TcpClient())
        {
            await c.ConnectAsync("127.0.0.1", port);
            var s = c.GetStream();
            await KbeHandshakeTests.SendVar(s, KbeMsg.Baseapp_hello, b => { b.Str("1.1.10"); b.Str("0.1.0"); b.Blob([]); });
            await KbeHandshakeTests.ReadVar(s);
            await KbeHandshakeTests.SendVar(s, KbeMsg.Baseapp_loginBaseapp, b => { b.Str("tester"); b.Str(""); });
            for (int i = 0; i < 4; i++) await KbeHandshakeTests.ReadVar(s);
            // Fresh buy of weapon 5: the client sends lv 1, echoed in-session and stored.
            await KbeHandshakeTests.SendVar(s, KbeMsg.Base_onRemoteMethodCall, b =>
            {
                b.I32(1); b.U16(AvatarDef.Req.BuySystemWeapon); b.U32(5); b.I32(1); b.U8(0); b.U8(0);
            });
            var (_, f) = await KbeHandshakeTests.ReadVar(s);
            Assert.Equal("0100000011c80000000500000001000000", Rest(f));
        }
        Assert.Equal(1u, new AccountStore(dir, new SystemClock()).ForWorld("tester").WeaponLevels[5]);

        // Relogin: the replay carries the stored 1. The client fires Max(minLv, lv) to its auto-equip gate, so 0 would
        // match minLv just the same (auto-equip at every login, the embEQ4 device log), while 1 also avoids the match
        // when the client's GetSystemWeaponMinLv reads 0 for the id. The patched game NOPs the auto-equip call.
        KbeListener.GuildInitDelayMs = 50;
        using var c2 = new TcpClient();
        await c2.ConnectAsync("127.0.0.1", port);
        var s2 = c2.GetStream();
        await KbeHandshakeTests.SendVar(s2, KbeMsg.Baseapp_hello, b => { b.Str("1.1.10"); b.Str("0.1.0"); b.Blob([]); });
        await KbeHandshakeTests.ReadVar(s2);
        await KbeHandshakeTests.SendVar(s2, KbeMsg.Baseapp_loginBaseapp, b => { b.Str("tester"); b.Str(""); });
        for (int i = 0; i < 5; i++) await KbeHandshakeTests.ReadVar(s2);   // login burst + guild-init release
        var (rid, r) = await KbeHandshakeTests.ReadVar(s2);
        Assert.Equal(KbeMsg.Client_onRemoteMethodCall, rid);
        Assert.Equal("0100000011c80000000500000001000000", Rest(r));
        KbeListener.GuildInitDelayMs = 60_000;
    }

    // ---- Wave 4: ugc ----------------------------------------------------------------------------------------

    [Fact]
    public void Set_user_icon_succeeds_persists_and_pushes_property_10()
    {
        var (store, acc, h, push, _) = Setup();
        var res = h.SetUserIcon(Call("ugc", "SetUserIcon", Msg(w => w.VarintField(1, 7))));
        Assert.Equal(ApiErrorCode.Success, res.Code);
        Assert.Equal("riovox.protocol.ugc.client.SetUserIconResponse", res.ResponseType);
        Assert.Equal("08011001", Hex(res.Response));                       // {isSuccess=true, errorCode=Success}
        Assert.Equal(7, store.Get(acc.AccountId)!.IconId);
        var (id, msg, payload) = Assert.Single(push.Sent);
        Assert.Equal(acc.AccountId, id);
        Assert.Equal(KbeMsg.Client_onUpdatePropertys, msg);
        Assert.Equal("010000000a07000000", payload);                       // eid 1, alias 10, int32 7

        // The login 511 now carries the icon too.
        var login = AvatarProfileCodec.LoginProps(store.Get(acc.AccountId)!);
        Assert.Equal("07000000", Hex(login.Single(p => p.Item1 == AvatarDef.Prop_iconId).Item2));
    }

    [Fact]
    public void Set_user_icon_without_a_live_connection_still_succeeds_for_the_next_login()
    {
        var (store, acc, h, push, _) = Setup(live: false);
        var res = h.SetUserIcon(Call("ugc", "SetUserIcon", Msg(w => w.VarintField(1, 12))));
        Assert.Equal("08011001", Hex(res.Response));
        Assert.Empty(push.Sent);
        Assert.Equal(12, store.Get(acc.AccountId)!.IconId);
    }

    [Fact]
    public void Set_user_icon_malformed_body_answers_success_and_stores_nothing()
    {
        var (store, acc, h, push, _) = Setup();
        var res = h.SetUserIcon(Call("ugc", "SetUserIcon", [0x0a, 0x7f]));
        Assert.Equal("08011001", Hex(res.Response));
        Assert.Empty(push.Sent);
        Assert.Equal(0, store.Get(acc.AccountId)!.IconId);
    }

    [Fact]
    public void Set_guild_icon_succeeds()
    {
        var (_, _, h, push, _) = Setup();
        var res = h.SetGuildIcon(Call("ugc", "SetGuildIcon", Msg(w => { w.VarintField(1, 9); w.VarintField(2, 3); })));
        Assert.Equal("riovox.protocol.ugc.client.SetGuildIconResponse", res.ResponseType);
        Assert.Equal("08011001", Hex(res.Response));
        Assert.Empty(push.Sent);
    }

    [Fact]
    public async Task Set_user_icon_pushes_on_the_live_kbe_connection_end_to_end()
    {
        KbeListener.GuildInitDelayMs = 60_000;
        Log.Console = false;
        var dir = TestData.TempDir();
        await using var g = new GameServer(new ServerSettings { DataDir = dir, KbePort = 0, HttpPort = 0, HttpFallbackPorts = [] });
        g.Start();
        using var c = new TcpClient();
        await c.ConnectAsync("127.0.0.1", g.KbePort);
        var s = c.GetStream();
        await KbeHandshakeTests.SendVar(s, KbeMsg.Baseapp_hello, b => { b.Str("1.1.10"); b.Str("0.1.0"); b.Blob([]); });
        await KbeHandshakeTests.ReadVar(s);
        await KbeHandshakeTests.SendVar(s, KbeMsg.Baseapp_loginBaseapp, b => { b.Str("tester"); b.Str(""); });
        for (int i = 0; i < 4; i++) await KbeHandshakeTests.ReadVar(s);

        var res = await Task.Run(() => g.Api.Dispatch(Call("ugc", "SetUserIcon", Msg(w => w.VarintField(1, 7)))));
        Assert.Equal("08011001", Hex(res.Response));
        var (id, f) = await KbeHandshakeTests.ReadVar(s);                 // the push arrives on the game connection
        var w = new KbeWriter(); w.U16(id); w.U16((ushort)(f.End - f.Pos));
        while (f.Pos < f.End) w.U8(f.U8());
        Assert.Equal("ff010900010000000a07000000", Hex(w.ToArray()));     // 511 {10: 7}
    }

    // ---- Wave 4/5: rank -------------------------------------------------------------------------------------

    private static byte[] RankReq(string board, Action<ProtoWriter>? more = null) => Msg(w =>
    {
        w.LenField(1, Msg(b => b.OptString(1, board)));
        more?.Invoke(w);
    });

    [Fact]
    public void Rank_answers_always_carry_basic_success()
    {
        var (_, _, h, _, _) = Setup();
        const string basic = "0a0610c086cfc906";                       // basic{generatedTime=Gen}
        Assert.Equal(basic + "1001", Hex(h.GetRankList(Call("rank", "GetRankList", RankReq("AbyssRank"))).Response));
        Assert.Equal(basic, Hex(h.GetAvailableRank(Call("rank", "GetAvailableRank", RankReq("AvatarLevel"))).Response));
        Assert.Equal(basic, Hex(h.GetRankRewards(Call("rank", "GetRankRewards", RankReq("AvatarLevel"))).Response));
        Assert.Equal(basic, Hex(h.GetSpecificContents(Call("rank", "GetSpecificContents", RankReq("BattlePassSeason"))).Response));
        Assert.Equal(basic, Hex(h.GetRankByIds(Call("rank", "GetRankByIds", RankReq("NoSuchBoard", w => w.VarintField(2, Aid)))).Response));
        // Even an unreadable request gets the basic block.
        Assert.Equal(basic + "1001", Hex(h.GetRankList(Call("rank", "GetRankList", [0x0a, 0x7f])).Response));
        Assert.Equal("riovox.protocol.rank.client.GetRankListResponse", h.GetRankList(Call("rank", "GetRankList", [])).ResponseType);
    }

    [Fact]
    public void Level_board_has_the_player_as_rank_1_on_page_0_only()
    {
        var (_, _, h, _, _) = Setup();
        Assert.Equal("0a0610c086cfc90610011a6108011081ade2041a580a3b747970652e676f6f676c65617069732e636f6d2f72696f766f782e70726f746f636f6c2e72616e6b2e636c69656e742e4176617461724c6576656c12190881ade2042a120a10" + Info,
            Hex(h.GetRankList(Call("rank", "GetRankList", RankReq("AvatarLevel", w => { w.VarintField(2, 0); w.VarintField(3, 20); }))).Response));
        Assert.Equal("0a0610c086cfc9061001",
            Hex(h.GetRankList(Call("rank", "GetRankList", RankReq("AvatarLevel", w => { w.VarintField(2, 20); w.VarintField(3, 20); }))).Response));
        Assert.Equal("0a0610c086cfc90612070881ade2041001",                // ranks {Aid: 1}
            Hex(h.GetRankByIds(Call("rank", "GetRankByIds", RankReq("AvatarLevel", w => w.LenField(2, [0x81, 0xad, 0xe2, 0x04])))).Response));
        Assert.Equal("0a0610c086cfc906",                                  // someone else: no rank
            Hex(h.GetRankByIds(Call("rank", "GetRankByIds", RankReq("AvatarLevel", w => w.VarintField(2, 42)))).Response));
    }

    [Fact]
    public void Board_names_map_to_their_content_type_not_to_themselves()
    {
        Assert.Equal("AvatarBattleSeasonLevel", ProfileApiCodec.BoardContentType("AvatarBattleSoloSeasonLevel"));
        Assert.Equal("AvatarBattleSeasonLevel", ProfileApiCodec.BoardContentType("AvatarBattleSeasonLevel_3"));
        Assert.Equal("AvatarBattleSeasonLevel", ProfileApiCodec.BoardContentType("AvatarBattleSeasonLevel"));
        Assert.Equal("AvatarLevel", ProfileApiCodec.BoardContentType("AvatarLevel"));
        Assert.Equal("BattleMonthlyKills", ProfileApiCodec.BoardContentType("BattleMonthlyKills"));
        Assert.Null(ProfileApiCodec.BoardContentType("Unknown"));
    }

    [Fact]
    public void Battle_boards_carry_the_history_aggregate_as_AvatarBattleSeasonLevel()
    {
        var (store, acc, h, _, _) = Setup();
        // No history: no row on the battle boards.
        Assert.Equal("0a0610c086cfc906", Hex(h.GetSpecificContents(Call("rank", "GetSpecificContents",
            RankReq("AvatarBattleSoloSeasonLevel", w => w.VarintField(2, Aid)))).Response));
        TwoMatches(store, acc);
        const string row = "0a0610c086cfc90612880108011081ade2041a7f0a47747970652e676f6f676c65617069732e636f6d2f72696f766f782e70726f746f636f6c2e72616e6b2e636c69656e742e417661746172426174746c65536561736f6e4c6576656c12340881ade2041219250000003f2d0000e03f30013801480750045801609c0468011a120a10" + Info;
        Assert.Equal(row, Hex(h.GetSpecificContents(Call("rank", "GetSpecificContents",
            RankReq("AvatarBattleSoloSeasonLevel", w => w.VarintField(2, Aid)))).Response));
        Assert.Equal(row, Hex(h.GetSpecificContents(Call("rank", "GetSpecificContents",
            RankReq("AvatarBattleSeasonLevel_2", w => w.VarintField(2, Aid)))).Response));
    }

    [Fact]
    public void Survival_board_row_from_survival_matches()
    {
        var (store, acc, h, _, _) = Setup();
        TwoMatches(store, acc);
        Assert.Equal("0a0610c086cfc90610011a7708011081ade2041a6e0a48747970652e676f6f676c65617069732e636f6d2f72696f766f782e70726f746f636f6c2e72616e6b2e636c69656e742e417661746172537572766976616c536561736f6e496e666f12220881ade20412071801200228f0011a120a10" + Info,
            Hex(h.GetRankList(Call("rank", "GetRankList", RankReq("AvatarSurvivalSeasonInfo"))).Response));
    }

    [Fact]
    public void Monthly_contents_golden_and_month_filter()
    {
        var a = new LocalAccount { AvatarId = Aid };
        Assert.Equal("0881ade204100718988bcfc90622120a10" + Info, Hex(ProfileApiCodec.MonthlyContent(a, 7, 1_765_000_600)));
        Assert.Equal("0881ade204100118988bcfc90622120a10" + Info, Hex(ProfileApiCodec.MonthlyContent(a, 1, 1_765_000_600)));

        var (store, acc, h, _, clock) = Setup();
        TwoMatches(store, acc);                                         // recorded "now" (Dec 2025)
        var kills = Hex(h.GetRankList(Call("rank", "GetRankList", RankReq("BattleMonthlyKills"))).Response);
        Assert.Contains("72616e6b2e636c69656e742e426174746c654d6f6e74686c794b696c6c73", kills); // type BattleMonthlyKills
        Assert.Contains("0881ade2041007", kills);                       // id, kills 7
        clock.Now = clock.Now.AddDays(40);                              // next month: the board is empty for us
        Assert.Equal("0a0610c086cfc9061001", Hex(h.GetRankList(Call("rank", "GetRankList", RankReq("BattleMonthlyWins"))).Response));
    }

    [Fact]
    public void Solo_rank_is_0()
    {
        var (_, _, h, _, _) = Setup();
        var res = h.GetBattleSeasonSoloRank(Call("rank", "GetBattleSeasonSoloRank", Msg(w => w.VarintField(1, Aid))));
        Assert.Equal("riovox.protocol.rank.client.GetBattleSeasonSoloRankResponse", res.ResponseType);
        Assert.Empty(res.Response);
    }

    // ---- Wave 4: social -------------------------------------------------------------------------------------

    private static string LenHex(int field, string hex)
    {
        var w = new ProtoWriter();
        w.LenField(field, Convert.FromHexString(hex));
        return Hex(w.ToArray());
    }

    [Fact]
    public void Avatars_all_data_builds_the_own_entry_with_the_login_context()
    {
        var clock = new FixedClock(Gen);
        var store = new AccountStore(TestData.TempDir(), clock);
        var acc = store.ForWorld("tester");
        // A runtime config with a spray table: the ownership seed must reach the profile entry as it reaches the login.
        var cfg = new Cnr.Services.Online.Config.GameConfig(null);
        cfg.Preload<IReadOnlyList<Cnr.Services.Online.Config.IdRow>>("AllSprayProps",
            new List<Cnr.Services.Online.Config.IdRow> { new(1, true), new(2, false), new(3, false) });
        var online = Cnr.Services.Online.Common.OnlineServices.Create(cfg);
        var h = new ProfileApiHandlers(store, null, clock, online);
        var res = h.GetAvatarsAllData(Call("social", "GetAvatarsAllData", Msg(w => w.LenField(1, [0x81, 0xad, 0xe2, 0x04]))));
        var a = store.Get(acc.AccountId)!;
        var login = AvatarDataBuilder.Build(a, online.LoginContext((ulong)Gen));
        Assert.Equal(Hex(ProfileApiCodec.AvatarsAllDataResponse(a, login)), Hex(res.Response));
        Assert.NotEqual(Hex(ProfileApiCodec.AvatarsAllDataResponse(a, AvatarDataBuilder.Build(a))), Hex(res.Response));
    }

    [Fact]
    public void Avatars_all_data_answers_the_player_only_with_info_and_data()
    {
        var (_, _, h, _, _) = Setup();
        var res = h.GetAvatarsAllData(Call("social", "GetAvatarsAllData", Msg(w => w.LenField(1, [0x81, 0xad, 0xe2, 0x04]))));
        Assert.Equal("riovox.protocol.social.client.GetAvatarsAllDataResponse", res.ResponseType);
        // AvatarsAllData entry {1 avatarId, 2 {1 info, 2 data}}; lengths computed (the data grows with the always-on fields).
        string data = TestData.MigratedHead + "320f080812001a00" + TestData.ArmorPlans + TestData.UgcSeed;
        string entry = "0881ade204" + LenHex(2, "0a10" + Info + LenHex(2, data));
        Assert.Equal(LenHex(1, entry), Hex(res.Response));
        // A bot / other id: no entry (the profile window then does not open — safe).
        Assert.Empty(h.GetAvatarsAllData(Call("social", "GetAvatarsAllData", Msg(w => w.VarintField(1, 42)))).Response);
    }

    [Fact]
    public void Avatar_info_carries_the_profile_fields()
    {
        var a = new LocalAccount { AvatarId = Aid, Nickname = "Zoë", IconId = 7, Introduction = "hi", IconFrameId = 1001, ChatBubbleId = 3 };
        Assert.Equal("0881ade20412045a6fc3ab186420073202686950e9076003", Hex(ProfileApiCodec.AvatarInfo(a)));
    }

    [Fact]
    public void Avatars_share_data_answers_the_player_idle()
    {
        var (_, _, h, _, _) = Setup();
        Assert.Equal("0a160a10" + Info + "12020801",
            Hex(h.GetAvatarsShareData(Call("social", "GetAvatarsShareData", Msg(w => { w.VarintField(1, Aid); w.VarintField(2, 1); }))).Response));
        Assert.Empty(h.GetAvatarsShareData(Call("social", "GetAvatarsShareData", Msg(w => w.VarintField(1, 5)))).Response);
    }

    // ---- Wave 5: match history ------------------------------------------------------------------------------

    /// <summary>CompetitionResultRequest{result=1 CompetitionResult{...}} built field by field (all.fds numbers).</summary>
    private static byte[] ResultRequest(ResultCodec.MatchResult m) => Msg(w => w.LenField(1, Msg(r =>
    {
        r.OptVarint(1, m.Mode); r.OptString(3, m.MapName); r.OptBool(4, m.IsWin); r.OptVarint(5, m.Kills);
        r.OptVarint(6, m.HeadShots); r.OptVarint(7, m.Assists); r.OptVarint(8, m.MaxKill); r.OptVarint(9, 4);
        r.OptVarint(10, m.Deaths); r.OptVarint(11, m.Damage); r.OptVarint(12, m.Hurt);
        r.LenField(13, Msg(e => { e.VarintField(1, 3); e.VarintField(2, 1); }));   // weaponKillNum {Sniper: 1}
        r.OptVarint(16, m.CreateTime); r.OptVarint(17, m.LastTime); r.OptVarint(18, m.Rating);
        r.OptBool(23, m.IsAIBattle); r.OptBool(24, m.IsMvp);
    })));

    [Fact]
    public void Result_request_keeps_the_history_fields()
    {
        var parsed = ResultCodec.ParseRequest(ResultRequest(M1));
        Assert.Equal(M1, parsed!.Value with { WeaponKills = null });
        Assert.Equal(1u, parsed.Value.KillsWith(3));                          // weaponKillNum is kept (battle-pass tasks)
        Assert.Equal(M2, ResultCodec.ParseRequest(ResultRequest(M2))!.Value with { WeaponKills = null });
        // Hostile values are clamped; a long map name is cut on a code point.
        var big = ResultCodec.ParseRequest(Msg(w => w.LenField(1, Msg(r =>
        {
            r.VarintField(5, ulong.MaxValue); r.VarintField(11, ulong.MaxValue); r.OptString(3, new string('é', 100));
        }))))!.Value;
        Assert.Equal(10_000u, big.Kills);
        Assert.Equal(10_000_000u, big.Damage);
        Assert.Equal(64, System.Text.Encoding.UTF8.GetByteCount(big.MapName));
    }

    [Fact]
    public void History_dedupes_resends_and_is_bounded()
    {
        var (store, acc, _, _, clock) = Setup();
        Assert.True(MatchHistory.Record(store, acc.AccountId, M1));
        for (int i = 0; i < 11; i++) Assert.False(MatchHistory.Record(store, acc.AccountId, M1));  // the 5 s resends
        Assert.True(MatchHistory.Record(store, acc.AccountId, M1 with { CreateTime = M1.CreateTime + 1 }));
        Assert.True(MatchHistory.Record(store, acc.AccountId, M1 with { Kills = 6 }));
        Assert.Equal(3, store.Get(acc.AccountId)!.MatchHistory.Count);

        // Without a createTime only an immediate repeat of the newest record is a resend.
        var noTime = M2 with { CreateTime = 0 };
        Assert.True(MatchHistory.Record(store, acc.AccountId, noTime));
        Assert.False(MatchHistory.Record(store, acc.AccountId, noTime));
        clock.Now = clock.Now.AddMinutes(5);
        Assert.True(MatchHistory.Record(store, acc.AccountId, noTime));   // a later, identical-looking match

        for (uint i = 0; i < 250; i++) MatchHistory.Record(store, acc.AccountId, M1 with { CreateTime = 2_000_000_000 + i });
        var h = store.Get(acc.AccountId)!.MatchHistory;
        Assert.Equal(MatchHistory.Max, h.Count);
        Assert.Equal(2_000_000_000u + 249, h[^1].CreateTime);             // newest kept, oldest dropped
        Assert.True(h.Zip(h.Skip(1)).All(p => p.First.Id < p.Second.Id)); // ids stay monotonic
    }

    [Fact]
    public void Totals_win_rate_is_a_fraction_and_kd_guards_zero_deaths()
    {
        var (store, acc, _, _, _) = Setup();
        TwoMatches(store, acc);
        var t = MatchTotals.Of(store.Get(acc.AccountId)!.MatchHistory);
        Assert.Equal((2u, 1u, 1u, 7u, 4u, 1u, 540u, 1u), (t.Total, t.Wins, t.Losses, t.Kills, t.Deaths, t.Assists, t.Time, t.Mvp));
        Assert.Equal(0.5f, t.WinRate);
        Assert.Equal(1.75f, t.Kd);
        var flawless = MatchTotals.Of([new MatchRecord { IsWin = true, Kills = 3 }]);
        Assert.Equal(1f, flawless.WinRate);
        Assert.Equal(3f, flawless.Kd);
        Assert.Equal(0f, MatchTotals.Of([]).WinRate);
    }

    [Fact]
    public void AvatarData_achievements_field_5_per_mode()
    {
        var (store, acc, _, _, _) = Setup();
        Assert.Equal(TestData.MigratedHead + "320f080812001a009001019a01009a0100" + TestData.UgcSeed, Hex(AvatarDataBuilder.Build(store.Get(acc.AccountId)!, _ => (1, 1)))); // no field 5 yet
        TwoMatches(store, acc);
        var w = new ProtoWriter();
        AvatarProfileCodec.WriteAchievements(w, MatchHistory.ByMode(store.Get(acc.AccountId)!.MatchHistory));
        // {2: {total 1, win 1, killed 5, death 2, time 300, mvp 1}, 8: {total 1, killed 2, death 2, time 240}}
        Assert.Equal("2a220a110802120d080110011805280230ac0238010a0d0808120908011802280230f001", Hex(w.ToArray()));
        // In the login blob it sits between records (4) and equippeds (6).
        var data = Hex(AvatarDataBuilder.Build(store.Get(acc.AccountId)!, _ => (1, 1)));
        Assert.Equal(TestData.MigratedHead + "2a220a110802120d080110011805280230ac0238010a0d0808120908011802280230f001320f080812001a009001019a01009a0100" + TestData.UgcSeed, data);
    }

    [Fact]
    public void Battle_level_answers_from_history_keyed_by_the_requested_own_id()
    {
        var (store, acc, h, _, _) = Setup();
        byte[] req = Msg(w => { w.LenField(1, [0x81, 0xad, 0xe2, 0x04]); w.VarintField(2, 3); });
        Assert.Equal("1003", Hex(h.GetAvatarsBattleLevel(Call("battle-statistic", "GetAvatarsBattleLevel", req)).Response)); // no history yet
        TwoMatches(store, acc);
        const string bl = "0a200881ade2041219250000003f2d0000e03f30013801480750045801609c0468011003";
        var res = h.GetAvatarsBattleLevel(Call("battle-statistic", "GetAvatarsBattleLevel", req));
        Assert.Equal("riovox.protocol.battle_statistic.client.GetAvatarsBattleLevelResponse", res.ResponseType);
        Assert.Equal(bl, Hex(res.Response));
        var solo = h.GetAvatarsBattleSoloLevel(Call("battle-statistic", "GetAvatarsBattleSoloLevel", req));
        Assert.Equal("riovox.protocol.battle_statistic.client.GetAvatarsBattleSoloLevelResponse", solo.ResponseType);
        Assert.Equal(bl, Hex(solo.Response));
        // A bot id gets no entry.
        Assert.Equal("1003", Hex(h.GetAvatarsBattleLevel(Call("battle-statistic", "GetAvatarsBattleLevel",
            Msg(w => { w.VarintField(1, 77); w.VarintField(2, 3); }))).Response));
    }

    [Fact]
    public void Last_competition_list_newest_first_filtered_by_mode()
    {
        var (store, acc, h, _, _) = Setup();
        TwoMatches(store, acc);
        const string r2 = "0a1f080812066d5f626574612002300240ac0248a006500160f00168988bcfc906";
        const string r1 = "0a26080212076d5f616c7068611801200528013002380240d20948c803500360ac0268c086cfc906";
        Assert.Equal(r2 + r1, Hex(h.GetAvatarLastCompetitionList(Call("battle-statistic", "GetAvatarLastCompetitionList",
            Msg(w => { w.VarintField(1, Aid); w.VarintField(3, 50); }))).Response));    // mode 0 = all
        Assert.Equal(r1, Hex(h.GetAvatarLastCompetitionList(Call("battle-statistic", "GetAvatarLastCompetitionList",
            Msg(w => { w.VarintField(1, Aid); w.VarintField(2, 2); w.VarintField(3, 50); }))).Response));
        Assert.Equal(r2, Hex(h.GetAvatarLastCompetitionList(Call("battle-statistic", "GetAvatarLastCompetitionList",
            Msg(w => { w.VarintField(1, Aid); w.VarintField(3, 1); }))).Response));     // count 1
        Assert.Empty(h.GetAvatarLastCompetitionList(Call("battle-statistic", "GetAvatarLastCompetitionList",
            Msg(w => { w.VarintField(1, 9); w.VarintField(3, 50); }))).Response);
    }

    [Fact]
    public void Last_battle_result_list_pages_by_local_battle_id()
    {
        var (store, acc, h, _, _) = Setup();
        TwoMatches(store, acc);
        // cursor 2 (the client starts at 0xFFFF... and pages down): only battle 1 remains.
        var res = h.GetAvatarLastBattleResultList(Call("battle-statistic", "GetAvatarLastBattleResultList",
            Msg(w => { w.VarintField(1, Aid); w.VarintField(2, 3); w.VarintField(3, 2); w.VarintField(4, 10); })));
        // scores (field 4, R-6) {0:1, 1:0} for this win, between lastTime (2) and seasonIndex (6).
        Assert.Equal("0a520a320881ade204122b0a1308051002180120d20928c8033002400350ac02120208011a10" + Info + "10ac02" +
                     "22040800100122040801100030033881ade204400148c086cfc906",
            Hex(res.Response));
        var all = h.GetAvatarLastBattleResultList(Call("battle-statistic", "GetAvatarLastBattleResultList",
            Msg(w => { w.VarintField(1, Aid); w.VarintField(2, 3); w.VarintField(3, ulong.MaxValue); w.VarintField(4, 10); })));
        var reader = new ProtoReader(all.Response);
        int n = 0; while (reader.ReadTag(out _, out int wt)) { reader.Skip(wt); n++; }
        Assert.Equal(2, n);
    }

    [Fact]
    public void Survival_info_from_survival_matches_only()
    {
        var (store, acc, h, _, _) = Setup();
        byte[] req = Msg(w => { w.VarintField(1, 3); w.VarintField(2, Aid); });
        Assert.Equal("0a00", Hex(h.GetSurvivalInfo(Call("battle-statistic", "GetSurvivalInfo", req)).Response));
        TwoMatches(store, acc);
        Assert.Equal("0a071801200228f001", Hex(h.GetSurvivalInfo(Call("battle-statistic", "GetSurvivalInfo", req)).Response));
        Assert.Empty(h.GetSurvivalInfo(Call("battle-statistic", "GetSurvivalInfo", Msg(w => w.VarintField(2, 4)))).Response);
    }

    [Fact]
    public void History_and_weapon_levels_survive_a_save_and_old_saves_load_empty()
    {
        var dir = TestData.TempDir();
        var store = new AccountStore(dir, new FixedClock(Gen));
        var acc = store.ForWorld("tester");
        TwoMatches(store, acc);
        store.Mutate(acc.AccountId, a => a.WeaponLevels[5] = 3);
        var again = new AccountStore(dir, new FixedClock(Gen)).Get(acc.AccountId)!;
        Assert.Equal(2, again.MatchHistory.Count);
        Assert.Equal("m_beta", again.MatchHistory[1].MapName);
        Assert.Equal(3u, again.NextMatchId);
        Assert.Equal(3u, again.WeaponLevels[5]);
        Assert.DoesNotContain("ShownTime", File.ReadAllText(Path.Combine(dir, "accounts.json")));

        // Snapshots are deep: changing one does not touch the store.
        again.MatchHistory[0].Kills = 99; again.WeaponLevels[5] = 9;
        Assert.Equal(5u, store.Get(acc.AccountId)!.MatchHistory[0].Kills);
        Assert.Equal(3u, store.Get(acc.AccountId)!.WeaponLevels[5]);

        var old = TestData.TempDir();
        File.WriteAllText(Path.Combine(old, "accounts.json"),
            """{"Version":1,"NextId":10000002,"Accounts":[{"AccountId":10000001,"AvatarId":10000001,"AccountName":"tester"}]}""");
        var legacy = new AccountStore(old, new FixedClock(Gen)).Get(10_000_001)!;
        Assert.Empty(legacy.MatchHistory);
        Assert.Empty(legacy.WeaponLevels);
        Assert.Equal(1u, legacy.NextMatchId);
    }

    [Fact]
    public async Task Competition_result_is_recorded_once_across_resends_end_to_end()
    {
        KbeListener.GuildInitDelayMs = 60_000;
        var dir = TestData.TempDir();
        await using var kbe = new KbeListener(new AccountStore(dir, new SystemClock()));
        int port = kbe.Start("127.0.0.1", 0);
        using var c = new TcpClient();
        await c.ConnectAsync("127.0.0.1", port);
        var s = c.GetStream();
        await KbeHandshakeTests.SendVar(s, KbeMsg.Baseapp_hello, b => { b.Str("1.1.10"); b.Str("0.1.0"); b.Blob([]); });
        await KbeHandshakeTests.ReadVar(s);
        await KbeHandshakeTests.SendVar(s, KbeMsg.Baseapp_loginBaseapp, b => { b.Str("tester"); b.Str(""); });
        for (int i = 0; i < 4; i++) await KbeHandshakeTests.ReadVar(s);

        var any = Msg(a =>
        {
            a.LenField(1, System.Text.Encoding.UTF8.GetBytes("type.googleapis.com/riovox.protocol.kbe.client.CompetitionResultRequest"));
            a.LenField(2, ResultRequest(M1));
        });
        async Task<byte> NextAlias()
        {
            var (id, f) = await KbeHandshakeTests.ReadVar(s);
            Assert.Equal(KbeMsg.Client_onRemoteMethodCall, id);
            Assert.Equal(1, f.I32());
            return f.U8();
        }
        for (ulong call = 1; call <= 3; call++)                           // the first send and two resends
        {
            var req = Msg(w => { w.VarintField(1, call); w.LenField(2, "CompetitionResultRequest"u8.ToArray()); w.LenField(3, any); });
            await KbeHandshakeTests.SendVar(s, KbeMsg.Base_onRemoteMethodCall, b => { b.I32(1); b.U16(AvatarDef.Req.ReqCommonRequest); b.Blob(req); });
            Assert.Equal(AvatarDef.Method_onCommonResponse, await NextAlias());        // each one is answered first
            if (call == 1)
            {
                // Only the newly recorded match: the mode's totals (alias 42, R-2), the online match hooks (alias 79: game
                // battle counter / level speed-up), then the BattleSeason removal (alias 79, R-6).
                Assert.Equal(AvatarDef.Method_onModeAchievementUpdate, await NextAlias());
                Assert.Equal(AvatarDef.Method_onServerNotifyList, await NextAlias());
                Assert.Equal(AvatarDef.Method_onServerNotifyList, await NextAlias());
            }
        }
        // The resends pushed nothing: the next frame is the answer to this unrelated request.
        var rel = Msg(w => { w.VarintField(1, 9); w.LenField(2, "TryAddWeaponRelationRequest"u8.ToArray()); });
        await KbeHandshakeTests.SendVar(s, KbeMsg.Base_onRemoteMethodCall, b => { b.I32(1); b.U16(AvatarDef.Req.ReqCommonRequest); b.Blob(rel); });
        var (_, relFrame) = await KbeHandshakeTests.ReadVar(s);
        Assert.Equal(1, relFrame.I32());
        Assert.Equal(AvatarDef.Method_onCommonResponse, relFrame.U8());
        Assert.Contains("TryAddWeaponRelationResponse", System.Text.Encoding.UTF8.GetString(relFrame.Blob()));
        var h = new AccountStore(dir, new SystemClock()).ForWorld("tester").MatchHistory;
        var m = Assert.Single(h);
        Assert.Equal((2u, "m_alpha", 5u, 2u, true), (m.Mode, m.MapName, m.Kills, m.Deaths, m.IsMvp));
    }

    [Fact]
    public async Task Game_server_registers_the_profile_handlers()
    {
        Log.Console = false;
        await using var g = new GameServer(new ServerSettings { DataDir = TestData.TempDir() });
        foreach (var e in new[] { "ugc/SetUserIcon", "ugc/SetGuildIcon", "rank/GetRankList", "rank/GetSpecificContents",
                     "rank/GetRankByIds", "rank/GetAvailableRank", "rank/GetRankRewards", "rank/GetBattleSeasonSoloRank",
                     "social/GetAvatarsAllData", "social/GetAvatarsShareData", "battle-statistic/GetAvatarsBattleLevel",
                     "battle-statistic/GetAvatarsBattleSoloLevel", "battle-statistic/GetAvatarLastCompetitionList",
                     "battle-statistic/GetAvatarLastBattleResultList", "battle-statistic/GetSurvivalInfo" })
            Assert.Contains(e, g.Api.Registered);
    }
}
