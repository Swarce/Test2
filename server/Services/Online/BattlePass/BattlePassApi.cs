using Cnr.Core;
using Cnr.Services.Account;
using Cnr.Services.Frontend;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Benefit;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Config;
using Cnr.Services.Online.Equip;
using Cnr.Services.Online.Notify;
using Cnr.Services.Online.Rewards;

namespace Cnr.Services.Online.BattlePass;

/// <summary>
/// The <c>/api battle-pass/*</c> service (package riovox.protocol.battle_pass.client; design §2.4). GetCurrentSeason is
/// polled at every login and after every props(41)/props(37) notify: it answers season 32 (the ServerSwitches season)
/// from the persisted state, with dense 90-entry received flags per track. Tier rewards come from the generated
/// <see cref="BattlePassTiers"/> table (fallback: weapon grade stones x100 per tier). The enums differ per response:
/// ReceiveRewards / UnlockGoldenRewards Success = 0 (field 1 left out), UpgradeLevel Success = 1. Every call logs one
/// line; field numbers from the client's descriptors. Expected; to be confirmed on a device.
/// </summary>
public sealed class BattlePassApi
{
    public const string Pkg = "riovox.protocol.battle_pass.client.";
    public const uint Silver = 1, Golden = 2;

    // ReceiveRewardsResponse.ErrorCode: Success 0, HasReceived 1, SeasonClosed 2, NotPermitted 3.
    public const int ReceiveHasReceived = 1, ReceiveNotPermitted = 3;
    // UnlockGoldenRewardsResponse.ErrorCode: Success 0, GoldenRewardsHasUnlocked 2.
    public const int UnlockAlready = 2;
    // UpgradeLevelResponse.ErrorCode: Success 1, TooManyLevelsToAdd 4.
    public const int UpgradeSuccess = 1, UpgradeTooMany = 4;

    private readonly AccountStore _store;
    private readonly IKbeSessions? _sessions;
    private readonly OnlineServices _online;

    public BattlePassApi(AccountStore store, IKbeSessions? sessions, OnlineServices online)
    {
        _store = store;
        _sessions = sessions;
        _online = online;
    }

    public static BattlePassApi Register(FrontendService api, AccountStore store, IKbeSessions? sessions, OnlineServices online)
    {
        var h = new BattlePassApi(store, sessions, online);
        void R(string method, Func<ApiCall, ApiResult> fn) => api.Register(new ApiHandler("battle-pass", method, fn));
        R("GetCurrentSeason", h.GetCurrentSeason);
        R("ReceiveRewards", h.ReceiveRewards);
        R("UnlockGoldenRewards", h.UnlockGoldenRewards);
        R("UpgradeLevel", h.UpgradeLevel);
        R("ReceiveNextExtraGifts", h.ReceiveNextExtraGifts);
        R("SlotBox", h.SlotBox);
        return h;
    }

    /// <summary>SlotBoxRequest -> isSuccess=false: the rerun pools need ConfigNotify 24, which is not in the client.</summary>
    public ApiResult SlotBox(ApiCall c)
    {
        Log.Info("api", "<- battle-pass/SlotBox -> isSuccess=false (rerun pools need config 24, not sent)");
        return ApiResult.Ok(Pkg + "SlotBoxResponse", []);
    }

    // ---- GetCurrentSeason -------------------------------------------------------------------------------------------

    /// <summary>GetCurrentSeasonResponse{1 energyPoints, 2 seasonId, 3 details SeasonSpecificDetails{1 exp,
    /// 2 isGoldenRewardsUnlocked, 3 hasReceivedRewards map&lt;int32 type, ReceivedLevels{1 flags}&gt;, 4
    /// maxUnlockedGoldenRewardLevel, 5 maxReceivedLevelOfExtraGifts, 6 unlockedByNormalPass, 7 unlockedByAdvancedPass}}.</summary>
    public static byte[] Season(BattlePassState bp)
    {
        uint max = Progression.MaxLevel(bp.SeasonId);
        var d = new ProtoWriter();
        d.OptVarint(1, bp.Exp);
        d.OptBool(2, bp.GoldenUnlocked);
        foreach (var type in new[] { Silver, Golden })
        {
            var got = bp.Received.GetValueOrDefault(type) ?? [];
            var flags = new byte[max];
            foreach (var l in got) if (l >= 1 && l <= max) flags[l - 1] = 1;
            var levels = new ProtoWriter();
            levels.LenField(1, flags);                                     // packed repeated bool, one per level
            var e = new ProtoWriter();
            e.VarintField(1, type);
            e.LenField(2, levels.ToArray());
            d.LenField(3, e.ToArray());
        }
        CommonCodec.WriteInt32(d, 4, (int)max);
        d.OptVarint(5, bp.MaxExtraGift);
        d.OptBool(6, bp.UnlockedByNormalPass);
        d.OptBool(7, bp.UnlockedByAdvancedPass);
        var w = new ProtoWriter();
        w.OptVarint(1, bp.EnergyPoints);
        w.OptVarint(2, ServerSwitchesBuilder.BattlePassSeasonId);
        w.LenField(3, d.ToArray());
        return w.ToArray();
    }

