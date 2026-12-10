namespace Cnr.Services.Online.Benefit;

/// <summary>Daily/free rewards, newbie levels, weekly retain, VIPs (design §2.5). The daily caps of the ad and free-gift
/// kinds live in <c>OnlineState.Daily</c> under the client's own dailyLimit keys.</summary>
public sealed class BenefitState
{
    /// <summary>DayStart of the migration day: week 0 of the weekly retain.</summary>
    public ulong RetainStart { get; set; }
    /// <summary>week index -> bitmask of received day indices.</summary>
    public Dictionary<uint, uint> RetainReceived { get; set; } = new();
    /// <summary>Newbie (growth bonus) levels received (alias 86 hasReceived).</summary>
    public List<uint> NewbieReceived { get; set; } = [];
    /// <summary>VIPType -> expire (unix seconds) (AvatarData 17 vips). 2 = Social.</summary>
    public Dictionary<uint, uint> Vips { get; set; } = new();
    /// <summary>ReceiveFreeGifts indices received (LoginExtraData 11).</summary>
    public List<uint> FreeGiftsReceived { get; set; } = [];
    /// <summary>benefit/SetVideoRecord url.</summary>
    public string VideoRecord { get; set; } = "";
    /// <summary>Redemption codes already used.</summary>
    public List<string> RedeemedCodes { get; set; } = [];
    /// <summary>GetCustomSkinEntryReward taken (also records[21]).</summary>
    public bool CustomSkinEntryRewardTaken { get; set; }
    /// <summary>SkipAds requests answered (log / diagnostics only).</summary>
    public uint SkipAdsCount { get; set; }
}
