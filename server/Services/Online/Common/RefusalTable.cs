namespace Cnr.Services.Online.Common;

/// <summary>
/// Clean refusals for CommonRequest kinds that the client constructs but that are dead or unreachable offline (design §2
/// "refuse" / "Dead (refusal table)" rows and §3): <c>ErrorCode=1 + &lt;Stem&gt;Response</c> whose value is empty (the
/// response's success field reads its default: isSuccess=false / code=0) or carries one failure code. Every table entry's
/// response has a success-shaped field 1 (an isSuccess bool, or a code/errorCode enum whose Success = 1), so an empty
/// value is a failure the callback handles and its spinner closes. The kinds whose EMPTY response means success or
/// carries state are excluded (<see cref="Excluded"/>): they get real handlers in their feature folders.
/// <para>The table is the registry's fallback: a feature handler that claims one of these kinds wins without any edit
/// here (CommonRegistry). Response class names and failure codes are from the client's message classes.</para>
/// Expected; to be confirmed on a device.
/// </summary>
public sealed class RefusalTable : ICommonHandler
{
    /// <summary>One refused kind: the request class name, the inner failure code written in field 1 (0 = empty value),
    /// the CommonResponse.ErrorCode (1 unless the envelope itself refuses), and why it is refused.</summary>
    public sealed record Entry(string Kind, int FailureCode, int EnvelopeErrorCode, string Why)
    {
        public string ResponseTypeUrl => CommonCodec.ResponseFor(Kind);
    }

    private const string Dead = "dead: no sender reachable on this build";
    private const string Retired = "retired event / config not sent";
    private const string NoSeason = "no ranked battle season offline (R-6 option A)";
    private const string NoEvent = "source event or offer not emulated";
    private const string NoBpShop = "BP exchange shop needs data that is not in the client";
    private const string Off = "feature switched off by default (no extracted table)";
    private const string Removed = "Halloween event removed (no menu assets in this build)";

    private static Entry E(string stem, string why, int failureCode = 0, int envelope = 1) => new(stem + "Request", failureCode, envelope, why);

    /// <summary>Every refused kind (design §2.1, 2.2, 2.4, 2.5, 2.6, 2.8, §3).</summary>
    public static readonly IReadOnlyList<Entry> Entries =
    [
        // §2.1 equip
        E("ActiveAndEquipCustomSkin", "needs a UGC copy of the skin (becomes a grant with UGC CopyShareFile)"),
        E("ReforgeArmor", "no reforge property pool exists in the client", failureCode: 2),          // Code.PropsNotEnough
        // §2.2 weapons
        E("TryEventWeapon", NoEvent),
        E("GetEventWeaponDiscount", NoEvent),
        E("TryMarketSpecialWeapon", NoEvent),
        E("GetEventWeaponAfterEvent", Dead),
        E("SetSlotWeaponSS", Dead),
        E("FreeTryWeaponByAds", Dead),
        E("BuyWeaponSkin", Dead),
        // §2.4 battle pass / season
        E("ReceiveBattleSeasonProgressRewards", NoSeason),
        E("ReceiveBattleSeasonRankRewards", NoSeason),
        E("ExchangeItem", NoBpShop),
        E("RefreshExchangeItems", NoBpShop),
        E("AddBattlePassEnergyPoint", Dead),
        E("WatchBattlePassTaskAds", Dead),
        E("ReceiveBattleSeasonAdsRewards", Dead),
        E("CSO_ReceiveBattleSeasonGift", Dead),
        E("HandbookPurchase", Off),
        E("HandbookReceiveRewards", Off),
        E("HandbookReceiveTask", Off),
        // §2.5 benefit
        E("BuyNewbieItems", "newbie packs are left empty (alias 86 carries none)"),
        E("ReceiveHeroBackGift", "heroBack is not emitted"),
        E("ReceiveCheckinGift", Retired),
        E("TakeWeekendGift", Retired),
        E("TakeWeekendFreeRewards", Retired),
        E("SignInEventVip", Retired),
        E("ReceiveRechargeBenefits", "real-money benefit"),
        E("GetGemBoostRewards", Retired),
        E("ReceiveIapPurchaseGift", "real-money benefit"),
        E("UnlockPaybackEvent", "real-money benefit"),
        E("PaybackReceiveRewards", "real-money benefit"),
        E("WatchAdsOfGiftpackEvent", Retired),
        E("ReceiveWelcomeBackGift", Dead),
        E("MondayGift", Dead),
        E("HomeReward", Dead),
        E("FreeTries", Dead),
        E("ReceiveCostGiftboxRewards", Dead),
        E("UnsafeAddRewards", Dead),
        E("CSO_ReceiveLoginGift", Dead),
        E("TSReceiveNextLoginGift", Dead),
        E("GetEventFreeAssets", Dead),
        E("GetEvent567FreeItem", Dead),
        E("ReceiveDailyFreeGifts", Dead),
        // §2.6 events
        E("RunLightChaser", Retired),
        E("WatchAdsOfLightChaser", Retired),
        E("ExchangeLightChaserPoint", Retired),
        E("MoonLightEventReceiveRewards", Retired),
        E("SlotEventEnergy", Retired),
        E("SlotLuckyMoney", Retired),
        E("RechargeEventEnergy", Retired),
        E("GetEventItemByEnergy", Retired),
        E("PurchaseMoonGift", Retired),
        E("LightEventReceiveTaskRewards", Retired),
        E("ReceiveEventVipTaskRewards", Retired),
        E("ReceiveEventVipSlotCountGift", Retired),
        E("BuyTimeLimitedPromotion", Retired),                                                        // Code.Invalid = 0
        E("LuckySlots", Retired),
        E("SlotSpecialBoss", Retired),
        E("SpecialBossWatchAds", Retired),
        // Halloween "Lantern Wishing" (COCGacha light event) and "Pumpkin Party" (DailyBattle special boss): removed, their
        // ServerSwitches and LoginExtraData 18 / 22 are not sent, so only a stale client call can reach these.
        E("LightEventSlot", Removed),
        E("LightEventReceiveLightedRewards", Removed),
        E("LightEventExchange", Removed),
        E("LightEventDailyExchange", Removed),
        E("SpecialBossReceiveDailyRewards", Removed),
        E("ReceiveTimeLimitedGamesCompletionRewards", Retired),
        E("ReceiveTimeLimitedGamesDailyReward", Retired),
        E("ReceiveElectionRewards", Retired),
        E("SlotCandyTreasureBox", Off, failureCode: 3),                                               // Code.NotInEvent
        // §2.8 guild
        E("GuildSignIn", Dead),
        E("SpringTreeReceiveGuildGiftBox", Dead),
        E("SetGuildBattleTeamMatch", "no guild-war match offline", envelope: 2),                      // envelope refusal
    ];