    public ApiResult GetCurrentSeason(ApiCall c)
    {
        var a = _store.ForApi(c.Token);
        var bp = a != null ? Migrated(a).Online.BattlePass : new BattlePassState { Exp = _online.Settings.BattlePassStartExp, GoldenUnlocked = _online.Settings.BattlePassPremium };
        var value = Season(bp);
        Log.Info("api", $"<- battle-pass/GetCurrentSeason -> season {ServerSwitchesBuilder.BattlePassSeasonId}, exp {bp.Exp} (level {Progression.Level(bp.Exp)}), golden {bp.GoldenUnlocked}, energy {bp.EnergyPoints}");
        return ApiResult.Ok(Pkg + "GetCurrentSeasonResponse", value);
    }

    // ---- tiers ------------------------------------------------------------------------------------------------------

    /// <summary>The rewards of one tier: the generated table's (num 0 read as 1, item-less entries skipped), else weapon
    /// grade stones x100 (fallback).</summary>
    public static List<Reward> TierRewards(uint season, uint type, uint level)
    {
        var list = BattlePassTiers.Rewards(season, type, level)
            .Where(r => r.Type != 0 && !(Grants.NeedsItemId(r.Type) && r.ItemId == 0)).Select(Grants.Normalized).ToList();
        return list.Count > 0 ? list : [new Reward(RewardEngine.WeaponGradeStone, 100)];
    }

    /// <summary>ReceiveRewardsRequest{1 type (Silver 1, Golden 2), 2 level (0 = every reached, unclaimed tier)} -> {1
    /// errorCode (Success 0), 2 rewards, 3 levels = the tiers granted (the client marks exactly these)}. HasReceived (1)
    /// when nothing is left, NotPermitted (3) for a locked track or an unreached tier.</summary>
    public ApiResult ReceiveRewards(ApiCall c)
    {
        var req = RequestFields.Parse(c.Request);
        uint type = req?.U32(1) ?? 0, level = req?.U32(2) ?? 0;
        var acc = _store.ForApi(c.Token);
        int code = ReceiveNotPermitted;
        var levels = new List<uint>();
        AppliedRewards? res = null;
        if (acc != null && req != null && type is Silver or Golden)
        {
            var ctx = Ctx(acc.AccountId);
            ctx.Mutate(a =>
            {
                var bp = a.Online.BattlePass;
                if (type == Golden && !bp.GoldenUnlocked) { code = ReceiveNotPermitted; return false; }
                uint max = Progression.MaxLevel(bp.SeasonId), reached = Math.Min(Progression.Level(bp.Exp), max);
                if (!bp.Received.TryGetValue(type, out var got)) bp.Received[type] = got = [];
                if (level == 0) levels.AddRange(Enumerable.Range(1, (int)reached).Select(l => (uint)l).Where(l => !got.Contains(l)));
                else if (level > reached) { code = ReceiveNotPermitted; return false; }
                else if (!got.Contains(level)) levels.Add(level);
                if (levels.Count == 0) { code = ReceiveHasReceived; return false; }
                got.AddRange(levels);
                var rewards = levels.SelectMany(l => TierRewards(bp.SeasonId, type, l)).ToList();
                res = Grants.Apply(ctx, a, rewards);
                code = 0;
                return true;
            });
        }
        var w = new ProtoWriter();
        CommonCodec.WriteInt32(w, 1, code);
        if (res != null)
        {
            CommonCodec.WriteRewards(w, 2, res.Granted);
            w.PackedUInt32(3, levels);
            Send(acc!.AccountId, res.Before.Concat(res.After).ToList());
        }
        Log.Info("api", $"<- battle-pass/ReceiveRewards(type={type}, level={level}) -> errorCode {code}" +
                        (res != null ? $", {levels.Count} tier(s) {levels.First()}..{levels.Last()}, {res.Granted.Count} reward(s)" : ""));
        return ApiResult.Ok(Pkg + "ReceiveRewardsResponse", w.ToArray());
    }

