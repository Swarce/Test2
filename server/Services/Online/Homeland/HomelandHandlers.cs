using Cnr.Core;
using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Benefit;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Config;
using Cnr.Services.Online.Notify;
using Cnr.Services.Online.Rewards;

namespace Cnr.Services.Online.Homeland;

/// <summary>
/// The homeland, fishing and Colee shop CommonRequests (online-full.md §3.7, onl_homeland). Every kind has a client global handler
/// that mirrors the reply into its HomelandSpace (rewards via AddRewardsToUserData; type 66 rods only through the
/// AddFishingRodsNotice CommonNotify, pushed Before the reply), so the server applies the same change to its stored space
/// and never re-pushes the whole space after a reply. Every currency total of a response is always filled (the client
/// sets the totals unconditionally, verifier corr. 6). Refusals are ErrorCode=1 with isSuccess=false / code != 1 (plus
/// the unchanged totals). Fishing outcomes are server-decided with the per-account RNG. Field numbers from the client's
/// response classes. Expected; to be confirmed on a device.
/// </summary>
public sealed class HomelandHandlers : ICommonHandler
{
    // BuyHomelandPropsResponse.Code / ExchangeHomelandCoinsResponse.Code / PrayHomelandResponse.Code.
    public const int UnsupportedProps = 2, InsufficientCoins = 3, LimitedCount = 4, PrayVersionTooOld = 2;
    // PrayType.
    public const uint PrayOnce = 2, PrayTen = 3;
    /// <summary>ExchangeHomelandCoinsRequest.useProps: PropsType Gem.</summary>
    public const uint UseGems = 2;

    public IEnumerable<string> Kinds =>
    [
        "HomelandTryFishRequest", "HomelandCommitFishRequest", "HomelandUseFishingRodRequest", "HomelandUseFishingBaitRequest",
        "HomelandBuyFishingRodRequest", "HomelandBuyFishingBaitRequest", "HomelandSellFishRequest", "HomelandExchangeItemRequest",
        "BuyHomelandPropsRequest", "ExchangeHomelandCoinsRequest", "PrayHomelandRequest", "GetHomelandFreeGiftRequest",
        "ReceiveHomelandRewardsRequest", "CompleteHomelandGuideRequest", "UpdateHomelandWeaponRackItemsRequest",
        "ColeeShopReceiveWelcomeGiftRequest", "ColeeShopReceiveFreeGiftRequest", "ColeeShopSlotRequest",
        "ColeeShopHireFishingRequest", "ColeeShopAutoFishRequest",
    ];

    public CommonReply? Handle(CommonCtx ctx, string kind, byte[] body)
    {
        List<(int Field, int Wire, ulong Varint, byte[] Bytes)> fields;
        try { fields = CommonCodec.ReadFields(body); }
        catch (FormatException) { return Grants.Refuse(kind, "malformed request"); }
        var v = new Dictionary<int, ulong>();
        foreach (var f in fields) if (f.Wire == 0) v[f.Field] = f.Varint;
        uint U(int f) => (uint)Math.Min(v.GetValueOrDefault(f), uint.MaxValue);
        // Store the homeland_props minCount seed before any change, so a granted or bought prop adds to the seed the
        // login push already showed (and is never folded into it).
        if (ctx.Account is { Online.Homeland.PropsSeeded: false } && ctx.Config.HomelandProps.Count > 0)
            ctx.Mutate(a => EnsureProps(a.Online.Homeland, ctx.Config));

        return kind switch
        {
            "HomelandTryFishRequest" => TryFish(ctx, kind, U(1), U(2), Float(fields, 3)),
            "HomelandCommitFishRequest" => CommitFish(ctx, kind, U(1)),
            "HomelandUseFishingRodRequest" => UseRod(ctx, kind, U(1)),
            "HomelandUseFishingBaitRequest" => UseBait(ctx, kind, U(1)),
            "HomelandBuyFishingRodRequest" => BuyRod(ctx, kind, U(1), U(2)),
            "HomelandBuyFishingBaitRequest" => BuyBait(ctx, kind, U(1), U(2)),
            "HomelandSellFishRequest" => SellFish(ctx, kind, U32Map(fields, 1)),
            "HomelandExchangeItemRequest" => ExchangeItem(ctx, kind, U(1), U(2)),
            "BuyHomelandPropsRequest" => BuyProps(ctx, kind, U(1), U(2)),
            "ExchangeHomelandCoinsRequest" => ExchangeCoins(ctx, kind, U(1), U(2)),
            "PrayHomelandRequest" => Pray(ctx, kind, U(1)),
            "GetHomelandFreeGiftRequest" => FreeGift(ctx, kind),
            "ReceiveHomelandRewardsRequest" => CollectionReward(ctx, kind, U(1)),
            "CompleteHomelandGuideRequest" => Guide(ctx, kind),
            "UpdateHomelandWeaponRackItemsRequest" => WeaponRack(ctx, kind, fields),
            "ColeeShopReceiveWelcomeGiftRequest" => ColeeWelcome(ctx, kind),
            "ColeeShopReceiveFreeGiftRequest" => ColeeFreeGift(ctx, kind),
            "ColeeShopSlotRequest" => ColeeSlot(ctx, kind, U(1)),
            "ColeeShopHireFishingRequest" => ColeeHire(ctx, kind),
            "ColeeShopAutoFishRequest" => ColeeAutoFish(ctx, kind),
            _ => null,
        };
    }

