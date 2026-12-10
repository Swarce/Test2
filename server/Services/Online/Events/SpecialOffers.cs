using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Config;
using Cnr.Services.Online.Rewards;

namespace Cnr.Services.Online.Events;

/// <summary>
/// The home special-offer shop (online-full.md §3.6, events verifier corr. 4): <c>SpecialOfferCollection{1 regularPacks,
/// 2 resupplyPacks, 3 limitedPacks: SpecialOfferPacks{1 expireTime, 2 packs: SpecialOfferPack{1 id, 2 rewardList,
/// 3 hasPurchased, 4 iapProductName, 5 iapDeveloperInfo}}, 4 version}</c>. The client never requests a missing collection,
/// so LoginExtraData 8 at login is the only way the shop fills. Packs are generated per UTC day from the three config
/// tables: 1-3 per kind, picked by randomWeight among the rows whose level range holds the player's level (100),
/// deterministic per account and day (no persisted list), so the same offers come back at every login of that day and
/// PurchaseWithCoupon can find a pack again by its developer info "so:&lt;kind&gt;:&lt;id&gt;". expireTime = next day start
/// + 1 day + 1 hour: the client shows packs while expireTime - 3600 &gt; now. Expected; to be confirmed on a device.
/// </summary>
public static class SpecialOffers
{
    /// <summary>The player's level as the server pins it (KBE level property).</summary>
    public const uint PlayerLevel = 100;
    public const int MaxPacksPerKind = 3;
    public const string DeveloperInfoPrefix = "so:";

    /// <summary>The offer period of <paramref name="now"/>: its day start and the expireTime sent.</summary>
    public static (ulong Period, ulong Expire) Window(ulong now)
    {
        ulong p = Periods.DayStart(now);
        return (p, p + 2 * Periods.Day + 3600);
    }

    /// <summary>The packs of one kind for an account and offer period (deterministic).</summary>
    public static List<SpecialOfferRow> Pick(ulong seed, ulong period, SpecialOfferKind kind, GameConfig cfg)
    {
        var rows = cfg.SpecialOffersOf(kind)
            .Where(r => r.Rewards.Count > 0 && r.MinLevel <= PlayerLevel && (r.MaxLevel == 0 || r.MaxLevel >= PlayerLevel))
            .OrderBy(r => r.Id).ToList();
        var picked = new List<SpecialOfferRow>();
        if (rows.Count == 0) return picked;
        ulong state = AccountRng.Mix(seed ^ AccountRng.Mix(period) ^ (ulong)kind);
        ulong Next() => state = AccountRng.Mix(state);
        int want = 1 + (int)(Next() % MaxPacksPerKind);
        while (picked.Count < want && rows.Count > 0)
        {
            long total = rows.Sum(r => (long)Math.Max(r.RandomWeight, 0));
            int i;
            if (total <= 0) i = (int)(Next() % (ulong)rows.Count);
            else
            {
                long x = (long)(Next() % (ulong)total);
                i = 0;
                for (; i < rows.Count; i++)
                {
                    long wgt = Math.Max(rows[i].RandomWeight, 0);
                    if (x < wgt) break;
                    x -= wgt;
                }
                if (i >= rows.Count) i = rows.Count - 1;
            }
            picked.Add(rows[i]);
            rows.RemoveAt(i);
        }
        return picked.OrderBy(r => r.Id).ToList();
    }

    public static string Key(uint kind, uint id) => $"{kind}:{id}";
    public static string DeveloperInfo(uint kind, uint id) => $"{DeveloperInfoPrefix}{kind}:{id}";

    /// <summary>Parse "so:&lt;kind&gt;:&lt;id&gt;"; false for anything else.</summary>
    public static bool TryParseDeveloperInfo(string info, out uint kind, out uint id)
    {
        kind = id = 0;
        if (!info.StartsWith(DeveloperInfoPrefix, StringComparison.Ordinal)) return false;
        var parts = info[DeveloperInfoPrefix.Length..].Split(':');
        return parts.Length == 2 && uint.TryParse(parts[0], out kind) && uint.TryParse(parts[1], out id);
    }

    /// <summary>True when the offer was bought during the period <paramref name="period"/>.</summary>
    public static bool Purchased(EventState e, uint kind, uint id, ulong period)
        => e.SpecialOfferPurchases.TryGetValue(Key(kind, id), out var at) && Periods.DayStart(at) == period;

    /// <summary>The SpecialOfferCollection message for an account at <paramref name="now"/>; null when the config has no
    /// pack at all (the field then stays absent and the shop shows nothing, as before).</summary>
    public static byte[]? Collection(LocalAccount a, ulong now, GameConfig cfg)
    {
        var (period, expire) = Window(now);
        var w = new ProtoWriter();
        bool any = false;
        foreach (var kind in new[] { SpecialOfferKind.Regular, SpecialOfferKind.Resupply, SpecialOfferKind.Limited })
        {
            var packs = Pick(a.Online.RngSeed, period, kind, cfg);
            if (packs.Count == 0) continue;
            any = true;
            var pw = new ProtoWriter();
            pw.VarintField(1, expire);
            foreach (var r in packs)
            {
                var p = new ProtoWriter();
                p.VarintField(1, r.Id);
                CommonCodec.WriteRewards(p, 2, r.Rewards);
                p.OptBool(3, Purchased(a.Online.Events, (uint)kind, r.Id, period));
                p.OptString(4, r.IapProductName);
                p.OptString(5, DeveloperInfo((uint)kind, r.Id));
                pw.LenField(2, p.ToArray());
            }
            w.LenField((int)kind, pw.ToArray());
        }
        return any ? w.ToArray() : null;
    }

    /// <summary>The config row of a special offer by kind and id (null when unknown).</summary>
    public static SpecialOfferRow? Find(GameConfig cfg, uint kind, uint id)
        => kind is >= 1 and <= 3 ? cfg.SpecialOffersOf((SpecialOfferKind)kind).FirstOrDefault(r => r.Id == id) : null;

    /// <summary>The config row whose iapProductName is <paramref name="product"/> (null when none).</summary>
    public static SpecialOfferRow? FindByProduct(GameConfig cfg, string product)
        => product.Length == 0 ? null : cfg.SpecialOffers.FirstOrDefault(r => string.Equals(r.IapProductName, product, StringComparison.Ordinal));
}

/// <summary>LoginExtraData 8 specialOfferCollection (when the config has packs).</summary>
public sealed class SpecialOfferLoginContributor : ILoginExtraContributor
{
    public const int FSpecialOfferCollection = 8;

    public void Contribute(LocalAccount a, LoginContext ctx, FieldChunks fields)
    {
        var c = SpecialOffers.Collection(a, ctx.Now, ctx.Config);
        if (c != null) fields.Len(FSpecialOfferCollection, c);
    }
}
