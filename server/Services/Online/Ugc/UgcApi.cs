using Cnr.Core;
using Cnr.Services.Account;
using Cnr.Services.Frontend;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Equip;
using Cnr.Services.Online.Rewards;

namespace Cnr.Services.Online.Ugc;

/// <summary>
/// The <c>/api ugc/*</c> service (package riovox.protocol.ugc.client; design §2.9, onl_ugc with its verifier
/// corrections). Every UGC wrapper in the client tests APIResponse Success and then the response's own field: an
/// ErrorCode enum whose 0 = SUCCESS, or an isSuccess bool. So the all-defaults fallback reads as success with null
/// sub-messages, which is a NullReferenceException for AddUserFile / CopyShareFile / CopyShadowFile; here they always
/// carry the file. Offline there are no other players: the "community" is the player's own shares (a local gallery),
/// reviews pass at once (checkStatus Checked 2, checkResult ""), ranks show the player's own row or nothing, and
/// elections / reviewer tools answer "not in an election" / "not a checker". Content bytes live in
/// <see cref="UgcStore"/>, the index in <see cref="UgcIndexRef"/>. SetUserIcon / SetGuildIcon stay in
/// ProfileApiHandlers. Every call logs one line. Expected; to be confirmed on a device (the editors themselves also
/// need the ff_late asset pack, a separate track).
/// </summary>
public sealed class UgcApi
{
    public const string Pkg = UgcCodec.Pkg;

    // AddUserFileResponse.ErrorCode
    public const int AddAvatarOffline = 1, AddQuantityLimited = 2, AddInvalidType = 3;
    // CopyShareFileResponse / CopyShadowFileResponse.ErrorCode
    public const int CopyTargetInvalid = 1, CopyQuantityLimited = 5, CopyInvalidType = 6;
    // AddOrUpdateShareFileResponse.ErrorCode
    public const int ShareNotPermitted = 1, ShareFileNotExist = 2;
    // CancelShareFileResponse.ErrorCode
    public const int CancelFileNotExist = 1, CancelNotSharing = 2;
    // AddUserFollowResponse.ErrorCode
    public const int FollowNotPermitted = 1, FollowTargetNotExist = 2;
    // AddRecommendResponse.ErrorCode
    public const int RecommendTargetNotExists = 1;
    // AddShadowFileResponse.ErrorCode
    public const int ShadowFileNotExist = 1;
    // BuySuitResponse.ErrorCode
    public const int BuySuitTargetInvalid = 1;
    // Get/Like/UnlikeElectionItem ErrorCode.NOT_IN_ELECTION
    public const int NotInElection = 1;
    /// <summary>CheckStatus.Checked: the instant review pass (cosmetic on this build, onl_ugc verifier corr. 1).</summary>
    public const int Checked = 2;
    /// <summary>RankType values that order the local gallery (Hot 1, Rating 2, New 3, Download 5, PlayerRecommendation 6);
    /// the official / election / coupon boards are empty offline.</summary>
    private static readonly int[] LocalRanks = [1, 2, 3, 5, 6];

    private readonly AccountStore _store;
    private readonly OnlineServices _online;
    private readonly UgcStore _blobs;

    public UgcApi(AccountStore store, OnlineServices online, UgcStore blobs)
    {
        _store = store;
        _online = online;
        _blobs = blobs;
    }

    public static UgcApi Register(FrontendService api, AccountStore store, OnlineServices online, UgcStore blobs)
    {
        var h = new UgcApi(store, online, blobs);
        void R(string method, Func<ApiCall, ApiResult> fn) => api.Register(new ApiHandler("ugc", method, fn));
        // own files
        R("AddUserFile", h.AddUserFile);
        R("ModUserFile", h.ModUserFile);
        R("DelUserFile", h.DelUserFile);
        R("GetUserFile", h.GetUserFile);
        R("CheckUserFilesState", h.CheckUserFilesState);
        R("AddCheckContents", h.AddCheckContents);
        R("CancelCheckUserFile", h.CancelCheckUserFile);
        R("RemoveCheckResult", h.RemoveCheckResult);
        R("SuspectUserFile", h.SuspectUserFile);
        R("UpdateUserFileStatistics", c => h.Success(c, "UpdateUserFileStatisticsResponse", "accepted and dropped"));
        R("UpdateSuitScreenShot", c => h.Success(c, "UpdateSuitScreenShotResponse", "accepted"));
        // sharing (local gallery)
        R("AddOrUpdateShareFile", h.AddOrUpdateShareFile);
        R("CancelShareFile", h.CancelShareFile);
        R("SearchShareFile", h.SearchShareFile);
        R("GetShareFile", h.GetShareFile);
        R("GetShareFileRank", h.GetShareFileRank);
        R("GetShareFileBySystemTags", h.GetShareFileBySystemTags);
        R("GetShareFileVersionInfo", h.GetShareFileVersionInfo);
        R("CopyShareFile", h.CopyShareFile);
        R("BatchDownloadShareFiles", h.BatchDownloadShareFiles);
        R("RateShareFile", h.RateShareFile);
        R("GetRateDetails", h.GetRateDetails);
        R("ViewShareFile", h.ViewShareFile);
        R("GetShareFileCounter", h.GetShareFileCounter);
        R("GetUserSharedInfo", h.GetUserSharedInfo);
        R("CheckIfInBlacklist", c => h.Empty(c, "CheckIfInBlacklistResponse", "nothing blacklisted"));
        R("AddRecommend", h.AddRecommend);
        R("DelRecommend", h.DelRecommend);
        R("GetRecommendLikes", h.GetRecommendLikes);
        R("GetRecommends", h.GetRecommends);
        R("GetSystemRecommends", c => h.Empty(c, "GetSystemRecommendsResponse", "no official maps offline"));
        // follows, users, ranks
        R("AddUserFollow", h.AddUserFollow);
        R("DelUserFollow", h.DelUserFollow);
        R("GetUserFollow", h.GetUserFollow);
        R("GetUserInfoByIds", h.GetUserInfoByIds);
        R("GetUserRank", h.GetUserRank);
        R("GetCreatorRank", h.GetCreatorRank);
        // rewards
        R("GetRewardScore", h.GetRewardScore);
        R("TakeReward", c => h.Empty(c, "TakeRewardResponse", "isSuccess=false (no reward due offline)"));
        R("AutoTakeRewardHint", h.AutoTakeRewardHint);
        R("GetCouponTracer", c => h.Success(c, "GetCouponTracerResponse", "isSuccess, zeros"));
        R("HintLogin", c => h.Empty(c, "HintLoginResponse", "{}"));
        // suits
        R("MakeSuit", h.MakeSuit);
        R("DropSuit", h.DropSuit);
        R("BuySuit", c => h.Code(c, "BuySuitResponse", BuySuitTargetInvalid, "TARGET_FILE_INVALID (no other players' suits)"));
        // custom-mode rooms (shadow files)
        R("AddShadowFile", h.AddShadowFile);
        R("CopyShadowFile", h.CopyShadowFile);
        R("GetShadowRank", h.GetShadowRank);
        R("JoinGameRecord", c => h.Success(c, "JoinGameRecordResponse", "accepted"));
        R("UpdateCustomModeScore", c => h.Success(c, "UpdateCustomModeScoreResponse", "accepted"));
        // battle-season maps, elections, reviewer tools, complaints
        R("GetBattleSeasonMapStatus", h.GetBattleSeasonMapStatus);
        R("GetBattleSeasonMapCandidates", h.GetBattleSeasonMapCandidates);
        R("VoteBattleSeasonMap", h.VoteBattleSeasonMap);
        R("ScoreBattleSeasonMaps", h.ScoreBattleSeasonMaps);
        R("GetShowBattleSeasonMap", c => h.Empty(c, "GetShowBattleSeasonMapResponse", "no show map"));
        R("RuleOutBattleSeasonMap", c => h.Success(c, "RuleOutBattleSeasonMapResponse", "accepted"));
        R("GetElectionLikes", c => h.Code(c, "GetElectionLikesResponse", NotInElection, "NOT_IN_ELECTION"));
        R("LikeElectionItem", c => h.Code(c, "LikeElectionItemResponse", NotInElection, "NOT_IN_ELECTION"));
        R("UnlikeElectionItem", c => h.Code(c, "UnlikeElectionItemResponse", NotInElection, "NOT_IN_ELECTION"));
        R("LookUpIfContentChecker", c => h.Empty(c, "LookUpIfContentCheckerResponse", "isChecker=false"));
        R("GetCheckContents", c => h.Empty(c, "GetCheckContentsResponse", "isChecker=false"));
        R("Complaint", h.Complaint);
        R("Confess", c => h.Success(c, "ConfessResponse", "accepted and dropped"));
        return h;
    }