    // ---- fishing ----------------------------------------------------------------------------------------------------

    /// <summary>HomelandTryFishRequest{1 rodId (seqId), 2 baitId, 3 throwDistance float, 4 isInFriendHomeland} -&gt;
    /// {1 isSuccess, 2 fishId, 3 usingRodId, 4 usingBaitId}. Consumes one durability and one bait exactly like the client's
    /// handler; fishId 0 = the bait's success roll failed ("no fish"). The drawn fish waits for CommitFish.</summary>
    private static CommonReply TryFish(CommonCtx ctx, string kind, uint rodSeq, uint baitId, float distance)
    {
        bool ok = false; uint fish = 0, usingRod = 0, usingBait = 0;
        string why = "";
        ctx.Mutate(a =>
        {
            var h = a.Online.Homeland;
            if (!h.Rods.TryGetValue(rodSeq, out var rod) || rod.Persistance == 0) { why = $"rod {rodSeq} not owned"; return false; }
            if (h.Baits.GetValueOrDefault(baitId) == 0) { why = $"no bait {baitId}"; return false; }
            rod.Persistance--;
            if (rod.Persistance == 0) h.Rods.Remove(rodSeq);
            Take(h.Baits, baitId, 1);
            h.UsingRodId = h.Rods.ContainsKey(rodSeq) ? rodSeq : BestRod(h, ctx.Config);
            h.UsingBaitId = h.Baits.GetValueOrDefault(baitId) > 0 ? baitId : 0;
            fish = DrawFish(a.Online, ctx.Config, baitId, Math.Clamp(float.IsFinite(distance) ? distance : 0, 0, HomelandTables.MaxThrowDistance));
            h.PendingFish = fish;
            usingRod = h.UsingRodId;
            usingBait = h.UsingBaitId;
            ok = true;
            return true;
        });
        if (!ok) return Grants.Refuse(kind, why);
        var w = CommonCodec.Ok();
        w.OptVarint(2, fish);
        w.OptVarint(3, usingRod);
        w.OptVarint(4, usingBait);
        return new CommonReply(CommonCodec.ResponseFor(kind), w.ToArray(), $"fish {fish} (rod {usingRod}, bait {usingBait})");
    }

    /// <summary>The rod the client's auto-pick would take: highest config quality, then most durability, then lowest seq.</summary>
    private static uint BestRod(HomelandState h, GameConfig cfg)
        => h.Rods.Where(kv => kv.Value.Persistance > 0)
                 .OrderByDescending(kv => cfg.HomelandRods.TryGetValue(kv.Value.RodId, out var r) ? r.Quality : 0)
                 .ThenByDescending(kv => kv.Value.Persistance).ThenBy(kv => kv.Key)
                 .Select(kv => kv.Key).FirstOrDefault();

    /// <summary>The fish a throw catches (0 = none). The bait's successRate decides whether anything bites (1.0 when the
    /// bait row is absent). The Christmas bait catches the ice fish (80 %) or another event fish; other baits catch a
    /// non-event fish whose distance range holds the throw and that is not friend-homeland only, quality weighted
    /// (INFERRED weights in <see cref="HomelandTables"/>). Event fish = no sell price.</summary>
    public static uint DrawFish(OnlineState o, GameConfig cfg, uint baitId, float distance)
    {
        var bait = cfg.HomelandBaits.GetValueOrDefault(baitId);
        float success = bait is { SuccessRate: > 0 } ? bait.SuccessRate : 1f;
        if (success < 1f && AccountRng.Below(o, 10_000) >= (uint)(success * 10_000)) return 0;
        var fish = cfg.HomelandFish.Values.Where(f => !f.FriendOnly).OrderBy(f => f.Id).ToList();
        if (fish.Count == 0) return 0;
        static bool IsEvent(FishRow f) => f.SellCoins == 0 && f.SellCrystals == 0;
        if (baitId == HomelandTables.ChristmasBait)
        {
            var others = fish.Where(f => IsEvent(f) && f.Id != HomelandTables.IceFish).ToList();
            bool ice = fish.Any(f => f.Id == HomelandTables.IceFish);
            if (ice && (others.Count == 0 || AccountRng.Below(o, 1000) < HomelandTables.ChristmasIceFishPermille)) return HomelandTables.IceFish;
            return others.Count == 0 ? 0 : others[(int)AccountRng.Below(o, (uint)others.Count)].Id;
        }
        var pool = fish.Where(f => !IsEvent(f) && f.MinDistance <= distance && distance <= f.MaxDistance).ToList();
        if (pool.Count == 0) pool = fish.Where(f => !IsEvent(f)).ToList();
        if (pool.Count == 0) return 0;
        float hq = bait?.HqFixRate ?? 0;
        var buckets = new[]
        {
            (List: pool.Where(f => f.Quality < HomelandTables.GradeA).ToList(), Weight: HomelandTables.WeightLow),
            (List: pool.Where(f => f.Quality == HomelandTables.GradeA).ToList(), Weight: (int)(HomelandTables.WeightA * (1 + hq))),
            (List: pool.Where(f => f.Quality >= HomelandTables.GradeS).ToList(), Weight: (int)(HomelandTables.WeightS * (1 + hq))),
        };
        int pick = AccountRng.Weighted(o, buckets.Select(b => b.List.Count > 0 ? b.Weight : 0).ToList());
        var list = buckets[Math.Max(pick, 0)].List;
        return list[(int)AccountRng.Below(o, (uint)list.Count)].Id;
    }

