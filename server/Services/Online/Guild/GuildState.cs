namespace Cnr.Services.Online.Guild;

/// <summary>The one guild record an account holds (own or a copied NPC guild, design §2.8).</summary>
public sealed class GuildState
{
    public ulong GuildId { get; set; }
    public string Name { get; set; } = "";
    public string Declaration { get; set; } = "";
    public string Bulletin { get; set; } = "";
    public int Level { get; set; } = 1;
    public int IconId { get; set; }
    public string Icon { get; set; } = "";
    public ulong RegTime { get; set; }
    public int Atp { get; set; }
    public int Funds { get; set; }
    public int State { get; set; }
    public int RenameCount { get; set; }
    public bool AutoJoin { get; set; } = true;
    public int JoinLvLimit { get; set; }
    public List<GuildMember> Members { get; set; } = [];
    public List<ulong> Applicants { get; set; } = [];
    public List<GuildLogEntry> Log { get; set; } = [];
    public ulong LastApplicantDay { get; set; }
}

public sealed class GuildMember
{
    public ulong AvatarId { get; set; }
    /// <summary>0 captain, 1 vice, 2 member (GuildUtil position type).</summary>
    public int Type { get; set; } = 2;
    public int Atp { get; set; }
    public ulong JoinTime { get; set; }
}

public sealed class GuildLogEntry
{
    public uint Type { get; set; }
    public ulong AvatarId { get; set; }
    public ulong Time { get; set; }
    public string Text { get; set; } = "";
}