    // ---- own files ---------------------------------------------------------------------------------------------------

    /// <summary>AddUserFileRequest{1 type, 2 content, 3 initProperty, 4 index} -&gt; {1 errorCode (SUCCESS 0 omitted),
    /// 2 file UserFileData, 3 property = initProperty}. The index is the requested one when free, else the next counter
    /// value. QUANTITY_LIMITED (2) at the slot limit or for an initProperty over <see cref="UgcRules.MaxPropertyBytes"/>
    /// (it would ride in every login frame), INVALID_TYPE (3) for an unknown type.</summary>
    public ApiResult AddUserFile(ApiCall c)
    {
        var req = RequestFields.Parse(c.Request);
        uint type = req?.U32(1) ?? 0, requested = req?.U32(4) ?? 0;
        byte[] content = Bytes(req, 2), init = Bytes(req, 3);
        var acc = Account(c);
        if (req == null || acc == null) return Code(c, "AddUserFileResponse", AddAvatarOffline, req == null ? "malformed request" : "no account");
        if (!UgcRules.IsValidType(type)) return Code(c, "AddUserFileResponse", AddInvalidType, $"type {type}");
        if (init.Length > UgcRules.MaxPropertyBytes)
            return Code(c, "AddUserFileResponse", AddQuantityLimited, $"type {type}: initProperty {init.Length} B over {UgcRules.MaxPropertyBytes} B");
        ulong now = Now;
        UgcFile? made = null;
        int limit = 0, count = 0;
        Ctx(acc.AccountId).Mutate(a =>
        {
            var u = a.Online.Ugc;
            limit = UgcRules.Limit(a, type);
            count = u.Files.Count(f => f.Type == type);
            if (count >= limit) return false;
            made = new UgcFile
            {
                Type = type,
                Index = UgcRules.TakeIndex(u, type, requested),
                CreateTime = now,
                UpdateTime = now,
                Property = init,
            };
            SetContent(made, content);
            u.Files.Add(made);
            return true;
        });
        if (made == null) return Code(c, "AddUserFileResponse", AddQuantityLimited, $"type {type}: {count} of {limit} slots used");
        if (content.Length > 0) _blobs.Write(UgcStore.FilePath(acc.AvatarId, type, made.Index), content);
        var w = new ProtoWriter();
        w.LenField(2, UgcCodec.UserFileData(acc.AvatarId, made));
        w.LenField(3, init);
        return Reply(c, "AddUserFileResponse", w, $"file ({type},{made.Index}) created, {content.Length} B, md5 '{made.Md5}'");
    }

    /// <summary>ModUserFileRequest{1 type, 2 index, 3 content, 4 forceKeepCheckStatus} -&gt; {1 isSuccess, 2 md5, 3 updateTime,
    /// 4 size}. The review state resets unless forceKeep (as the client does locally). isSuccess=false for an unknown file.</summary>
    public ApiResult ModUserFile(ApiCall c)
    {
        var req = RequestFields.Parse(c.Request);
        uint type = req?.U32(1) ?? 0, index = req?.U32(2) ?? 0;
        byte[] content = Bytes(req, 3);
        bool keep = req?.Bool(4) ?? false;
        var acc = Account(c);
        if (req == null || acc == null) return Empty(c, "ModUserFileResponse", "isSuccess=false: " + (req == null ? "malformed request" : "no account"));
        ulong now = Now;
        UgcFile? f = null;
        Ctx(acc.AccountId).Mutate(a =>
        {
            var u = a.Online.Ugc;
            f = UgcRules.Find(u, type, index);
            if (f == null) return false;
            SetContent(f, content);
            f.UpdateTime = now;
            if (!keep) { f.CheckStatus = 0; f.CheckResult = ""; if (f.ShareId != 0) f.IsShareUpdatable = true; }
            if (type == UgcRules.UserIcon && a.IconId == -(long)index) u.UserIconMd5 = f.RawMd5;
            if (type == UgcRules.GuildIcon && a.Online.Guild is { } g && g.IconId == -(long)index) g.Icon = f.RawMd5;
            return true;
        });
        if (f == null) return Empty(c, "ModUserFileResponse", $"isSuccess=false: no file ({type},{index})");
        var path = UgcStore.FilePath(acc.AvatarId, type, index);
        if (content.Length > 0) _blobs.Write(path, content); else _blobs.Delete(path);
        var w = CommonCodec.Ok();
        w.OptString(2, f.Md5);
        w.OptInt32(3, (int)f.UpdateTime);
        w.OptInt32(4, f.Size);
        return Reply(c, "ModUserFileResponse", w, $"file ({type},{index}) saved, {content.Length} B, md5 '{f.Md5}'");
    }

    /// <summary>DelUserFileRequest{1 type, 2 index, ...} -&gt; {1 isSuccess, 3 rewards (always written, empty)}. The file
    /// and its content go; its shares stay in the gallery. Idempotent (an unknown file also answers isSuccess).</summary>
    public ApiResult DelUserFile(ApiCall c)
    {
        var req = RequestFields.Parse(c.Request);
        uint type = req?.U32(1) ?? 0, index = req?.U32(2) ?? 0;
        var acc = Account(c);
        bool removed = false;
        if (req != null && acc != null)
        {
            Ctx(acc.AccountId).Mutate(a =>
            {
                removed = a.Online.Ugc.Files.RemoveAll(f => f.Type == type && f.Index == index) > 0;
                return removed;
            });
            if (removed) _blobs.Delete(UgcStore.FilePath(acc.AvatarId, type, index));
        }
        var w = CommonCodec.Ok();
        CommonCodec.WriteRewards(w, 3, []);
        return Reply(c, "DelUserFileResponse", w, removed ? $"file ({type},{index}) deleted" : $"no file ({type},{index}); isSuccess anyway");
    }

    /// <summary>GetUserFileRequest{1 isFindAll, 2 type, 3 fileIndex, 4 count} -&gt; {1 hasMore=false, 2 files}: every file of
    /// the type, or the one index when !isFindAll and fileIndex &gt; 0 (the login self-heal after a reinstall).</summary>
    public ApiResult GetUserFile(ApiCall c)
    {
        var req = RequestFields.Parse(c.Request);
        bool all = req?.Bool(1) ?? true;
        uint type = req?.U32(2) ?? 0, index = req?.U32(3) ?? 0;
        var acc = Account(c);
        var w = new ProtoWriter();
        int n = 0;
        if (acc != null)
            foreach (var f in acc.Online.Ugc.Files.Where(f => f.Type == type && (all || index == 0 || f.Index == index)).OrderBy(f => f.Index))
            {
                w.LenField(2, UgcCodec.UserFileData(acc.AvatarId, f));
                n++;
            }
        return Reply(c, "GetUserFileResponse", w, $"type {type}: {n} file(s)");
    }