    /// <summary>HomelandCommitFishRequest{1 fishId} -&gt; {1 isSuccess, 2 weight float}: only the fish the last TryFish drew;
    /// weight uniform in the fish's [minWeight, maxWeight] (HomelandFishAttribute 8 / 9, floats in kg, 2 decimals). Pushes
    /// OnFishingRecordChanged After. Weight 0 (field omitted) is the intended result for the junk rows of the table (fish
    /// bone, old shoes, pearl), which carry no weight range: the client stores the reply's weight in
    /// HomeLandFishCtrl.curWeight (HomeLandFishWindow.&lt;Update&gt;b__21_0 0x43B1714) and its catch popup
    /// (HomeLandWindow.PopHomelandFishingSuccessNode MoveNext 0x43EC44C) prints "Common_Weight" only when curWeight &gt; 0,
    /// else a blank label and no "new record" mark.</summary>
    private static CommonReply CommitFish(CommonCtx ctx, string kind, uint fishId)
    {
        bool ok = false; float weight = 0; HomelandFishRecord? rec = null;
        string why = "";
        ctx.Mutate(a =>
        {
            var h = a.Online.Homeland;
            if (fishId == 0 || h.PendingFish != fishId) return false;
            h.PendingFish = 0;
            var row = ctx.Config.HomelandFish.GetValueOrDefault(fishId);
            float lo = row == null ? 0 : Math.Max(0, Math.Min(row.MinWeight, row.MaxWeight));
            float hi = row == null ? 0 : Math.Max(row.MinWeight, row.MaxWeight);
            if (hi > 0)
            {
                weight = MathF.Round(lo + (hi - lo) * AccountRng.Below(a.Online, 10_001) / 10_000f, 2);
                weight = Math.Clamp(weight, lo, hi);      // rounding never leaves the configured range
                if (!float.IsFinite(weight)) weight = 0;   // PERSIST-1: a NaN/Inf config row never reaches the save
            }
            else why = row == null ? " (fish not in the fish table)" : " (no weight range in the fish table)";
            h.Fishes[fishId] = h.Fishes.GetValueOrDefault(fishId) + 1;
            rec = h.FishingRecords.GetValueOrDefault(fishId) ?? new HomelandFishRecord();
            rec.Count++;
            rec.MaxWeight = Math.Max(rec.MaxWeight, weight);
            h.FishingRecords[fishId] = rec;
            ok = true;
            return true;
        });
        if (!ok) return Grants.Refuse(kind, $"fish {fishId} is not the pending catch");
        var w = CommonCodec.Ok();
        w.OptFloat(2, weight);
        var reply = new CommonReply(CommonCodec.ResponseFor(kind), w.ToArray(), $"fish {fishId} weight {weight}{why}");
        reply.After.AddRange(new ServerNotifyBuilder().Common(HomelandCodec.RecordChangedName,
            CommonCodec.Homeland(HomelandCodec.RecordChangedName), HomelandCodec.RecordChanged(fishId, rec!)).Pushes());
        return reply;
    }

    /// <summary>HomelandUseFishingRodRequest{1 id = seqId} -&gt; isSuccess when owned (0 = none, allowed).</summary>
    private static CommonReply UseRod(CommonCtx ctx, string kind, uint seq)
    {
        bool ok = false;
        ctx.Mutate(a =>
        {
            var h = a.Online.Homeland;
            if (seq != 0 && !h.Rods.ContainsKey(seq)) return false;
            ok = true;
            if (h.UsingRodId == seq) return false;
            h.UsingRodId = seq;
            return true;
        });
        return ok ? new CommonReply(CommonCodec.ResponseFor(kind), CommonCodec.OkBytes(), $"using rod {seq}") : Grants.Refuse(kind, $"rod {seq} not owned");
    }

    /// <summary>HomelandUseFishingBaitRequest{1 id = bait type} -&gt; isSuccess when owned (0 allowed).</summary>
    private static CommonReply UseBait(CommonCtx ctx, string kind, uint baitId)
    {
        bool ok = false;
        ctx.Mutate(a =>
        {
            var h = a.Online.Homeland;
            if (baitId != 0 && h.Baits.GetValueOrDefault(baitId) == 0) return false;
            ok = true;
            if (h.UsingBaitId == baitId) return false;
            h.UsingBaitId = baitId;
            return true;
        });
        return ok ? new CommonReply(CommonCodec.ResponseFor(kind), CommonCodec.OkBytes(), $"using bait {baitId}") : Grants.Refuse(kind, $"bait {baitId} not owned");
    }

