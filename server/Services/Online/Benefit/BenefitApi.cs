using Cnr.Core;
using Cnr.Services.Account;
using Cnr.Services.Frontend;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Config;
using Cnr.Services.Online.Equip;
using Cnr.Services.Online.Rewards;

namespace Cnr.Services.Online.Benefit;

/// <summary>
/// The <c>/api benefit/*</c> service (package riovox.protocol.benefit.client; design §2.5). The client's BenefitService
/// polls GetWeeklyRetain, GetOfflineRewards and GetDailyTimeRangeRewards at every login (AutoRefreshers), so those three
/// always answer typed. The weekly retain (the new-player 7-day button) runs from the account's RetainStart (DayStart of
/// its migration day) with the client-baked WeeklyRetainConfig table (generated partial; authored fallback). Redemption
/// codes come only from the optional local table (<see cref="OnlineSettings.RedemptionCodes"/>); Anniversary26 / event
/// teams need other players and answer Unavailable / empty. Every call logs one line. Field numbers are from the
/// client's descriptors. Expected; to be confirmed on a device.
/// </summary>
public sealed class BenefitApi
{
    public const string Pkg = "riovox.protocol.benefit.client.";
    /// <summary>Weeks of the first-stage retain (firstStage has 5 weeks; afterwards the home button hides itself).</summary>
    public const int RetainWeeks = 5;

    // ReceiveRedemptionCodeRewardsResponse.ErrorCode
    private const int RedeemSuccess = 1, RedeemUnknownCode = 3, RedeemUsedCode = 4;
    // CreateAnniversary26TeamResponse.Code.Unavailable = 3, JoinAnniversary26TeamResponse.Code.Unavailable = 5,
    // QuitAnniversary26TeamResponse.Code.NotExist = 2, KickAnniversary26TeamResponse.Code.NotExist = 2,
    // SetAnniversary26TeamActivedResponse.Code.PermissionDenied = 2.
    private const int TeamCreateUnavailable = 3, TeamJoinUnavailable = 5, TeamNotExist = 2, TeamPermissionDenied = 2;

    private readonly AccountStore _store;
    private readonly IKbeSessions? _sessions;
    private readonly OnlineServices _online;

    public BenefitApi(AccountStore store, IKbeSessions? sessions, OnlineServices online)
    {
        _store = store;
        _sessions = sessions;
        _online = online;
    }

    public static BenefitApi Register(FrontendService api, AccountStore store, IKbeSessions? sessions, OnlineServices online)
    {
        var h = new BenefitApi(store, sessions, online);
        void R(string method, Func<ApiCall, ApiResult> fn) => api.Register(new ApiHandler("benefit", method, fn));
        R("GetWeeklyRetain", h.GetWeeklyRetain);
        R("ReceiveWeeklyRetainRewards", h.ReceiveWeeklyRetainRewards);
        R("GetOfflineRewards", c => h.Empty(c, "GetOfflineRewardsResponse", "no offline rewards"));
        R("GetDailyTimeRangeRewards", c => h.Empty(c, "GetDailyTimeRangeRewardsResponse", "no daily time-range rewards"));
        R("ReceiveOfflineRewards", c => h.Empty(c, "ReceiveOfflineRewardsResponse", "isSuccess=false (no caller)"));
        R("ReceiveDailyTimeRangeRewards", c => h.Empty(c, "ReceiveDailyTimeRangeRewardsResponse", "isSuccess=false (no caller)"));
        R("ReceiveRedemptionCodeRewards", h.ReceiveRedemptionCode);
        R("GetVideoRecord", h.GetVideoRecord);
        R("SetVideoRecord", h.SetVideoRecord);
        // Teams need other players: creation / join are Unavailable, everything else reads "no team".
        R("CreateAnniversary26Team", c => h.Code(c, "CreateAnniversary26TeamResponse", TeamCreateUnavailable, "Unavailable"));
        R("JoinAnniversary26Team", c => h.Code(c, "JoinAnniversary26TeamResponse", TeamJoinUnavailable, "Unavailable"));
        R("QuitAnniversary26Team", c => h.Code(c, "QuitAnniversary26TeamResponse", TeamNotExist, "NotExist"));
        R("KickAnniversary26Team", c => h.Code(c, "KickAnniversary26TeamResponse", TeamNotExist, "NotExist"));
        R("SetAnniversary26TeamActived", c => h.Code(c, "SetAnniversary26TeamActivedResponse", TeamPermissionDenied, "PermissionDenied"));
        R("GetOwnAnniversary26Team", c => h.Empty(c, "GetOwnAnniversary26TeamResponse", "no team"));
        R("ReceiveAnniversary26TeamReward", c => h.Empty(c, "ReceiveAnniversary26TeamRewardResponse", "no team"));
        R("GetAnniversary26TeamRank", c => h.Empty(c, "GetAnniversary26TeamRankResponse", "no teams"));
        R("GetAnniversary26TeamById", c => h.Empty(c, "GetAnniversary26TeamByIdResponse", "no team"));
        R("GetAnniversary26AvatarRecordById", c => h.Empty(c, "GetAnniversary26AvatarRecordByIdResponse", "no record"));
        return h;
    }

