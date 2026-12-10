namespace Cnr.Tests.Workshop;

/// <summary>
/// The request universe the gate is checked against (method names only, from ugcoff_writes §3/§4: the 80
/// ugc.client.SubRequest operations + GetCouponTracer, the dead legacy envelope, and the other /api services).
/// </summary>
internal static class WorkshopNames
{
    /// <summary>The 10 public reads (R-ALLOW) of ugcoff_writes §3.</summary>
    public static readonly string[] ReadAllow =
    [
        "GetShareFileVersionInfo", "GetShareFile", "SearchShareFile", "GetShareFileRank", "GetUserInfoByIds",
        "GetRecommends", "GetShareFileBySystemTags", "CheckIfInBlacklist", "GetSystemRecommends", "GetShadowRank",
    ];

    /// <summary>The 24 reads that are private, privileged or not needed (R-NO).</summary>
    public static readonly string[] ReadNo =
    [
        "GetUserFile", "GetUserFollow", "GetUserFollowRank", "SearchUserInfo", "GetShadowFile", "GetElectionLikes",
        "GetRewardScore", "GetUserRank", "GetElectionLikeList", "GetRecommendLikes", "CheckUserFilesState",
        "LookUpIfContentChecker", "GetElectionRank", "GetShareFilePreCheckRank", "GetShareFilePreCheckMark",
        "GetRateDetails", "GetShareFileCounter", "GetUserSharedInfo", "GetUserFileByChecker", "GetCreatorRank",
        "GetBattleSeasonMapStatus", "GetBattleSeasonMapCandidates", "GetShowBattleSeasonMap", "GetCouponTracer",
    ];

    /// <summary>All 47 writes and hidden writes (W / W?) of ugcoff_writes §3.</summary>
    public static readonly string[] Writes =
    [
        "AddUserFile", "ModUserFile", "DelUserFile", "SuspectUserFile", "AddUserFollow", "DelUserFollow",
        "AddOrUpdateShareFile", "CancelShareFile", "CopyShareFile", "RateShareFile", "ViewShareFile", "AddShadowFile",
        "CopyShadowFile", "Complaint", "SetUserIcon", "SetGuildIcon", "Confess", "JoinElection", "QuitElection",
        "LikeElectionItem", "UnlikeElectionItem", "BatchDownloadShareFiles", "MakeSuit", "DropSuit", "BuySuit",
        "TakeReward", "HintLogin", "AddRecommend", "DelRecommend", "AutoTakeRewardHint", "CancelCheckUserFile",
        "GetCheckContents", "CancelCheckContents", "SubmitCheckResult", "UpdateSuitScreenShot", "RuleOutElectionFile",
        "MarkShareFilePreCheck", "RemoveCheckResult", "UpdateUserFileStatistics", "AddCheckContents", "JoinGameRecord",
        "UnpassUserFileByChecker", "UpdateCustomModeScore", "VoteBattleSeasonMap", "ScoreBattleSeasonMaps",
        "RuleOutBattleSeasonMap", "AddShadowFileByShared",
    ];

    /// <summary>The legacy multiplexed ugc envelope (never used by the client; must never be sendable).</summary>
    public static readonly string[] LegacyEnvelope = ["WebRequest", "SubRequest"];

    public static IEnumerable<string> AllUgc => ReadAllow.Concat(ReadNo).Concat(Writes);

    /// <summary>Other /api services and methods (ugcoff_writes §4), all denied.</summary>
    public static readonly (string Service, string Method)[] OtherApi =
    [
        ("account", "ReqLogin"), ("account", "ReqCreateAccount"), ("account", "ReqRebindAccount"), ("account", "ReqResetPassword"),
        ("account", "ReqBindVaildate"), ("account", "ReqRetrievePassword"), ("account", "IsAccountNameExist"),
        ("account", "ReqAccountData"), ("account", "GetLinkedAccount"), ("account", "LinkAccount"), ("account", "TakeoverAccount"),
        ("account", "GetTransferRights"), ("account", "UpdateTransferRights"), ("account", "BindAntiAddiction"),
        ("account", "UnbindAntiAddiction"), ("account", "BindIdentityCode"),
        ("battle-pass", "GetCurrentSeason"), ("battle-pass", "ReceiveRewards"), ("battle-pass", "UnlockGoldenRewards"),
        ("battle-statistic", "GetSurvivalReward"), ("battle-statistic", "RollbackBattleCheater"),
        ("benefit", "ReceiveRedemptionCodeRewards"), ("benefit", "GetWeeklyRetain"),
        ("bytes-storage", "CreateContent"), ("bytes-storage", "ModifyContent"), ("bytes-storage", "PutContent"),
        ("bytes-storage", "BatchPutContents"), ("bytes-storage", "CheckContent"), ("bytes-storage", "GetCheckContents"),
        ("bytes-storage", "DeleteContent"), ("destroy", "DestroyAccount"), ("dun-163", "Forward"), ("dun-163", "HeartBeat"),
        ("message", "GetMessages"), ("message", "TakeAllRewards"), ("message", "ClearMessages"),
        ("pay", "GenerateOrder"), ("pay", "UploadReceipt"), ("voxpay", "UploadReceipt"), ("push", "UploadDeviceToken"),
        ("rank", "GetRankList"), ("rank", "GetRankRewards"), ("recall", "RecallAvatar"), ("social", "AddFriendReq"),
        ("social", "GetFriendList"), ("third-party", "SendSmsCode"), ("third-party", "UploadVideo"), ("task", "ReceiveTaskRewards"),
        ("api", "Login"), ("api", "UploadAssetsFiles"), ("transfer", "TransferFile"), ("filter", "FilterText"),
        ("user_behaviour", "Punch"), ("ohayoo", "UploadPlayerStatus"), ("chat", "SendMessage"),
    ];
}