    /// <summary>CheckUserFilesStateRequest{1 checkFiles map&lt;int32 type, CheckIndexes{1 indexes}&gt;} -&gt; {1 results
    /// map&lt;int32, CheckResults{1 rep CheckResult{1 index, 2 isShareUpdatable, 3 shareId, 4 shareVersion, 5 description,
    /// 6 checkStatus, 7 checkResult}}&gt;}: the stored state of every requested file that exists.</summary>
    public ApiResult CheckUserFilesState(ApiCall c)
    {
        var acc = Account(c);
        var w = new ProtoWriter();
        int n = 0;
        if (acc != null && TryMap(c.Request, 1) is { } entries)
            foreach (var (key, value) in entries)
            {
                List<uint> indexes;
                try { indexes = RequestFields.Parse(value)?.TryU32s(1) ?? []; }
                catch (FormatException) { indexes = []; }
                var results = new ProtoWriter();
                foreach (var i in indexes)
                {
                    if (UgcRules.Find(acc.Online.Ugc, (uint)key, i) is not { } f) continue;
                    var r = new ProtoWriter();
                    r.OptVarint(1, f.Index);
                    r.OptBool(2, f.IsShareUpdatable);
                    r.OptVarint(3, f.ShareId);
                    r.OptVarint(4, f.ShareVersion);
                    r.OptString(5, f.Description);
                    r.OptInt32(6, f.CheckStatus);
                    r.OptString(7, f.CheckResult);
                    results.LenField(1, r.ToArray());
                    n++;
                }
                var entry = new ProtoWriter();
                CommonCodec.WriteInt32Always(entry, 1, key);
                entry.LenField(2, results.ToArray());
                w.LenField(1, entry.ToArray());
            }
        return Reply(c, "CheckUserFilesStateResponse", w, $"{n} file state(s)");
    }

    /// <summary>AddCheckContentsRequest{1 type, 2 index} -&gt; isSuccess; the review passes at once (Checked, "").</summary>
    public ApiResult AddCheckContents(ApiCall c)
    {
        var (type, index, f) = EditFile(c, f => { f.CheckStatus = Checked; f.CheckResult = ""; });
        return f == null ? Empty(c, "AddCheckContentsResponse", $"isSuccess=false: no file ({type},{index})")
                         : Reply(c, "AddCheckContentsResponse", CommonCodec.Ok(), $"file ({type},{index}) checked (instant pass)");
    }

    /// <summary>CancelCheckUserFileRequest{1 type, 2 index} -&gt; {1 checkStatus NotChecked, 2 checkResult "", 4 userFileData}.</summary>
    public ApiResult CancelCheckUserFile(ApiCall c)
    {
        var acc = Account(c);
        var (type, index, f) = EditFile(c, f => { f.CheckStatus = 0; f.CheckResult = ""; });
        var w = new ProtoWriter();
        if (f != null && acc != null) w.LenField(4, UgcCodec.UserFileData(acc.AvatarId, f));
        return Reply(c, "CancelCheckUserFileResponse", w, f == null ? $"no file ({type},{index})" : $"file ({type},{index}) review cancelled");
    }

    /// <summary>RemoveCheckResultRequest{1 fileType, 2 fileIndex} -&gt; {1 isSuccess, 2 isShareUpdatable, 3 shareId,
    /// 4 shareVersion, 5 description, 6 checkStatus, 7 checkResult ""}.</summary>
    public ApiResult RemoveCheckResult(ApiCall c)
    {
        var (type, index, f) = EditFile(c, f => f.CheckResult = "");
        if (f == null) return Empty(c, "RemoveCheckResultResponse", $"isSuccess=false: no file ({type},{index})");
        var w = CommonCodec.Ok();
        w.OptBool(2, f.IsShareUpdatable);
        w.OptVarint(3, f.ShareId);
        w.OptVarint(4, f.ShareVersion);
        w.OptString(5, f.Description);
        w.OptInt32(6, f.CheckStatus);
        return Reply(c, "RemoveCheckResultResponse", w, $"file ({type},{index}) check result cleared");
    }

    public ApiResult SuspectUserFile(ApiCall c)
    {
        var req = RequestFields.Parse(c.Request);
        uint type = req?.U32(1) ?? 0, index = req?.U32(2) ?? 0;
        bool exists = Account(c) is { } a && UgcRules.Find(a.Online.Ugc, type, index) != null;
        var w = new ProtoWriter();
        w.OptBool(1, !exists);
        return Reply(c, "SuspectUserFileResponse", w, $"isNotExists={!exists}");
    }

    // ---- sharing -----------------------------------------------------------------------------------------------------

    /// <summary>AddOrUpdateShareFileRequest{1 type, 2 index, 3 name, 4 editVersion, 5 detail, 6 versionInfo, 7 isShareMould,
    /// 8 screenShot, 10 systemTags, 12 couponPrice} -&gt; {1 errorCode, 2 shareId, 3 versionId}. A new share or the next
    /// version of the file's share; the content and the screenshot are snapshotted (Share/Data, Share/Preview).</summary>
    public ApiResult AddOrUpdateShareFile(ApiCall c)
    {
        var req = RequestFields.Parse(c.Request);
        var acc = Account(c);
        if (req == null || acc == null) return Code(c, "AddOrUpdateShareFileResponse", ShareNotPermitted, req == null ? "malformed request" : "no account");
        uint type = req.U32(1), index = req.U32(2);
        byte[] shot = Bytes(req, 8);
        List<uint> tags = req.TryU32s(10) ?? [];
        ulong now = Now;
        UgcShare? share = null;
        int code = 0;
        Ctx(acc.AccountId).Mutate(a =>
        {
            var u = a.Online.Ugc;
            var f = UgcRules.Find(u, type, index);
            if (f == null) { code = ShareFileNotExist; return false; }
            share = f.ShareId != 0 ? u.Shares.Find(s => s.ShareId == f.ShareId) : null;
            if (share == null)
            {
                if (u.Shares.Count >= UgcRules.MaxShares) { code = ShareNotPermitted; return false; }
                share = new UgcShare { ShareId = UgcRules.ShareId(a.AvatarId, u.NextShareId++), Type = type, Index = index, CreateTime = now };
                u.Shares.Add(share);
            }
            share.Version++;
            share.Name = req.Str(3);
            share.EditVersion = req.Str(4);
            share.Detail = req.Str(5);
            share.IsShareMould = req.Bool(7);
            share.SystemTags = tags;
            share.CouponPrice = req.U32(12);
            share.UpdateTime = now;
            share.Size = f.Size;
            share.Property = UgcRules.Capped(f.Property);
            if (shot.Length > 0) share.PreviewMd5 = UgcHash.Md5Hex(shot);
            share.History.Add(new UgcShareVersion { Version = share.Version, Info = req.Str(6), CreateTime = now });
            if (share.History.Count > UgcRules.MaxHistory) share.History.RemoveAt(0);
            f.ShareId = share.ShareId;
            f.ShareVersion = share.Version;
            f.IsShareUpdatable = false;
            if (f.Name.Length == 0) f.Name = share.Name;
            return true;
        });
        if (share == null) return Code(c, "AddOrUpdateShareFileResponse", code, $"file ({type},{index})");
        _blobs.Copy(UgcStore.FilePath(acc.AvatarId, type, index), UgcStore.SharePath(acc.AvatarId, share.ShareId));
        if (shot.Length > 0) _blobs.Write(UgcStore.PreviewPath(acc.AvatarId, share.ShareId), shot);
        var w = new ProtoWriter();
        w.VarintField(2, share.ShareId);
        w.VarintField(3, share.Version);
        return Reply(c, "AddOrUpdateShareFileResponse", w, $"file ({type},{index}) shared as {share.ShareId} v{share.Version}");
    }