    // ---- shop -------------------------------------------------------------------------------------------------------

    /// <summary>Deduct <paramref name="cost"/> in the homeland currency <paramref name="currency"/> (65 = crystals, any other
    /// = coins); false when short.</summary>
    private static bool Pay(HomelandState h, uint currency, ulong cost)
    {
        if (currency == RewardEngine.HomelandCrystal)
        {
            if (h.Crystals < cost) return false;
            h.Crystals -= (uint)cost;
        }
        else
        {
            if (h.Coins < cost) return false;
            h.Coins -= (uint)cost;
        }
        return true;
    }

    /// <summary>{2 coins, 3 crystals} after field 1 (the totals the client sets unconditionally).</summary>
    private static byte[] Totals(bool ok, HomelandState h)
    {
        var w = ok ? CommonCodec.Ok() : new ProtoWriter();
        w.OptVarint(2, h.Coins);
        w.OptVarint(3, h.Crystals);
        return w.ToArray();
    }

    /// <summary>HomelandBuyFishingRodRequest{1 id (rod type), 2 count} -&gt; {1 isSuccess, 2 coins, 3 crystals}. The rods arrive
    /// through AddFishingRodsNotice, pushed Before the reply (the client's handler does not add them).</summary>
    private static CommonReply BuyRod(CommonCtx ctx, string kind, uint rodId, uint count)
    {
        bool ok = false; string why = ""; byte[] value = [];
        AppliedRewards? res = null;
        ctx.Mutate(a =>
        {
            var h = a.Online.Homeland;
            bool changed = false;
            var row = ctx.Config.HomelandRods.GetValueOrDefault(rodId);
            if (row == null || row.Price == 0) why = $"rod {rodId} not for sale";
            else if (count == 0 || count > HomelandTables.MaxBuyCount) why = $"count {count}";
            else if (!Pay(h, row.CurrencyType, (ulong)row.Price * count)) why = "not enough currency";
            else
            {
                res = Grants.Apply(ctx, a, [new Reward(RewardEngine.HomelandFishingRod, count, rodId)]);
                ok = changed = true;
            }
            value = Totals(ok, h);
            return changed;
        });
        var reply = new CommonReply(CommonCodec.ResponseFor(kind), value, ok ? $"rod {rodId} x{count}" : $"refused ({why})");
        if (res != null) { reply.Before.AddRange(res.Before); reply.After.AddRange(res.After); }
        return reply;
    }

    /// <summary>HomelandBuyFishingBaitRequest{1 id, 2 count} -&gt; {1 isSuccess, 2 coins, 3 crystals}. Baits priced 0 or in
    /// gems (the Christmas / summer baits) are Colee rewards only: refused.</summary>
    private static CommonReply BuyBait(CommonCtx ctx, string kind, uint baitId, uint count)
    {
        bool ok = false; string why = ""; byte[] value = [];
        ctx.Mutate(a =>
        {
            var h = a.Online.Homeland;
            var row = ctx.Config.HomelandBaits.GetValueOrDefault(baitId);
            if (row == null || row.Price == 0 || row.CurrencyType == RewardEngine.Gem) why = $"bait {baitId} not for sale";
            else if (count == 0 || count > HomelandTables.MaxBuyCount) why = $"count {count}";
            else if (!Pay(h, row.CurrencyType, (ulong)row.Price * count)) why = "not enough currency";
            else
            {
                h.Baits[baitId] = Sat(h.Baits.GetValueOrDefault(baitId), count);
                ok = true;
            }
            value = Totals(ok, h);
            return ok;
        });
        return new CommonReply(CommonCodec.ResponseFor(kind), value, ok ? $"bait {baitId} x{count}" : $"refused ({why})");
    }

    /// <summary>HomelandSellFishRequest{1 fishes map&lt;fishId, count&gt;} -&gt; {1 isSuccess, 2 rewards}: coins (60) and
    /// crystals (65) from the fish table (zero rows omitted); every count must be owned.</summary>
    private static CommonReply SellFish(CommonCtx ctx, string kind, Dictionary<uint, uint> sell)
    {
        AppliedRewards? res = null; string why = "nothing to sell";
        ctx.Mutate(a =>
        {
            var h = a.Online.Homeland;
            if (sell.Count == 0 || sell.Values.Any(n => n == 0)) return false;
            ulong coins = 0, crystals = 0;
            foreach (var (id, n) in sell)
            {
                if (h.Fishes.GetValueOrDefault(id) < n) { why = $"fish {id} x{n} not owned"; return false; }
                var row = ctx.Config.HomelandFish.GetValueOrDefault(id);
                coins += (ulong)(row?.SellCoins ?? 0) * n;
                crystals += (ulong)(row?.SellCrystals ?? 0) * n;
            }
            foreach (var (id, n) in sell) Take(h.Fishes, id, n);
            var rewards = new List<Reward>();
            if (coins > 0) rewards.Add(new Reward(RewardEngine.HomelandCoin, (uint)Math.Min(coins, uint.MaxValue)));
            if (crystals > 0) rewards.Add(new Reward(RewardEngine.HomelandCrystal, (uint)Math.Min(crystals, uint.MaxValue)));
            res = Grants.Apply(ctx, a, rewards);
            return true;
        });
        return res != null ? Grants.Rewards(kind, res, "sold") : Grants.Refuse(kind, why);
    }