    // ---- weekly retain -------------------------------------------------------------------------------------------

    /// <summary>The current retain week of an account: w = (DayStart(now) - RetainStart) / 7 days.</summary>
    public static (uint Week, ulong Start) RetainWeek(BenefitState b, ulong now)
    {
        ulong origin = b.RetainStart != 0 ? b.RetainStart : Periods.DayStart(now);
        ulong today = Periods.DayStart(now);
        uint w = today > origin ? (uint)((today - origin) / Periods.Week) : 0;
        return (w, origin + w * Periods.Week);
    }

    /// <summary>GetWeeklyRetainResponse fields 1-4 for an account: {1 index = w, 2 startTime = RetainStart + 7d·w,
    /// 3 validTime = startTime, 4 receivedIndices = the day bitmask of week w}. The client reads week = index and
    /// day = min(6, (now - startTime) / 86400) once validTime &lt;= now.</summary>
    public static void WriteRetain(ProtoWriter w, BenefitState b, ulong now)
    {
        var (week, start) = RetainWeek(b, now);
        w.OptVarint(1, week);
        w.OptVarint(2, start);
        w.OptVarint(3, start);
        CommonCodec.WriteInt32(w, 4, (int)b.RetainReceived.GetValueOrDefault(week));
    }

    public ApiResult GetWeeklyRetain(ApiCall c)
    {
        var a = _store.ForApi(c.Token);
        ulong now = Now;
        var w = new ProtoWriter();
        if (a != null)
        {
            var b = Migrated(a).Online.Benefit;
            WriteRetain(w, b, now);
        }
        else WriteRetain(w, new BenefitState { RetainStart = Periods.DayStart(now) }, now);
        Log.Info("api", $"<- benefit/GetWeeklyRetain -> {Hex(w.ToArray())}");
        return ApiResult.Ok(Pkg + "GetWeeklyRetainResponse", w.ToArray());
    }

    /// <summary>The rewards of one retain day: the client-baked firstStage[week] day (PriorityReward groups resolved
    /// against what the account owns), else the authored fallback (grade stones 100 x (day + 1); day 6 adds Grade_A
    /// cores x5).</summary>
    public static List<Reward> RetainRewards(LocalAccount a, uint week, uint day)
    {
        var groups = WeeklyRetain.Day($"firstStage[{week}]", (int)day);
        var list = Grants.Resolve(a, groups).Select(Grants.Normalized).ToList();
        if (list.Count > 0) return list;
        var fb = new List<Reward> { new(RewardEngine.WeaponGradeStone, 100 * (day + 1)) };
        if (day == 6) fb.Add(new Reward(RewardEngine.WeaponGradeCore, 5, 4));
        return fb;
    }

