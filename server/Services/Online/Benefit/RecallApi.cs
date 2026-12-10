using Cnr.Core;
using Cnr.Services.Frontend;
using Cnr.Services.Online.Common;

namespace Cnr.Services.Online.Benefit;

/// <summary>
/// The <c>/api recall/*</c> service (package riovox.protocol.recall.client; online-full.md §3.5): "invite inactive friends
/// back", a feature about other players. Its screens stay hidden offline (no ConfigNotify 21 recallConfig is sent), so
/// every call is a typed refusal: the all-defaults message (is_success=false, result_code 0, no rewards, no avatars),
/// except ReceiveRecalledGift which names NotInEvent. Every call logs one line. Expected; to be confirmed on a device.
/// </summary>
public static class RecallApi
{
    public const string Pkg = "riovox.protocol.recall.client.";

    /// <summary>The nine methods and their response messages.</summary>
    public static readonly IReadOnlyList<(string Method, string Response)> Methods =
    [
        ("GetBasicInfos", "GetBasicInfosResponse"),
        ("GetCurrentBasicInfos", "GetCurrentBasicInfosResponse"),
        ("CommitRecallerCode", "CommitRecallerCodeResponse"),
        ("ReceiveRewards", "ReceiveRewardsResponse"),
        ("ReceiveRecalledGift", "ReceiveRecalledGiftResponse"),
        ("ReceiveRecallerGift", "ReceiveRecallerGiftResponse"),
        ("ReceiveRecallerDailyGift", "ReceiveRecallerDailyGiftResponse"),
        ("CheckRecalledAvatars", "CheckRecalledAvatarsResponse"),
        ("RecallAvatar", "RecallAvatarResponse"),
    ];

    /// <summary>ReceiveRecalledGiftResponse.result_code NotInEvent (onl_rewards §4).</summary>
    public const int RecalledGiftNotInEvent = 3;

    public static void Register(FrontendService api)
    {
        foreach (var (method, response) in Methods)
        {
            var value = method == "ReceiveRecalledGift" ? CommonCodec.Code(RecalledGiftNotInEvent).ToArray() : [];
            api.Register(new ApiHandler("recall", method, _ =>
            {
                Log.Info("api", $"<- recall/{method} -> refused (no recall event offline)");
                return ApiResult.Ok(Pkg + response, value);
            }));
        }
    }
}
