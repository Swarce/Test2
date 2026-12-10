using Cnr.Core;
using Cnr.Services.Account;
using Cnr.Services.Frontend;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Config;
using Cnr.Services.Online.Guild;
using Cnr.Services.Online.Mail;
using Cnr.Services.Online.Rewards;
using Cnr.Services.Online.Social;
using Cnr.Services.Profile;

namespace Cnr.Tests;

/// <summary>
/// Step 5, online-full.md §3.8: the KBE guild methods (create, quit, kick, appoint, disband, declaration / bulletin, upgrade,
/// funds, sign-in, store), the guild CommonRequests (donate, rename, guild-battle teams), the guild login state, the
/// social /api (bot friends, NPC guilds, applicants, logs), chat (KBE 8 types 3 / 4), the mailbox (welcome mail, claims
/// with alias 1) and the profile answers for bots. Synthetic config rows and invented bot names only. The client
/// behaviour is expected, to be confirmed on a device.
/// </summary>
public sealed class GuildSocialMailTests
{
    private static string Hex(byte[] b) => OnlineKit.Hex(b);

    /// <summary>Records the pushes an /api handler sends on the KBE side.</summary>
    private sealed class FakeSessions : IKbeSessions
    {
        public readonly List<byte[]> Sent = [];
        public Task<bool> TrySend(ulong accountId, ushort msgId, byte[] payload)
        {
            Sent.Add(payload);
            return Task.FromResult(true);
        }

        /// <summary>The frame an /api push of <paramref name="p"/> produces.</summary>
        public static string Frame(KbePush p) => Hex(KbeMsg.RemoteMethodCall(KbeListener.AvatarEid, AvatarDef.UseMethodAlias, p.Alias, p.Args));
        public static string Frame(byte alias, byte[] args) => Frame(new KbePush(alias, args));
    }

    private sealed class Env
    {
        public readonly OnlineKit K = new();
        public readonly FakeSessions Push = new();
        public readonly SocialApi Social;
        public readonly MessageApi Mail;
        public readonly ProfileApiHandlers Profile;

        public Env()
        {
            K.Config.Preload<IReadOnlyDictionary<uint, GuildStoreRow>>("guild_store", new Dictionary<uint, GuildStoreRow>
            {
                [1] = new(1, 1, 0, [new Reward(RewardEngine.DoubleRewardCard, 1)]),
                [3] = new(3, 1, 0, [new Reward(RewardEngine.Weapon, 1, 74)]),
                [4] = new(4, 3, 200, [new Reward(RewardEngine.Weapon, 1, 75)]),
            });
            var online = new OnlineServices(K.Config, K.Settings, CommonRegistry.Default(), new KbeMethodRegistry(OnlineHandlers.KbeMethods), OnlineHandlers.MatchHooks);
            Social = new SocialApi(K.Store, Push, online);
            Mail = new MessageApi(K.Store, Push, online);
            Profile = new ProfileApiHandlers(K.Store, Push, K.Time);
        }

        public LocalAccount Acc => K.Acc;
        public ulong Me => K.Acc.AvatarId;
        public GuildState? Guild => K.Acc.Online.Guild;
    }

    private static ApiCall Call(string service, string method, Action<ProtoWriter>? body = null)
    {
        var w = new ProtoWriter();
        body?.Invoke(w);
        return new ApiCall(service, method, "", method + "Request", w.ToArray());
    }

    private static byte[] Ok(ApiResult r)
    {
        Assert.Equal(ApiErrorCode.Success, r.Code);
        return r.Response;
    }

    private static KbeMethodResult Create(Env e, string name = "Test Crew", string decl = "hello")
        => e.K.Method(GuildUtypes.CreateGuild, w => { w.Unicode(name); w.Unicode(decl); });

    private static string Ints(params int[] xs)
    {
        var w = new KbeWriter();
        foreach (var x in xs) w.I32(x);
        return Hex(w.ToArray());
    }

    // ---- guild: create and login ---------------------------------------------------------------------------------------

    [Fact]
    public void Create_guild_pushes_enter_result_member_list_then_create_result_and_a_mail_notify()
    {
        var e = new Env();
        var r = Create(e);
        Assert.Equal([AvatarDef.Method_onEnterGuildResult, AvatarDef.Method_onGuildAvatarList, AvatarDef.Method_onCreateGuildResult, AvatarDef.Method_onServerNotifyList],
            r.Pushes.Select(p => p.Alias).ToArray());
        var g = e.Guild!;
        Assert.Equal(GuildRules.OwnBase + e.Me, g.GuildId);
        Assert.Equal("Test Crew", g.Name);
        Assert.Equal(GuildRules.Captain, Assert.Single(g.Members).Type);
        Assert.Equal(3, g.Applicants.Count);
        Assert.Equal(GuildRules.LogCreate, Assert.Single(g.Log).Type);

        // alias 29: 200, GUILD_INFOS (18 fields), lastLeftGuildTime.
        string name = AvatarProfileCodec.DisplayName(e.Acc);
        var infos = new KbeWriter();
        infos.I32(200);
        infos.U64(g.GuildId); infos.Unicode("Test Crew"); infos.I32(1); infos.I32(1); infos.I32(0);
        infos.Unicode(""); infos.Unicode("hello"); infos.Unicode(""); infos.U64((ulong)OnlineKit.T0);
        infos.I32(0); infos.I32(0); infos.Unicode(name); infos.I32(0); infos.U64(0); infos.U64(0); infos.U64(0); infos.I32(0); infos.U32(0);
        infos.U64(0);
        Assert.Equal(Hex(infos.ToArray()), Hex(r.Pushes[0].Args));
        // alias 35: count 1; dbid, name, level 100, icon 0, "", type 0 captain, "", join time, atp 0.
        var list = new KbeWriter();
        list.U32(1); list.U64(e.Me); list.Unicode(name); list.I32(100); list.I32(0); list.Unicode(""); list.I32(0); list.Unicode("");
        list.U64((ulong)OnlineKit.T0); list.I32(0);
        Assert.Equal(Hex(list.ToArray()), Hex(r.Pushes[1].Args));
        Assert.Equal(Ints(200), Hex(r.Pushes[2].Args));
        // MailNotify{1 OFFICIAL, 2 alterCount 1} inside ServerNotify.mail (case 1).
        Assert.Contains("0a040801" + "1001", Hex(r.Pushes[3].Args));
        Assert.Contains(e.Acc.Online.Mail.Mails, m => m.Title == "Guild created");

        // Every login now carries the in-guild state instead of -105.
        var plan = LoginPushPlan.Build(e.Acc, new LoginContext((ulong)OnlineKit.T0, e.K.Config, e.K.Settings));
        Assert.Equal(AvatarDef.Method_onEnterGuildResult, plan[0].Alias);
        Assert.StartsWith(Ints(200), Hex(plan[0].Args));
        Assert.Equal(AvatarDef.Method_onGuildAvatarList, plan[1].Alias);
    }

