using Cnr.Core;
using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Notify;
using Cnr.Services.Online.Social;

namespace Cnr.Services.Online.Guild;

/// <summary>
/// Guild wire shapes. KBE (types from the client's own stream readers, onl_guild_social §0): GUILD_INFOS (u64 dbid,
/// UNICODE name, i32 lv, i32 avatarNum, i32 iconId, UNICODE icon, UNICODE declaration, UNICODE bulletin, u64 regtime,
/// i32 atp, i32 coins, UNICODE captain, i32 state, u64 last, u64 extraId, u64 extraId2, i32 renameCount, u32 lockTime) and
/// GUILD_AVATAR_INFOS_LIST (u32 count, then per member u64 dbid, UNICODE name, i32 lv, i32 iconId, UNICODE icon, i32 type,
/// UNICODE state, u64 last, i32 atp). Protobuf (common.client): GuildData{1 id .. 19 extraId2}, GuildNotify{2 guildId,
/// oneof 1 chat{1 avatarId, 2 message, 3 createTime}, 3 guildReqAdded / 4 guildReqDeleted / 6 guildMemberJoined /
/// 7 guildMemberQuitted {1 avatarId}, 5 guildPositionChanged{1 avatarId, 2 type}, 8 guildBaseInfoChanged{1 level, 2 atp,
/// 3 coins, 4 state, 8 renameCount, 9 name (always set: the client sets the name unconditionally), 10 lockTime},
/// 9 guildDeclarationChanged{1}, 10 guildBulletinChanged{1}, 11 guildIconChanged{1 iconId, 2 iconMD5}}.
/// </summary>
public static class GuildCodec
{
    public static void GuildInfos(KbeWriter w, LocalAccount a, GuildState g)
    {
        w.U64(g.GuildId);
        w.Unicode(g.Name);
        w.I32(g.Level); w.I32(g.Members.Count); w.I32(g.IconId);
        w.Unicode(g.Icon); w.Unicode(g.Declaration); w.Unicode(g.Bulletin);
        w.U64(g.RegTime);
        w.I32(g.Atp); w.I32(g.Funds);
        w.Unicode(GuildRules.CaptainName(a, g));
        w.I32(g.State);
        w.U64(0); w.U64(0); w.U64(0);              // last, extraId, extraId2
        w.I32(g.RenameCount);
        w.U32(0);                                  // lockTime
    }

    /// <summary>alias 29 onEnterGuildResult(200, GUILD_INFOS, lastLeftTime).</summary>
    public static byte[] EnterGuildArgs(LocalAccount a, GuildState g)
    {
        var w = new KbeWriter();
        w.I32(GuildRules.Ok);
        GuildInfos(w, a, g);
        w.U64(a.Online.LastLeftGuildTime);
        return w.ToArray();
    }

    /// <summary>alias 35 onGuildAvatarList(GUILD_AVATAR_INFOS_LIST). The client reads only dbid / type / atp (names come
    /// from social/GetGuildMembersInfo); the other fields are still filled for alignment.</summary>
    public static byte[] AvatarListArgs(LocalAccount a, GuildState g)
    {
        var w = new KbeWriter();
        w.U32((uint)g.Members.Count);
        foreach (var m in g.Members)
        {
            w.U64(m.AvatarId);
            w.Unicode(SocialCodec.NameOf(a, m.AvatarId));
            w.I32(SocialCodec.LevelOf(a, m.AvatarId));
            w.I32(SocialCodec.IconOf(a, m.AvatarId));
            w.Unicode("");
            w.I32(m.Type);
            w.Unicode("");
            w.U64(m.JoinTime);
            w.I32(m.Atp);
        }
        return w.ToArray();
    }

    /// <summary>The in-guild state: alias 29 (200) then alias 35 (the client becomes InGuild on the member list).</summary>
    public static List<KbePush> EnterPushes(LocalAccount a, GuildState g) =>
    [
        new KbePush(AvatarDef.Method_onEnterGuildResult, EnterGuildArgs(a, g)),
        new KbePush(AvatarDef.Method_onGuildAvatarList, AvatarListArgs(a, g)),
    ];

    /// <summary>A KBE reply of INT32 arguments (result first).</summary>
    public static KbePush Ints(byte alias, params int[] args)
    {
        var w = new KbeWriter();
        foreach (var v in args) w.I32(v);
        return new KbePush(alias, w.ToArray());
    }

    // ---- GuildData (social /api) ---------------------------------------------------------------------------------------