    /// <summary>CancelShareFileRequest{1 type, 2 index} -&gt; {1 errorCode}: the share and its snapshots go.</summary>
    public ApiResult CancelShareFile(ApiCall c)
    {
        var req = RequestFields.Parse(c.Request);
        uint type = req?.U32(1) ?? 0, index = req?.U32(2) ?? 0;
        var acc = Account(c);
        if (acc == null) return Code(c, "CancelShareFileResponse", CancelFileNotExist, "no account");
        int code = 0;
        ulong shareId = 0;
        Ctx(acc.AccountId).Mutate(a =>
        {
            var u = a.Online.Ugc;
            var f = UgcRules.Find(u, type, index);
            if (f == null) { code = CancelFileNotExist; return false; }
            if (f.ShareId == 0) { code = CancelNotSharing; return false; }
            shareId = f.ShareId;
            u.Shares.RemoveAll(s => s.ShareId == shareId);
            foreach (var k in u.Recommended.Where(kv => kv.Value == shareId).Select(kv => kv.Key).ToList()) u.Recommended.Remove(k);
            f.ShareId = 0; f.ShareVersion = 0; f.IsShareUpdatable = false;
            return true;
        });
        if (code != 0) return Code(c, "CancelShareFileResponse", code, $"file ({type},{index})");
        _blobs.Delete(UgcStore.SharePath(acc.AvatarId, shareId));
        _blobs.Delete(UgcStore.PreviewPath(acc.AvatarId, shareId));
        return Reply(c, "CancelShareFileResponse", new ProtoWriter(), $"share {shareId} cancelled");
    }