    [Fact]
    public void Create_guild_refuses_bad_names_npc_names_the_rejoin_punishment_and_a_second_guild()
    {
        var e = new Env();
        Assert.Equal(Ints(-102), Hex(Assert.Single(Create(e, "   ").Pushes).Args));
        Assert.Equal(Ints(-102), Hex(Assert.Single(Create(e, new string('x', 25)).Pushes).Args));
        Assert.Equal(Ints(-103), Hex(Assert.Single(Create(e, "harbor watch").Pushes).Args));
        Assert.Null(e.Guild);
        Create(e);
        Assert.Equal(Ints(-1), Hex(Assert.Single(Create(e, "Other").Pushes).Args));
        // A normal quit starts the one-hour punishment.
        var q = e.K.Method(GuildUtypes.QuitGuild);
        Assert.Equal(Ints(200, 0), Hex(Assert.Single(q.Pushes).Args));
        Assert.Null(e.Guild);
        Assert.Equal((ulong)OnlineKit.T0, e.Acc.Online.LastLeftGuildTime);
        Assert.Equal(Ints(-115), Hex(Assert.Single(Create(e, "Again").Pushes).Args));
        e.K.Time.Now = e.K.Time.Now.AddHours(1);
        Assert.Equal(4, Create(e, "Again").Pushes.Count);
        // Quit outside a guild: -1.
        e.K.Method(GuildUtypes.QuitGuild);
        Assert.Equal(Ints(-1, 0), Hex(Assert.Single(e.K.Method(GuildUtypes.QuitGuild).Pushes).Args));
    }

    // ---- guild: base changes ---------------------------------------------------------------------------------------------

    [Fact]
    public void Sign_in_once_a_day_raises_activity_and_funds_and_notifies_the_base_info()
    {
        var e = new Env();
        Assert.Equal(Ints(-1), Hex(Assert.Single(e.K.Method(GuildUtypes.GuildSignIn).Pushes).Args));
        Create(e);
        var r = e.K.Method(GuildUtypes.GuildSignIn);
        Assert.Equal(Ints(200), Hex(r.Pushes[0].Args));
        // GuildNotify{2 guildId, 8 baseInfoChanged{1 level 1, 2 atp 10, 3 coins 50, 9 name}} in ServerNotify.guild (case 5).
        var g = e.Guild!;
        var gid = new ProtoWriter(); gid.VarintField(2, g.GuildId);
        string notify = Hex(gid.ToArray()) + "42" + "11" + "0801" + "100a" + "1832" + "4a09" + Hex("Test Crew"u8.ToArray());
        Assert.Equal(AvatarDef.Method_onServerNotifyList, r.Pushes[1].Alias);
        Assert.Contains(notify, Hex(r.Pushes[1].Args));
        Assert.Equal((10, 50, 10), (g.Atp, g.Funds, GuildRules.Self(e.Acc)!.Atp));
        Assert.Equal(1, e.Acc.Online.Daily.Values[DailyKeys.GuildSignIn]);
        Assert.Equal(Ints(-1), Hex(Assert.Single(e.K.Method(GuildUtypes.GuildSignIn).Pushes).Args));
        e.K.Time.Now = e.K.Time.Now.AddDays(1);
        Assert.Equal(Ints(200), Hex(e.K.Method(GuildUtypes.GuildSignIn).Pushes[0].Args));
        Assert.Equal(20, e.Guild!.Atp);
    }

    [Fact]
    public void Funds_upgrade_declaration_and_bulletin()
    {
        var e = new Env();
        Create(e);
        var f = e.K.Method(GuildUtypes.AddGuildFunds, w => { w.I32(500); w.I32(3); });
        Assert.Equal(Ints(200, 500, 3), Hex(f.Pushes[0].Args));
        Assert.Equal(800, e.Guild!.Funds);
        Assert.Equal(Ints(-1, -5, 0), Hex(Assert.Single(e.K.Method(GuildUtypes.AddGuildFunds, w => { w.I32(-5); w.I32(0); }).Pushes).Args));

        // Level 1 -> 2 needs 2000 activity and 24000 funds (spent).
        Assert.Equal(Ints(-112, 1), Hex(Assert.Single(e.K.Method(GuildUtypes.UpgradeGuild).Pushes).Args));
        e.K.Edit(a => { a.Online.Guild!.Atp = 2000; a.Online.Guild.Funds = 25_000; });
        var u = e.K.Method(GuildUtypes.UpgradeGuild);
        Assert.Equal(Ints(200, 2), Hex(u.Pushes[0].Args));
        Assert.Equal((2, 1000), (e.Guild!.Level, e.Guild.Funds));
        Assert.Contains(e.Guild.Log, l => l.Type == GuildRules.LogLevelUp && l.Extra == 2);
        Assert.Contains(e.Acc.Online.Mail.Mails, m => m.Title == "Guild level up");

        var d = e.K.Method(GuildUtypes.UpdateDeclaration, w => w.Unicode("new words"));
        Assert.Contains("4a0b0a096e657720776f726473", Hex(Assert.Single(d.Pushes).Args));     // 9 declarationChanged{1 "new words"}
        Assert.Equal("new words", e.Guild!.Declaration);
        var b = e.K.Method(GuildUtypes.UpdateBulletin, w => w.Unicode("hi"));
        Assert.Contains("52040a026869", Hex(Assert.Single(b.Pushes).Args));                    // 10 bulletinChanged{1 "hi"}
        Assert.Equal("hi", e.Guild!.Bulletin);
    }