    /// <summary>ReceiveWeeklyRetainRewardsRequest{1 dayIndex, 2 isByAds} -> {1-4 as GetWeeklyRetain after the claim,
    /// 5 isSuccess, 6 receivedRewards}. Refused when the day is ahead of today's, already received, or the retain is
    /// finished (week &gt;= 5); a refusal still carries fields 1-4 so the cached state stays right.</summary>
    public ApiResult ReceiveWeeklyRetainRewards(ApiCall c)
    {
        var req = RequestFields.Parse(c.Request);
        uint day = req?.U32(1) ?? 0;
        bool byAds = req?.Bool(2) ?? false;
        var acc = _store.ForApi(c.Token);
        ulong now = Now;
        AppliedRewards? res = null;
        string why = req == null ? "malformed request" : acc == null ? "no account" : "";
        if (acc != null && req != null)
        {
            var ctx = Ctx(acc.AccountId);
            ctx.Mutate(a =>
            {
                var b = a.Online.Benefit;
                var (week, start) = RetainWeek(b, now);
                // A device clock set before the retain start must not wrap the ulong subtraction (all 7 days claimable).
                ulong ds = Periods.DayStart(now);
                uint today = ds > start ? (uint)Math.Min(6UL, (ds - start) / Periods.Day) : 0;
                uint mask = b.RetainReceived.GetValueOrDefault(week);
                if (week >= RetainWeeks) { why = $"retain finished (week {week})"; return false; }
                if (day > today) { why = $"day {day} is ahead of today ({today})"; return false; }
                if ((mask & (1u << (int)day)) != 0) { why = $"day {day} already received"; return false; }
                var list = RetainRewards(a, week, day);
                if (byAds) list = Grants.Doubled(list);
                b.RetainReceived[week] = mask | (1u << (int)day);
                res = Grants.Apply(ctx, a, list);
                return true;
            });
            acc = _store.Get(acc.AccountId) ?? acc;
        }
        var w = new ProtoWriter();
        WriteRetain(w, acc?.Online.Benefit ?? new BenefitState { RetainStart = Periods.DayStart(now) }, now);
        if (res != null)
        {
            w.VarintField(5, 1);
            CommonCodec.WriteRewards(w, 6, res.Granted);
            Send(acc!.AccountId, res.Before.Concat(res.After).ToList());
            Log.Info("api", $"<- benefit/ReceiveWeeklyRetainRewards(day={day}, byAds={byAds}) -> isSuccess, rewards [{string.Join(" ", res.Granted)}]");
        }
        else Log.Info("api", $"<- benefit/ReceiveWeeklyRetainRewards(day={day}, byAds={byAds}) -> isSuccess=false ({why})");
        return ApiResult.Ok(Pkg + "ReceiveWeeklyRetainRewardsResponse", w.ToArray());
    }

    // ---- redemption codes, video record ----------------------------------------------------------------------------

    /// <summary>ReceiveRedemptionCodeRewardsRequest{1 type, 2 code, 3 channel} -> {1 errorCode, 2 rewards}: UnknownCode (3)
    /// unless the code is in the local table (<see cref="OnlineSettings.RedemptionCodes"/>): then Success with its
    /// rewards (applied by the reward engine; the client adds them itself), once per account (UsedCode 4).</summary>
    public ApiResult ReceiveRedemptionCode(ApiCall c)
    {
        var req = RequestFields.Parse(c.Request);
        string code = (req?.Str(2) ?? "").Trim();
        var acc = _store.ForApi(c.Token);
        int result = RedeemUnknownCode;
        AppliedRewards? res = null;
        if (acc != null && code.Length > 0 && _online.Settings.RedemptionCodes.TryGetValue(code, out var text))
        {
            var rewards = ParseRewards(text);
            var ctx = Ctx(acc.AccountId);
            ctx.Mutate(a =>
            {
                var used = a.Online.Benefit.RedeemedCodes;
                if (used.Contains(code, StringComparer.Ordinal)) { result = RedeemUsedCode; return false; }
                used.Add(code);
                res = Grants.Apply(ctx, a, rewards);
                result = RedeemSuccess;
                return true;
            });
        }
        var w = new ProtoWriter();
        CommonCodec.WriteInt32(w, 1, result);
        if (res != null)
        {
            CommonCodec.WriteRewards(w, 2, res.Granted);
            Send(acc!.AccountId, res.Before.Concat(res.After).ToList());
        }
        Log.Info("api", $"<- benefit/ReceiveRedemptionCodeRewards(code={code.Length} chars) -> errorCode {result}");
        return ApiResult.Ok(Pkg + "ReceiveRedemptionCodeRewardsResponse", w.ToArray());
    }

