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
    /// decision); the embedded server finds it in the player's own installed game files
    /// (<see cref="BusinessIdSource"/>). This hash only proves that the supplied value is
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
    /// <summary>The gate's floor: a bare tick only after more than 15 s without one, counted per LOGIN (the stock
    /// client keeps one <c>_lastTickTime</c> for the whole login, loginapp ticks included; V client rule
    /// <c>TimeSpan.Seconds &gt; serverHeartbeatTick</c>, the value 15 is the ctor default, the scene value is I).</summary>
    public static readonly TimeSpan KbeTickMinSpacing = TimeSpan.FromSeconds(15);
    /// <summary>The stock effective keep-alive interval on a held baseapp connection: <c>.Seconds &gt; 15</c> polled at
    /// 10 Hz is reached 16 s after the previous tick (V, design §K.1.1). The pump ticks exactly this often.</summary>
    public static readonly TimeSpan KbeKeepAliveInterval = TimeSpan.FromSeconds(16);
    /// <summary>The stock "Receive appTick timeout!" rule: the previous tick must have been answered (47) by the time
    /// the next tick is due, within the 1 s of the <c>.Seconds</c> truncation (V).</summary>
    public static readonly TimeSpan KbeTickAckSlack = TimeSpan.FromSeconds(1);
    // ------------------------------------------------------------------ the held game session (design §K, D6)

    /// <summary>D6: the held game session closes this long after the last workshop request.</summary>
    public static readonly TimeSpan WorkshopIdleClose = TimeSpan.FromMinutes(2);
    /// <summary>While the player is in the workshop scene (the game-state signal, embLIVE2 F1) the idle clock does not
    /// run, but after this long in the scene without any workshop request the session is closed all the same (an AFK
    /// player; I, open for the user to confirm).</summary>
    public static readonly TimeSpan WorkshopSceneIdleCap = TimeSpan.FromMinutes(30);
    /// <summary>After a held game session closed (ours or the server's; not after a token refusal), no new account login
    /// before this much time has passed: the official server needs about 30 s to release the previous session, and a
    /// login inside that window got KBE code 8 SERVER_ERR_BUSY on the device (embLIVE2; estimated from two logs, I).</summary>
    public static readonly TimeSpan ReloginSettle = TimeSpan.FromSeconds(60);
    /// <summary>The wait after the 1st, 2nd and 3rd "previous session still held" answer (KBE code 8 or 10) in one
    /// release episode; the 4th holds every login for <see cref="StillHeldRepeatHold"/> (embLIVE2 F5; I).</summary>
    public static readonly TimeSpan[] StillHeldBackoff = [TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(120)];
    public static readonly TimeSpan StillHeldRepeatHold = TimeSpan.FromMinutes(10);

    /// <summary>Safety bound: a held game session never lives longer than this, whatever the activity (I).</summary>
    public static readonly TimeSpan SessionMaxLifetime = TimeSpan.FromHours(4);
    /// <summary>Inbound bytes on a held connection: more than <see cref="KbeInboundWindowCap"/> in one
    /// <see cref="KbeInboundWindow"/>, or more than <see cref="KbeInboundSessionCap"/> in all, closes it (I: hall
    /// pushes are small; a flood means something is wrong).</summary>
    public static readonly TimeSpan KbeInboundWindow = TimeSpan.FromSeconds(60);
    public const long KbeInboundWindowCap = 1L << 20;
    public const long KbeInboundSessionCap = 64L << 20;
    /// <summary>The pump wakes at least this often to look at the switches (kill switch, settings, end of life).</summary>
    public static readonly TimeSpan KbePumpPoll = TimeSpan.FromSeconds(5);
    /// <summary>Every computed pump wait is at least this long (no spinning, checker C10).</summary>
    public static readonly TimeSpan KbePumpMinWait = TimeSpan.FromMilliseconds(50);
    /// <summary>A pump that wakes later than max(2 x its planned wait, this) was frozen (cached-app freezer, Doze): the
    /// session closes as Stalled (checker C10; I).</summary>
    public static readonly TimeSpan KbeStallMin = TimeSpan.FromSeconds(10);
    /// <summary>How long a clean shutdown waits for the pump to finish.</summary>
    public static readonly TimeSpan KbeCloseWait = TimeSpan.FromSeconds(2);

    /// <summary>One server-to-client frame may not be larger than this (I).</summary>
    public const int KbeFrameCap = 4 << 20;
    /// <summary>The 502 account name the baseapp login echoes: printable ASCII, at most this long (I).</summary>
    public const int KbeMaxAccountName = 64;

    // ------------------------------------------------------------------ the guest's budget (§6A.1, §6A.6)

    /// <summary>At most one account login per run.</summary>
    public const int LoginsPerRun = 1;
    /// <summary>At most 16 logins in a rolling 24 hours per install (design §K.4.4: the stock client logs in on every
    /// launch, after an app pause and on every reconnect, so 10-20 a day is an ordinary player's footprint; the guest
    /// logs in only when the player opens the workshop). Below <see cref="LoginHistory"/>, so the cap stays exact.</summary>
    public const int LoginsPer24h = 16;
    /// <summary>At most 8 guest logins per phone process (design §K.4.4: one browsing visit = one login with the
    /// keep-alive, plus a few re-logins after a refusal).</summary>
    public const int LoginsPerProcess = 8;
    /// <summary>At least this long between two account logins (L1 sends), in-process on the monotonic clock and across
    /// restarts from guest.json (design §K.4.4).</summary>
    public static readonly TimeSpan MinLoginSpacing = TimeSpan.FromSeconds(60);
    /// <summary>A second "token died while its game session was open" within this window switches live off for the
    /// run (design §K.4.3 (c)).</summary>
    public static readonly TimeSpan TokenDeathRepeatWindow = TimeSpan.FromMinutes(10);
    /// <summary>Two consecutive held sessions that the server ended sooner than this after they opened are reported
    /// as SESSION_DROPPED_REPEAT (a diagnostic only, checker C2).</summary>
    public static readonly TimeSpan SessionDropRepeatWindow = TimeSpan.FromMinutes(5);
    /// <summary>A stored /api token older than this is not presented (I; overridable only downwards).</summary>
    public static readonly TimeSpan TokenMaxAge = TimeSpan.FromHours(24);
    /// <summary>The /api token: 1..4096 printable ASCII characters (I).</summary>
    public const int TokenMaxLength = 4096;
    /// <summary>guest.json keeps the UTC times of the last logins only (no other data).</summary>
    public const int LoginHistory = 20;

    /// <summary>The folder inside the output folder that holds guest.json and session.json.</summary>
    public const string GuestFolder = "guest";
}
