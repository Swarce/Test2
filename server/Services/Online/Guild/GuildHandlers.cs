using Cnr.Services.Kbe;
using Cnr.Services.Online.Benefit;
using Cnr.Services.Online.Common;

namespace Cnr.Services.Online.Guild;

/// <summary>
/// The guild CommonRequests (online-full.md §3.8): GuildDonate (the client's global handler adds the daily counters 2 / 3 and the
/// member activity), GuildRename, and the guild-battle team kinds, answered so no await hangs while the guild-war tab
/// stays idle (SetGuildBattleTeamMatch stays refused by the RefusalTable: no guild-war match offline). Field numbers from
/// the client's request / response classes. Expected; to be confirmed on a device.
/// </summary>
public sealed class GuildHandlers : ICommonHandler
{
    // GuildDonateResponse.Code / GuildRenameResponse.Code.
    public const int DonateGuildInvalid = 2, DonateUpLimit = 3;
    public const int RenameNameUnique = 2, RenamePermissionDenied = 3, RenameInvalid = 4;
    // JoinOrCreateGuildBattleTeamResponse.ErrorCode.NotInGuild / QuickJoinOrCreate...NotInGuild.
    public const int JoinNotInGuild = 6, QuickJoinNotInGuild = 3;

    private static readonly string[] EmptyBattleKinds =
    [
        "EnterGuildBattleLobbyRequest", "ExitGuildBattleLobbyRequest", "QuitGuildBattleTeamRequest", "KickGuildBattleTeamRequest",
        "CustomEventInGuildBattleTeamRequest", "SetReadyInGuildBattleTeamRequest", "SetGuildBattleTeamLockRequest",
    ];

    public IEnumerable<string> Kinds =>
        ["GuildDonateRequest", "GuildRenameRequest", "JoinOrCreateGuildBattleTeamRequest", "QuickJoinOrCreateGuildBattleTeamRequest", .. EmptyBattleKinds];

    public CommonReply? Handle(CommonCtx ctx, string kind, byte[] body)
    {
        List<(int Field, int Wire, ulong Varint, byte[] Bytes)> fields;
        try { fields = CommonCodec.ReadFields(body); }
        catch (FormatException) { fields = []; }
        int I(int f) => (int)(long)(fields.FirstOrDefault(x => x.Field == f && x.Wire == 0).Varint);
        string S(int f) => System.Text.Encoding.UTF8.GetString(fields.FirstOrDefault(x => x.Field == f && x.Wire == 2).Bytes ?? []);

        if (EmptyBattleKinds.Contains(kind)) return new CommonReply(CommonCodec.ResponseFor(kind), [], "guild war idle offline (empty answer)");
        return kind switch
        {
            "GuildDonateRequest" => Donate(ctx, kind, I(1), I(2)),
            "GuildRenameRequest" => Rename(ctx, kind, S(1)),
            "JoinOrCreateGuildBattleTeamRequest" => Team(ctx, kind, JoinNotInGuild),
            "QuickJoinOrCreateGuildBattleTeamRequest" => Team(ctx, kind, QuickJoinNotInGuild),
            _ => null,
        };
    }

    /// <summary>GuildDonateRequest{1 coinTime, 2 gemTime} -&gt; {1 code}: within the daily caps (const 3 / 10, UpLimit 3
    /// beyond), GuildInvalid 2 without a guild; guild activity += (c+g)·10, funds += (c+g)·200, the player's member activity
    /// as the client's handler; guildBaseInfoChanged After.</summary>
    private static CommonReply Donate(CommonCtx ctx, string kind, int coinTime, int gemTime)
    {
        int code = DonateGuildInvalid;
        byte[]? notify = null;
        ctx.Mutate(a =>
        {
            var g = a.Online.Guild;
            var self = GuildRules.Self(a);
            if (g == null || self == null) { code = DonateGuildInvalid; return false; }
            var d = a.Online.Daily;
            ulong now = ctx.UnixNow;
            var caps = ctx.Config.Const;
            if (coinTime < 0 || gemTime < 0 || coinTime + gemTime == 0
                || d.Get(DailyKeys.GuildDonateCoins, now) + coinTime > caps.GuildDonateCoinLimit
                || d.Get(DailyKeys.GuildDonateGems, now) + gemTime > caps.GuildDonateGemLimit) { code = DonateUpLimit; return false; }
            if (coinTime > 0) d.Add(DailyKeys.GuildDonateCoins, coinTime, now);
            if (gemTime > 0) d.Add(DailyKeys.GuildDonateGems, gemTime, now);
            int times = coinTime + gemTime;
            self.Atp += times * GuildRules.DonateAtp;
            g.Atp += times * GuildRules.DonateAtp;
            g.Funds += times * GuildRules.DonateFunds;
            notify = GuildCodec.BaseInfoChanged(g);
            code = 1;
            return true;
        });
        var reply = new CommonReply(CommonCodec.ResponseFor(kind), CommonCodec.Code(code).ToArray(),
            code == 1 ? $"donated coins x{coinTime} gems x{gemTime}" : $"refused code={code}");
        if (notify != null) reply.After.AddRange(GuildCodec.Pushes(notify));
        return reply;
    }

    /// <summary>GuildRenameRequest{1 newName, 2 costGems} -&gt; {1 code} for the captain (PermissionDenied 3 otherwise,
    /// Invalid 4 blank / over 24 characters, NameUnique 2 an NPC guild's name); guildBaseInfoChanged After carries the new
    /// name (the name changes only through it). Gems are pinned: nothing deducted.</summary>
    private static CommonReply Rename(CommonCtx ctx, string kind, string name)
    {
        int code = RenamePermissionDenied;
        byte[]? notify = null;
        ctx.Mutate(a =>
        {
            var g = a.Online.Guild;
            if (g == null || GuildRules.Rank(a) != GuildRules.Captain) { code = RenamePermissionDenied; return false; }
            if (GuildRules.BadName(name)) { code = RenameInvalid; return false; }
            if (GuildRules.IsNpcName(name)) { code = RenameNameUnique; return false; }
            g.Name = name.Trim();
            g.RenameCount++;
            notify = GuildCodec.BaseInfoChanged(g);
            code = 1;
            return true;
        });
        var reply = new CommonReply(CommonCodec.ResponseFor(kind), CommonCodec.Code(code).ToArray(), code == 1 ? $"renamed to \"{name.Trim()}\"" : $"refused code={code}");
        if (notify != null) reply.After.AddRange(GuildCodec.Pushes(notify));
        return reply;
    }

    /// <summary>JoinOrCreate / QuickJoinOrCreateGuildBattleTeamRequest -&gt; {1 code Success 0, 2 team MatchTeam{1 id 1,
    /// 2 groupId = guild id, 3 members [{1 self, 2 status Normal 0}]}} in a guild; NotInGuild otherwise.</summary>
    private static CommonReply Team(CommonCtx ctx, string kind, int notInGuild)
    {
        var a = ctx.Account;
        var g = a?.Online.Guild;
        if (a == null || g == null) return Grants.RefuseCode(kind, notInGuild, "not in a guild");
        var member = new ProtoWriter();
        member.OptVarint(1, a.AvatarId);
        var team = new ProtoWriter();
        team.VarintField(1, 1);
        team.OptVarint(2, g.GuildId);
        team.LenField(3, member.ToArray());
        var w = new ProtoWriter();
        w.LenField(2, team.ToArray());
        return new CommonReply(CommonCodec.ResponseFor(kind), w.ToArray(), "one-member team (guild war idle offline)");
    }
}
