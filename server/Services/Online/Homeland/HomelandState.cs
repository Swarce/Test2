namespace Cnr.Services.Online.Homeland;

/// <summary>The HomelandSpace message state (homeland.client, design §2.7) plus the server's bookkeeping.</summary>
public sealed class HomelandState
{
    public bool HasGenerated { get; set; }
    public uint Coins { get; set; }
    public uint Crystals { get; set; }
    /// <summary>homeland prop id -> count.</summary>
    public Dictionary<uint, uint> Props { get; set; } = new();
    /// <summary>rod seqId -> rod.</summary>
    public Dictionary<uint, HomelandRod> Rods { get; set; } = new();
    /// <summary>bait id -> count.</summary>
    public Dictionary<uint, uint> Baits { get; set; } = new();
    /// <summary>fish id -> count.</summary>
    public Dictionary<uint, uint> Fishes { get; set; } = new();
    /// <summary>fish id -> best record.</summary>
    public Dictionary<uint, HomelandFishRecord> FishingRecords { get; set; } = new();
    public uint UsingRodId { get; set; }
    public uint UsingBaitId { get; set; }
    public uint ExchangeWeekTime { get; set; }
    public Dictionary<uint, uint> ExchangedCounters { get; set; } = new();
    public uint NextRodSeq { get; set; } = 1;
    /// <summary>The fish a TryFish drew and CommitFish may take (0 = none).</summary>
    public uint PendingFish { get; set; }
    public ColeeShopState Colee { get; set; } = new();
    /// <summary>HomelandShared weapon rack (AvatarData 36): raw WeaponRackItem messages as sent by the client.</summary>
    public List<byte[]> WeaponRackItems { get; set; } = [];
}

public sealed class HomelandRod
{
    public uint RodId { get; set; }
    public uint Persistance { get; set; }
}

public sealed class HomelandFishRecord
{
    public uint Count { get; set; }
    public float MaxWeight { get; set; }
}

public sealed class ColeeShopState
{
    public string Name { get; set; } = "";
    public bool WelcomeGiftReceived { get; set; }
    public ulong LastFreeGiftDay { get; set; }
    public bool HireFishingUnlocked { get; set; }
    public ulong LastAutoFishDay { get; set; }
    public uint SlotCount { get; set; }
}