    public static byte[] GuildData(LocalAccount a, GuildState g)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, g.GuildId);
        w.OptString(2, g.Name);
        w.OptInt32(3, g.Level);
        w.OptInt32(4, g.Members.Count);
        w.OptString(5, g.Declaration);
        w.OptInt32(6, g.IconId);
        w.OptString(7, g.Icon);
        w.OptString(8, g.Bulletin);
        w.OptVarint(9, g.RegTime);
        w.OptInt32(10, g.Atp);
        w.OptInt32(11, g.Funds);
        w.OptString(12, GuildRules.CaptainName(a, g));
        w.OptInt32(13, g.JoinLvLimit);
        w.OptBool(14, g.AutoJoin);
        w.OptInt32(15, g.AutoJoinLvLimit);
        w.OptInt32(16, g.State);
        return w.ToArray();
    }

    // ---- GuildNotify (alias 79 ServerNotify.guild) ---------------------------------------------------------------------

    public const int NChat = 1, NReqAdded = 3, NReqDeleted = 4, NPositionChanged = 5, NMemberJoined = 6, NMemberQuitted = 7,
        NBaseInfoChanged = 8, NDeclarationChanged = 9, NBulletinChanged = 10, NIconChanged = 11;

    /// <summary>GuildNotify{2 guildId, <paramref name="oneofCase"/>: body}, fields ascending.</summary>
    public static byte[] Notify(ulong guildId, int oneofCase, byte[] body)
    {
        var w = new ProtoWriter();
        if (oneofCase == NChat) w.LenField(NChat, body);
        w.OptVarint(2, guildId);
        if (oneofCase != NChat) w.LenField(oneofCase, body);
        return w.ToArray();
    }

    private static byte[] AvatarId(ulong id)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, id);
        return w.ToArray();
    }

    private static byte[] Text(string s)
    {
        var w = new ProtoWriter();
        w.OptString(1, s);
        return w.ToArray();
    }

    public static byte[] BaseInfoChanged(GuildState g)
    {
        var b = new ProtoWriter();
        b.OptInt32(1, g.Level);
        b.OptInt32(2, g.Atp);
        b.OptInt32(3, g.Funds);
        b.OptInt32(4, g.State);
        b.OptInt32(8, g.RenameCount);
        b.LenField(9, System.Text.Encoding.UTF8.GetBytes(g.Name));
        return Notify(g.GuildId, NBaseInfoChanged, b.ToArray());
    }

    public static byte[] MemberJoined(ulong guildId, ulong id) => Notify(guildId, NMemberJoined, AvatarId(id));
    public static byte[] MemberQuitted(ulong guildId, ulong id) => Notify(guildId, NMemberQuitted, AvatarId(id));
    public static byte[] ReqDeleted(ulong guildId, ulong id) => Notify(guildId, NReqDeleted, AvatarId(id));
    public static byte[] DeclarationChanged(GuildState g) => Notify(g.GuildId, NDeclarationChanged, Text(g.Declaration));
    public static byte[] BulletinChanged(GuildState g) => Notify(g.GuildId, NBulletinChanged, Text(g.Bulletin));

    public static byte[] PositionChanged(ulong guildId, ulong id, int type)
    {
        var b = new ProtoWriter();
        b.OptVarint(1, id);
        b.OptInt32(2, type);
        return Notify(guildId, NPositionChanged, b.ToArray());
    }

    public static byte[] IconChanged(GuildState g)
    {
        var b = new ProtoWriter();
        b.OptInt32(1, g.IconId);
        b.OptString(2, g.Icon);
        return Notify(g.GuildId, NIconChanged, b.ToArray());
    }

    /// <summary>chat{1 avatarId, 2 message, 3 createTime} (the only way a guild chat line is displayed).</summary>
    public static byte[] Chat(ulong guildId, ulong avatarId, string message, ulong time)
    {
        var b = new ProtoWriter();
        b.OptVarint(1, avatarId);
        b.OptString(2, message);
        b.OptVarint(3, time);
        return Notify(guildId, NChat, b.ToArray());
    }

    /// <summary>The alias 79 pushes for <paramref name="guildNotifies"/>.</summary>
    public static List<KbePush> Pushes(params byte[][] guildNotifies)
    {
        var n = new ServerNotifyBuilder();
        foreach (var g in guildNotifies) n.Guild(g);
        return n.Pushes();
    }
}

/// <summary>Login (online-full.md §1.5 step 1): in a guild, alias 29 (200, GUILD_INFOS, lastLeft) then alias 35; otherwise the
/// plan's default -105 "no guild".</summary>
public sealed class GuildLoginSource : ILoginPushSource
{
    public LoginPushSlot Slot => LoginPushSlot.Guild;

    public List<KbePush> Pushes(LocalAccount a, LoginContext ctx, ServerNotifyBuilder notify)
        => a.Online.Guild is { } g ? GuildCodec.EnterPushes(a, g) : [];
}

/// <summary>Own guild: one more bot applicant per UTC day while the applicants and members are below their caps (the
/// request list, agree / refuse, member list, appoint and kick screens then have something to work on). Idempotent by
/// <see cref="GuildState.LastApplicantDay"/>.</summary>
public sealed class GuildDailySeeder : IOnlineSeeder
{
    public bool Seed(LocalAccount a, DateTimeOffset now, OnlineSettings settings)
    {
        var g = a.Online.Guild;
        if (g == null || GuildRules.Rank(a) != GuildRules.Captain || GuildRules.IsNpc(g.GuildId)) return false;
        ulong t = Periods.Unix(now), day = Periods.DayStart(t);
        if (g.LastApplicantDay == day) return false;
        g.LastApplicantDay = day;
        GuildOps.AddApplicants(g, 1, t);
        return true;
    }
}
