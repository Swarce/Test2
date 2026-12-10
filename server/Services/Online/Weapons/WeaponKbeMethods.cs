using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Config;
using Cnr.Services.Online.Rewards;

namespace Cnr.Services.Online.Weapons;

/// <summary>Shared draw of weapon inlay cards for the card chest and the debris exchange (isSlots cards of weapon_inlay,
/// grade-weighted, INFERRED weights).</summary>
public static class InlayCardDraw
{
    public static IReadOnlyList<WeaponInlayRow> Pool(GameConfig cfg)
        => cfg.WeaponInlays.Values.Where(r => r.IsSlots && r.Id != 0).OrderBy(r => r.Id).ToList();

    public static uint Draw(LocalAccount a, IReadOnlyList<WeaponInlayRow> pool)
        => pool[Math.Max(AccountRng.Weighted(a.Online, pool.Select(r => WeaponTables.CardGradeWeight(r.Grade)).ToList()), 0)].Id;
}

/// <summary>
/// reqExchangeWeaponInlayDebrisForCards (utype 99, avatar_table.txt:78, no arguments) -> alias 62
/// onReqExchangeWeaponInlayDebrisForCards(INT32, UINT32 cardId, UINT32 cost) (avatar_table.txt:167). On 200 the client
/// subtracts min(debris, cost) from its inlay debris and adds one card; the server draws the card (an isSlots card) and
/// charges <see cref="WeaponTables.CardExchangeCost"/> debris. Short of debris, or no card table: -1 (the spinner closes,
/// nothing changes). Expected; to be confirmed on a device.
/// </summary>
public sealed class ExchangeInlayDebrisMethod : IKbeMethodHandler
{
    /// <summary>onReqExchangeWeaponInlayDebrisForCards (avatar_table.txt:167: alias 62, utype 193).</summary>
    public const byte ReplyAlias = 62;

    public ushort Utype => AvatarDef.Req.ExchangeWeaponInlayDebrisForCards;

    public KbeMethodResult Handle(KbeMethodCtx ctx, KbeReader args)
    {
        var pool = InlayCardDraw.Pool(ctx.Config);
        uint card = 0;
        uint cost = WeaponTables.CardExchangeCost;
        ctx.Mutate(a =>
        {
            var p = a.Online.Props;
            if (pool.Count == 0 || p.WeaponInlayDebris < cost) return false;
            card = InlayCardDraw.Draw(a, pool);
            p.WeaponInlayDebris -= cost;
            p.WeaponInlayCards[card] = p.WeaponInlayCards.GetValueOrDefault(card) + 1;
            return true;
        });
        var w = new KbeWriter();
        w.I32(card != 0 ? AvatarDef.SuccessCode : -1);
        w.U32(card);
        w.U32(card != 0 ? cost : 0);
        return new KbeMethodResult(card != 0 ? $"reqExchangeWeaponInlayDebrisForCards -> 200 card {card} (-{cost} debris)"
                                             : "reqExchangeWeaponInlayDebrisForCards -> -1 (debris short or no card table)",
            new KbePush(ReplyAlias, w.ToArray()));
    }
}

/// <summary>
/// reqSlotWeaponInlayCardOrDebris (utype 101, avatar_table.txt:80 <c>INT32 propsType, UINT32 count, UINT8 isFree</c>) ->
/// alias 74 onReqSlotWeaponInlayCardOrDebris(INT32, INT32, UINT32, UINT8, BLOB RewardList) (avatar_table.txt:179): the
/// card chest. 200 + the request echo + <c>count</c> rewards {30 WeaponInlayCard, 1, card}; the client applies the list
/// (TryAddRewardsToUserData), the server mirrors it. Currencies are pinned offline. No card table: -1. Expected; to be
/// confirmed on a device.
/// </summary>
public sealed class SlotInlayCardMethod : IKbeMethodHandler
{
    public const uint MaxCount = 10;
    /// <summary>onReqSlotWeaponInlayCardOrDebris (avatar_table.txt:179: alias 74, utype 195).</summary>
    public const byte ReplyAlias = 74;

    public ushort Utype => AvatarDef.Req.SlotWeaponInlayCardOrDebris;

    public KbeMethodResult Handle(KbeMethodCtx ctx, KbeReader args)
    {
        int propsType = args.I32();
        uint count = args.U32();
        byte isFree = args.U8();
        var pool = InlayCardDraw.Pool(ctx.Config);
        uint n = Math.Clamp(count, 1, MaxCount);
        List<Reward>? granted = null;
        ctx.Mutate(a =>
        {
            if (pool.Count == 0) return false;
            var rewards = new List<Reward>();
            for (uint i = 0; i < n; i++) rewards.Add(new Reward(RewardEngine.WeaponInlayCard, 1, InlayCardDraw.Draw(a, pool)));
            granted = RewardEngine.Apply(a, rewards, RewardSource.ClientApplies, ctx.Clock.Now, ctx.Config).Granted;
            return true;
        });
        var w = new KbeWriter();
        w.I32(granted != null ? AvatarDef.SuccessCode : -1);
        w.I32(propsType);
        w.U32(count);
        w.U8(isFree);
        w.Blob(granted != null ? RewardList.Encode(granted) : []);
        return new KbeMethodResult(granted != null
                ? $"reqSlotWeaponInlayCardOrDebris(propsType={propsType}, count={count}) -> 200 cards [{string.Join(",", granted.Select(r => r.ItemId))}]"
                : "reqSlotWeaponInlayCardOrDebris -> -1 (no card table)",
            new KbePush(ReplyAlias, w.ToArray()));
    }
}

/// <summary>
/// notifyPropsExpired (utype 53, avatar_table.txt:55 <c>INT32 propsType, UINT32 id</c>), sent after the client dropped an
/// expired weapon try card (propsType 6) locally. The server deletes its copy (so login stops handing it back) and pushes
/// alias 99 onWeaponTryCardExpired(UINT32 weaponId, UINT32 level, FLOAT discount 0) (avatar_table.txt:204), which offers
/// the buy prompt for a weapon that is not owned. Other props types: nothing to do (no reply exists).
/// </summary>
public sealed class PropsExpiredMethod : IKbeMethodHandler
{
    public const int PropsWeaponTryCard = 6;

    public ushort Utype => AvatarDef.Req.NotifyPropsExpired;

    public KbeMethodResult Handle(KbeMethodCtx ctx, KbeReader args)
    {
        int type = args.I32();
        uint id = args.U32();
        if (type != PropsWeaponTryCard) return new KbeMethodResult($"notifyPropsExpired(type={type}, id={id}) -> nothing to do");
        uint level = 0;
        bool had = false;
        ctx.Mutate(a =>
        {
            if (!a.Online.Props.TryCards.Remove(id, out var card)) return false;
            had = true;
            level = card.Level;
            return true;
        });
        if (!had) return new KbeMethodResult($"notifyPropsExpired(try card {id}) -> no stored card");
        var w = new KbeWriter();
        w.U32(id);
        w.U32(level);
        w.Float(0f);
        return new KbeMethodResult($"notifyPropsExpired(try card {id}) -> removed, onWeaponTryCardExpired(lv {level})",
            new KbePush(AvatarDef.Method_onWeaponTryCardExpired, w.ToArray()));
    }
}
