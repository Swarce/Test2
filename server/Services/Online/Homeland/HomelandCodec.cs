using Cnr.Core;
using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Config;

namespace Cnr.Services.Online.Homeland;

/// <summary>
/// Encoders for the homeland messages (riovox.protocol.homeland.client, field numbers from the client's descriptors):
/// HomelandSpace{1 hasGenerated, 2 coins, 3 crystals, 4 props map, 5 rods map&lt;seqId, FishingRod{1 id, 2 persistance}&gt;,
/// 6 baits map, 7 fishes map, 8 fishingRecords map&lt;fishId, FishingRecord{1 totalCount, 2 maxWeight float}&gt;,
/// 9 usingRodId, 10 usingBaitId, 11 exchangeWeekTime, 12 exchangedCounters map, 13 coleeShop}, ColeeShop{1
/// hasReceivedGift, 2 lastReceiveFreeGiftDay, 3 hasSlotedCount, 4 hireFishingUnlocked, 5 lastAutoFishDay, 6 name},
/// OnFishingRecordChanged{1 fishId, 2 record}, and common.client HomelandShared{1 weaponRackItems WeaponRackItem{1
/// isCustom, 2 weaponId, 3 skinId}} (AvatarData 36). Canonical output: ascending fields, proto3 defaults omitted.
/// </summary>
public static class HomelandCodec
{
    public const string SpaceName = "HomelandSpace", ColeeName = "ColeeShop", RecordChangedName = "OnFishingRecordChanged";

    /// <summary>The props the client should see: the stored counts, plus <c>minCount</c> of every configured prop while
    /// the seed has not been stored yet (<see cref="HomelandState.PropsSeeded"/>).</summary>
    public static Dictionary<uint, uint> EffectiveProps(HomelandState h, GameConfig cfg)
    {
        var props = new Dictionary<uint, uint>(h.Props);
        if (!h.PropsSeeded)
            foreach (var row in cfg.HomelandProps.Values)
                if (row.MinCount > props.GetValueOrDefault(row.Id)) props[row.Id] = row.MinCount;
        return props;
    }

    public static byte[] Space(HomelandState h, GameConfig cfg)
    {
        var w = new ProtoWriter();
        w.OptBool(1, h.HasGenerated);
        w.OptVarint(2, h.Coins);
        w.OptVarint(3, h.Crystals);
        CommonCodec.WriteU32Map(w, 4, EffectiveProps(h, cfg));
        CommonCodec.WriteMessageMap(w, 5, h.Rods, Rod);
        CommonCodec.WriteU32Map(w, 6, h.Baits);
        CommonCodec.WriteU32Map(w, 7, h.Fishes);
        CommonCodec.WriteMessageMap(w, 8, h.FishingRecords, Record);
        w.OptVarint(9, h.UsingRodId);
        w.OptVarint(10, h.UsingBaitId);
        w.OptVarint(11, h.ExchangeWeekTime);
        CommonCodec.WriteU32Map(w, 12, h.ExchangedCounters);
        if (h.Colee.Name.Length > 0) w.LenField(13, Colee(h.Colee));
        return w.ToArray();
    }

    public static byte[] Rod(HomelandRod r)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, r.RodId);
        w.OptVarint(2, r.Persistance);
        return w.ToArray();
    }

    public static byte[] Record(HomelandFishRecord r)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, r.Count);
        w.OptFloat(2, r.MaxWeight);
        return w.ToArray();
    }

    public static byte[] Colee(ColeeShopState c)
    {
        var w = new ProtoWriter();
        w.OptBool(1, c.WelcomeGiftReceived);
        w.OptVarint(2, (uint)c.LastFreeGiftDay);
        w.OptVarint(3, c.SlotCount);
        w.OptBool(4, c.HireFishingUnlocked);
        w.OptVarint(5, (uint)c.LastAutoFishDay);
        w.OptString(6, c.Name);
        return w.ToArray();
    }

    public static byte[] RecordChanged(uint fishId, HomelandFishRecord r)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, fishId);
        w.LenField(2, Record(r));
        return w.ToArray();
    }

    public static byte[] RackItem(WeaponRackEntry e)
    {
        var w = new ProtoWriter();
        w.OptBool(1, e.IsCustom);
        w.OptVarint(2, e.WeaponId);
        w.OptVarint(3, e.SkinId);
        return w.ToArray();
    }

    /// <summary>HomelandShared{1 weaponRackItems}.</summary>
    public static byte[] Shared(IEnumerable<WeaponRackEntry> items)
    {
        var w = new ProtoWriter();
        foreach (var e in items) w.LenField(1, RackItem(e));
        return w.ToArray();
    }

    /// <summary>Parse one WeaponRackItem (unknown fields skipped); throws FormatException on malformed bytes.</summary>
    public static WeaponRackEntry ParseRackItem(byte[] b)
    {
        var e = new WeaponRackEntry();
        var pr = new ProtoReader(b);
        while (pr.ReadTag(out int f, out int wire))
        {
            switch (f, wire)
            {
                case (1, 0): e.IsCustom = pr.Varint() != 0; break;
                case (2, 0): e.WeaponId = (uint)pr.Varint(); break;
                case (3, 0): e.SkinId = (uint)pr.Varint(); break;
                default: pr.Skip(wire); break;
            }
        }
        return e;
    }
}

