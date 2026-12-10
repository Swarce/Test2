using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Config;
using Cnr.Services.Online.Equip;
using Cnr.Services.Online.Rewards;

namespace Cnr.Services.Online.Benefit;

/// <summary>
/// The daily / free reward and ad CommonRequests (design §2.5, onl_rewards with its verifier V1). On the global build
/// every ad button ends in "ad not ready, skip with 1 coupon" -> <c>SkipAdsRequest{kind=Coupon}</c>, so answering SkipAds
/// with the stored coupon balance completes every ad with one extra tap; the screen then sends its own reward request,
/// answered here with a grant. Rewards are applied by the client's global handlers, so the server mirrors them through
/// the reward engine (no alias 1). Daily caps use the client's own dailyLimit keys (alias 26 carries them at login).
/// Request / response field numbers are from the client's message classes. Every kind answers (a refusal rather than
/// silence). Expected; to be confirmed on a device.
/// </summary>
public sealed class BenefitHandlers : ICommonHandler
{
    /// <summary>Newbie (growth bonus) levels the client can claim: the player is pinned at level 100.</summary>
    public const uint MaxNewbieLevel = 100;
    /// <summary>The AdsRewards key the match-result "video slot" sends (client constant) and its daily cap (INFERRED).</summary>
    public const uint VideoSlotKey = DailyKeys.VideoSlot;
    public const int VideoSlotDailyCap = 5;
    /// <summary>ReceiveAdsRewards claims per day for each of the two keys 53 / 54 (INFERRED: the client shows no cap).</summary>
    public const int SlotFreeAdsDailyCap = 5;
    /// <summary>ReceiveAdsRewards grant: gift boxes x5 (the button label says 5; INFERRED).</summary>
    public const uint SlotFreeAdsGiftBoxes = 5;
    /// <summary>FreeVip (Social VIP bought with gems): 30 days per purchase (INFERRED: the duration is not in the client).</summary>
    public const uint FreeVipDays = 30;
    /// <summary>VIPType.VIP_Social, the only type FreeVip accepts.</summary>
    public const uint VipSocial = RewardEngine.VipSocial;
    /// <summary>SkipAdsRecord.weeklyCounter answered (never decremented; only read by the CN path).</summary>
    public const uint SkipAdsWeeklyCounter = 9999;
    /// <summary>The rookie free gifts by ReceiveFreeGifts index (the callback equips weapons 45 / 380 / 292 + 125).</summary>
    public static readonly IReadOnlyDictionary<uint, uint[]> FreeGiftWeapons = new Dictionary<uint, uint[]>
    {
        [1] = [45], [2] = [380], [3] = [292, 125],
    };

    private const int CodeAdsUpLimit = 2, CodeAdsInvalidKey = 3, CodeVipInvalid = 2;

    public IEnumerable<string> Kinds =>
    [
        "SkipAdsRequest", "ReceiveNewbieRewardsRequest", "ReceiveDailyFreeGiftPackageRequest", "AdsRewardsRequest",
        "ReceiveAdsRewardsRequest", "FreeVipRequest", "ReceiveFreeGiftsRequest", "RefreshTimeFixerRequest",
        "ReadXsollaPurchaseRequest", "AddAntiAddictionRechargedAmountRequest",
    ];

    public CommonReply? Handle(CommonCtx ctx, string kind, byte[] body)
    {
        var f = RequestFields.Parse(body);
        if (f == null) return Grants.Refuse(kind, "malformed body");
        return kind switch
        {
            "SkipAdsRequest" => SkipAds(ctx, kind, f.U32(1), f.Str(3)),
            "ReceiveNewbieRewardsRequest" => Newbie(ctx, kind, f.U32(1), f.Bool(2)),
            "ReceiveDailyFreeGiftPackageRequest" => DailyFreeGift(ctx, kind, f.U32(1), f.U32(2)),
            "AdsRewardsRequest" => AdsRewards(ctx, kind, f.U32(1)),
            "ReceiveAdsRewardsRequest" => ReceiveAdsRewards(ctx, kind, f.Bool(1)),
            "FreeVipRequest" => FreeVip(ctx, kind, f.U32(1)),
            "ReceiveFreeGiftsRequest" => FreeGifts(ctx, kind, f.U32(1)),
            "RefreshTimeFixerRequest" => TimeFixer(kind, f.U32(1)),
            // Harmless acknowledgements (dead offline: no purchase is listed and no payment exists).
            "ReadXsollaPurchaseRequest" or "AddAntiAddictionRechargedAmountRequest"
                => new CommonReply(CommonCodec.ResponseFor(kind), CommonCodec.OkBytes(), "acknowledged"),
            _ => null,
        };
    }