    /// <summary>SearchShareFileRequest{1 type, 2 subType, 3 keyword, 4 userId, 5 cursorId, 6 count} -&gt; {1 nextCursorId,
    /// 2 files}: the player's own shares of the type whose name contains the keyword (another user id: none), newest
    /// first; cursorId is an offset, 0 when there is no next page.</summary>
    public ApiResult SearchShareFile(ApiCall c)
    {
        var req = RequestFields.Parse(c.Request);
        uint type = req?.U32(1) ?? 0;
        string keyword = req?.Str(3) ?? "";
        ulong user = req?.V(4) ?? 0, cursor = req?.V(5) ?? 0;
        int count = Count(req?.I32(6) ?? 0);
        var acc = Account(c);
        var w = new ProtoWriter();
        int n = 0;
        if (acc != null && (user == 0 || user == acc.AvatarId))
        {
            var list = acc.Online.Ugc.Shares
                .Where(s => (type == 0 || s.Type == type) && (keyword.Length == 0 || s.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(s => s.UpdateTime).ThenByDescending(s => s.ShareId).ToList();
            var page = list.Skip((int)Math.Min(cursor, int.MaxValue)).Take(count).ToList();
            ulong next = cursor + (ulong)page.Count;
            w.OptVarint(1, next < (ulong)list.Count ? next : 0);
            foreach (var s in page) { w.LenField(2, UgcCodec.ShareFileData(acc, s)); n++; }
        }
        return Reply(c, "SearchShareFileResponse", w, $"{n} own share(s)");
    }

    public ApiResult GetShareFile(ApiCall c)
    {
        var ids = U64s(c.Request, 1);
        var acc = Account(c);
        var w = new ProtoWriter();
        int n = 0;
        if (acc != null)
            foreach (var id in ids)
                if (acc.Online.Ugc.Shares.Find(s => s.ShareId == id) is { } s) { w.LenField(1, UgcCodec.ShareFileData(acc, s)); n++; }
        return Reply(c, "GetShareFileResponse", w, $"{n} of {ids.Count} share(s) known");
    }

    /// <summary>GetShareFileRankRequest{1 userfile, 2 rank, 3 subRank, 4 subType, 5 cursorId, 6 count} -&gt; {1 nextCursorId,
    /// 2 files}: the own shares of the type in the board's order; official / election / coupon boards are empty.</summary>
    public ApiResult GetShareFileRank(ApiCall c)
    {
        var req = RequestFields.Parse(c.Request);
        return RankedShares(c, "GetShareFileRankResponse", req?.U32(1) ?? 0, req?.I32(2) ?? 0, req?.I32(5) ?? 0, req?.I32(6) ?? 0, null);
    }

    /// <summary>GetShareFileBySystemTagsRequest{1 userfile, 2 subType, 3 systemTag, 4 rank, 5 cursorId, 6 count}.</summary>
    public ApiResult GetShareFileBySystemTags(ApiCall c)
    {
        var req = RequestFields.Parse(c.Request);
        return RankedShares(c, "GetShareFileBySystemTagsResponse", req?.U32(1) ?? 0, req?.I32(4) ?? 0, req?.I32(5) ?? 0, req?.I32(6) ?? 0, req?.U32(3) ?? 0);
    }

    private ApiResult RankedShares(ApiCall c, string response, uint type, int rank, int cursor, int count, uint? tag)
    {
        var acc = Account(c);
        var w = new ProtoWriter();
        int n = 0;
        if (acc != null && (LocalRanks.Contains(rank) || tag != null))
        {
            var src = acc.Online.Ugc.Shares.Where(s => (type == 0 || s.Type == type) && (tag == null || s.SystemTags.Contains(tag.Value)));
            var list = (rank switch
            {
                2 => src.OrderByDescending(s => s.Reviews == 0 ? 0 : (double)s.ScoreSum / s.Reviews),
                3 => src.OrderByDescending(s => s.CreateTime),
                5 => src.OrderByDescending(s => s.Downloads),
                6 => src.OrderByDescending(s => s.Recommends),
                _ => src.OrderByDescending(UgcCodec.HotScore),
            }).ThenByDescending(s => s.ShareId).ToList();
            int start = Math.Max(0, cursor);
            var page = list.Skip(start).Take(Count(count)).ToList();
            int next = start + page.Count;
            CommonCodec.WriteInt32(w, 1, next < list.Count ? next : 0);
            foreach (var s in page) { w.LenField(2, UgcCodec.ShareFileData(acc, s)); n++; }
        }
        return Reply(c, response, w, $"rank {rank}: {n} own share(s)");
    }

    /// <summary>GetShareFileVersionInfoRequest{1 shareId, 2 isIncreasing, 3 cursorId, 4 count} -&gt; {1 hasMore, 2 rep
    /// ShareFileVersionInfoData{1 version, 2 info, 3 createTime}}.</summary>
    public ApiResult GetShareFileVersionInfo(ApiCall c)
    {
        var req = RequestFields.Parse(c.Request);
        ulong id = req?.V(1) ?? 0;
        bool inc = req?.Bool(2) ?? false;
        int cursor = (int)Math.Min(req?.U32(3) ?? 0, int.MaxValue), count = Count(req?.I32(4) ?? 0);
        var w = new ProtoWriter();
        int n = 0;
        if (Account(c)?.Online.Ugc.Shares.Find(s => s.ShareId == id) is { } share)
        {
            var list = inc ? share.History.OrderBy(h => h.Version).ToList() : share.History.OrderByDescending(h => h.Version).ToList();
            var page = list.Skip(cursor).Take(count).ToList();
            w.OptBool(1, cursor + page.Count < list.Count);
            foreach (var h in page)
            {
                var v = new ProtoWriter();
                v.OptVarint(1, h.Version);
                v.OptString(2, h.Info);
                v.OptInt32(3, (int)h.CreateTime);
                w.LenField(2, v.ToArray());
                n++;
            }
        }
        return Reply(c, "GetShareFileVersionInfoResponse", w, $"share {id}: {n} version(s)");
    }

    /// <summary>CopyShareFileRequest{1 shareId, 2 copyOption, 3 payOption, ...} -&gt; {1 errorCode, 2 file, 3 property,
    /// 4 actualPrice 0}: a new own file from the share snapshot (Downloads + 1). TARGET_FILE_INVALID for an unknown share,
    /// QUANTITY_LIMITED at the slot limit. Never deducts coupons (actualPrice 0).</summary>
    public ApiResult CopyShareFile(ApiCall c)
    {
        var req = RequestFields.Parse(c.Request);
        ulong id = req?.V(1) ?? 0;
        var acc = Account(c);
        if (acc == null) return Code(c, "CopyShareFileResponse", CopyTargetInvalid, "no account");
        var share = acc.Online.Ugc.Shares.Find(s => s.ShareId == id);
        if (share == null) return Code(c, "CopyShareFileResponse", CopyTargetInvalid, $"share {id} unknown (no other players offline)");
        byte[] content = _blobs.Read(UgcStore.SharePath(acc.AvatarId, id)) ?? [];
        return CopyInto(c, "CopyShareFileResponse", acc, share.Type, share.Property, content, share.Name, $"share {id}", a =>
        {
            if (a.Online.Ugc.Shares.Find(s => s.ShareId == id) is { } live) live.Downloads++;
        }, writePrice: true);
    }

    /// <summary>A new own file of <paramref name="type"/> holding <paramref name="content"/> and <paramref name="property"/>
    /// (Copy*File). {1 errorCode, 2 file, 3 property[, 4 actualPrice 0]}.</summary>
    private ApiResult CopyInto(ApiCall c, string response, LocalAccount acc, uint type, byte[] property, byte[] content, string name,
                               string what, Action<LocalAccount> also, bool writePrice)
    {
        if (!UgcRules.IsValidType(type)) return Code(c, response, CopyInvalidType, $"{what}: type {type}");
        if (property.Length > UgcRules.MaxPropertyBytes)
            return Code(c, response, CopyQuantityLimited, $"{what}: property {property.Length} B over {UgcRules.MaxPropertyBytes} B");
        ulong now = Now;
        UgcFile? made = null;
        Ctx(acc.AccountId).Mutate(a =>
        {
            var u = a.Online.Ugc;
            if (u.Files.Count(f => f.Type == type) >= UgcRules.Limit(a, type)) return false;
            made = new UgcFile
            {
                Type = type, Index = UgcRules.TakeIndex(u, type, 0), Name = name, IsDownloaded = true,
                CreateTime = now, UpdateTime = now, Property = property, CheckStatus = Checked,
            };
            SetContent(made, content);
            u.Files.Add(made);
            also(a);
            return true;
        });
        if (made == null) return Code(c, response, CopyQuantityLimited, $"{what}: type {type} slots full");
        if (content.Length > 0) _blobs.Write(UgcStore.FilePath(acc.AvatarId, type, made.Index), content);
        var w = new ProtoWriter();
        w.LenField(2, UgcCodec.UserFileData(acc.AvatarId, made));
        w.LenField(3, property);
        if (writePrice) w.OptVarint(4, 0);
        return Reply(c, response, w, $"{what} copied to file ({type},{made.Index}), {content.Length} B");
    }

    /// <summary>BatchDownloadShareFilesRequest{1 shareIds} -&gt; {1 files map&lt;uint64, bytes&gt;}: the stored (gzip) snapshots.</summary>
    public ApiResult BatchDownloadShareFiles(ApiCall c)
    {
        var ids = U64s(c.Request, 1);
        var acc = Account(c);
        var w = new ProtoWriter();
        int n = 0;
        if (acc != null)
            foreach (var id in ids.Distinct())
            {
                if (acc.Online.Ugc.Shares.All(s => s.ShareId != id) || _blobs.Read(UgcStore.SharePath(acc.AvatarId, id)) is not { } b) continue;
                var e = new ProtoWriter();
                e.VarintField(1, id);
                e.LenField(2, b);
                w.LenField(1, e.ToArray());
                n++;
            }
        return Reply(c, "BatchDownloadShareFilesResponse", w, $"{n} of {ids.Count} snapshot(s)");
    }

    /// <summary>RateShareFileRequest{1 shareId, 2 score} -&gt; isSuccess; the player's one rating per share.</summary>
    public ApiResult RateShareFile(ApiCall c)
    {
        var req = RequestFields.Parse(c.Request);
        ulong id = req?.V(1) ?? 0;
        int score = req?.I32(2) ?? 0;
        var acc = Account(c);
        bool ok = false;
        if (acc != null)
            Ctx(acc.AccountId).Mutate(a =>
            {
                var u = a.Online.Ugc;
                if (u.Shares.Find(s => s.ShareId == id) is not { } s) return false;
                if (u.Rated.TryGetValue(id, out var old)) s.ScoreSum -= old; else s.Reviews++;
                s.ScoreSum += score;
                u.Rated[id] = score;
                return ok = true;
            });
        return ok ? Reply(c, "RateShareFileResponse", CommonCodec.Ok(), $"share {id} rated {score}")
                  : Empty(c, "RateShareFileResponse", $"isSuccess=false: share {id} unknown");
    }

    /// <summary>GetRateDetailsRequest{1 shareId} -&gt; {1 rep RateDetails{1 createTime, 2 creatorId, 3 score}}: the player's row.</summary>
    public ApiResult GetRateDetails(ApiCall c)
    {
        ulong id = RequestFields.Parse(c.Request)?.V(1) ?? 0;
        var acc = Account(c);
        var w = new ProtoWriter();
        if (acc != null && acc.Online.Ugc.Rated.TryGetValue(id, out var score))
        {
            var d = new ProtoWriter();
            d.OptVarint(1, acc.Online.Ugc.Shares.Find(s => s.ShareId == id)?.UpdateTime ?? 0);
            d.OptVarint(2, acc.AvatarId);
            CommonCodec.WriteInt32(d, 3, score);
            w.LenField(1, d.ToArray());
        }
        return Reply(c, "GetRateDetailsResponse", w, $"share {id}");
    }

    public ApiResult ViewShareFile(ApiCall c)
    {
        var ids = U64s(c.Request, 1);
        var acc = Account(c);
        if (acc != null && ids.Count > 0)
            Ctx(acc.AccountId).Mutate(a =>
            {
                bool any = false;
                foreach (var s in a.Online.Ugc.Shares.Where(s => ids.Contains(s.ShareId))) { s.Views++; any = true; }
                return any;
            });
        return Reply(c, "ViewShareFileResponse", CommonCodec.Ok(), $"{ids.Count} view(s)");
    }

    /// <summary>GetShareFileCounterRequest{1 id} -&gt; {1 counters map&lt;uint32, uint32&gt;}: for the player, UserFileType -&gt;
    /// number of own shares (INFERRED key meaning); another id: empty.</summary>
    public ApiResult GetShareFileCounter(ApiCall c)
    {
        ulong id = RequestFields.Parse(c.Request)?.V(1) ?? 0;
        var acc = Account(c);
        var w = new ProtoWriter();
        if (acc != null && (id == 0 || id == acc.AvatarId))
        {
            var counts = acc.Online.Ugc.Shares.GroupBy(s => s.Type).ToDictionary(g => g.Key, g => (uint)g.Count());
            CommonCodec.WriteU32Map(w, 1, counts);
        }
        return Reply(c, "GetShareFileCounterResponse", w, $"id {id}");
    }

    /// <summary>GetUserSharedInfoRequest{1 id} -&gt; {1 rep UserSharedInfo{1 userFileType, 2 index, 3 shareId, 4 shareVersion}}.</summary>
    public ApiResult GetUserSharedInfo(ApiCall c)
    {
        ulong id = RequestFields.Parse(c.Request)?.V(1) ?? 0;
        var acc = Account(c);
        var w = new ProtoWriter();
        if (acc != null && (id == 0 || id == acc.AvatarId))
            foreach (var s in acc.Online.Ugc.Shares.OrderBy(s => s.ShareId))
            {
                var i = new ProtoWriter();
                i.VarintField(1, s.Type);
                i.OptVarint(2, s.Index);
                i.VarintField(3, s.ShareId);
                i.OptVarint(4, s.Version);
                w.LenField(1, i.ToArray());
            }
        return Reply(c, "GetUserSharedInfoResponse", w, $"id {id}");
    }

    /// <summary>AddRecommendRequest{1 shareId} -&gt; {1 errorCode, 2 type}: the player's recommendation for the share's type
    /// (one per type; a new one replaces the old).</summary>
    public ApiResult AddRecommend(ApiCall c)
    {
        ulong id = RequestFields.Parse(c.Request)?.V(1) ?? 0;
        var acc = Account(c);
        uint type = 0;
        if (acc != null)
            Ctx(acc.AccountId).Mutate(a =>
            {
                var u = a.Online.Ugc;
                if (u.Shares.Find(s => s.ShareId == id) is not { } s) return false;
                type = s.Type;
                if (u.Recommended.TryGetValue(type, out var old) && old != id && u.Shares.Find(x => x.ShareId == old) is { } prev && prev.Recommends > 0) prev.Recommends--;
                if (!u.Recommended.TryGetValue(type, out var cur) || cur != id) s.Recommends++;
                u.Recommended[type] = id;
                return true;
            });
        if (type == 0) return Code(c, "AddRecommendResponse", RecommendTargetNotExists, $"share {id} unknown");
        var w = new ProtoWriter();
        w.VarintField(2, type);
        return Reply(c, "AddRecommendResponse", w, $"share {id} recommended for type {type}");
    }

    public ApiResult DelRecommend(ApiCall c)
    {
        ulong id = RequestFields.Parse(c.Request)?.V(1) ?? 0;
        var acc = Account(c);
        if (acc != null)
            Ctx(acc.AccountId).Mutate(a =>
            {
                var u = a.Online.Ugc;
                var keys = u.Recommended.Where(kv => kv.Value == id).Select(kv => kv.Key).ToList();
                foreach (var k in keys) u.Recommended.Remove(k);
                if (keys.Count > 0 && u.Shares.Find(s => s.ShareId == id) is { } s && s.Recommends > 0) s.Recommends--;
                return keys.Count > 0;
            });
        return Reply(c, "DelRecommendResponse", CommonCodec.Ok(), $"share {id} no longer recommended");
    }

    /// <summary>GetRecommendLikes {} -&gt; {1 serverDate, 2 shareIds map&lt;int32 type, uint64&gt;}. serverDate is today's day
    /// start in unix seconds: UgcService.RefreshRecommends clears its cache whenever it differs from
    /// NewUserDataPrefs.GetStartServerTime(0) = now / 86400 * 86400 on this (non-CN) build. Polled at every login.</summary>
    public ApiResult GetRecommendLikes(ApiCall c)
    {
        var acc = Account(c);
        var w = new ProtoWriter();
        CommonCodec.WriteInt32(w, 1, (int)Periods.DayStart(Now));
        if (acc != null)
            foreach (var (type, id) in acc.Online.Ugc.Recommended.OrderBy(kv => kv.Key))
            {
                var e = new ProtoWriter();
                e.VarintField(1, type);
                e.VarintField(2, id);
                w.LenField(2, e.ToArray());
            }
        return Reply(c, "GetRecommendLikesResponse", w, $"{acc?.Online.Ugc.Recommended.Count ?? 0} recommendation(s)");
    }

    /// <summary>GetRecommendsRequest{1 recommendType, 2 userFileType, 3 subType, 4 start, 5 count} -&gt; {1 files}: own
    /// shares of the type, newest first.</summary>
    public ApiResult GetRecommends(ApiCall c)
    {
        var req = RequestFields.Parse(c.Request);
        uint type = req?.U32(2) ?? 0;
        int start = Math.Max(0, req?.I32(4) ?? 0), count = Count(req?.I32(5) ?? 0);
        var acc = Account(c);
        var w = new ProtoWriter();
        int n = 0;
        if (acc != null)
            foreach (var s in acc.Online.Ugc.Shares.Where(s => type == 0 || s.Type == type).OrderByDescending(s => s.CreateTime).Skip(start).Take(count))
            { w.LenField(1, UgcCodec.ShareFileData(acc, s)); n++; }
        return Reply(c, "GetRecommendsResponse", w, $"{n} own share(s)");
    }

    // ---- follows, users, ranks ---------------------------------------------------------------------------------------

    /// <summary>AddUserFollowRequest{1 type (Content 1, Author 2), 2 followId} -&gt; {1 errorCode, 2 follow UserFollowData{1 type,
    /// 2 followId, 3 subType}}: content follows of the player's own shares; following oneself as an author is
    /// NOT_PERMITTED; anything else TARGET_NOT_EXIST.</summary>
    public ApiResult AddUserFollow(ApiCall c)
    {
        var req = RequestFields.Parse(c.Request);
        uint type = req?.U32(1) ?? 0;
        ulong id = req?.V(2) ?? 0;
        var acc = Account(c);
        if (acc == null) return Code(c, "AddUserFollowResponse", FollowTargetNotExist, "no account");
        if (type == 2 && id == acc.AvatarId) return Code(c, "AddUserFollowResponse", FollowNotPermitted, "cannot follow oneself");
        var share = type == 1 ? acc.Online.Ugc.Shares.Find(s => s.ShareId == id) : null;
        if (share == null) return Code(c, "AddUserFollowResponse", FollowTargetNotExist, $"type {type} id {id} unknown");
        var follow = new UgcFollow { Type = type, FollowId = id, SubType = share.Type };
        Ctx(acc.AccountId).Mutate(a =>
        {
            var l = a.Online.Ugc.Follows;
            if (l.Any(f => f.Type == type && f.FollowId == id) || l.Count >= UgcRules.MaxFollows) return false;
            l.Add(follow);
            return true;
        });
        var w = new ProtoWriter();
        w.LenField(2, FollowData(follow));
        return Reply(c, "AddUserFollowResponse", w, $"following share {id}");
    }

    public ApiResult DelUserFollow(ApiCall c)
    {
        var req = RequestFields.Parse(c.Request);
        uint type = req?.U32(1) ?? 0;
        ulong id = req?.V(2) ?? 0;
        if (Account(c) is { } acc)
            Ctx(acc.AccountId).Mutate(a => a.Online.Ugc.Follows.RemoveAll(f => f.Type == type && f.FollowId == id) > 0);
        return Reply(c, "DelUserFollowResponse", CommonCodec.Ok(), $"unfollowed type {type} id {id}");
    }

    /// <summary>GetUserFollowRequest{1 isFindAll, 2 type, 3 followId, 4 count} -&gt; {1 hasMore=false, 2 follows}.</summary>
    public ApiResult GetUserFollow(ApiCall c)
    {
        var req = RequestFields.Parse(c.Request);
        uint type = req?.U32(2) ?? 0;
        var w = new ProtoWriter();
        int n = 0;
        if (Account(c) is { } acc)
            foreach (var f in acc.Online.Ugc.Follows.Where(f => type == 0 || f.Type == type)) { w.LenField(2, FollowData(f)); n++; }
        return Reply(c, "GetUserFollowResponse", w, $"{n} follow(s)");
    }

    private static byte[] FollowData(UgcFollow f)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, f.Type);
        w.OptVarint(2, f.FollowId);
        w.OptVarint(3, f.SubType);
        return w.ToArray();
    }

