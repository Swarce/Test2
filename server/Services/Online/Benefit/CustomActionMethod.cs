using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Rewards;

namespace Cnr.Services.Online.Benefit;

/// <summary>
/// KBE base method 54 <c>notifyCustomAction(INT32 action, UNICODE text, INT32 extra, INT32, INT32)</c>
/// (avatar_table.txt:56) -> alias 25 <c>onCustomActionResultNew(INT32 result, INT32 action, INT32 extra, BLOB
/// RewardList)</c>. Taken over from AvatarProfileHandlers (design §2.5 "profile cross-group"): with the coupon skip-ad
/// path every ad completes, so action 1 WatchAdsForGem becomes a grant: 200 with a non-empty RewardList (the client's
/// CommonCtrl::OnCustomActionResult dereferences the list on 200, an empty blob would be a null list), gems x50 (a
/// pinned currency: echoed only; INFERRED amount), at most <see cref="WatchAdsForGemDailyCap"/> a day (beyond it the
/// old refusal -1 closes the spinner). Every other action keeps the old behaviour: 200, no rewards, and the record the
/// client writes for it persisted (AvatarProfileCodec.CustomActionRecord). Expected; to be confirmed on a device.
/// </summary>
public sealed class CustomActionMethod : IKbeMethodHandler
{
    public const int WatchAdsForGem = 1;
    public const uint GemsPerAd = 50;
    public const int WatchAdsForGemDailyCap = 10;
    /// <summary>Server-side daily counter key for WatchAdsForGem (a private key: the client's own key is not traced).</summary>
    public const uint DailyKeyWatchAdsForGem = 1001;
    public const int RefusedCode = -1;

    public ushort Utype => AvatarDef.Req.NotifyCustomAction;

    public KbeMethodResult Handle(KbeMethodCtx ctx, KbeReader args)
    {
        int action = args.I32();
        string text = args.Unicode();
        int extra = args.I32();
        if (action == WatchAdsForGem)
        {
            bool granted = false;
            ctx.Mutate(a =>
            {
                granted = a.Online.Daily.TakeUpTo(DailyKeyWatchAdsForGem, 1, WatchAdsForGemDailyCap, ctx.UnixNow) > 0;
                return granted;
            });
            if (!granted)
                return new KbeMethodResult($"notifyCustomAction(WatchAdsForGem) -> onCustomActionResultNew({RefusedCode}) (daily cap {WatchAdsForGemDailyCap})",
                    new KbePush(AvatarDef.Method_onCustomActionResultNew, AvatarProfileCodec.CustomActionResult(RefusedCode, action, extra, [])));
            var list = RewardList.Encode([new Reward(RewardEngine.Gem, GemsPerAd)]);
            return new KbeMethodResult($"notifyCustomAction(WatchAdsForGem) -> onCustomActionResultNew(200, gems x{GemsPerAd})",
                new KbePush(AvatarDef.Method_onCustomActionResultNew, AvatarProfileCodec.CustomActionResult(AvatarDef.SuccessCode, action, extra, list)));
        }
        var rec = AvatarProfileCodec.CustomActionRecord(action, extra);
        if (rec is { } kv && kv.Key != AvatarDef.PinnedRecordKey)
            ctx.Store.MutateIf(ctx.AccountId, a => AvatarProfileHandlers.SetRecord(a, kv.Key, kv.Value));
        return new KbeMethodResult($"notifyCustomAction(action={action}, extra={extra}, len={text.Length}) -> onCustomActionResultNew(200, no rewards)" +
                                   (rec is { } p ? $" record[{p.Key}]={p.Value}" : ""),
            new KbePush(AvatarDef.Method_onCustomActionResultNew, AvatarProfileCodec.CustomActionResult(AvatarDef.SuccessCode, action, extra, [])));
    }
}