    /// <summary>A local redemption code's reward text: rewards separated by ';', each "type,num[,itemId[,level]]"
    /// (PropsType numbers). Malformed entries are skipped.</summary>
    public static List<Reward> ParseRewards(string text)
    {
        var list = new List<Reward>();
        foreach (var part in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var n = part.Split(',', StringSplitOptions.TrimEntries);
            var v = new uint[4];
            bool ok = n.Length is >= 2 and <= 4;
            for (int i = 0; ok && i < n.Length; i++) ok = uint.TryParse(n[i], out v[i]);
            if (ok && v[0] != 0) list.Add(new Reward(v[0], v[1], v[2], v[3]));
        }
        return list;
    }

    public ApiResult GetVideoRecord(ApiCall c)
    {
        var a = _store.ForApi(c.Token);
        var w = new ProtoWriter();
        string url = a?.Online.Benefit.VideoRecord ?? "";
        if (url.Length > 0) w.LenField(1, System.Text.Encoding.UTF8.GetBytes(url));
        Log.Info("api", $"<- benefit/GetVideoRecord -> url {url.Length} chars");
        return ApiResult.Ok(Pkg + "GetVideoRecordResponse", w.ToArray());
    }

    public ApiResult SetVideoRecord(ApiCall c)
    {
        var req = RequestFields.Parse(c.Request);
        string url = req?.Str(1) ?? "";
        if (url.Length > 2048) url = url[..2048];
        var a = _store.ForApi(c.Token);
        if (a != null && req != null) Ctx(a.AccountId).Mutate(x => { x.Online.Benefit.VideoRecord = url; return true; });
        Log.Info("api", $"<- benefit/SetVideoRecord(url {url.Length} chars) -> isSuccess=true");
        return ApiResult.Ok(Pkg + "SetVideoRecordResponse", CommonCodec.OkBytes());
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------

    private ApiResult Empty(ApiCall c, string response, string what)
    {
        Log.Info("api", $"<- {c.Service}/{c.Method} -> {what}");
        return ApiResult.Ok(Pkg + response, []);
    }

    private ApiResult Code(ApiCall c, string response, int code, string name)
    {
        Log.Info("api", $"<- {c.Service}/{c.Method} -> code {code} {name} (no other players offline)");
        return ApiResult.Ok(Pkg + response, CommonCodec.Code(code).ToArray());
    }

    private ulong Now => Periods.Unix(_store.Clock.Now);

    private CommonCtx Ctx(ulong accountId) => new(accountId, _store, _store.Clock, _online.Config, _online.Settings);

    /// <summary>The account after its migration (an /api call can come before the world login of a fresh save).</summary>
    private LocalAccount Migrated(LocalAccount a)
    {
        if (a.Online.SchemaVersion >= OnlineMigration.Current) return a;
        Ctx(a.AccountId).Mutate(_ => false);
        return _store.Get(a.AccountId) ?? a;
    }

    private void Send(ulong accountId, List<KbePush> pushes)
    {
        if (_sessions == null || pushes.Count == 0) return;
        var sessions = _sessions;
        _ = Task.Run(async () =>
        {
            try { await OnlinePush.TrySend(sessions, accountId, pushes); }
            catch (Exception e) { Log.Warn("api", $"benefit push failed: {e.Message}"); }
        });
    }

    private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();
}
