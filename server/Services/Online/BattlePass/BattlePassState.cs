namespace Cnr.Services.Online.BattlePass;

/// <summary>Battle pass, its task collection and the progression side features (design §2.4).</summary>
public sealed class BattlePassState
{
    public uint SeasonId { get; set; } = 32;
    /// <summary>Exp; set to OnlineSettings.BattlePassStartExp at migration.</summary>
    public uint Exp { get; set; }
    public bool GoldenUnlocked { get; set; }
    /// <summary>track type (1 normal, 2 golden) -> received tier levels.</summary>
    public Dictionary<uint, List<uint>> Received { get; set; } = new();
    public uint MaxExtraGift { get; set; }
    public uint EnergyPoints { get; set; }
    public BattlePassTaskCollectionState Collection { get; set; } = new();
    public HandbookState Handbook { get; set; } = new();
    /// <summary>GameBattleCounter (LoginExtraData 16): game mode -> finished matches, and received counter tiers.</summary>
    public Dictionary<uint, uint> CounterValues { get; set; } = new();
    public Dictionary<uint, List<uint>> CounterReceived { get; set; } = new();
    /// <summary>LevelSpeedUp records (LoginExtraData 26): key -> counter / received.</summary>
    public Dictionary<uint, uint> LevelSpeedUp { get; set; } = new();
    public Dictionary<uint, uint> LevelSpeedUpReceived { get; set; } = new();
    /// <summary>Growth fund: received levels (AvatarData 30).</summary>
    public List<uint> GrowthFundReceived { get; set; } = [];
    /// <summary>BanBattleSeasonWeapon votes (harmless store).</summary>
    public List<uint> BannedWeaponVotes { get; set; } = [];
}

/// <summary>The battle-pass task collection (daily set, weekly sets, fixed set) and its refresh bookkeeping.</summary>
public sealed class BattlePassTaskCollectionState
{
    public ulong DailyTaskRefreshDay { get; set; }
    public List<BattlePassTaskState> Daily { get; set; } = [];
    /// <summary>week index (1-based) -> tasks of that week.</summary>
    public Dictionary<uint, List<BattlePassTaskState>> Weekly { get; set; } = new();
    public List<BattlePassTaskState> Fixed { get; set; } = [];
    public ulong WeeklyRefreshDay { get; set; }
    public uint WeeklyRefreshCount { get; set; }
}

public sealed class BattlePassTaskState
{
    public uint TaskId { get; set; }
    public uint Grade { get; set; }
    public uint CurrentCount { get; set; }
    public uint TargetCount { get; set; }
    public bool Received { get; set; }
}

public sealed class HandbookState
{
    public bool ExtrasUnlocked { get; set; }
    public uint Exp { get; set; }
    public List<uint> Received { get; set; } = [];
    public Dictionary<uint, uint> TaskClaims { get; set; } = new();
}