    [Fact]
    public void Donate_and_rename_are_CommonRequests_with_their_codes()
    {
        var e = new Env();
        Assert.Equal("0802", Hex(e.K.Common("GuildDonateRequest", w => w.VarintField(1, 1)).Value));        // GuildInvalid
        Assert.Equal("0803", Hex(e.K.Common("GuildRenameRequest", w => w.LenField(1, "X"u8.ToArray())).Value)); // PermissionDenied
        Create(e);
        var r = e.K.Common("GuildDonateRequest", w => { w.VarintField(1, 2); w.VarintField(2, 1); });
        Assert.Equal("0801", Hex(r.Value));
        Assert.Contains("42", Hex(Assert.Single(r.After).Args));
        Assert.Equal((30, 600), (e.Guild!.Atp, e.Guild.Funds));
        Assert.Equal(30, GuildRules.Self(e.Acc)!.Atp);
        // Daily caps 3 coins / 10 gems: 2 more coin donations exceed it.
        Assert.Equal("0803", Hex(e.K.Common("GuildDonateRequest", w => w.VarintField(1, 2)).Value));
        Assert.Equal("0801", Hex(e.K.Common("GuildDonateRequest", w => w.VarintField(1, 1)).Value));

        Assert.Equal("0804", Hex(e.K.Common("GuildRenameRequest", w => w.LenField(1, "  "u8.ToArray())).Value));
        Assert.Equal("0802", Hex(e.K.Common("GuildRenameRequest", w => w.LenField(1, "Night Shift"u8.ToArray())).Value));
        var n = e.K.Common("GuildRenameRequest", w => { w.LenField(1, "Renamed"u8.ToArray()); w.VarintField(2, 200); });
        Assert.Equal("0801", Hex(n.Value));
        Assert.Contains("4001" + "4a07" + Hex("Renamed"u8.ToArray()), Hex(Assert.Single(n.After).Args));     // renameCount 1, name
        Assert.Equal(("Renamed", 1), (e.Guild!.Name, e.Guild.RenameCount));
    }

    [Fact]
    public void Guild_store_grants_the_configured_row_and_applies_its_gates()
    {
        var e = new Env();
        var none = e.K.Method(GuildUtypes.BuyGuildItem, w => w.U32(3));
        Assert.Equal("ffffffff" + "03000000" + "00000000", Hex(Assert.Single(none.Pushes).Args));
        Create(e);
        var r = e.K.Method(GuildUtypes.BuyGuildItem, w => w.U32(3));
        var p = Assert.Single(r.Pushes);
        Assert.Equal(AvatarDef.Res.BuyGuildItemResult, p.Alias);
        Assert.Equal(Ints(200) + "03000000" + "08000000" + "0a06" + "0804" + "1001" + "184a", Hex(p.Args));   // RewardList{Reward{4, 1, 74}}
        Assert.Contains(74u, e.Acc.SystemWeapons);
        // Item 4 needs guild level 3 and 200 member activity; unknown ids are refused.
        Assert.StartsWith("ffffffff", Hex(Assert.Single(e.K.Method(GuildUtypes.BuyGuildItem, w => w.U32(4)).Pushes).Args));
        Assert.StartsWith("ffffffff", Hex(Assert.Single(e.K.Method(GuildUtypes.BuyGuildItem, w => w.U32(99)).Pushes).Args));
        // Item 1 once a day.
        Assert.StartsWith(Ints(200), Hex(e.K.Method(GuildUtypes.BuyGuildItem, w => w.U32(1)).Pushes[0].Args));
        Assert.StartsWith("ffffffff", Hex(e.K.Method(GuildUtypes.BuyGuildItem, w => w.U32(1)).Pushes[0].Args));
        Assert.Equal(1u, e.Acc.Online.Props.DoubleRewardCards);
    }