    // ---- ads ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// SkipAdsRequest{1 kind (Default 0, Coupon 1), 2 scene, 3 reason} -> {1 isSuccess, 2 record SkipAdsRecord{1 seasonId,
    /// 2 weeklyCounter, 3 weekTime}, 3 coupons int32}. The global handler copies <c>coupons</c> for kind Coupon with no
    /// isSuccess test, so it is always the stored balance after the 1-coupon charge and never 0 (a 0 would send every
    /// later ad to the dead coupon store): below 2 the balance refills to the starting value first. The record is
    /// always written (kind Default passes it to SetSkipAdsCounter, a null would throw).
    /// </summary>
    private static CommonReply SkipAds(CommonCtx ctx, string kind, uint skipKind, string reason)
    {
        int coupons = 0;
        ctx.Mutate(a =>
        {
            var p = a.Online.Props;
            if (p.Coupons < 2) p.Coupons = Math.Max(ctx.Settings.StartingCoupons, 2);
            if (skipKind == 1) p.Coupons -= 1;
            a.Online.Benefit.SkipAdsCount++;
            coupons = p.Coupons;
            return true;
        });
        if (coupons <= 0) coupons = Math.Max(ctx.Settings.StartingCoupons, 1);   // unknown account: still never 0
        var w = CommonCodec.Ok();
        w.LenField(2, SkipAdsRecord(ctx.UnixNow));
        CommonCodec.WriteInt32(w, 3, coupons);
        return Grants.Reply(kind, w, null, $"skip ad (kind {skipKind}, pos '{reason}') -> coupons {coupons}");
    }

    /// <summary>SkipAdsRecord{1 seasonId 0, 2 weeklyCounter 9999, 3 weekTime = WeekStart(now)}.</summary>
    public static byte[] SkipAdsRecord(ulong now)
    {
        var r = new ProtoWriter();
        r.VarintField(2, SkipAdsWeeklyCounter);
        r.OptVarint(3, Periods.WeekStart(now));
        return r.ToArray();
    }

    /// <summary>AdsRewardsRequest{1 key} (match-result video slot, key 31) -> {1 code (Success 1, UpLimit 2,
    /// InvalidKey 3), 2 rewards}: a small random reward (grade stones 50..200, or one weapon inlay card when the config
    /// has cards), at most <see cref="VideoSlotDailyCap"/> a day.</summary>
    private static CommonReply AdsRewards(CommonCtx ctx, string kind, uint key)
    {
        if (key == 0) return Grants.RefuseCode(kind, CodeAdsInvalidKey, "no key");
        AppliedRewards? res = null;
        bool capped = false;
        var cards = ctx.Config.WeaponInlays.Keys.OrderBy(x => x).ToList();
        ctx.Mutate(a =>
        {
            var o = a.Online;
            if (o.Daily.TakeUpTo(key, 1, VideoSlotDailyCap, ctx.UnixNow) == 0) { capped = true; return false; }
            Reward r = cards.Count > 0 && AccountRng.Below(o, 4) == 0
                ? new Reward(RewardEngine.WeaponInlayCard, 1, cards[(int)AccountRng.Below(o, (uint)cards.Count)])
                : new Reward(RewardEngine.WeaponGradeStone, AccountRng.Range(o, 50, 200));
            res = Grants.Apply(ctx, a, [r]);
            return true;
        });
        if (capped) return Grants.RefuseCode(kind, CodeAdsUpLimit, $"daily cap {VideoSlotDailyCap} for key {key}");
        if (res == null) return Grants.Refuse(kind, "no account");
        return Grants.Rewards(kind, res, $"video slot key {key}");
    }