    /// <summary>HomelandExchangeItemRequest{1 index, 2 count} -&gt; {1 isSuccess, 2 rewards, 3 crystals, 4 weekTime,
    /// 5 exchangedCounter} from the client's 9-row table; weekly caps per index (counters reset when the week changes);
    /// weekTime is always the current week start (the client updates its counters only when it is non-zero).</summary>
    private static CommonReply ExchangeItem(CommonCtx ctx, string kind, uint index, uint count)
    {
        bool ok = false; string why = ""; byte[] value = [];
        AppliedRewards? res = null;
        ctx.Mutate(a =>
        {
            var h = a.Online.Homeland;
            uint week = (uint)Periods.WeekStart(ctx.UnixNow);
            bool changed = false;
            if (h.ExchangeWeekTime != week) { h.ExchangeWeekTime = week; h.ExchangedCounters.Clear(); changed = true; }
            var row = HomelandTables.Exchange.FirstOrDefault(r => r.Index == index);
            uint have = h.ExchangedCounters.GetValueOrDefault(index);
            if (row == null) why = $"index {index}";
            else if (count == 0 || count > HomelandTables.MaxBuyCount) why = $"count {count}";
            else if ((ulong)have + count > row.WeeklyCap) why = $"weekly cap {row.WeeklyCap}";
            else if (!Pay(h, RewardEngine.HomelandCrystal, (ulong)row.Price * count)) why = "not enough crystals";
            else
            {
                h.ExchangedCounters[index] = have + count;
                bool unique = row.Type is RewardEngine.Weapon or RewardEngine.UserIconFrame;
                res = Grants.Apply(ctx, a, [new Reward(row.Type, unique ? 1 : count, row.ItemId)]);
                ok = changed = true;
            }
            var w = ok ? CommonCodec.Ok() : new ProtoWriter();
            if (ok) CommonCodec.WriteRewards(w, 2, res!.Granted);
            w.OptVarint(3, h.Crystals);
            w.OptVarint(4, week);
            w.OptVarint(5, h.ExchangedCounters.GetValueOrDefault(index));
            value = w.ToArray();
            return changed;
        });
        var reply = new CommonReply(CommonCodec.ResponseFor(kind), value, ok ? $"exchange {index} x{count}" : $"refused ({why})");
        if (res != null) { reply.Before.AddRange(res.Before); reply.After.AddRange(res.After); }
        return reply;
    }

    /// <summary>Store the homeland_props minCount seed once (the login push shows it before that).</summary>
    private static bool EnsureProps(HomelandState h, GameConfig cfg)
    {
        if (h.PropsSeeded || cfg.HomelandProps.Count == 0) return false;
        foreach (var (id, n) in HomelandCodec.EffectiveProps(h, cfg)) h.Props[id] = n;
        h.PropsSeeded = true;
        return true;
    }

    /// <summary>BuyHomelandPropsRequest{1 itemId, 2 count} -&gt; {1 code, 2 homelandCoins, 3 itemCount}: 2 unknown prop,
    /// 3 not enough coins, 4 over maxCount.</summary>
    private static CommonReply BuyProps(CommonCtx ctx, string kind, uint itemId, uint count)
    {
        int code = 1; byte[] value = [];
        ctx.Mutate(a =>
        {
            var h = a.Online.Homeland;
            bool changed = EnsureProps(h, ctx.Config);
            var row = ctx.Config.HomelandProps.GetValueOrDefault(itemId);
            uint have = h.Props.GetValueOrDefault(itemId);
            if (row == null || count == 0 || count > HomelandTables.MaxBuyCount) code = UnsupportedProps;
            else if (row.MaxCount > 0 && (ulong)have + count > row.MaxCount) code = LimitedCount;
            else if (!Pay(h, RewardEngine.HomelandCoin, (ulong)row.Price * count)) code = InsufficientCoins;
            else { h.Props[itemId] = have + count; changed = true; }
            var w = CommonCodec.Code(code);
            w.OptVarint(2, h.Coins);
            w.OptVarint(3, h.Props.GetValueOrDefault(itemId));
            value = w.ToArray();
            return changed;
        });
        return new CommonReply(CommonCodec.ResponseFor(kind), value, code == 1 ? $"prop {itemId} x{count}" : $"refused code={code} (prop {itemId} x{count})");
    }