    [Fact]
    public void Applicants_appoint_kick_and_disband()
    {
        var e = new Env();
        Create(e);
        var bot0 = BotRoster.All[0].Id;
        var bot1 = BotRoster.All[1].Id;
        // The request list shows the 3 seeded applicants; agreeing makes them members (joined + reqDeleted pushes).
        var reqs = Ok(e.Social.GetGuildReqList(Call("social", "GetGuildReqList")));
        Assert.Equal(3, FieldChunks.Split(reqs).Items.Count(c => c.Field == 1));
        Assert.Equal("0801", Hex(Ok(e.Social.AgreeGuildReq(Call("social", "AgreeGuildReq", w => w.VarintField(1, bot0))))));
        Assert.Equal("0801", Hex(Ok(e.Social.AgreeGuildReq(Call("social", "AgreeGuildReq", w => w.VarintField(1, bot1))))));
        Assert.Equal("0802", Hex(Ok(e.Social.AgreeGuildReq(Call("social", "AgreeGuildReq", w => w.VarintField(1, bot1))))));
        Assert.Equal(3, e.Guild!.Members.Count);
        Assert.Equal(2, e.Push.Sent.Count);
        var gid = e.Guild.GuildId;
        Assert.Equal(FakeSessions.Frame(Assert.Single(GuildCodec.Pushes(GuildCodec.MemberJoined(gid, bot0), GuildCodec.ReqDeleted(gid, bot0)))), Hex(e.Push.Sent[0]));
        var rm = Ok(e.Social.RemoveGuildReq(Call("social", "RemoveGuildReq", w => w.VarintField(1, BotRoster.All[2].Id))));
        Assert.StartsWith("0801", Hex(rm));
        Assert.Empty(e.Guild!.Applicants);

        // Level 1: one vice captain at most.
        var ap = e.K.Method(GuildUtypes.AppointGuildAvatar, w => { w.U64(bot0); w.I32(GuildRules.Vice); });
        Assert.Equal(Ints(200), Hex(ap.Pushes[0].Args));
        Assert.Contains(Hex(GuildCodec.PositionChanged(e.Guild!.GuildId, bot0, GuildRules.Vice)), Hex(ap.Pushes[1].Args));
        Assert.Equal(Ints(-109), Hex(Assert.Single(e.K.Method(GuildUtypes.AppointGuildAvatar, w => { w.U64(bot1); w.I32(GuildRules.Vice); }).Pushes).Args));
        // The captain kicks a member; nobody kicks themselves.
        var k = e.K.Method(GuildUtypes.KickGuild, w => w.U64(bot1));
        var kick = new KbeWriter(); kick.I32(200); kick.U64(bot1);
        Assert.Equal(Hex(kick.ToArray()), Hex(k.Pushes[0].Args));
        Assert.Equal(2, e.Guild!.Members.Count);
        Assert.StartsWith("ffffffff", Hex(Assert.Single(e.K.Method(GuildUtypes.KickGuild, w => w.U64(e.Me)).Pushes).Args));
        // Captain transfer: the player takes the vice position.
        e.K.Method(GuildUtypes.AppointGuildAvatar, w => { w.U64(bot0); w.I32(GuildRules.Captain); });
        Assert.Equal(GuildRules.Vice, GuildRules.Rank(e.Acc));
        // Only the captain disbands.
        var bad = Assert.Single(e.K.Method(GuildUtypes.DisbandGuild, w => w.U8(1)).Pushes);
        Assert.Equal(Ints(-1) + "01", Hex(bad.Args));
        e.K.Method(GuildUtypes.AppointGuildAvatar, w => { w.U64(e.Me); w.I32(GuildRules.Captain); });   // not allowed (not captain)
        e.K.Edit(a => { a.Online.Guild!.Members.First(m => m.AvatarId == e.Me).Type = GuildRules.Captain; });
        var dis = e.K.Method(GuildUtypes.DisbandGuild, w => w.U8(1));
        Assert.Equal([AvatarDef.Method_onDisbandGuildResult, AvatarDef.Method_onQuitGuildResult], dis.Pushes.Select(p => p.Alias).ToArray());
        Assert.Equal(Ints(200) + "01", Hex(dis.Pushes[0].Args));
        Assert.Equal(Ints(200, 2), Hex(dis.Pushes[1].Args));
        Assert.Null(e.Guild);
        Assert.Equal(0ul, e.Acc.Online.LastLeftGuildTime);   // no punishment after a disband
    }

    [Fact]
    public void Npc_guilds_are_recommended_searched_and_joined_through_the_api()
    {
        var e = new Env();
        var rec = Ok(e.Social.GetGuildRecommendList(Call("social", "GetGuildRecommendList", w => w.VarintField(1, 10))));
        Assert.Equal(3, FieldChunks.Split(rec).Items.Count);
        Assert.Contains(Hex("Harbor Watch"u8.ToArray()), Hex(rec));
        Assert.Contains("7001", Hex(rec));                                    // autoJoinEnabled
        var found = Ok(e.Social.GetGuildInfos(Call("social", "GetGuildInfos", w => w.LenField(2, "shift"u8.ToArray()))));
        Assert.Single(FieldChunks.Split(found).Items);
        Assert.Contains(Hex("Night Shift"u8.ToArray()), Hex(found));

        Assert.Equal("0802", Hex(Ok(e.Social.AddGuildReq(Call("social", "AddGuildReq", w => w.VarintField(1, 12345))))));
        var join = Ok(e.Social.AddGuildReq(Call("social", "AddGuildReq", w => w.VarintField(1, GuildRules.NpcBase + 2))));
        Assert.Equal("0801", Hex(join));
        var g = e.Guild!;
        Assert.Equal("Night Shift", g.Name);
        Assert.Equal(GuildRules.Member, GuildRules.Rank(e.Acc));
        Assert.Equal(6, g.Members.Count);
        // alias 29 (200) + alias 35 on the live connection.
        Assert.Equal(2, e.Push.Sent.Count);
        Assert.Equal(FakeSessions.Frame(AvatarDef.Method_onEnterGuildResult, GuildCodec.EnterGuildArgs(e.Acc, g)), Hex(e.Push.Sent[0]));
        Assert.Equal(FakeSessions.Frame(AvatarDef.Method_onGuildAvatarList, GuildCodec.AvatarListArgs(e.Acc, g)), Hex(e.Push.Sent[1]));
        Assert.Equal("0804", Hex(Ok(e.Social.AddGuildReq(Call("social", "AddGuildReq", w => w.VarintField(1, GuildRules.NpcBase + 1))))));
        // The recommend list no longer offers the joined guild.
        rec = Ok(e.Social.GetGuildRecommendList(Call("social", "GetGuildRecommendList")));
        Assert.DoesNotContain(Hex("Night Shift"u8.ToArray()), Hex(rec));
        // Members info carries names (the captain bot) and types.
        var members = Ok(e.Social.GetGuildMembersInfo(Call("social", "GetGuildMembersInfo")));
        Assert.Equal(6, FieldChunks.Split(members).Items.Count);
        Assert.Contains(Hex(BotRoster.All[6].Name.Select(c => (byte)c).ToArray()), Hex(members));
        // A plain member cannot manage: no request list, join limits refused, sign-in works.
        Assert.Equal("0803", Hex(Ok(e.Social.SetGuildJoinLimit(Call("social", "SetGuildJoinLimit", w => w.VarintField(1, 10))))));
        Assert.Equal(Ints(200), Hex(e.K.Method(GuildUtypes.GuildSignIn).Pushes[0].Args));
        // Log: the join, newest first.
        var log = Ok(e.Social.GetGuildLogList(Call("social", "GetGuildLogList")));
        Assert.Contains("1001", Hex(log));                                     // type Join
        // Quit -> punishment 5 on a rejoin within the hour.
        e.K.Method(GuildUtypes.QuitGuild);
        Assert.Equal("0805", Hex(Ok(e.Social.AddGuildReq(Call("social", "AddGuildReq", w => w.VarintField(1, GuildRules.NpcBase + 1))))));
    }

