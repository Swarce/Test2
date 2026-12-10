using Cnr.Services.Account;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Mail;
using Cnr.Services.Online.Social;

namespace Cnr.Services.Online.Guild;

/// <summary>State changes shared by the KBE guild methods and the social /api (call inside the store lock).</summary>
public static class GuildOps
{
    /// <summary>Create the player's own guild (captain), with <see cref="GuildRules.SeedApplicants"/> bot applicants and
    /// a "guild created" mail.</summary>
    public static GuildState Create(LocalAccount a, string name, string declaration, ulong now)
    {
        var g = new GuildState
        {
            GuildId = GuildRules.OwnBase + a.AvatarId, Name = name.Trim(), Declaration = GuildRules.Clamp(declaration, GuildRules.TextMaxBytes),
            RegTime = now, LastApplicantDay = Periods.DayStart(now),
        };
        g.Members.Add(new GuildMember { AvatarId = a.AvatarId, Type = GuildRules.Captain, JoinTime = now });
        GuildRules.AddLog(g, GuildRules.LogCreate, a.AvatarId, a.AvatarId, now);
        AddApplicants(g, GuildRules.SeedApplicants, now);
        a.Online.Guild = g;
        MailBox.Add(a.Online.Mail, "Guild created", $"Your guild \"{g.Name}\" is ready. Invite members and sign in every day.", null, now);
        return g;
    }

    /// <summary>Join NPC guild <paramref name="npc"/> (a fresh copy becomes the player's guild, the player a member).</summary>
    public static GuildState JoinNpc(LocalAccount a, GuildState npc, ulong now)
    {
        npc.Members.Add(new GuildMember { AvatarId = a.AvatarId, Type = GuildRules.Member, JoinTime = now });
        GuildRules.AddLog(npc, GuildRules.LogJoin, a.AvatarId, a.AvatarId, now);
        npc.LastApplicantDay = Periods.DayStart(now);
        a.Online.Guild = npc;
        return npc;
    }

    /// <summary>Leave the guild (an own guild is dissolved with it). A normal quit starts the 1 h rejoin punishment.</summary>
    public static void Leave(LocalAccount a, bool normalQuit, ulong now)
    {
        a.Online.Guild = null;
        if (normalQuit) a.Online.LastLeftGuildTime = now;
    }

    /// <summary>Add up to <paramref name="n"/> bot applicants not yet members or applicants, while below the caps.</summary>
    public static int AddApplicants(GuildState g, int n, ulong now)
    {
        int added = 0;
        foreach (var bot in BotRoster.All)
        {
            if (added == n || g.Applicants.Count >= GuildRules.MaxApplicants || g.Members.Count + g.Applicants.Count >= GuildRules.Cap(g.Level)) break;
            if (g.Members.Any(m => m.AvatarId == bot.Id) || g.Applicants.Any(x => x.AvatarId == bot.Id)) continue;
            g.Applicants.Add(new GuildApplicant { AvatarId = bot.Id, Time = now });
            added++;
        }
        return added;
    }
}