    /// <summary>ExchangeHomelandCoinsRequest{1 useProps = 2 Gem, 2 costCount} -&gt; {1 code, 2 homelandCoins}: 100 coins per
    /// gem (gems are pinned: nothing deducted).</summary>
    private static CommonReply ExchangeCoins(CommonCtx ctx, string kind, uint useProps, uint gems)
    {
        int code = 1; byte[] value = [];
        ctx.Mutate(a =>
        {
            var h = a.Online.Homeland;
            if (useProps != UseGems || gems == 0) code = UnsupportedProps;
            else h.Coins = Sat(h.Coins, (uint)Math.Min((ulong)gems * HomelandTables.CoinsPerGem, uint.MaxValue));
            var w = CommonCodec.Code(code);
            w.OptVarint(2, h.Coins);
            value = w.ToArray();
            return code == 1;
        });
        return new CommonReply(CommonCodec.ResponseFor(kind), value, code == 1 ? $"+{(ulong)gems * HomelandTables.CoinsPerGem} coins" : $"refused code={code}");
    }

    /// <summary>PrayHomelandRequest{1 prayType 2 once / 3 ten} -&gt; {1 code, 2 homelandCoins, 3 rewards}. The coins total is
    /// the one after the cost, before the drawn rewards (the client sets it, then adds the rewards). Pool INFERRED.</summary>
    private static CommonReply Pray(CommonCtx ctx, string kind, uint prayType)
    {
        int code = 1; byte[] value = []; AppliedRewards? res = null;
        ctx.Mutate(a =>
        {
            var h = a.Online.Homeland;
            uint draws = prayType == PrayOnce ? 1u : prayType == PrayTen ? 10u : 0u;
            uint cost = prayType == PrayOnce ? HomelandTables.PrayOnceCost : HomelandTables.PrayTenCost;
            bool changed = false;
            if (draws == 0) code = PrayVersionTooOld;
            else if (!Pay(h, RewardEngine.HomelandCoin, cost)) code = InsufficientCoins;
            var w = CommonCodec.Code(code);
            w.OptVarint(2, h.Coins);
            if (code == 1)
            {
                var props = ctx.Config.HomelandProps.Values.Where(p => !p.IsShowStore && p.ActivityFlag.Length == 0).OrderBy(p => p.Id).ToList();
                var weights = HomelandTables.PrayPool.Select(r => r.Type == RewardEngine.HomelandItem && props.Count == 0 ? 0 : r.Permille).ToList();
                var rewards = new List<Reward>();
                for (int i = 0; i < draws; i++)
                {
                    var row = HomelandTables.PrayPool[Math.Max(0, AccountRng.Weighted(a.Online, weights))];
                    uint item = row.Type == RewardEngine.HomelandItem ? props[(int)AccountRng.Below(a.Online, (uint)props.Count)].Id : row.ItemId;
                    rewards.Add(new Reward(row.Type, row.Num, item));
                }
                res = Grants.Apply(ctx, a, rewards);
                CommonCodec.WriteRewards(w, 3, res.Granted);
                changed = true;
            }
            value = w.ToArray();
            return changed;
        });
        var reply = new CommonReply(CommonCodec.ResponseFor(kind), value, code == 1 ? $"pray x{(prayType == PrayOnce ? 1 : 10)} rewards [{string.Join(" ", res!.Granted)}]" : $"refused code={code}");
        if (res != null) { reply.Before.AddRange(res.Before); reply.After.AddRange(res.After); }
        return reply;
    }

    // ---- gifts and progress -------------------------------------------------------------------------------------------

    /// <summary>A once-per-condition grant: <paramref name="claim"/> returns the rewards (null = refused, with a reason).</summary>
    private static CommonReply Claim(CommonCtx ctx, string kind, Func<LocalAccount, List<Reward>?> claim, string what)
    {
        AppliedRewards? res = null;
        ctx.Mutate(a =>
        {
            var list = claim(a);
            if (list == null) return false;
            res = Grants.Apply(ctx, a, list);
            return true;
        });
        return res != null ? Grants.Rewards(kind, res, what) : Grants.Refuse(kind, $"{what}: already claimed or not available");
    }

    /// <summary>GetHomelandFreeGiftRequest -&gt; {1 isSuccess, 2 rewards}: 200 coins once a day (daily key 48).</summary>
    private static CommonReply FreeGift(CommonCtx ctx, string kind) => Claim(ctx, kind, a =>
        a.Online.Daily.TakeUpTo(DailyKeys.HomelandFreeGift, 1, 1, ctx.UnixNow) == 1
            ? [new Reward(RewardEngine.HomelandCoin, HomelandTables.FreeGiftCoins)] : null, "free gift");

    /// <summary>ReceiveHomelandRewardsRequest{1 count} -&gt; {1 isSuccess, 2 rewards}: accepted when count is the next step
    /// (record 16 + 50, while record 16 &lt;= 499): 1000 coins on multiples of 100, else 500; record 16 = count.</summary>
    private static CommonReply CollectionReward(CommonCtx ctx, string kind, uint count) => Claim(ctx, kind, a =>
    {
        uint done = a.Records.GetValueOrDefault(RecordCollection);
        if (done > HomelandTables.CollectionMaxRecord || count != done + HomelandTables.CollectionStep) return null;
        AvatarProfileHandlers.SetRecord(a, RecordCollection, count);
        return [new Reward(RewardEngine.HomelandCoin, count % 100 == 0 ? HomelandTables.CollectionCoinsRound : HomelandTables.CollectionCoins)];
    }, $"collection {count}");

