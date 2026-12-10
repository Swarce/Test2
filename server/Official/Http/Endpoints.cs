namespace Cnr.Official;

/// <summary>The creation types (common.enum.UserFileType, 1..12). 0 (Unknown) is never sent.</summary>
public enum UserFileType
{
    Weapon = 1, Skin = 2, Map = 3, WeaponModel = 4, UserIcon = 5, GuildIcon = 6, Armor = 7, Suit = 8,
    MapPrefab = 9, WeaponPrefab = 10, ArmorModel = 11, Sticker = 12,
}

/// <summary>ugc.client.RankType 1..11 (0 Unknown is never sent).</summary>
public enum RankType
{
    Hot = 1, Rating = 2, New = 3, Election = 4, Download = 5, PlayerRecommendation = 6, OfficialRecommendation = 7,
    HistoryReserved = 8, OfficialShow = 9, GodWorks = 10, CouponSales = 11,
}

/// <summary>ugc.client.SubRankType.</summary>
public enum SubRankType { All = 0, ThisMonth = 1, LastMonth = 2 }

/// <summary>ugc.client.RecommendType.</summary>
public enum RecommendType { DailyNew = 0, CustomModeMap = 1 }

/// <summary>ugc.client.ShadowRankType (only Highlight is sent).</summary>
public enum ShadowRankType { Highlight = 1 }

/// <summary>Which object of a share or shadow a GET asks for.</summary>
public enum BlobKind { Data, Preview }

/// <summary>
/// The only /api/ugc methods the library knows (design §4 rows A1-A8, §L.3.2 row A9). All are reads. The URL method
/// always equals the request type name (V, svcmap), so this enum is also the type_url suffix. Nothing else can be
/// named: there is no string-taking request API anywhere in the library. SearchShareFile (A9) is enabled only by
/// <see cref="GatePolicy.Live"/>; the PC policies never allow it.
/// </summary>
public enum ApiMethod
{
    GetShareFileRank, GetShareFileBySystemTags, GetRecommends, GetSystemRecommends, GetShadowRank, GetShareFile,
    GetUserInfoByIds, GetShareFileVersionInfo, SearchShareFile,
}

/// <summary>
/// Constants of the official side (design §4, §6.1, §7). All V unless the comment says I.
/// </summary>
public static class Endpoints
{
    /// <summary>The Google Play front (V: GetFrontServiceUrl 0x3DA34C8, ProxyType None, non-CN build).</summary>
    public const string FrontDefault = "https://cnrfps-ga.jdgames.us:15030";

    public const string RouterPath = "/router/ServerCheck";
    public const string ApiPathPrefix = "/api/ugc/";

    /// <summary>The <c>Any.Pack</c> default prefix (I) + the package (V).</summary>
    public const string TypeUrlPrefix = "type.googleapis.com/riovox.protocol.ugc.client.";

    /// <summary>The router body constants (§6.1): the stock platform string seen in device logs of the local router
    /// (V) and the client's version (V). Language and agreement version are the player's settings: not sent.</summary>
    public const string RouterPlatform = "GOOGLEPLAY";
    public const string RouterGameVersion = "v18.6.0";
    /// <summary>lastAgreementVersion of a fresh install (device log: agreement=v0.0.0).</summary>
    public const string RouterAgreementVersion = "v0.0.0";
    /// <summary>languageCode the stock client sends by default (device log: lang=1).</summary>
    public const int RouterLanguageCode = 1;

    /// <summary>LanguageCode values a player may pick with --router-language (common.enum.LanguageCode 1..13, V).</summary>
    public const int MinLanguageCode = 1, MaxLanguageCode = 13;

    /// <summary>Fixed headers (§7, I: chosen to look like the stock Unity client; none of them identifies anyone).</summary>
    public const string UserAgent = "UnityPlayer/2022.3.62f2c1 (UnityWebRequest/1.0, libcurl/8.5.0-DEV)";
    public const string UnityVersion = "2022.3.62f2c1";
    public const string PostContentType = "application/x-www-form-urlencoded";

    /// <summary>Field bounds (§5.2): 30 is a count the stock client uses (V, UGCSelectionWindow).</summary>
    public const int MaxCount = 30, MaxIdsPerRequest = 30;

    /// <summary>A9's keyword (only when the player turned live search on, LU1): at most this many characters (I).</summary>
    public const int MaxKeywordChars = 32;

    /// <summary>Live policy (checker C5): a systemTag comes from the client's own tag picker, not from an official
    /// answer, so it is range-checked instead (u32 1..1000; I for the real range). A non-zero subType likewise.</summary>
    public const uint MaxLiveSystemTag = 1000;
    public const int MaxLiveSubType = 1000;

    /// <summary>The probe page: the stock Weapon / Hot first page (V: LoadRankData count 12).</summary>
    public const int ProbeCount = 12;

    /// <summary>Response size caps (I).</summary>
    public const int MaxRouterReplyBytes = 4 << 20, MaxApiReplyBytes = 16 << 20, MaxBlobBytes = 32 << 20;

    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan ApiTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan BlobTimeout = TimeSpan.FromSeconds(120);

    /// <summary>The official shutdown (16 January 2027), the warning day after it, and the day from which the tool
    /// refuses to send anything (the *.jdgames.us certificate expiry 2027-02-01, V; an abandoned domain could later
    /// serve something else, I).</summary>
    public static readonly DateTimeOffset Shutdown = new(2027, 1, 16, 0, 0, 0, TimeSpan.Zero);
    public static readonly DateTimeOffset WarnFrom = new(2027, 1, 17, 0, 0, 0, TimeSpan.Zero);
    public static readonly DateTimeOffset RefuseFrom = new(2027, 2, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>The S3 path type segment: the C# enum field name, <c>UserFileWeapon</c> (V: GetShareFilePath calls
    /// Enum.ToString; ugcoff_auth verifier correction 1).</summary>
    public static string TypeSegment(UserFileType t) => "UserFile" + t.ToString();

    /// <summary>The proto OriginalName spelling <c>UserFile_Weapon</c>: only a guarded fallback (§4), off by default.</summary>
    public static string UnderscoreTypeSegment(UserFileType t) => "UserFile_" + t.ToString();

    public static string TypeUrl(ApiMethod m) => TypeUrlPrefix + m.ToString() + "Request";
    public static string ResponseTypeUrl(ApiMethod m) => TypeUrlPrefix + m.ToString() + "Response";

    /// <summary>The legacy ugc envelope's response type (all.fds: ugc.client.WebResponse{1 errorCode, 2 response});
    /// only read, to recognise a TOKEN_INVALID answer.</summary>
    public const string UgcWebResponseTypeUrl = TypeUrlPrefix + "WebResponse";
    public const int UgcWebResponseTokenInvalid = 5;

    internal static readonly IReadOnlyDictionary<string, ApiMethod> MethodByName =
        Enum.GetValues<ApiMethod>().ToDictionary(m => m.ToString(), m => m, StringComparer.Ordinal);

    internal static readonly IReadOnlyDictionary<string, UserFileType> TypeBySegment =
        Enum.GetValues<UserFileType>().ToDictionary(TypeSegment, t => t, StringComparer.Ordinal);

    internal static readonly IReadOnlyDictionary<string, UserFileType> TypeByUnderscoreSegment =
        Enum.GetValues<UserFileType>().ToDictionary(UnderscoreTypeSegment, t => t, StringComparer.Ordinal);
}
