using Cnr.Services.Account;
using Cnr.Services.Online.Social;

namespace Cnr.Services.Online.Guild;

/// <summary>
/// Guild constants baked into the client's GuildUtil and windows (onl_guild_social §0, verifier-confirmed byte for byte),
/// the offline NPC guilds, and small helpers over <see cref="GuildState"/>. The daily caps (sign-in 1, coin / gem
/// donations 3 / 10) come from the client's const table at runtime (<see cref="Config.GameConfig.Const"/>).
/// </summary>
public static class GuildRules
{
    // GuildMemberType.
    public const int Captain = 0, Vice = 1, Member = 9;
    // GuildLogType.
    public const uint LogCreate = 0, LogJoin = 1, LogQuit = 2, LogAppoint = 3, LogLevelUp = 4, LogDisband = 5;
    // GuildQuitType (onQuitGuildResult arg 2): 0 normal quit (1 h rejoin punishment), 2 disband.
    public const int QuitNormal = 0, QuitDisband = 2;

    // KBE result codes of the guild replies (GuildCtrl handlers).
    public const int Ok = 200, Failed = -1, NameLengthLimit = -102, NameExist = -103, ViceLimit = -109,
        UpgradeNotSatisfied = -112, LeftPunishment = -115;

    /// <summary>GuildUtil max level (ReqUpgradeGuild refuses at level &gt;= 5).</summary>
    public const int MaxLevel = 5;
    /// <summary>Max members per level 1..5 (GuildUtil table 0x1268290, default 20).</summary>
    public static readonly int[] MemberCap = [20, 25, 35, 50, 100];
    /// <summary>Upgrade from level L (1..4) needs this guild activity (0x1267FF0) ...</summary>
    public static readonly int[] UpgradeAtp = [2000, 9000, 29000, 89000];
    /// <summary>... and these funds, which the upgrade spends (0x1267230; the deduction is INFERRED).</summary>
    public static readonly int[] UpgradeFunds = [24000, 110000, 290000, 900000];
    /// <summary>Name length limit (GuildNotInWindow::OnCreateGuildClicked) and declaration / bulletin bytes kept.</summary>
    public const int NameMaxChars = 24, TextMaxBytes = 256;
    /// <summary>Rejoin punishment after a normal quit (GuildItem::OnJoinBtnClicked: now &lt; lastLeft + 0xE10).</summary>
    public const ulong RejoinPunishment = 3600;
    /// <summary>Supply window: funds = coins x1 + gems x100 (GuildSupplyWindow ctor constants 50/1/1/100).</summary>
    public const int FundsPerGem = 100;
    /// <summary>Sign-in: member and guild activity +10, funds +50 (OnGuildDonateResultShow(100, 10, 50) display).</summary>
    public const int SignInAtp = 10, SignInFunds = 50;
    /// <summary>Donation per time unit: activity +10, funds +200 (b__137_2 math and the result popup).</summary>
    public const int DonateAtp = 10, DonateFunds = 200;
    /// <summary>Guild store item 1 is limited once a day (daily key 10, Avatar::onBuyGuildItemResult).</summary>
    public const uint DailyStoreItem = 1;

    // Server bounds (INFERRED choices).
    public const int MaxLog = 50, MaxApplicants = 20, SeedApplicants = 3;

    /// <summary>Own guild id: <c>0x4700_0000_0000 + avatarId</c> (never collides with the NPC ids).</summary>
    public const ulong OwnBase = 0x4700_0000_0000UL;
    /// <summary>NPC guild n (1..3): <c>0x4700_FFFF_0000 + n</c>.</summary>
    public const ulong NpcBase = 0x4700_FFFF_0000UL;

    public static int Cap(int level) => MemberCap[Math.Clamp(level, 1, MaxLevel) - 1];
    public static int ViceCap(int level) => (level + 1) / 2;   // ceil(level * 0.5) (0x352D020)