    /// <summary>Avatar records: 16 = highest collection score rewarded, 17 = homeland guide done.</summary>
    public const uint RecordCollection = 16, RecordGuide = 17;

    /// <summary>CompleteHomelandGuideRequest -&gt; {1 isSuccess, 2 rewards} once (record 17 = 1).</summary>
    private static CommonReply Guide(CommonCtx ctx, string kind) => Claim(ctx, kind, a =>
    {
        if (a.Records.GetValueOrDefault(RecordGuide) != 0) return null;
        AvatarProfileHandlers.SetRecord(a, RecordGuide, 1);
        return [.. HomelandTables.GuideRewards()];
    }, "guide");

    /// <summary>UpdateHomelandWeaponRackItemsRequest{1 items} -&gt; {1 isSuccess, 2 items} (the same items; AvatarData 36).</summary>
    private static CommonReply WeaponRack(CommonCtx ctx, string kind, List<(int Field, int Wire, ulong Varint, byte[] Bytes)> fields)
    {
        List<WeaponRackEntry> items;
        try { items = fields.Where(f => f.Field == 1 && f.Wire == 2).Select(f => HomelandCodec.ParseRackItem(f.Bytes)).Take(HomelandTables.MaxRackItems).ToList(); }
        catch (FormatException) { return Grants.Refuse(kind, "malformed rack item"); }
        ctx.Mutate(a => { a.Online.Homeland.WeaponRackItems = items; return true; });
        var w = CommonCodec.Ok();
        foreach (var e in items) w.LenField(2, HomelandCodec.RackItem(e));
        return new CommonReply(CommonCodec.ResponseFor(kind), w.ToArray(), $"rack {items.Count} item(s)");
    }

    // ---- Colee shop ----------------------------------------------------------------------------------------------------

    /// <summary>ColeeShopReceiveWelcomeGiftRequest -&gt; 50 Christmas bait, once.</summary>
    private static CommonReply ColeeWelcome(CommonCtx ctx, string kind) => Claim(ctx, kind, a =>
    {
        var c = a.Online.Homeland.Colee;
        if (c.WelcomeGiftReceived) return null;
        c.WelcomeGiftReceived = true;
        return [new Reward(RewardEngine.HomelandFishingBait, HomelandTables.WelcomeBait, HomelandTables.ChristmasBait)];
    }, "Colee welcome gift");

    /// <summary>ColeeShopReceiveFreeGiftRequest -&gt; 25 Christmas bait + 1 ice fish, once a day.</summary>
    private static CommonReply ColeeFreeGift(CommonCtx ctx, string kind) => Claim(ctx, kind, a =>
    {
        var c = a.Online.Homeland.Colee;
        ulong today = Periods.DayStart(ctx.UnixNow);
        if (c.LastFreeGiftDay == today) return null;
        c.LastFreeGiftDay = today;
        return [new Reward(RewardEngine.HomelandFishingBait, HomelandTables.DailyFreeBait, HomelandTables.ChristmasBait),
                new Reward(RewardEngine.HomelandFish, HomelandTables.DailyFreeFish, HomelandTables.IceFish)];
    }, "Colee daily gift");

    /// <summary>ColeeShopSlotRequest{1 count} -&gt; {1 isSuccess, 2 rewards, 3 hasSlotedCount}: one ice fish per draw from the
    /// client's preview table; limited items are never granted twice (their weight drops to 0 once owned); every 50th
    /// draw is a limited item not yet owned while one is left (pity, INFERRED from PitySlotTotal).</summary>
    private static CommonReply ColeeSlot(CommonCtx ctx, string kind, uint count)
    {
        AppliedRewards? res = null; uint total = 0; string why = "";
        ctx.Mutate(a =>
        {
            var h = a.Online.Homeland;
            if (count == 0 || count > 100) { why = $"count {count}"; return false; }
            if (h.Fishes.GetValueOrDefault(HomelandTables.IceFish) < count) { why = "not enough ice fish"; return false; }
            Take(h.Fishes, HomelandTables.IceFish, count);
            var rewards = new List<Reward>();
            var owned = new HashSet<(uint, uint)>();
            for (int i = 0; i < count; i++)
            {
                h.Colee.SlotCount++;
                bool Has(HomelandTables.ColeeRow r) => owned.Contains((r.Type, r.ItemId)) || Grants.IsOwned(a, new Reward(r.Type, 1, r.ItemId))
                    || (r.Type == RewardEngine.ArmorInlayCard && a.Online.Props.NewArmorInlayCards.ContainsKey(r.ItemId))
                    || (r.Type == RewardEngine.SurvivalGuard && a.SurvivalGuards.Contains(r.ItemId));
                bool pity = h.Colee.SlotCount % HomelandTables.ColeePity == 0;
                var weights = HomelandTables.ColeePool.Select(r => r.Limited ? (Has(r) ? 0 : r.Permille) : (pity ? 0 : r.Permille)).ToList();
                int pick = AccountRng.Weighted(a.Online, weights);
                if (pick < 0) pick = AccountRng.Weighted(a.Online, HomelandTables.ColeePool.Select(r => r.Limited ? 0 : r.Permille).ToList());
                var row = HomelandTables.ColeePool[pick];
                if (row.Limited) owned.Add((row.Type, row.ItemId));
                rewards.Add(new Reward(row.Type, row.Num, row.ItemId) { Limit = row.Limited ? 1u : 0u });
            }
            res = Grants.Apply(ctx, a, rewards);
            total = h.Colee.SlotCount;
            return true;
        });
        if (res == null) return Grants.Refuse(kind, why);
        var w = CommonCodec.Ok();
        CommonCodec.WriteRewards(w, 2, res.Granted);
        w.OptVarint(3, total);
        return Grants.Reply(kind, w, res, $"Colee x{count} (total {total}) rewards [{string.Join(" ", res.Granted)}]");
    }