    /// <summary>Kinds whose empty response is a neutral, valid answer (a count of 0), answered the same way but not
    /// refusals: their response has no success field (design §2.2 / §2.5 dead rows).</summary>
    public static readonly IReadOnlyList<Entry> TypedEmpty =
    [
        E("GetSystemWeaponPlatesLeftCount", Dead),            // {1 count} = 0
        E("QueryAntiAddictionRechargedAmount", Dead),         // {1 rechargedAmount} = 0
    ];

    /// <summary>Kinds that must NEVER be in the table: their empty response means success or carries state (design §1.2).</summary>
    public static readonly IReadOnlySet<string> Excluded = new HashSet<string>(StringComparer.Ordinal)
    {
        "TryRefreshBattlePassTasksRequest", "BattlePassTaskForTimerRequest", "RefreshSpecialOfferCollectionRequest",
        "SetBadgeSlotPriorityRequest", "SetHiddenArmorTypesRequest", "ConsumeBadgeDurabilityRequest",
        "MoonLightEventGetGlobalLightsRequest", "JoinOrCreateGuildBattleTeamRequest", "QuickJoinOrCreateGuildBattleTeamRequest",
        "EnterGuildBattleLobbyRequest", "ExitGuildBattleLobbyRequest", "QuitGuildBattleTeamRequest", "KickGuildBattleTeamRequest",
        "CustomEventInGuildBattleTeamRequest", "SetReadyInGuildBattleTeamRequest", "SetGuildBattleTeamLockRequest",
    };

    private static readonly Dictionary<string, Entry> ByKind = Entries.Concat(TypedEmpty).ToDictionary(e => e.Kind, StringComparer.Ordinal);

    public IEnumerable<string> Kinds => ByKind.Keys;

    public CommonReply? Handle(CommonCtx ctx, string kind, byte[] body)
    {
        if (!ByKind.TryGetValue(kind, out var e)) return null;
        var value = e.FailureCode == 0 ? [] : CommonCodec.Code(e.FailureCode).ToArray();
        bool neutral = TypedEmpty.Contains(e);
        return new CommonReply(e.ResponseTypeUrl, value,
            neutral ? $"empty answer ({e.Why})" : $"refused{(e.FailureCode != 0 ? $" code={e.FailureCode}" : "")}{(e.EnvelopeErrorCode != 1 ? $" ErrorCode={e.EnvelopeErrorCode}" : "")} ({e.Why})")
        {
            ErrorCode = e.EnvelopeErrorCode,
        };
    }
}