    /// <summary>UnlockGoldenRewardsRequest{1 kind (NormalPass 1, AdvancedPass 2)} -> {1 errorCode (Success 0), 2 exp = the
    /// full current exp (the client overwrites its exp with it), 3 cost 0, 4 rewards (empty)}; 2 when already unlocked.</summary>
    public ApiResult UnlockGoldenRewards(ApiCall c)
    {
        var req = RequestFields.Parse(c.Request);
        uint kind = req?.U32(1) ?? 0;
        var acc = _store.ForApi(c.Token);
        int code = UnlockAlready;
        uint exp = 0;
        if (acc != null && req != null)
        {
            Ctx(acc.AccountId).Mutate(a =>
            {
                var bp = a.Online.BattlePass;
                exp = bp.Exp;
                if (bp.GoldenUnlocked) return false;
                bp.GoldenUnlocked = true;
                if (kind == 1) bp.UnlockedByNormalPass = true; else bp.UnlockedByAdvancedPass = true;
                code = 0;
                return true;
            });
        }
        var w = new ProtoWriter();
        CommonCodec.WriteInt32(w, 1, code);
        w.OptVarint(2, exp);
        CommonCodec.WriteRewards(w, 4, []);
        Log.Info("api", $"<- battle-pass/UnlockGoldenRewards(kind={kind}) -> errorCode {code}, exp {exp}");
        return ApiResult.Ok(Pkg + "UnlockGoldenRewardsResponse", w.ToArray());
    }

    /// <summary>UpgradeLevelRequest{1 addLevels} -> {1 errorCode (Success 1), 2 exp (full, after += 100 x addLevels), 3
    /// cost 0 (no energy is charged, INFERRED price)}; TooManyLevelsToAdd (4) for 0 or more than the season's levels.</summary>
    public ApiResult UpgradeLevel(ApiCall c)
    {
        var req = RequestFields.Parse(c.Request);
        uint add = req?.U32(1) ?? 0;
        var acc = _store.ForApi(c.Token);
        int code = UpgradeTooMany;
        uint exp = 0;
        var notify = new ServerNotifyBuilder();
        if (acc != null && req != null)
        {
            var ctx = Ctx(acc.AccountId);
            ctx.Mutate(a =>
            {
                var bp = a.Online.BattlePass;
                exp = bp.Exp;
                if (add == 0 || add > Progression.MaxLevel(bp.SeasonId)) return false;
                uint before = bp.Exp;
                bp.Exp = (uint)Math.Min((ulong)bp.Exp + (ulong)add * Progression.ExpPerLevel, uint.MaxValue);
                Progression.BpExpGained(a.Online, before, ctx.UnixNow, ctx.Settings, notify);
                exp = bp.Exp;
                code = UpgradeSuccess;
                return true;
            });
        }
        var w = new ProtoWriter();
        CommonCodec.WriteInt32(w, 1, code);
        w.OptVarint(2, exp);
        if (acc != null) Send(acc.AccountId, notify.Pushes());
        Log.Info("api", $"<- battle-pass/UpgradeLevel(addLevels={add}) -> errorCode {code}, exp {exp}");
        return ApiResult.Ok(Pkg + "UpgradeLevelResponse", w.ToArray());
    }

    /// <summary>ReceiveNextExtraGiftsRequest{1 tryReceiveLevels} -> {1 isSuccess, 2 receivedLevels, 3 rewards}: the gifts
    /// past the last tier (ExtraGiftsCount = level - max(maxReceived, maxLevel)); each gift is a treasure box (item 2)
    /// and 100 weapon grade stones (authored: the real contents were server-side).</summary>
    public ApiResult ReceiveNextExtraGifts(ApiCall c)
    {
        var req = RequestFields.Parse(c.Request);
        uint want = req?.U32(1) ?? 0;
        var acc = _store.ForApi(c.Token);
        AppliedRewards? res = null;
        uint received = 0, n = 0;
        if (acc != null && req != null && want > 0)
        {
            var ctx = Ctx(acc.AccountId);
            ctx.Mutate(a =>
            {
                var bp = a.Online.BattlePass;
                uint max = Progression.MaxLevel(bp.SeasonId), level = Progression.Level(bp.Exp), from = Math.Max(bp.MaxExtraGift, max);
                uint open = level > from ? level - from : 0;
                n = Math.Min(Math.Min(want, open), 10);
                if (n == 0) return false;
                bp.MaxExtraGift = from + n;
                received = bp.MaxExtraGift;
                res = Grants.Apply(ctx, a, [new Reward(RewardEngine.TreasureBox, n, 2), new Reward(RewardEngine.WeaponGradeStone, 100 * n)]);
                return true;
            });
        }
        var w = new ProtoWriter();
        if (res != null)
        {
            w.VarintField(1, 1);
            w.OptVarint(2, received);
            CommonCodec.WriteRewards(w, 3, res.Granted);
            Send(acc!.AccountId, res.Before.Concat(res.After).ToList());
        }
        Log.Info("api", $"<- battle-pass/ReceiveNextExtraGifts(try={want}) -> " + (res != null ? $"isSuccess, {n} gift(s), receivedLevels {received}" : "isSuccess=false (no gift open)"));
        return ApiResult.Ok(Pkg + "ReceiveNextExtraGiftsResponse", w.ToArray());
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------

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
            catch (Exception e) { Log.Warn("api", $"battle-pass push failed: {e.Message}"); }
        });
    }
}