    /// <summary>ColeeShopHireFishingRequest -&gt; one ice fish per Christmas bait; all Christmas bait is consumed (the client
    /// removes it). Needs the hire unlock (granted at creation).</summary>
    private static CommonReply ColeeHire(CommonCtx ctx, string kind) => Claim(ctx, kind, a =>
    {
        var h = a.Online.Homeland;
        uint baits = h.Baits.GetValueOrDefault(HomelandTables.ChristmasBait);
        if (!h.Colee.HireFishingUnlocked || baits == 0) return null;
        h.Baits.Remove(HomelandTables.ChristmasBait);
        if (h.UsingBaitId == HomelandTables.ChristmasBait) h.UsingBaitId = 0;
        return [new Reward(RewardEngine.HomelandFish, baits, HomelandTables.IceFish)];
    }, "Colee hire fishing");

    /// <summary>ColeeShopAutoFishRequest -&gt; {1 isSuccess, 2 rewards, 3 lastAutoFishDay}: 3 ice fish per whole day since the
    /// last collection (the client's ColeeShopAutoFishingExpectedCount); nothing to collect = refused.</summary>
    private static CommonReply ColeeAutoFish(CommonCtx ctx, string kind)
    {
        AppliedRewards? res = null; ulong today = Periods.DayStart(ctx.UnixNow);
        ctx.Mutate(a =>
        {
            var c = a.Online.Homeland.Colee;
            if (c.LastAutoFishDay == 0 || today <= c.LastAutoFishDay) return false;
            ulong n = (today - c.LastAutoFishDay) / Periods.Day * HomelandTables.AutoFishPerDay;
            if (n == 0) return false;
            c.LastAutoFishDay = today;
            res = Grants.Apply(ctx, a, [new Reward(RewardEngine.HomelandFish, (uint)Math.Min(n, 9999), HomelandTables.IceFish)]);
            return true;
        });
        if (res == null) return Grants.Refuse(kind, "no auto-fished catch to collect");
        var w = CommonCodec.Ok();
        CommonCodec.WriteRewards(w, 2, res.Granted);
        w.OptVarint(3, today);
        return Grants.Reply(kind, w, res, $"Colee auto fish rewards [{string.Join(" ", res.Granted)}]");
    }

    // ---- helpers ------------------------------------------------------------------------------------------------------

    private static void Take(Dictionary<uint, uint> map, uint id, uint n)
    {
        uint left = map.GetValueOrDefault(id) - Math.Min(n, map.GetValueOrDefault(id));
        if (left == 0) map.Remove(id); else map[id] = left;
    }

    private static uint Sat(uint a, uint b) => a > uint.MaxValue - b ? uint.MaxValue : a + b;

    /// <summary>A float field (wire 5), 0 when absent.</summary>
    private static float Float(List<(int Field, int Wire, ulong Varint, byte[] Bytes)> fields, int field)
    {
        foreach (var f in fields) if (f.Field == field && f.Wire == 5) return BitConverter.UInt32BitsToSingle((uint)f.Varint);
        return 0;
    }

    /// <summary>map&lt;uint32, uint32&gt; entries of a field; malformed entries are skipped.</summary>
    private static Dictionary<uint, uint> U32Map(List<(int Field, int Wire, ulong Varint, byte[] Bytes)> fields, int field)
    {
        var map = new Dictionary<uint, uint>();
        foreach (var f in fields.Where(f => f.Field == field && f.Wire == 2))
        {
            var e = CommonCodec.TryVarints(f.Bytes);
            if (e == null) continue;
            uint k = (uint)Math.Min(e.GetValueOrDefault(1), uint.MaxValue), n = (uint)Math.Min(e.GetValueOrDefault(2), uint.MaxValue);
            map[k] = map.GetValueOrDefault(k) + n;
        }
        return map;
    }
}
