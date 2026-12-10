using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Benefit;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Config;
using Cnr.Services.Online.Equip;
using Cnr.Services.Online.Notify;
using Cnr.Services.Online.Rewards;

namespace Cnr.Services.Online.Events;

/// <summary>
/// Coupons, the client's offline payment rail (design §2.6, onl_events §0.7). Both storefront paths check the local
/// coupon balance (AvatarPropsData 34, granted at migration and refilled at login) and send:
/// <list type="bullet">
/// <item>BuyItemWithCouponRequest{1 group, 2 name, ..., 6 giftTarget} -> {1 code, 2 coupons, 3 rewards}: priced and
/// filled from the client's own AllCouponItemGroups table (event packs: pumpkins, festival / limited packs).</item>
/// <item>PurchaseWithCouponRequest{1 productName, 2 developerInfo} -> {1 code, 2 coupons, 3 rewards}: the IAP
/// storefronts; this server's catalog covers special offers (by developer info or product name), weapon rebuild
/// cards and the fixed-name products of <see cref="Products"/> (growth fund, GemBoost, Social and crafting VIP, exact
/// names from the client's call sites); anything else is InvalidProduct (logged with both strings).</item>
/// <item>RefreshSpecialOfferCollectionRequest{} -> {1 collection} (no success field; only sent when a session crosses
/// the offer expiry).</item>
/// </list>
/// <c>coupons</c> is the absolute balance after the purchase (the handler copies it). Every coupon spent also counts
/// toward the cumulative recharge event; the counter change is pushed as CommonNotify OnRechargeEventCounterChanged.
/// No real payment is involved anywhere. Expected; to be confirmed on a device.
/// </summary>
public sealed class CouponHandlers : ICommonHandler
{
    /// <summary>Coupon price of one PurchaseWithCoupon product (INFERRED: the client reads its prices from an asset the
    /// server does not have; the reply's absolute balance means a mismatch only shows as a balance jump).</summary>
    public const int PurchasePrice = 100;
    /// <summary>Weapon rebuild modifiers per "WeaponRebuildCard:{type}" purchase (INFERRED).</summary>
    public const uint RebuildCardModifiers = 10;
    /// <summary>Social VIP days per VIP product (INFERRED).</summary>
    public const uint VipProductDays = 30;
    /// <summary>AvatarData.records key of the growth fund VIP flag.</summary>
    public const uint RecordGrowthFund = 32;
    public const string RebuildCardPrefix = "WeaponRebuildCard:";

    // BuyItemWithCouponResponse.Code
    private const int BuyNoSuchGroup = 2, BuyNoSuchName = 3, BuyNoEnoughCoupons = 4, BuyCountLimited = 5, BuyNotAllowGift = 7;
    // PurchaseWithCouponResponse.Code
    private const int PurchaseInvalidProduct = 2, PurchaseNoEnoughCoupons = 3;
    // CouponItem.LimitType
    public const uint LimitNone = 0, LimitAllTime = 1, LimitDaily = 2, LimitWeekly = 3, LimitMonthly = 4;

    public IEnumerable<string> Kinds => ["BuyItemWithCouponRequest", "PurchaseWithCouponRequest", "RefreshSpecialOfferCollectionRequest"];

    public CommonReply? Handle(CommonCtx ctx, string kind, byte[] body)
    {
        if (kind == "RefreshSpecialOfferCollectionRequest") return RefreshSpecialOffers(ctx, kind);
        var f = RequestFields.Parse(body);
        if (f == null) return Grants.Refuse(kind, "malformed body");
        return kind switch
        {
            "BuyItemWithCouponRequest" => BuyItem(ctx, kind, f.Str(1), f.Str(2), f.V(6)),
            "PurchaseWithCouponRequest" => Purchase(ctx, kind, f.Str(1), f.Str(2)),
            _ => null,
        };
    }

    // ---- BuyItemWithCoupon ------------------------------------------------------------------------------------------

    /// <summary>The start of the limit period of <paramref name="limitType"/> containing <paramref name="now"/>
    /// (0 for no-limit / all-time).</summary>
    public static ulong PeriodStart(uint limitType, ulong now) => limitType switch
    {
        LimitDaily => Periods.DayStart(now),
        LimitWeekly => Periods.WeekStart(now),
        LimitMonthly => MonthStart(now),
        _ => 0,
    };