    [Fact]
    public void Join_limits_and_impeachment_answers()
    {
        var e = new Env();
        Assert.Equal("0802", Hex(Ok(e.Social.SetGuildJoinLimit(Call("social", "SetGuildJoinLimit", w => w.VarintField(1, 10))))));
        Create(e);
        Assert.Equal("0801", Hex(Ok(e.Social.SetGuildJoinLimit(Call("social", "SetGuildJoinLimit", w => { w.VarintField(1, 10); w.VarintField(3, 20); })))));
        Assert.Equal("080a" + "1814", Hex(Ok(e.Social.GetGuildJoinLimit(Call("social", "GetGuildJoinLimit")))));    // autoJoin off now
        var fe = new FrontendService();
        SocialApi.Register(fe, e.K.Store, null, OnlineServices.Create(e.K.Config, e.K.Settings));
        Assert.Equal("0805", Hex(Ok(fe.Dispatch(new ApiCall("social", "InitiateGuildImpeach", "", "", [])))));
        Assert.Equal("0805", Hex(Ok(fe.Dispatch(new ApiCall("social", "VoteGuildImpeach", "", "", [])))));
        Assert.Empty(Ok(fe.Dispatch(new ApiCall("social", "GetGuildImpeachInfo", "", "", []))));
    }

    [Fact]
    public void Guild_battle_team_kinds_answer_without_hanging()
    {
        var e = new Env();
        Assert.Equal("0806", Hex(e.K.Common("JoinOrCreateGuildBattleTeamRequest").Value));        // NotInGuild
        Assert.Equal("0803", Hex(e.K.Common("QuickJoinOrCreateGuildBattleTeamRequest").Value));
        Create(e);
        var gid = new ProtoWriter(); gid.VarintField(2, e.Guild!.GuildId);
        var member = new ProtoWriter(); member.VarintField(1, e.Me);
        var team = new ProtoWriter(); team.VarintField(1, 1); team.VarintField(2, e.Guild.GuildId); team.LenField(3, member.ToArray());
        var want = new ProtoWriter(); want.LenField(2, team.ToArray());
        Assert.Equal(Hex(want.ToArray()), Hex(e.K.Common("JoinOrCreateGuildBattleTeamRequest").Value));
        Assert.Equal(Hex(want.ToArray()), Hex(e.K.Common("QuickJoinOrCreateGuildBattleTeamRequest").Value));
        foreach (var kind in new[] { "EnterGuildBattleLobbyRequest", "ExitGuildBattleLobbyRequest", "QuitGuildBattleTeamRequest",
                     "KickGuildBattleTeamRequest", "CustomEventInGuildBattleTeamRequest", "SetReadyInGuildBattleTeamRequest", "SetGuildBattleTeamLockRequest" })
        {
            var r = e.K.Common(kind);
            Assert.Empty(r.Value);
            Assert.Equal(1, r.ErrorCode);
        }
        // The match itself stays refused (envelope ErrorCode 2).
        Assert.Equal(2, e.K.Common("SetGuildBattleTeamMatchRequest").ErrorCode);
    }

    [Fact]
    public void Guild_chat_is_a_guild_notify_and_the_daily_seeder_adds_applicants()
    {
        var e = new Env();
        var none = e.K.Method(ChatMethod.UtypeSendMessage, w => { w.I32(4); w.U64(0); w.Unicode("hi all"); });
        Assert.Empty(none.Pushes);
        Create(e);
        var r = e.K.Method(ChatMethod.UtypeSendMessage, w => { w.I32(4); w.U64(0); w.Unicode("hi all"); });
        var chat = new ProtoWriter(); chat.VarintField(1, e.Me); chat.LenField(2, "hi all"u8.ToArray()); chat.VarintField(3, (ulong)OnlineKit.T0);
        Assert.Contains("0a" + (chat.Length).ToString("x2") + Hex(chat.ToArray()), Hex(Assert.Single(r.Pushes).Args));

        e.K.Edit(a => a.Online.Guild!.Applicants.Clear());
        e.K.Time.Now = e.K.Time.Now.AddDays(1);
        e.K.Common("GuildDonateRequest");                                       // any online call runs the migration
        Assert.Single(e.Guild!.Applicants);
        e.K.Common("GuildDonateRequest");
        Assert.Single(e.Guild!.Applicants);
    }

    // ---- friends and private chat ----------------------------------------------------------------------------------------