/// <summary>
/// The homeland space a migration creates (online-full.md §3.7; INFERRED starter amounts in <see cref="HomelandTables"/>):
/// hasGenerated, 2000 coins, one Primary rod (seq 1, durability 20) in use, 20 Primary bait in use, and the Colee shop
/// opened with its name and both pack unlocks (hire fishing, auto fishing from the feature epoch's day), which the client
/// shows as Pack3 / Pack4 owned. Idempotent by <see cref="HomelandState.HasGenerated"/>.
/// </summary>
public sealed class HomelandSeeder : IOnlineSeeder
{
    public bool Seed(LocalAccount a, DateTimeOffset now, OnlineSettings settings)
    {
        var h = a.Online.Homeland;
        if (h.HasGenerated) return false;
        h.HasGenerated = true;
        h.Coins = Math.Max(h.Coins, HomelandTables.StartCoins);
        if (h.NextRodSeq == 0) h.NextRodSeq = 1;
        uint seq = h.NextRodSeq++;
        h.Rods[seq] = new HomelandRod { RodId = HomelandTables.StartRodType, Persistance = HomelandTables.StartRodPersistance };
        h.UsingRodId = seq;
        h.Baits[HomelandTables.StartBait] = h.Baits.GetValueOrDefault(HomelandTables.StartBait) + HomelandTables.StartBaitCount;
        h.UsingBaitId = HomelandTables.StartBait;
        ulong epoch = a.Online.FeatureEpoch != 0 ? a.Online.FeatureEpoch : Periods.Unix(now);
        h.Colee.Name = Notify.ServerSwitchesBuilder.ColeeShopName;
        h.Colee.HireFishingUnlocked = true;
        if (h.Colee.LastAutoFishDay == 0) h.Colee.LastAutoFishDay = Periods.DayStart(epoch);
        return true;
    }
}

/// <summary>The full HomelandSpace as a CommonNotify (type_url homeland.client) in the login state batch, at every login
/// of a migrated account (it is not in AvatarData; the only setter is OnCommonNotified). Never re-pushed after a reply.</summary>
public sealed class HomelandLoginSource : ILoginPushSource
{
    public LoginPushSlot Slot => LoginPushSlot.CommonNotifyState;

    public List<KbePush> Pushes(LocalAccount a, LoginContext ctx, Notify.ServerNotifyBuilder notify)
    {
        if (a.Online.SchemaVersion < 1 || !a.Online.Homeland.HasGenerated) return [];
        notify.Common(HomelandCodec.SpaceName, CommonCodec.Homeland(HomelandCodec.SpaceName), HomelandCodec.Space(a.Online.Homeland, ctx.Config));
        return [];
    }
}

/// <summary>AvatarData 36 homelandShared (the weapon rack), only when the player has set one.</summary>
public sealed class HomelandContributor : IAvatarDataContributor
{
    public const int FHomelandShared = 36;

    public void Contribute(LocalAccount a, AvatarDataParts parts)
    {
        var items = a.Online.Homeland.WeaponRackItems;
        if (items.Count > 0) parts.Top.Len(FHomelandShared, HomelandCodec.Shared(items));
    }
}
