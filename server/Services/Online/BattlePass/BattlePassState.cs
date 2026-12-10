namespace Cnr.Services.Online.BattlePass;

/// <summary>Battle pass, its task collection and the progression side features (online-full.md §3.4).</summary>
public sealed class BattlePassState
{
    public uint SeasonId { get; set; } = 32;
    /// <summary>Start of the ServerSwitches battle-pass window this state belongs to (0 = not stamped yet). When the
    /// window rolls forward (one year later) the season state is reset (<see cref="BattlePassSeeder"/>).</summary>
    public ulong SeasonStart { get; set; }
    /// <summary>Exp; set to OnlineSettings.BattlePassStartExp at migration. Level = Exp / 100 + 1.</summary>
    public uint Exp { get; set; }
    public bool GoldenUnlocked { get; set; }
    public bool UnlockedByNormalPass { get; set; }
    public bool UnlockedByAdvancedPass { get; set; }
    /// <summary>track type (1 Silver, 2 Golden) -> received tier levels.</summary>
    public Dictionary<uint, List<uint>> Received { get; set; } = new();
    public uint MaxExtraGift { get; set; }
    public uint EnergyPoints { get; set; }
    public BattlePassTaskCollectionState Collection { get; set; } = new();
    public HandbookState Handbook { get; set; } = new();
    /// <summary>GameBattleCounter (LoginExtraData 16): game mode -> finished matches, and received counter tiers.</summary>
    public Dictionary<uint, uint> CounterValues { get; set; } = new();
    public Dictionary<uint, List<uint>> CounterReceived { get; set; } = new();
    /// <summary>LevelSpeedUp ("elite training") records (LoginExtraData 26): key 1..4 -> record.</summary>
    public Dictionary<uint, LevelSpeedUpState> LevelSpeedUp { get; set; } = new();
    /// <summary>Growth fund: received level -> gems (AvatarData 30).</summary>
    public Dictionary<uint, uint> GrowthFund { get; set; } = new();
    /// <summary>BanBattleSeasonWeapon votes (harmless store) and the week they were cast.</summary>
    public List<uint> BannedWeaponVotes { get; set; } = [];
    public ulong BannedWeekTime { get; set; }
    /// <summary>CompetitionExtraReward: the match (MatchRecord.Id) whose extra rewards were taken and the ExtraType bits.</summary>
    public ulong ExtraRewardMatchId { get; set; }
    public uint ExtraRewardTypes { get; set; }
}

/// <summary>The battle-pass task collection (daily set, weekly sets, fixed set) and its refresh bookkeeping.</summary>
public sealed class BattlePassTaskCollectionState
{
    /// <summary>DayStart of the day the daily set belongs to (0 = never generated).</summary>
    public ulong DailyTaskRefreshDay { get; set; }
    public List<BattlePassTaskState> Daily { get; set; } = [];
    /// <summary>week index (1-based, from the window start) -> tasks of that week.</summary>
    public Dictionary<uint, List<BattlePassTaskState>> Weekly { get; set; } = new();
    public List<BattlePassTaskState> Fixed { get; set; } = [];
    public ulong WeeklyRefreshDay { get; set; }
    public uint WeeklyRefreshCount { get; set; }
}

public sealed class BattlePassTaskState
{
    public uint TaskId { get; set; }
    /// <summary>TaskGrade: C 1, B 2, A 3, S 4.</summary>
    public uint Grade { get; set; }
    public uint CurrentCount { get; set; }
    public uint TargetCount { get; set; }
    public ulong RefreshDay { get; set; }
    public bool Received { get; set; }

    public bool Complete => CurrentCount >= TargetCount;
}

/// <summary>One LevelSpeedUpRecord: last update (unix seconds), counter and claimed count.</summary>
public sealed class LevelSpeedUpState
{
    public ulong UpdateTime { get; set; }
    public uint Counter { get; set; }
    public uint Received { get; set; }
}

/// <summary>The handbook event (behind OnlineSettings.Handbook).</summary>
public sealed class HandbookState
{
    public bool ExtrasUnlocked { get; set; }
    public uint Exp { get; set; }
    public List<uint> Normals { get; set; } = [];
    public List<uint> Extras { get; set; } = [];
    /// <summary>DayStart of the daily task records below.</summary>
    public ulong DailyStamp { get; set; }
    /// <summary>Daily task key -> progress counter / claimed count (today).</summary>
    public Dictionary<uint, uint> DailyCounters { get; set; } = new();
    public Dictionary<uint, uint> DailyReceived { get; set; } = new();
}