    [Fact]
    public void Friends_are_bots_added_at_once_and_kept()
    {
        var e = new Env();
        Assert.Empty(Ok(e.Social.GetFriendList(Call("social", "GetFriendList"))));
        Assert.Empty(Ok(e.Social.GetFriendReqCount(Call("social", "GetFriendReqCount"))));
        var rec = Ok(e.Social.GetFriendRecommendList(Call("social", "GetFriendRecommendList", w => w.VarintField(1, 5))));
        Assert.Equal(5, FieldChunks.Split(rec).Items.Count);
        var bot = BotRoster.All[3];
        Assert.Equal("0802", Hex(Ok(e.Social.AddFriendReq(Call("social", "AddFriendReq", w => w.VarintField(1, 777))))));
        Assert.Equal("0801", Hex(Ok(e.Social.AddFriendReq(Call("social", "AddFriendReq", w => w.VarintField(1, bot.Id))))));
        // friendAdded{1 friendId} with notifyId 1, in ServerNotify.friend (case 2).
        var fid = new ProtoWriter(); fid.VarintField(1, bot.Id);
        var notify = new ProtoWriter(); notify.VarintField(1, 1); notify.LenField(2, fid.ToArray());
        Assert.Equal(FakeSessions.Frame(Assert.Single(new Services.Online.Notify.ServerNotifyBuilder().Friend(notify.ToArray()).Pushes())), Hex(Assert.Single(e.Push.Sent)));

        var list = Ok(e.Social.GetFriendList(Call("social", "GetFriendList")));
        Assert.Equal(Hex(SocialCodec.BotShare(bot, (ulong)OnlineKit.T0)), Hex(OnlineKit.Field(list, 1)));
        rec = Ok(e.Social.GetFriendRecommendList(Call("social", "GetFriendRecommendList", w => w.VarintField(1, 50))));
        Assert.Equal(15, FieldChunks.Split(rec).Items.Count);

        Assert.Equal("0801", Hex(Ok(e.Social.EditFriendExtraInfo(Call("social", "EditFriendExtraInfo", w =>
        {
            w.VarintField(1, bot.Id);
            w.LenField(2, [0x0a, 0x03, (byte)'P', (byte)'a', (byte)'l']);
        })))));
        Assert.Contains("12" + "0f", Hex(Ok(e.Social.GetFriendList(Call("social", "GetFriendList")))));
        Assert.Equal("Pal", e.Acc.Online.Social.FriendExtra[bot.Id]);
        Assert.Equal("0803", Hex(Ok(e.Social.EditFriendExtraInfo(Call("social", "EditFriendExtraInfo", w => w.VarintField(1, 999))))));

        // Settings toggle.
        Assert.Empty(Ok(e.Social.GetFriendReqClosed(Call("social", "GetFriendReqClosed"))));
        e.Social.SetFriendReqClosed(Call("social", "SetFriendReqClosed", w => w.VarintField(1, 1)));
        var me = new ProtoWriter(); me.VarintField(1, e.Me);
        Assert.Equal(Hex(me.ToArray()), Hex(Ok(e.Social.GetFriendReqClosed(Call("social", "GetFriendReqClosed")))));

        // Delete: friendDeleted push, FriendNotExist afterwards.
        var del = Ok(e.Social.DeleteFriend(Call("social", "DeleteFriend", w => w.VarintField(1, bot.Id))));
        Assert.StartsWith("0801", Hex(del));
        Assert.Equal(2, e.Push.Sent.Count);
        Assert.StartsWith("0803", Hex(Ok(e.Social.DeleteFriend(Call("social", "DeleteFriend", w => w.VarintField(1, bot.Id))))));
        Assert.Empty(e.Acc.Online.Social.Friends);
    }

    [Fact]
    public void Friend_cap_comes_from_the_const_table()
    {
        var e = new Env();
        e.K.Config.Preload("const", new ConstRow(1, 3, 10, 1000, 2));
        foreach (var b in BotRoster.All.Take(2)) e.Social.AddFriendReq(Call("social", "AddFriendReq", w => w.VarintField(1, b.Id)));
        Assert.Equal("0803", Hex(Ok(e.Social.AddFriendReq(Call("social", "AddFriendReq", w => w.VarintField(1, BotRoster.All[5].Id))))));
        // Agree / remove a stored request.
        e.K.Edit(a => a.Online.Social.FriendRequests.Add(BotRoster.All[6].Id));
        Assert.Equal("0801", Hex(Ok(e.Social.GetFriendReqCount(Call("social", "GetFriendReqCount")))));
        var reqs = Ok(e.Social.GetFriendReqList(Call("social", "GetFriendReqList", w => w.VarintField(1, 1))));
        Assert.Single(FieldChunks.Split(reqs).Items);
        Assert.StartsWith("0805", Hex(Ok(e.Social.AgreeFriendReq(Call("social", "AgreeFriendReq", w => w.VarintField(1, BotRoster.All[6].Id))))));
        Assert.StartsWith("0801", Hex(Ok(e.Social.RemoveFriendReq(Call("social", "RemoveFriendReq", w => { w.VarintField(1, 1); w.VarintField(2, BotRoster.All[6].Id); })))));
        Assert.Empty(e.Acc.Online.Social.FriendRequests);
    }

    [Fact]
    public void Private_chat_echoes_stores_and_a_bot_friend_answers()
    {
        var e = new Env();
        var bot = BotRoster.All[2];
        // To a non-friend bot: echo + stored, no answer.
        var r = e.K.Method(ChatMethod.UtypeSendMessage, w => { w.I32(3); w.U64(bot.Id); w.Unicode("hello"); });
        var echo = Assert.Single(r.Pushes);
        Assert.Equal(AvatarDef.Method_onSendMessageResult, echo.Alias);
        Assert.Equal(Hex(AvatarProfileCodec.SendMessageResult(200, 3, bot.Id, "hello", 1)), Hex(echo.Args));
        e.Social.AddFriendReq(Call("social", "AddFriendReq", w => w.VarintField(1, bot.Id)));
        r = e.K.Method(ChatMethod.UtypeSendMessage, w => { w.I32(3); w.U64(bot.Id); w.Unicode("again"); });
        Assert.Equal(2, r.Pushes.Count);
        Assert.Equal(AvatarDef.Method_onServerNotifyList, r.Pushes[1].Alias);
        Assert.Contains("32", Hex(r.Pushes[1].Args));                         // friendMessage (case 6)
        var log = e.Acc.Online.Social.Chats[bot.Id];
        Assert.Equal(3, log.Count);
        Assert.Equal(bot.Id, log[^1].From);
        Assert.False(log[^1].Read);

        // Unread count {bot: 1}; history; mark read.
        var unread = Ok(e.Social.GetFriendUnReadMessageCount(Call("social", "GetFriendUnReadMessageCount")));
        var entry = new ProtoWriter(); entry.VarintField(1, bot.Id); entry.VarintField(2, 1);
        var want = new ProtoWriter(); want.LenField(1, entry.ToArray());
        Assert.Equal(Hex(want.ToArray()), Hex(unread));
        var msgs = Ok(e.Social.GetFriendMessages(Call("social", "GetFriendMessages", w => { w.VarintField(1, bot.Id); w.VarintField(3, 2); })));
        var items = FieldChunks.Split(msgs).Items;
        Assert.Equal(2, items.Count(c => c.Field == 1));
        Assert.Contains(items, c => c.Field == 2);                              // older lines remain
        e.Social.SetFriendMessageReaded(Call("social", "SetFriendMessageReaded", w => { w.VarintField(1, bot.Id); w.VarintField(2, log[^1].Id); }));
        Assert.Empty(Ok(e.Social.GetFriendUnReadMessageCount(Call("social", "GetFriendUnReadMessageCount"))));
        // Other types are dropped.
        Assert.Empty(e.K.Method(ChatMethod.UtypeSendMessage, w => { w.I32(7); w.U64(bot.Id); w.Unicode("invite"); }).Pushes);
    }