    public static ulong MonthStart(ulong now)
    {
        var d = DateTimeOffset.FromUnixTimeSeconds((long)Math.Min(now, (ulong)long.MaxValue / 2));
        return (ulong)new DateTimeOffset(d.Year, d.Month, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
    }

    /// <summary>The count of an item that its limit compares with: all time, or in the current period.</summary>
    public static uint CountFor(CouponCount? c, uint limitType, ulong now)
    {
        if (c == null) return 0;
        if (limitType is LimitDaily or LimitWeekly or LimitMonthly) return c.Stamp == PeriodStart(limitType, now) ? c.InPeriod : 0;
        return c.Total;
    }

    public static string CouponKey(string group, string name) => group + "/" + name;

    /// <summary>
    /// BuyItemWithCoupon: NotAllowGift (7) for a gift to a friend (no other players), NoSuchGroup (2) / NoSuchName (3)
    /// for an item not in the table, CountLimited (5) when its AllTime / Daily / Weekly / Monthly limit is reached,
    /// NoEnoughCoupons (4) when the balance is short; else the cost is deducted, the item's rewards granted and its
    /// counter raised (the global handler's IncreaseCouponLimitCounter; LoginExtraData 23 at login).
    /// </summary>
    private static CommonReply BuyItem(CommonCtx ctx, string kind, string group, string name, ulong giftTarget)
    {
        if (giftTarget != 0) return Grants.RefuseCode(kind, BuyNotAllowGift, "gifts to friends need other players");
        var items = ctx.Config.CouponItems;
        if (!items.Any(i => i.Group == group)) return Grants.RefuseCode(kind, BuyNoSuchGroup, $"group '{group}'");
        var item = items.FirstOrDefault(i => i.Group == group && i.Name == name);
        if (item == null) return Grants.RefuseCode(kind, BuyNoSuchName, $"'{group}' item '{name}'");
        int code = 0, coupons = 0;
        uint counter = 0;
        AppliedRewards? res = null;
        ctx.Mutate(a =>
        {
            var e = a.Online.Events;
            ulong now = ctx.UnixNow;
            string key = CouponKey(group, name);
            var c = e.CouponCounts.GetValueOrDefault(key);
            if (item.LimitType != LimitNone && item.LimitValue > 0 && CountFor(c, item.LimitType, now) >= item.LimitValue)
            { code = BuyCountLimited; return false; }
            if (a.Online.Props.Coupons < item.CostCount) { code = BuyNoEnoughCoupons; return false; }
            a.Online.Props.Coupons -= (int)item.CostCount;
            c ??= new CouponCount();
            c.Total++;
            ulong ps = PeriodStart(item.LimitType, now);
            if (ps != 0)
            {
                if (c.Stamp != ps) { c.Stamp = ps; c.InPeriod = 0; }
                c.InPeriod++;
            }
            e.CouponCounts[key] = c;
            counter = AddRecharge(e, item.CostCount);
            res = Grants.Apply(ctx, a, item.Rewards.Select(r => r.Copy()).ToList());
            coupons = a.Online.Props.Coupons;
            code = 1;
            return true;
        });
        if (code == BuyCountLimited) return Grants.RefuseCode(kind, code, $"'{key(group, name)}' limit {item.LimitValue} reached");
        if (code == BuyNoEnoughCoupons) return Grants.RefuseCode(kind, code, $"cost {item.CostCount} over the balance");
        if (res == null) return Grants.Refuse(kind, "no account");
        var w = CommonCodec.Ok();
        CommonCodec.WriteInt32(w, 2, coupons);
        CommonCodec.WriteRewards(w, 3, res.Granted);
        var reply = Grants.Reply(kind, w, res, $"'{key(group, name)}' for {item.CostCount} coupons -> balance {coupons}, rewards [{string.Join(" ", res.Granted)}]");
        if (ctx.Settings.EventsAlwaysOn) reply.After.AddRange(RechargeCounterPush(counter));
        return reply;

        static string key(string g, string n) => CouponKey(g, n);
    }

    // ---- PurchaseWithCoupon -----------------------------------------------------------------------------------------

    /// <summary>What a fixed-name PurchaseWithCoupon product grants.</summary>
    public enum ProductKind { GrowthFund, Vip }

    /// <summary>One fixed-name product: the (productName, developerInfo) pair the storefront passes to
    /// CRCouponUtil::CouponBuyItem (0x343B1C4), read from the call site cited in <paramref name="Source"/>; an empty
    /// developerInfo is what that call site passes. <paramref name="VipType"/> is a VIPType (1 UGC, 2 Social, 4
    /// GemBoost), <paramref name="Days"/> what one purchase adds.</summary>
    public sealed record Product(string Name, string DeveloperInfo, ProductKind Kind, uint VipType, uint Days, string Source);

    /// <summary>VIPType values (common.enum VIPType): 1 VIP_UGC (the crafting VIP: CraftVipWindow::UpdateCraftVipTime
    /// 0x4090224 asks IAPConfigManager::IsVIP(1)), 2 VIP_Social, 4 VIP_GemBoost.</summary>
    public const uint VipUgc = 1, VipGemBoost = 4;
    /// <summary>GemBoost days per purchase (INFERRED: the client opens it as the "fifteen day" pack,
    /// PurchaseWindow::GoToGemBoostFifteenDayPack).</summary>
    public const uint GemBoostDays = 15;

    /// <summary>The fixed-name products: product names and developer infos are string constants at the client's call
    /// sites (small constants transcribed from client code; the RVA of each call site is given). The novice packs
    /// ("specialoffer{1,3,5,10}dollar" with "Newbie2:{1..4}") and the rookie pack ("specialoffer3dollar" with
    /// "MARKET_SPECIAL_2") are named here too but have no contents server-side: they answer InvalidProduct.</summary>
    public static readonly Product[] Products =
    [
        new("specialoffer10dollar", "GrowthFund", ProductKind.GrowthFund, 0, 0, "GemBoostWindow::OnGrowthFundBuyBtnClick 0x4092CA4"),
        new("specialoffer3dollar", "GemBoost", ProductKind.Vip, VipGemBoost, GemBoostDays, "GemBoostWindow::OnBuyBtnClick 0x4092B94"),
        new("socialpack", "", ProductKind.Vip, RewardEngine.VipSocial, VipProductDays, "SocialVipWindow::OnIAPBuySocialVipBtnClick 0x40EE590"),
        new("craftingvip7days", "", ProductKind.Vip, VipUgc, 7, "CraftVipWindow::OnCraftDaysBtnClick 0x4090570"),
        new("craftingvip30days", "", ProductKind.Vip, VipUgc, 30, "CraftVipWindow::OnCraftMonthBtnClick 0x409063C"),
    ];

    /// <summary>Storefronts whose developerInfo is known but whose contents the server does not have (InvalidProduct,
    /// with this reason in the log): Novice*Window / NoviceBattleCoinPackWindow and RookieBenefits*.</summary>
    public static string? KnownWithoutContents(string developerInfo) =>
        developerInfo.StartsWith("Newbie2:", StringComparison.Ordinal) ? "novice pack: contents not known offline"
        : developerInfo == "MARKET_SPECIAL_2" ? "rookie benefits pack: contents not known offline"
        : null;

    /// <summary>The fixed-name product for this pair: an exact (name, developerInfo) match, or an entry with an empty
    /// developerInfo whose name matches exactly. Null otherwise.</summary>
    public static Product? FindProduct(string productName, string developerInfo) =>
        Products.FirstOrDefault(p => p.Name == productName && p.DeveloperInfo == developerInfo)
        ?? Products.FirstOrDefault(p => p.Name == productName && p.DeveloperInfo.Length == 0);

    /// <summary>
    /// PurchaseWithCoupon catalog, in order: a special offer by developer info "so:&lt;kind&gt;:&lt;id&gt;" -> that
    /// pack's rewards, marked purchased for its period (a second buy is InvalidProduct); a fixed-name product of
    /// <see cref="Products"/> (exact names from the client's call sites: growth fund -> records[32] = 1, no reward;
    /// GemBoost / Social / crafting VIP -> that VIP's expiry extended); "WeaponRebuildCard:{type}" ->
    /// WeaponPropertyModifier x10 of that type; a special offer by its iapProductName. Anything else is InvalidProduct
    /// (2), logged with both strings. NoEnoughCoupons (3) when the balance is below the price.
    /// </summary>
    private static CommonReply Purchase(CommonCtx ctx, string kind, string product, string developerInfo)
    {
        SpecialOfferRow? offer = null;
        Product? fixedProduct = null;
        uint rebuildType = 0;
        bool rebuild = false;
        if (SpecialOffers.TryParseDeveloperInfo(developerInfo, out uint soKind, out uint soId))
            offer = SpecialOffers.Find(ctx.Config, soKind, soId);
        else if ((fixedProduct = FindProduct(product, developerInfo)) != null) { }
        else if (product.StartsWith(RebuildCardPrefix, StringComparison.Ordinal)
                 && uint.TryParse(product[RebuildCardPrefix.Length..], out rebuildType) && rebuildType != 0)
            rebuild = true;
        else if (KnownWithoutContents(developerInfo) is { } why)
            return Grants.RefuseCode(kind, PurchaseInvalidProduct, $"'{product}' ({developerInfo}): {why}");
        else if (SpecialOffers.FindByProduct(ctx.Config, product) is { } byName)
            (offer, soKind, soId) = (byName, byName.Kind, byName.Id);
        if (offer == null && fixedProduct == null && !rebuild)
            return Grants.RefuseCode(kind, PurchaseInvalidProduct, $"unknown product '{product}' (developerInfo '{developerInfo}')");

        int code = 0, coupons = 0;
        uint counter = 0;
        string what = "";
        AppliedRewards? res = null;
        ctx.Mutate(a =>
        {
            var o = a.Online;
            ulong now = ctx.UnixNow;
            if (offer != null && SpecialOffers.Purchased(o.Events, soKind, soId, Periods.DayStart(now))) { code = PurchaseInvalidProduct; return false; }
            if (o.Props.Coupons < PurchasePrice) { code = PurchaseNoEnoughCoupons; return false; }
            o.Props.Coupons -= PurchasePrice;
            List<Reward> rewards = [];
            if (offer != null)
            {
                o.Events.SpecialOfferPurchases[SpecialOffers.Key(soKind, soId)] = now;
                rewards = offer.Rewards.Select(r => r.Copy()).ToList();
                what = $"special offer {soKind}:{soId}";
            }
            else if (rebuild)
            {
                rewards = [new Reward(RewardEngine.WeaponPropertyModifier, RebuildCardModifiers, rebuildType)];
                what = $"rebuild card type {rebuildType}";
            }
            else if (fixedProduct!.Kind == ProductKind.GrowthFund)
            {
                a.Records[RecordGrowthFund] = 1;
                what = "growth fund";
            }
            else
            {
                uint t = fixedProduct.VipType;
                ulong from = Math.Max(now, o.Benefit.Vips.GetValueOrDefault(t));
                o.Benefit.Vips[t] = (uint)Math.Min(from + fixedProduct.Days * Periods.Day, uint.MaxValue);
                what = $"VIP type {t} +{fixedProduct.Days} days";
            }
            counter = AddRecharge(o.Events, PurchasePrice);
            res = Grants.Apply(ctx, a, rewards);
            coupons = o.Props.Coupons;
            code = 1;
            return true;
        });
        if (code == PurchaseInvalidProduct) return Grants.RefuseCode(kind, code, $"special offer {soKind}:{soId} already bought");
        if (code == PurchaseNoEnoughCoupons) return Grants.RefuseCode(kind, code, $"price {PurchasePrice} over the balance");
        if (res == null) return Grants.Refuse(kind, "no account");
        var w = CommonCodec.Ok();
        CommonCodec.WriteInt32(w, 2, coupons);
        CommonCodec.WriteRewards(w, 3, res.Granted);
        var reply = Grants.Reply(kind, w, res, $"'{product}' = {what} for {PurchasePrice} coupons -> balance {coupons}, rewards [{string.Join(" ", res.Granted)}]");
        if (ctx.Settings.EventsAlwaysOn) reply.After.AddRange(RechargeCounterPush(counter));
        return reply;
    }

    /// <summary>RefreshSpecialOfferCollection: {1 collection} for the current offer period (an empty value when the
    /// config has no pack: the callback then stores an empty collection).</summary>
    private static CommonReply RefreshSpecialOffers(CommonCtx ctx, string kind)
    {
        ctx.Mutate(_ => false);
        var a = ctx.Account;
        var c = a == null ? null : SpecialOffers.Collection(a, ctx.UnixNow, ctx.Config);
        var w = new ProtoWriter();
        if (c != null) w.LenField(1, c);
        return new CommonReply(CommonCodec.ResponseFor(kind), w.ToArray(), c == null ? "no special offers (config absent)" : "special offers regenerated");
    }

    // ---- recharge counter -----------------------------------------------------------------------------------------

    /// <summary>Count <paramref name="coupons"/> spent toward the cumulative recharge event; returns the new counter.</summary>
    public static uint AddRecharge(EventState e, uint coupons)
    {
        e.RechargeCounter = e.RechargeCounter > uint.MaxValue - coupons ? uint.MaxValue : e.RechargeCounter + coupons;
        return e.RechargeCounter;
    }

    /// <summary>Alias 79 CommonNotify OnRechargeEventCounterChanged{1 counter} (common.client).</summary>
    public static List<KbePush> RechargeCounterPush(uint counter)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, counter);
        return new ServerNotifyBuilder()
            .Common("OnRechargeEventCounterChanged", CommonCodec.Common("OnRechargeEventCounterChanged"), w.ToArray()).Pushes();
    }
}