    public static GuildMember? Self(LocalAccount a) => a.Online.Guild?.Members.FirstOrDefault(m => m.AvatarId == a.AvatarId);

    /// <summary>The player's GuildMemberType, or -1 when not in a guild.</summary>
    public static int Rank(LocalAccount a) => Self(a)?.Type ?? -1;

    public static bool CanManage(LocalAccount a) => Rank(a) is Captain or Vice;

    public static GuildMember? CaptainOf(GuildState g) => g.Members.FirstOrDefault(m => m.Type == Captain);

    public static string CaptainName(LocalAccount a, GuildState g) => CaptainOf(g) is { } c ? SocialCodec.NameOf(a, c.AvatarId) : "";

    /// <summary>Append a log entry (bounded to <see cref="MaxLog"/>, oldest dropped).</summary>
    public static void AddLog(GuildState g, uint type, ulong operatorId, ulong targetId, ulong now, int extra = 0)
    {
        g.Log.Add(new GuildLogEntry { Id = g.NextLogId++, Type = type, OperatorId = operatorId, TargetId = targetId, Extra = extra, Time = now });
        if (g.Log.Count > MaxLog) g.Log.RemoveRange(0, g.Log.Count - MaxLog);
    }

    /// <summary>Trim to <paramref name="maxBytes"/> UTF-8 bytes without splitting a character.</summary>
    public static string Clamp(string s, int maxBytes) => Kbe.KbeMsg.ClampUtf8(s, maxBytes);

    /// <summary>True when the name is blank or longer than <see cref="NameMaxChars"/> characters.</summary>
    public static bool BadName(string name) => string.IsNullOrWhiteSpace(name) || name.Trim().Length > NameMaxChars;

    // ---- NPC guilds ----------------------------------------------------------------------------------------------------

    private sealed record NpcSpec(string Name, int Level, int FirstBot, int Bots, int Atp, int Funds, string Declaration);

    // Invented neutral names; members are roster bots (the first one is the captain). Auto-join on, no level limit, so
    // the client's local checks before AddGuildReq pass.
    private static readonly NpcSpec[] Npc =
    [
        new("Harbor Watch", 3, 0, 6, 12_000, 50_000, "Casual squad. Everyone is welcome."),
        new("Night Shift", 2, 6, 5, 5_000, 20_000, "We play after dark."),
        new("Blue Sirens", 1, 11, 5, 800, 3_000, "New guild, join and help us grow."),
    ];

    /// <summary>NPC guild registration time (2026-01-01 00:00 UTC; display only).</summary>
    public const ulong NpcRegTime = 1_767_225_600;

    public static int NpcCount => Npc.Length;

    public static bool IsNpc(ulong guildId) => guildId > NpcBase && guildId <= NpcBase + (ulong)Npc.Length;

    public static bool IsNpcName(string name) => Npc.Any(n => string.Equals(n.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>A fresh copy of NPC guild <paramref name="n"/> (1-based), bot members only.</summary>
    public static GuildState NpcGuild(int n)
    {
        var s = Npc[n - 1];
        var g = new GuildState
        {
            GuildId = NpcBase + (ulong)n, Name = s.Name, Level = s.Level, Declaration = s.Declaration, RegTime = NpcRegTime,
            Atp = s.Atp, Funds = s.Funds, AutoJoin = true,
        };
        for (int i = 0; i < s.Bots; i++)
        {
            var bot = BotRoster.All[s.FirstBot + i];
            g.Members.Add(new GuildMember { AvatarId = bot.Id, Type = i == 0 ? Captain : Member, Atp = 100 + 37 * (bot.Index + 1), JoinTime = NpcRegTime });
        }
        return g;
    }

    public static IEnumerable<GuildState> NpcGuilds() => Enumerable.Range(1, Npc.Length).Select(NpcGuild);

    /// <summary>The NPC guild with this id (a fresh copy), or null.</summary>
    public static GuildState? NpcById(ulong guildId) => IsNpc(guildId) ? NpcGuild((int)(guildId - NpcBase)) : null;
}