    [Fact]
    public void Avatars_state_share_data_all_data_and_guild_info_cover_bots()
    {
        var e = new Env();
        var bot = BotRoster.All[0];
        var share = Ok(e.Profile.GetAvatarsShareData(Call("social", "GetAvatarsShareData", w => { w.VarintField(1, e.Me); w.VarintField(1, bot.Id); w.VarintField(1, 1); })));
        var items = FieldChunks.Split(share).Items;
        Assert.Equal(2, items.Count);
        Assert.Equal(Hex(SocialCodec.BotShare(bot, (ulong)OnlineKit.T0)), Hex(FieldChunks.Payload(items[1].Raw)));

        var states = Ok(e.Social.GetAvatarsState(Call("social", "GetAvatarsState", w => w.VarintField(1, bot.Id))));
        Assert.Contains("0801" + "1a0e" + Hex("CNRFPS_v18.6.0"u8.ToArray()), Hex(states));

        // The player's own all-data entry gains the guild fields once in a guild; a bot gets {info, data{6 {}}} + its NPC guild.
        string ownBefore = Hex(Ok(e.Profile.GetAvatarsAllData(Call("social", "GetAvatarsAllData", w => w.VarintField(1, e.Me)))));
        Create(e);
        var all = Ok(e.Profile.GetAvatarsAllData(Call("social", "GetAvatarsAllData", w => { w.VarintField(1, e.Me); w.VarintField(1, bot.Id); })));
        var entries = FieldChunks.Split(all).Items;
        Assert.Equal(2, entries.Count);
        Assert.NotEqual(ownBefore, Hex(entries[0].Raw));
        Assert.Contains("22" + "09" + Hex("Test Crew"u8.ToArray()), Hex(entries[0].Raw));
        Assert.Contains("1202" + "3200", Hex(entries[1].Raw));
        Assert.Contains(Hex("Harbor Watch"u8.ToArray()), Hex(entries[1].Raw));

        var gi = Ok(e.Social.GetAvatarGuildInfo(Call("social", "GetAvatarGuildInfo", w => w.VarintField(1, e.Me))));
        Assert.Contains(Hex("Test Crew"u8.ToArray()), Hex(gi));

        // SetGuildIcon for the player's guild stores the icon and pushes guildIconChanged{1 iconId 7}.
        e.Profile.SetGuildIcon(Call("ugc", "SetGuildIcon", w => { w.VarintField(1, e.Guild!.GuildId); w.VarintField(2, 7); }));
        Assert.Equal(7, e.Guild!.IconId);
        Assert.Contains("5a020807", Hex(e.Push.Sent[^1]));
        e.Profile.SetGuildIcon(Call("ugc", "SetGuildIcon", w => { w.VarintField(1, 1); w.VarintField(2, 9); }));
        Assert.Equal(7, e.Guild!.IconId);
    }

    [Fact]
    public void Address_is_stored_and_echoed()
    {
        var e = new Env();
        var info = new ProtoWriter(); info.LenField(1, "A"u8.ToArray()); info.LenField(3, "Street 1"u8.ToArray());
        Assert.Equal("0801", Hex(e.K.Common("UploadAvatarAddressRequest", w => w.LenField(1, info.ToArray())).Value));
        Assert.Equal("0801" + "12" + info.Length.ToString("x2") + Hex(info.ToArray()), Hex(e.K.Common("GetAvatarAddressRequest").Value));
    }

    [Fact]
    public void Device_token_upload_is_acknowledged()
    {
        var e = new Env();
        var fe = new FrontendService();
        SocialApi.Register(fe, e.K.Store, null, OnlineServices.Create(e.K.Config, e.K.Settings));
        var r = fe.Dispatch(new ApiCall("push", "UploadDeviceToken", "", "", []));
        Assert.Equal(("riovox.protocol.push.client.UploadDeviceTokenResponse", "0801"), (r.ResponseType, Hex(r.Response)));
    }

    // ---- mail ------------------------------------------------------------------------------------------------------------