    /// <summary>ReceiveAdsRewardsRequest{1 extraGifts} (slots page free ads) -> {1 isSuccess, 2 rewards, 3 giftboxInBank}:
    /// gift boxes x5 (a pinned currency: echoed only), daily keys 53 (normal) / 54 (extra). giftboxInBank is the
    /// stored piggy bank (the handler copies it).</summary>
    private static CommonReply ReceiveAdsRewards(CommonCtx ctx, string kind, bool extra)
    {
        uint key = extra ? DailyKeys.SlotFreeAds2 : DailyKeys.SlotFreeAds1;
        AppliedRewards? res = null;
        uint bank = 0;
        bool capped = false;
        ctx.Mutate(a =>
        {
            if (a.Online.Daily.TakeUpTo(key, 1, SlotFreeAdsDailyCap, ctx.UnixNow) == 0) { capped = true; return false; }
            res = Grants.Apply(ctx, a, [new Reward(RewardEngine.GiftBox, SlotFreeAdsGiftBoxes)]);
            bank = a.Online.Props.GiftboxInBank;
            return true;
        });
        if (capped) return Grants.Refuse(kind, $"daily cap {SlotFreeAdsDailyCap} for key {key}");
        if (res == null) return Grants.Refuse(kind, "no account");
        var w = CommonCodec.Ok();
        CommonCodec.WriteRewards(w, 2, res.Granted);
        w.OptVarint(3, bank);
        return Grants.Reply(kind, w, res, $"slot free ads (key {key}) rewards [{string.Join(" ", res.Granted)}]");
    }

    // ---- free gifts ------------------------------------------------------------------------------------------------

    /// <summary>
    /// ReceiveNewbieRewardsRequest{1 level, 2 isByAds} -> {1 isSuccess, 2 rewards}: the client-baked growth-bonus table
    /// (version 11) for that level, nums doubled for the ad button (INFERRED); fallback when the generated table is
    /// absent: grade stones 5 x level. Refused above level 100 or when already received. The global handler marks
    /// hasReceived[level]; alias 86 at login carries the stored set.
    /// </summary>
    private static CommonReply Newbie(CommonCtx ctx, string kind, uint level, bool byAds)
    {
        if (level == 0 || level > MaxNewbieLevel) return Grants.Refuse(kind, $"level {level} out of range");
        AppliedRewards? res = null;
        bool already = false;
        ctx.Mutate(a =>
        {
            var b = a.Online.Benefit;
            if (b.NewbieReceived.Contains(level)) { already = true; return false; }
            var list = NewbieRewardsFor(level);
            if (byAds) list = Grants.Doubled(list);
            b.NewbieReceived.Add(level);
            res = Grants.Apply(ctx, a, list);
            return true;
        });
        if (already) return Grants.Refuse(kind, $"level {level} already received");
        if (res == null) return Grants.Refuse(kind, "no account");
        return Grants.Rewards(kind, res, $"newbie level {level}{(byAds ? " (x2 ad)" : "")}");
    }

    /// <summary>The newbie rewards of one level: the generated table (version 11), else the fallback grade stones.</summary>
    public static List<Reward> NewbieRewardsFor(uint level)
    {
        var list = NewbieRewards.Rewards(LoginPushPlan.NewbieVersion, level).Select(Grants.Normalized).ToList();
        return list.Count > 0 ? list : [new Reward(RewardEngine.WeaponGradeStone, Math.Max(1, 5 * level))];
    }

    /// <summary>
    /// ReceiveDailyFreeGiftPackageRequest{1 version, 2 dailyKey} -> {1 isSuccess, 2 rewards}: one bundle per key per UTC
    /// day (key 0 counts as 50, as the global handler does). The bundle is authored (the windows read it from a manager
    /// list, not a table; INFERRED): grade stones x100, Grade_A cores x5, skin debris x30.
    /// </summary>
    private static CommonReply DailyFreeGift(CommonCtx ctx, string kind, uint version, uint dailyKey)
    {
        uint key = dailyKey == 0 ? DailyKeys.FreeSupply : dailyKey;
        AppliedRewards? res = null;
        bool capped = false;
        ctx.Mutate(a =>
        {
            if (a.Online.Daily.TakeUpTo(key, 1, 1, ctx.UnixNow) == 0) { capped = true; return false; }
            res = Grants.Apply(ctx, a, DailyFreeGiftBundle());
            return true;
        });
        if (capped) return Grants.Refuse(kind, $"key {key} already received today");
        if (res == null) return Grants.Refuse(kind, "no account");
        return Grants.Rewards(kind, res, $"daily free gift (version {version}, key {key})");
    }