    /// <summary>GetUserInfoByIdsRequest{1 userIds} -&gt; {1 infos}: the player's UserInfoData (AvatarInfo with the custom icon
    /// MD5); other ids are skipped.</summary>
    public ApiResult GetUserInfoByIds(ApiCall c)
    {
        var ids = U64s(c.Request, 1);
        var acc = Account(c);
        var w = new ProtoWriter();
        bool self = acc != null && ids.Contains(acc.AvatarId);
        if (self) w.LenField(1, UgcCodec.UserInfo(acc!));
        return Reply(c, "GetUserInfoByIdsResponse", w, self ? "own info" : $"{ids.Count} unknown id(s)");
    }

    /// <summary>GetUserRankRequest{1 rankType, 2 cursorId, 3 count} -&gt; {1 infos, 2 nextCursorId 0}: the player's row on the
    /// first page.</summary>
    public ApiResult GetUserRank(ApiCall c)
    {
        var req = RequestFields.Parse(c.Request);
        int cursor = req?.I32(2) ?? 0;
        var acc = Account(c);
        var w = new ProtoWriter();
        if (acc != null && cursor == 0) w.LenField(1, UgcCodec.UserInfo(acc));
        return Reply(c, "GetUserRankResponse", w, acc != null && cursor == 0 ? "own row" : "empty page");
    }

