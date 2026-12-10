namespace Cnr.Services.Online.Guild;

/// <summary>
/// The one guild record an account holds (online-full.md §3.8): its own guild, or a copy of an NPC guild it joined (the copy is
/// the player's from then on; nothing else simulates it). Members other than the player are bots
/// (<see cref="Social.BotRoster"/>). Bounded: log 50 entries, applicants 20.
/// </summary>
public sealed class GuildState
{
    public ulong GuildId { get; set; }
    public string Name { get; set; } = "";
    public string Declaration { get; set; } = "";
    public string Bulletin { get; set; } = "";
    /// <summary>1..5 (GuildUtil max level 5).</summary>
    public int Level { get; set; } = 1;
    public int IconId { get; set; }
    /// <summary>GUILD_INFOS.icon / GuildData.iconMd5.</summary>
    public string Icon { get; set; } = "";
    public ulong RegTime { get; set; }
    /// <summary>Guild activity (GUILD_INFOS.atp, gates upgrades).</summary>
    public int Atp { get; set; }
    /// <summary>Guild funds (GUILD_INFOS.coins, gate and cost of upgrades).</summary>
    public int Funds { get; set; }
    /// <summary>GuildStateType (Normal 0).</summary>
    public int State { get; set; }
    public int RenameCount { get; set; }
    public bool AutoJoin { get; set; } = true;
    public int JoinLvLimit { get; set; }
    public int AutoJoinLvLimit { get; set; }
    public List<GuildMember> Members { get; set; } = [];
    public List<GuildApplicant> Applicants { get; set; } = [];
    public List<GuildLogEntry> Log { get; set; } = [];
    public ulong NextLogId { get; set; } = 1;
    /// <summary>DayStart of the last day a bot applicant was added (own guild: one per UTC day while below the caps).</summary>
    public ulong LastApplicantDay { get; set; }
}

public sealed class GuildMember
{
    public ulong AvatarId { get; set; }
    /// <summary>GuildMemberType: 0 captain, 1 vice captain, 9 member.</summary>
    public int Type { get; set; } = GuildRules.Member;
    public int Atp { get; set; }
    public ulong JoinTime { get; set; }
}

/// <summary>A bot's join request (own guild only).</summary>
public sealed class GuildApplicant
{
    public ulong AvatarId { get; set; }
    public string ReqInfo { get; set; } = "";
    public ulong Time { get; set; }
}

/// <summary>GuildLog{1 id, 2 type GuildLogType, 3 targetName, 4 extraInfo, 5 createTime, 6 operatorName}; names are
/// resolved when the log is read (from the account or the bot roster).</summary>
public sealed class GuildLogEntry
{
    public ulong Id { get; set; }
    /// <summary>GuildLogType: Create 0, Join 1, Quit 2, Appoint 3, LevelUp 4, Disband 5, Impeach 6.</summary>
    public uint Type { get; set; }
    public ulong OperatorId { get; set; }
    public ulong TargetId { get; set; }
    public int Extra { get; set; }
    public ulong Time { get; set; }
}
