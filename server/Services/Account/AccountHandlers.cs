using Cnr.Core;
using Cnr.Core.Wire;
using Cnr.Services.Frontend;

namespace Cnr.Services.Account;

/// <summary>
/// account service ([RiovoxService(ServiceName = "account")] in the client).
/// ReqLogin: LoginReq{idp=1, accountName=2, password=3, token=4, autoCreate=5, countryCode=6,
/// deviceId=7, platform=8, extraData=9, publishChannel=10} -> LoginRes{code=1, account=2, token=3}.
/// On success the client stores the account and logs in to KBE with the token.
/// </summary>
public static class AccountHandlers
{
    private const string Pkg = "riovox.protocol.account.client.";
    private const int StateSuccess = 1;
    private const int PlatformGooglePlay = 2;

    public static void Register(FrontendService api, AccountStore store)
    {
        api.Register(new ApiHandler("account", "ReqLogin", c => Login(c, store)));
        api.Register(new ApiHandler("account", "IsAccountNameExist", _ =>
            ApiResult.Ok(Pkg + "IsNameExistRes", new WireWriter().Enum(1, StateSuccess).ToArray())));
    }

    public static ApiResult Login(ApiCall c, AccountStore store)
    {
        var req = WireMessage.Parse(c.Request);
        var idp = (int)req.Varint(1);
        var name = req.String(2);
        var country = (int)req.Varint(6);
        var device = req.String(7);
        var channel = req.String(10);
        var acc = store.LoginOrCreate(name, device, idp, country);
        Log.Info("account", $"login idp={idp} account={acc.AccountId} channel={channel}");

        var res = new WireWriter()
            .Enum(1, StateSuccess)
            .Message(2, a => a
                .Varint(1, acc.AccountId)
                .Enum(2, acc.Idp)
                .String(3, acc.AccountName)
                .Varint(7, acc.CreateTime)
                .Varint(8, acc.LastLoginTime)
                .Enum(11, acc.CountryCode)
                .String(15, acc.DeviceId)
                .Enum(16, PlatformGooglePlay)
                .String(19, channel)
                .Varint(20, acc.AvatarId))
            .String(3, acc.Token)
            .ToArray();
        return ApiResult.Ok(Pkg + "LoginRes", res);
    }
}