    /// <summary>GetCreatorRankRequest{1 tag "YYYY:MM", 2 userFileType, 3 cursorId, 4 count} -&gt; {1 infos, 2 nextCursorId}: the
    /// player's row when they share that type, else empty.</summary>
    public ApiResult GetCreatorRank(ApiCall c)
    {
        var req = RequestFields.Parse(c.Request);
        uint type = req?.U32(2) ?? 0;
        int cursor = req?.I32(3) ?? 0;
        var acc = Account(c);
        var w = new ProtoWriter();
        bool row = acc != null && cursor == 0 && acc.Online.Ugc.Shares.Any(s => type == 0 || s.Type == type);
        if (row) w.LenField(1, UgcCodec.UserInfo(acc!));
        return Reply(c, "GetCreatorRankResponse", w, row ? "own row" : "empty");
    }

    // ---- rewards -----------------------------------------------------------------------------------------------------

    /// <summary>GetRewardScoreRequest{1 type} -&gt; {1 rep RewardScoreItem{1 type, 2 currentScore, 3 targetScore 0, 4 rewards
    /// (always written, empty)}}: no creator reward ladder exists offline.</summary>
    public ApiResult GetRewardScore(ApiCall c)
    {
        uint type = RequestFields.Parse(c.Request)?.U32(1) ?? 0;
        var acc = Account(c);
        var w = new ProtoWriter();
        if (UgcRules.IsValidType(type))
        {
            var item = new ProtoWriter();
            item.VarintField(1, type);
            item.OptVarint(2, acc?.Online.Ugc.RewardScore ?? 0);
            CommonCodec.WriteRewards(item, 4, []);
            w.LenField(1, item.ToArray());
        }
        return Reply(c, "GetRewardScoreResponse", w, $"type {type}: score {acc?.Online.Ugc.RewardScore ?? 0}, no ladder");
    }

    /// <summary>AutoTakeRewardHintRequest{1 notOwnedIconFrameIds} -&gt; {1 isSuccess, 2 rewards (always written, empty)}: the
    /// creator icon frames are awards of a ladder that does not exist offline. Polled at every login.</summary>
    public ApiResult AutoTakeRewardHint(ApiCall c)
    {
        var w = CommonCodec.Ok();
        CommonCodec.WriteRewards(w, 2, Array.Empty<Reward>());
        return Reply(c, "AutoTakeRewardHintResponse", w, "isSuccess, no rewards");
    }

    // ---- suits -------------------------------------------------------------------------------------------------------

    /// <summary>MakeSuitRequest{1 index, 2 shareIds, 3 preview, 4 name, ...} -&gt; {1 isSuccess, 2 file (type Suit 8),
    /// 3 property SuitProperty{}}.</summary>
    public ApiResult MakeSuit(ApiCall c)
    {
        var req = RequestFields.Parse(c.Request);
        var acc = Account(c);
        if (req == null || acc == null) return Empty(c, "MakeSuitResponse", "isSuccess=false: " + (req == null ? "malformed request" : "no account"));
        ulong now = Now;
        UgcFile? made = null;
        Ctx(acc.AccountId).Mutate(a =>
        {
            var u = a.Online.Ugc;
            if (u.Files.Count(f => f.Type == UgcRules.Suit) >= UgcRules.Limit(a, UgcRules.Suit)) return false;
            made = new UgcFile { Type = UgcRules.Suit, Index = UgcRules.TakeIndex(u, UgcRules.Suit, req.U32(1)), Name = req.Str(4), CreateTime = now, UpdateTime = now };
            u.Files.Add(made);
            return true;
        });
        if (made == null) return Empty(c, "MakeSuitResponse", "isSuccess=false: suit slots full");
        var w = CommonCodec.Ok();
        w.LenField(2, UgcCodec.UserFileData(acc.AvatarId, made));
        w.LenField(3, []);
        return Reply(c, "MakeSuitResponse", w, $"suit {made.Index} made");
    }

    public ApiResult DropSuit(ApiCall c)
    {
        uint index = RequestFields.Parse(c.Request)?.U32(1) ?? 0;
        if (Account(c) is { } acc)
            Ctx(acc.AccountId).Mutate(a => a.Online.Ugc.Files.RemoveAll(f => f.Type == UgcRules.Suit && f.Index == index) > 0);
        return Reply(c, "DropSuitResponse", CommonCodec.Ok(), $"suit {index} dropped");
    }

    // ---- shadow files (custom-mode rooms) ----------------------------------------------------------------------------

    /// <summary>AddShadowFileRequest{1 type, 2 index, 3 name} -&gt; {1 errorCode, 2 shadowId, 3 isDownloadable, 5 property,
    /// 6 contentMd5}: a room snapshot of an own file (Shadow/Data). FILE_NOT_EXIST for an unknown file; the oldest
    /// snapshot goes past <see cref="UgcRules.MaxShadows"/>.</summary>
    public ApiResult AddShadowFile(ApiCall c)
    {
        var req = RequestFields.Parse(c.Request);
        uint type = req?.U32(1) ?? 0, index = req?.U32(2) ?? 0;
        var acc = Account(c);
        if (acc == null) return Code(c, "AddShadowFileResponse", ShadowFileNotExist, "no account");
        ulong now = Now;
        UgcShadow? made = null;
        ulong dropped = 0;
        Ctx(acc.AccountId).Mutate(a =>
        {
            var u = a.Online.Ugc;
            if (UgcRules.Find(u, type, index) is not { } f) return false;
            made = new UgcShadow
            {
                ShadowId = UgcRules.ShadowId(a.AvatarId, u.NextShadowId++), Type = type, Index = index, ShareId = f.ShareId,
                ShareVersion = f.ShareVersion, Name = req?.Str(3) ?? "", ContentMd5 = f.Md5, Size = f.Size, CreateTime = now,
                Property = UgcRules.Capped(f.Property),
            };
            u.Shadows.Add(made);
            if (u.Shadows.Count > UgcRules.MaxShadows) { dropped = u.Shadows[0].ShadowId; u.Shadows.RemoveAt(0); }
            return true;
        });
        if (made == null) return Code(c, "AddShadowFileResponse", ShadowFileNotExist, $"no file ({type},{index})");
        _blobs.Copy(UgcStore.FilePath(acc.AvatarId, type, index), UgcStore.ShadowPath(acc.AvatarId, made.ShadowId));
        if (dropped != 0) _blobs.Delete(UgcStore.ShadowPath(acc.AvatarId, dropped));
        var w = new ProtoWriter();
        w.VarintField(2, made.ShadowId);
        w.OptBool(3, true);
        if (made.Property.Length > 0) w.LenField(5, made.Property);
        w.OptString(6, made.ContentMd5);
        return Reply(c, "AddShadowFileResponse", w, $"file ({type},{index}) -> shadow {made.ShadowId}");
    }

    /// <summary>CopyShadowFileRequest{1 shadowId} -&gt; {1 errorCode, 2 file, 3 property}: a new own file from the snapshot.</summary>
    public ApiResult CopyShadowFile(ApiCall c)
    {
        ulong id = RequestFields.Parse(c.Request)?.V(1) ?? 0;
        var acc = Account(c);
        var shadow = acc?.Online.Ugc.Shadows.Find(s => s.ShadowId == id);
        if (acc == null || shadow == null) return Code(c, "CopyShadowFileResponse", CopyTargetInvalid, $"shadow {id} unknown");
        byte[] content = _blobs.Read(UgcStore.ShadowPath(acc.AvatarId, id)) ?? [];
        return CopyInto(c, "CopyShadowFileResponse", acc, shadow.Type, shadow.Property, content, shadow.Name, $"shadow {id}", _ => { }, writePrice: false);
    }

    /// <summary>GetShadowRankRequest{1 rankType, 2 start, 3 count} -&gt; {1 files}: the own room snapshots, newest first.</summary>
    public ApiResult GetShadowRank(ApiCall c)
    {
        var req = RequestFields.Parse(c.Request);
        int start = Math.Max(0, req?.I32(2) ?? 0), count = Count(req?.I32(3) ?? 0);
        var w = new ProtoWriter();
        int n = 0;
        if (Account(c) is { } acc)
            foreach (var s in acc.Online.Ugc.Shadows.OrderByDescending(s => s.CreateTime).ThenByDescending(s => s.ShadowId).Skip(start).Take(count))
            { w.LenField(1, UgcCodec.ShadowFileData(acc.AvatarId, s)); n++; }
        return Reply(c, "GetShadowRankResponse", w, $"{n} own room map(s)");
    }