    public static List<Reward> DailyFreeGiftBundle() =>
    [
        new(RewardEngine.WeaponGradeStone, 100),
        new(RewardEngine.WeaponGradeCore, 5, 4),
        new(RewardEngine.SkinDebris, 30),
    ];

    /// <summary>FreeVipRequest{1 type, 2 useProps} -> {1 code (Success 1, Invalid 2), 2 extendTime, 3 expireTime}: Social
    /// VIP (type 2) for 30 more days from max(now, stored expiry); the global handler stores vips[type] = expireTime,
    /// and AvatarData 17 carries it at login.</summary>
    private static CommonReply FreeVip(CommonCtx ctx, string kind, uint type)
    {
        if (type != VipSocial) return Grants.RefuseCode(kind, CodeVipInvalid, $"VIP type {type}");
        uint extend = FreeVipDays * (uint)Periods.Day, expire = 0;
        ctx.Mutate(a =>
        {
            var vips = a.Online.Benefit.Vips;
            ulong from = Math.Max(ctx.UnixNow, vips.GetValueOrDefault(type));
            expire = (uint)Math.Min(from + extend, uint.MaxValue);
            vips[type] = expire;
            return true;
        });
        var w = CommonCodec.Ok();
        w.OptVarint(2, extend);
        w.OptVarint(3, expire);
        return Grants.Reply(kind, w, null, $"social VIP until {expire}");
    }

    /// <summary>ReceiveFreeGiftsRequest{1 index} -> {1 isSuccess, 2 rewards}: the rookie weapons of that index (1: 45,
    /// 2: 380, 3: 292 + 125; level 1), once each; the global handler records the index (LoginExtraData 11).</summary>
    private static CommonReply FreeGifts(CommonCtx ctx, string kind, uint index)
    {
        if (!FreeGiftWeapons.TryGetValue(index, out var weapons)) return Grants.Refuse(kind, $"index {index}");
        AppliedRewards? res = null;
        bool already = false;
        ctx.Mutate(a =>
        {
            var b = a.Online.Benefit;
            if (b.FreeGiftsReceived.Contains(index)) { already = true; return false; }
            b.FreeGiftsReceived.Add(index);
            res = Grants.Apply(ctx, a, weapons.Select(id => new Reward(RewardEngine.Weapon, 1, id, 1)).ToList());
            return true;
        });
        if (already) return Grants.Refuse(kind, $"index {index} already received");
        if (res == null) return Grants.Refuse(kind, "no account");
        return Grants.Rewards(kind, res, $"rookie free gift {index}");
    }

    /// <summary>RefreshTimeFixerRequest{1 checkPoint} -> {1 enabled=false, 2 checkPoint echo}: never started offline
    /// (LoginExtraData 14 stays unset); if sent, the client stops its time fixer.</summary>
    private static CommonReply TimeFixer(string kind, uint checkPoint)
    {
        var w = new ProtoWriter();
        w.OptVarint(2, checkPoint);
        return new CommonReply(CommonCodec.ResponseFor(kind), w.ToArray(), $"time fixer disabled (checkPoint {checkPoint})");
    }
}

/// <summary>LoginExtraData 11 receivedFreeGifts (packed uint32), only when an index was received.</summary>
public sealed class BenefitLoginContributor : ILoginExtraContributor
{
    public const int FReceivedFreeGifts = 11;

    public void Contribute(LocalAccount a, LoginContext ctx, FieldChunks fields)
    {
        var got = a.Online.Benefit.FreeGiftsReceived;
        if (got.Count > 0) fields.Packed(FReceivedFreeGifts, got.Distinct().OrderBy(x => x).ToList());
    }
}