    [Fact]
    public void Welcome_mail_is_listed_claimed_once_with_alias_1_and_cleared()
    {
        var e = new Env();
        var mails = e.Acc.Online.Mail.Mails;
        var welcome = Assert.Single(mails);
        Assert.Equal(MailBox.WelcomeTitle, welcome.Title);
        Assert.Equal("0801", Hex(Ok(e.Mail.GetUnReadMessageCount(Call("message", "GetUnReadMessageCount")))));

        var list = Ok(e.Mail.GetMessages(Call("message", "GetMessages", w => { w.VarintField(1, 1); w.VarintField(2, ulong.MaxValue); w.VarintField(3, 12); })));
        // {2 nextCursorId 1, 3 detail} (no more data).
        Assert.StartsWith("1001" + "1a", Hex(list));
        var detail = Hex(MessageApi.Detail(welcome));
        Assert.EndsWith(detail, Hex(list));
        Assert.StartsWith("0801" + "18", detail);                                // id 1, hasRead false, createTime
        Assert.Contains("2a", detail);                                           // attachments
        Assert.Contains(Hex(MailBox.WelcomeTitle.Select(c => (byte)c).ToArray()), detail);

        uint cards = e.Acc.NickNameCards, stones = e.Acc.WeaponGradeStones;
        Assert.Equal("0801", Hex(Ok(e.Mail.ReadMessage(Call("message", "ReadMessage", w => w.VarintField(1, 99))))));   // MESSAGE_NOT_EXISTS
        var read = Ok(e.Mail.ReadMessage(Call("message", "ReadMessage", w => w.VarintField(1, 1))));
        var att = new ProtoWriter(); CommonCodec.WriteRewards(att, 2, MailBox.WelcomeAttachments());
        Assert.Equal(Hex(att.ToArray()), Hex(read));                           // SUCCESS (0, omitted) + attachments
        Assert.Equal(cards + 1, e.Acc.NickNameCards);
        Assert.Equal(stones + 1000, e.Acc.WeaponGradeStones);
        Assert.Equal(3u, e.Acc.Online.Props.DoubleRewardCards);
        // alias 1 notifyReceiveReward(RewardList) on the live connection, once.
        var blob = new KbeWriter(); blob.Blob(RewardList.Encode(MailBox.WelcomeAttachments()));
        Assert.Equal(FakeSessions.Frame(AvatarDef.Method_notifyReceiveReward, blob.ToArray()), Hex(Assert.Single(e.Push.Sent)));
        Assert.Equal("0802", Hex(Ok(e.Mail.ReadMessage(Call("message", "ReadMessage", w => w.VarintField(1, 1))))));     // OPERATION_DUPLICATED
        Assert.Single(e.Push.Sent);
        Assert.Equal(cards + 1, e.Acc.NickNameCards);
        Assert.Empty(Ok(e.Mail.GetUnReadMessageCount(Call("message", "GetUnReadMessageCount"))));

        Assert.Equal("0801", Hex(Ok(e.Mail.ClearMessages(Call("message", "ClearMessages")))));
        Assert.Empty(e.Acc.Online.Mail.Mails);
        // Never seeded twice.
        e.K.Common("GuildDonateRequest");
        Assert.Empty(e.Acc.Online.Mail.Mails);
    }

    [Fact]
    public void Take_all_claims_every_uncollected_attachment_mail_with_one_push_and_pages_by_cursor()
    {
        var e = new Env();
        e.K.Edit(a =>
        {
            MailBox.Add(a.Online.Mail, "Second", "b", [new Reward(RewardEngine.WeaponGradeStone, 5)], (ulong)OnlineKit.T0);
            MailBox.Add(a.Online.Mail, "Note", "no gift", null, (ulong)OnlineKit.T0);
        });
        // Page of 2 from the newest: ids 3, 2, more data, next cursor 2.
        var page = Ok(e.Mail.GetMessages(Call("message", "GetMessages", w => { w.VarintField(2, ulong.MaxValue); w.VarintField(3, 2); })));
        Assert.StartsWith("0801" + "1002", Hex(page));
        var next = Ok(e.Mail.GetMessages(Call("message", "GetMessages", w => { w.VarintField(2, 2); w.VarintField(3, 2); })));
        Assert.StartsWith("1001" + "1a", Hex(next));

        uint stones = e.Acc.WeaponGradeStones;
        var all = Ok(e.Mail.TakeAllRewards(Call("message", "TakeAllRewards")));
        Assert.Equal(2, FieldChunks.Split(all).Items.Count);
        Assert.Equal(stones + 1005, e.Acc.WeaponGradeStones);
        Assert.Single(e.Push.Sent);
        // The note without attachments stays unread until opened.
        Assert.Equal("0801", Hex(Ok(e.Mail.GetUnReadMessageCount(Call("message", "GetUnReadMessageCount")))));
        Assert.Equal("1200", Hex(Ok(e.Mail.ReadMessage(Call("message", "ReadMessage", w => w.VarintField(1, 3))))));   // SUCCESS, no attachments
        Assert.Empty(Ok(e.Mail.GetUnReadMessageCount(Call("message", "GetUnReadMessageCount"))));
        Assert.Empty(Ok(e.Mail.TakeAllRewards(Call("message", "TakeAllRewards"))));
        Assert.Single(e.Push.Sent);
    }

    [Fact]
    public void Mailbox_is_bounded_dropping_read_mails_first()
    {
        var box = new MailState();
        var first = MailBox.Add(box, "keep", "", [new Reward(1, 1)], 1);
        var read = MailBox.Add(box, "read", "", null, 2);
        read.Read = true;
        for (int i = 0; i < MailBox.MaxMails - 1; i++) MailBox.Add(box, $"m{i}", "", null, 3);
        Assert.Equal(MailBox.MaxMails, box.Mails.Count);
        Assert.Contains(first, box.Mails);
        Assert.DoesNotContain(read, box.Mails);
    }

    [Fact]
    public void Guild_friends_chat_and_mail_survive_a_reload()
    {
        var e = new Env();
        Create(e);
        e.Social.AgreeGuildReq(Call("social", "AgreeGuildReq", w => w.VarintField(1, BotRoster.All[0].Id)));
        e.Social.AddFriendReq(Call("social", "AddFriendReq", w => w.VarintField(1, BotRoster.All[4].Id)));
        e.K.Method(ChatMethod.UtypeSendMessage, w => { w.I32(3); w.U64(BotRoster.All[4].Id); w.Unicode("yo"); });
        var back = new AccountStore(e.K.Dir, e.K.Time).Get(e.K.Id)!;
        var g = back.Online.Guild!;
        Assert.Equal(("Test Crew", 2, 2), (g.Name, g.Members.Count, g.Applicants.Count));
        Assert.Equal(GuildRules.Captain, g.Members[0].Type);
        Assert.Equal(2, g.Log.Count);
        Assert.Equal([BotRoster.All[4].Id], back.Online.Social.Friends);
        Assert.Equal(2, back.Online.Social.Chats[BotRoster.All[4].Id].Count);
        Assert.Equal(e.Acc.Online.Mail.Mails.Count, back.Online.Mail.Mails.Count);
        Assert.Equal(MailBox.WelcomeAttachments().Count, back.Online.Mail.Mails[0].Attachments.Count);
    }
}
