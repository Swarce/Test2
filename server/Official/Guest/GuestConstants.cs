using Cnr.Official;

namespace Cnr.Official.Guest;

/// <summary>
/// Constants of the one throwaway guest login (design §6A, user decision D4 of 2026-12-10). The account path, the
/// account type_urls and the game-session handshake strings live here and nowhere else (a metadata test pins that):
/// they are <c>static readonly</c>, not <c>const</c>, so the C# compiler cannot copy them into other types.
/// Protocol constants only, all V unless the comment says I; no user data and no game data.
/// </summary>
public static class GuestConstants
{
    // ------------------------------------------------------------------ account step (L1)

    /// <summary>The stock visitor login: POST {FRONTEND}/api/account/ReqLogin (V, guest_account §2.1).</summary>
    public static readonly string ReqLoginPath = "/api/account/ReqLogin";

    /// <summary>Any type_url of account.client.LoginReq (V for the type; I for the Any.Pack default prefix).</summary>
    public static readonly string LoginReqTypeUrl = "type.googleapis.com/riovox.protocol.account.client.LoginReq";

    /// <summary>Any type_url of the answer, account.client.LoginRes (I, by the Any convention).</summary>
    public static readonly string LoginResTypeUrl = "type.googleapis.com/riovox.protocol.account.client.LoginRes";

    /// <summary>common.enum.Platform GooglePlay (V, hard-coded in ReqLoginByVisitor and clientapp::Login).</summary>
    public const int PlatformGooglePlay = 2;

    /// <summary>common.enum.CountryCode US: what an English UI gives on the first launch (V, GetCountryCode table).</summary>
    public const int CountryUs = 1;

    /// <summary>The publish channel string (V, ToolClass.PublishChannel = 3 = GOOGLEPLAY).</summary>
    public static string PublishChannel => Endpoints.RouterPlatform;

    /// <summary>The client version the game-session LoginReq carries (V literal).</summary>
    public static string GameVersion => Endpoints.RouterGameVersion;

    /// <summary>
    /// SHA-256 (lowercase hex) of the stock Greetings channel value, the app's public 32-character anti-fraud
    /// business id that every stock login puts in LoginReq.extraData (V, guest_account §2.4). The value itself is a
    /// constant of the game binary, so it is not in the repository (design §6A.11 GB4 / §21 O1b is an open user
    /// decision); the player supplies it once (<c>--business-id</c>) or the tool finds it in the player's own game
    /// file (<c>--game-file</c>, <see cref="BusinessIdSource"/>). This hash only proves that the supplied value is
    /// exactly the stock one, so the login stays byte-identical to a fresh install.
    /// </summary>
    public static readonly string BusinessIdSha256 = "6b79374835bedfff2d1ee9999809374a2b9ecdaa5c644be5c2847fa8c8948308";

    /// <summary>Default device strings for the game-session LoginReq fields 7, 8, 10 and 11 (I: plausible generic
    /// Unity Android values, not the player's phone). Copied into guest.json at creation so reruns stay identical.</summary>
    public static readonly string DefaultOperatingSystem = "Android OS 13 / API-33";
    public static readonly string DefaultDeviceModel = "Google Pixel 6";
    public static readonly string DefaultGraphicsVendor = "ARM";
    public static readonly string DefaultProcessorType = "ARM64 FP ASIMD AES";

    // ------------------------------------------------------------------ game-session handshake (K1 / K2)

    /// <summary>hello: clientVersion and clientScriptVersion (V, device bytes).</summary>
    public static readonly string KbeClientVersion = "1.1.10";
    public static readonly string KbeScriptVersion = "0.1.0";

    /// <summary>The fixed user name and password of the loginapp login and the baseapp password (V literal).</summary>
    public static readonly string KbeFixedUser = "Riovox";

    /// <summary>clientType (V: ctype=7 in every device log; the KBEngineArgs default).</summary>
    public const sbyte KbeClientType = 7;

    public static readonly TimeSpan KbeConnectTimeout = TimeSpan.FromSeconds(10);
    /// <summary>The overall deadline from the loginapp connect to the token (I, guest_kbe §8).</summary>
    public static readonly TimeSpan KbeDeadline = TimeSpan.FromSeconds(30);
    /// <summary>A bare tick only after more than 15 s without one (V client rule; the value is a scene value, I).</summary>
    public static readonly TimeSpan KbeTickInterval = TimeSpan.FromSeconds(15);
    /// <summary>One server-to-client frame may not be larger than this (I).</summary>
    public const int KbeFrameCap = 4 << 20;
    /// <summary>The 502 account name the baseapp login echoes: printable ASCII, at most this long (I).</summary>
    public const int KbeMaxAccountName = 64;

    // ------------------------------------------------------------------ the guest's budget (§6A.1, §6A.6)

    /// <summary>At most one account login per run.</summary>
    public const int LoginsPerRun = 1;
    /// <summary>At most three logins in a rolling 24 hours per output folder (I: bounds the footprint).</summary>
    public const int LoginsPer24h = 3;
    /// <summary>A stored /api token older than this is not presented (I; overridable only downwards).</summary>
    public static readonly TimeSpan TokenMaxAge = TimeSpan.FromHours(24);
    /// <summary>The /api token: 1..4096 printable ASCII characters (I).</summary>
    public const int TokenMaxLength = 4096;
    /// <summary>guest.json keeps the UTC times of the last logins only (no other data).</summary>
    public const int LoginHistory = 20;

    /// <summary>The folder inside the output folder that holds guest.json and session.json.</summary>
    public const string GuestFolder = "guest";
}