    // ---- battle-season maps, complaints ------------------------------------------------------------------------------

    /// <summary>GetBattleSeasonMapStatus {} -&gt; {1 timeFlag = the UGC week number (INFERRED), 2 votedShareIds of this week,
    /// 3 hasScored}. Polled at every login.</summary>
    public ApiResult GetBattleSeasonMapStatus(ApiCall c)
    {
        uint week = UgcRules.WeekFlag(Now);
        var acc = Account(c);
        var w = new ProtoWriter();
        w.OptVarint(1, week);
        var u = acc?.Online.Ugc;
        bool current = u != null && u.VoteWeek == week;
        if (current) foreach (var id in u!.Votes) w.VarintField(2, id);
        w.OptBool(3, current && u!.VoteScored);
        return Reply(c, "GetBattleSeasonMapStatusResponse", w, $"week {week}, {(current ? u!.Votes.Count : 0)} vote(s)");
    }

    /// <summary>GetBattleSeasonMapCandidatesRequest{1 cursorId, 2 count} -&gt; {1 hasMoreData false, 3 files}: the player's
    /// own shared maps.</summary>
    public ApiResult GetBattleSeasonMapCandidates(ApiCall c)
    {
        var w = new ProtoWriter();
        int n = 0;
        if (Account(c) is { } acc)
            foreach (var s in acc.Online.Ugc.Shares.Where(s => s.Type == UgcRules.Map).OrderByDescending(s => s.CreateTime).Take(Count(0)))
            { w.LenField(3, UgcCodec.ShareFileData(acc, s)); n++; }
        return Reply(c, "GetBattleSeasonMapCandidatesResponse", w, $"{n} own map(s)");
    }

    /// <summary>VoteBattleSeasonMapRequest{1 deviceId, 2 shareId} -&gt; isSuccess; persisted for the current week.</summary>
    public ApiResult VoteBattleSeasonMap(ApiCall c)
    {
        ulong id = RequestFields.Parse(c.Request)?.V(2) ?? 0;
        uint week = UgcRules.WeekFlag(Now);
        if (Account(c) is { } acc && id != 0)
            Ctx(acc.AccountId).Mutate(a =>
            {
                var u = a.Online.Ugc;
                if (u.VoteWeek != week) { u.VoteWeek = week; u.Votes.Clear(); u.VoteScored = false; }
                if (u.Votes.Contains(id) || u.Votes.Count >= UgcRules.MaxFollows) return true;
                u.Votes.Add(id);
                return true;
            });
        return Reply(c, "VoteBattleSeasonMapResponse", CommonCodec.Ok(), $"vote {id} (week {week})");
    }

    public ApiResult ScoreBattleSeasonMaps(ApiCall c)
    {
        uint week = UgcRules.WeekFlag(Now);
        if (Account(c) is { } acc)
            Ctx(acc.AccountId).Mutate(a =>
            {
                var u = a.Online.Ugc;
                if (u.VoteWeek != week) { u.VoteWeek = week; u.Votes.Clear(); }
                bool changed = !u.VoteScored;
                u.VoteScored = true;
                return changed;
            });
        return Reply(c, "ScoreBattleSeasonMapsResponse", CommonCodec.Ok(), $"scored (week {week})");
    }

    private long _complaints;

    /// <summary>ComplaintRequest -&gt; {1 isSuccess, 2 complaintId}: accepted and dropped (no reviewers offline).</summary>
    public ApiResult Complaint(ApiCall c)
    {
        var w = CommonCodec.Ok();
        w.VarintField(2, (ulong)Interlocked.Increment(ref _complaints));
        return Reply(c, "ComplaintResponse", w, "accepted and dropped");
    }

    // ---- helpers -----------------------------------------------------------------------------------------------------

    /// <summary>Most rows one page carries (the client asks for 12-50).</summary>
    public const int MaxPage = 50;

    private static int Count(int requested) => requested <= 0 ? MaxPage : Math.Min(requested, MaxPage);

    private static void SetContent(UgcFile f, byte[] content)
    {
        f.HasContent = content.Length > 0;
        f.Size = content.Length;
        f.Md5 = UgcHash.ContentMd5(content);
        f.RawMd5 = content.Length > 0 ? UgcHash.Md5Hex(content) : "";
    }

    /// <summary>Edit the file named by request fields 1 (type) and 2 (index); null when it does not exist.</summary>
    private (uint Type, uint Index, UgcFile? File) EditFile(ApiCall c, Action<UgcFile> edit)
    {
        var req = RequestFields.Parse(c.Request);
        uint type = req?.U32(1) ?? 0, index = req?.U32(2) ?? 0;
        var acc = Account(c);
        UgcFile? found = null;
        if (acc != null && req != null)
            Ctx(acc.AccountId).Mutate(a =>
            {
                if (UgcRules.Find(a.Online.Ugc, type, index) is not { } f) return false;
                edit(f);
                found = f;
                return true;
            });
        return (type, index, found);
    }

    private static byte[] Bytes(RequestFields? req, int field) => req?.All(field).LastOrDefault() ?? [];

    /// <summary>A repeated uint64 field (packed or not); empty on malformed bytes.</summary>
    internal static List<ulong> U64s(byte[] body, int field)
    {
        var r = new List<ulong>();
        try
        {
            foreach (var x in CommonCodec.ReadFields(body))
            {
                if (x.Field != field) continue;
                if (x.Wire == 0) r.Add(x.Varint);
                else if (x.Wire == 2) { var p = new ProtoReader(x.Bytes); while (!p.End) r.Add(p.Varint()); }
            }
        }
        catch (FormatException) { return []; }
        return r;
    }

    /// <summary>The entries of a map&lt;int32, message&gt; field as (key, value bytes); null when malformed.</summary>
    internal static List<(int Key, byte[] Value)>? TryMap(byte[] body, int field)
    {
        try
        {
            var list = new List<(int, byte[])>();
            foreach (var x in CommonCodec.ReadFields(body))
            {
                if (x.Field != field || x.Wire != 2) continue;
                int key = 0; byte[] value = [];
                foreach (var e in CommonCodec.ReadFields(x.Bytes))
                {
                    if (e.Field == 1 && e.Wire == 0) key = unchecked((int)e.Varint);
                    else if (e.Field == 2 && e.Wire == 2) value = e.Bytes;
                }
                list.Add((key, value));
            }
            return list;
        }
        catch (FormatException) { return null; }
    }

    private ulong Now => Periods.Unix(_store.Clock.Now);

    private CommonCtx Ctx(ulong accountId) => new(accountId, _store, _store.Clock, _online.Config, _online.Settings);

    /// <summary>The account of the call after its migration (an /api call can come before the world login).</summary>
    private LocalAccount? Account(ApiCall c)
    {
        var a = _store.ForApi(c.Token);
        if (a == null || a.Online.SchemaVersion >= OnlineMigration.Current) return a;
        Ctx(a.AccountId).Mutate(_ => false);
        return _store.Get(a.AccountId) ?? a;
    }

    private static ApiResult Reply(ApiCall c, string response, ProtoWriter w, string what)
    {
        Log.Info("api", $"<- ugc/{c.Method} -> {what}");
        return ApiResult.Ok(Pkg + response, w.ToArray());
    }

    private ApiResult Empty(ApiCall c, string response, string what) => Reply(c, response, new ProtoWriter(), what);

    private ApiResult Success(ApiCall c, string response, string what) => Reply(c, response, CommonCodec.Ok(), "isSuccess, " + what);

    private ApiResult Code(ApiCall c, string response, int code, string what)
        => Reply(c, response, CommonCodec.Code(code), $"errorCode {code}: {what}");
}
