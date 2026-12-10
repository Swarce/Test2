using System.Text;
using System.Text.RegularExpressions;
using Cnr.Services.Kbe;
using Cnr.Official.Guest;

namespace Cnr.Official;

/// <summary>A request the gate refused. It never goes out; the caller logs it and fails the current work item.</summary>
public sealed class GateRefused(string reason) : Exception("send gate refused: " + reason)
{
    public string Reason { get; } = reason;
}

/// <summary>
/// What a run may send at all (design §4 "filtered by the run's enabled options"). The probe policy allows exactly
/// the router check and the GetShareFileRank method (design §6.1: exactly two requests), and no GET.
/// <see cref="TokenRequired"/> (design §6A.5, D4): every /api/ugc read must carry exactly the session's /api token,
/// and the one account login (rule L1) may be enabled with <see cref="SendGate.UseSession"/>; without it the token
/// must be absent and no account path passes.
/// </summary>
/// <see cref="LiveRanges"/> (design §L.3.2 + checker C5, live only): systemTag and subType come from the client's own
/// pickers, so they are range-checked instead of requiring provenance. <see cref="SearchKeyword"/> (LU1, default off):
/// A9 may carry the player's typed keyword.
public sealed record GatePolicy(
    IReadOnlySet<ApiMethod> Methods, bool SharePreview, bool ShareData, bool ShadowBlobs, bool CreatorIcons,
    int? RouterLanguage, bool UnderscoreSpelling = false, bool TokenRequired = false, bool LiveRanges = false,
    bool SearchKeyword = false)
{
    /// <summary>
    /// The phone's live gallery (design §L.3.2, D5): the router check, the one guest login (rule L1, with an attached
    /// session), the reads A1-A9 with the guest token, and the S3 GETs G1-G3. SearchShareFile (A9) carries a keyword
    /// only when <paramref name="search"/> is on (LU1, default off); without one it is only an official creator's page.
    /// No write has a row here or anywhere else.
    /// </summary>
    public static GatePolicy Live(bool search = false, bool creatorIcons = true) =>
        new(new HashSet<ApiMethod>
            {
                ApiMethod.GetShareFileRank, ApiMethod.GetShareFileBySystemTags, ApiMethod.GetRecommends,
                ApiMethod.GetSystemRecommends, ApiMethod.GetShadowRank, ApiMethod.GetShareFile, ApiMethod.GetUserInfoByIds,
                ApiMethod.GetShareFileVersionInfo, ApiMethod.SearchShareFile,
            },
            SharePreview: true, ShareData: true, ShadowBlobs: true, CreatorIcons: creatorIcons, RouterLanguage: null,
            TokenRequired: true, LiveRanges: true, SearchKeyword: search);

    /// <summary>Design §6.1 / D1: the router check and ONE GetShareFileRank page; no GET at all.</summary>
    public static GatePolicy Probe(int? routerLanguage) =>
        new(new HashSet<ApiMethod> { ApiMethod.GetShareFileRank }, SharePreview: false, ShareData: false,
            ShadowBlobs: false, CreatorIcons: false, routerLanguage);

    /// <summary>D4 <c>login</c>: the router check and L1 only (no read, no GET).</summary>
    public static GatePolicy SessionLogin(int? routerLanguage) =>
        new(new HashSet<ApiMethod>(), SharePreview: false, ShareData: false, ShadowBlobs: false, CreatorIcons: false,
            routerLanguage, TokenRequired: true);

    /// <summary>D4 <c>guest-check</c> (design §6A.9): the router check, L1 when needed, and GetShareFileRank with the
    /// token; no GET.</summary>
    public static GatePolicy SessionCheck(int? routerLanguage) =>
        new(new HashSet<ApiMethod> { ApiMethod.GetShareFileRank }, SharePreview: false, ShareData: false,
            ShadowBlobs: false, CreatorIcons: false, routerLanguage, TokenRequired: true);

    /// <summary>D4 <c>run</c> (later slice): <see cref="Crawl"/> with the token rule.</summary>
    public static GatePolicy SessionCrawl(int? routerLanguage, bool withHistory, bool withCreatorIcons) =>
        Crawl(routerLanguage, withHistory, withCreatorIcons) with { TokenRequired = true };

    /// <summary>The full crawl's policy (later slice): A1-A7, A8 with --with-history, G3 with --with-creator-icons.</summary>
    public static GatePolicy Crawl(int? routerLanguage, bool withHistory, bool withCreatorIcons)
    {
        var m = new HashSet<ApiMethod>
        {
            ApiMethod.GetShareFileRank, ApiMethod.GetShareFileBySystemTags, ApiMethod.GetRecommends,
            ApiMethod.GetSystemRecommends, ApiMethod.GetShadowRank, ApiMethod.GetShareFile, ApiMethod.GetUserInfoByIds,
        };
        if (withHistory) m.Add(ApiMethod.GetShareFileVersionInfo);
        return new(m, SharePreview: true, ShareData: true, ShadowBlobs: true, CreatorIcons: withCreatorIcons, routerLanguage);
    }
}

/// <summary>How a list is paged: by an opaque cursor the server returns, or by start += count.</summary>
public enum PositionKind { None, Cursor, Start }

/// <summary>
/// The gate's decoded view of one allowed /api request: the list key (method + every non-position field), the
/// position sent, the count, the type and the ids. <see cref="ResponseParsers"/> uses it to update the ledger.
/// </summary>
public sealed record QueryShape(
    ApiMethod Method, string? ListKey, PositionKind PositionKind, long Position, int Count, UserFileType? Type,
    IReadOnlyList<ulong> Ids);

/// <summary>
/// THE single outbound HTTP send gate (design §5.1 layer 2, §5.2, §L.4.4), the same code on the PC and the phone.
/// <see cref="GatedTransport"/> is the only code that touches the network and it calls <see cref="Check"/> on the final verb, URL, headers and body bytes of every
/// request first. The gate is independent of the request builders: it parses the bytes itself, validates every
/// field, re-encodes the request canonically and requires byte equality, so nothing it did not understand can pass.
/// Rules (all must hold):
/// <list type="bullet">
/// <item>scheme https (http only where the router reply said Http for that key); host and port exactly the front
/// literal (no override exists), or FRONTEND / S3 from an accepted official router reply; canonical URL, no query, fragment,
/// percent-escape, backslash, user info, "..", "//" or trailing "/";</item>
/// <item>POST only for {front}/router/ServerCheck and {FRONTEND}/api/ugc/{M} with M in the policy (A1-A8; A9
/// SearchShareFile only under <see cref="GatePolicy.Live"/>);
/// GET only on S3 for Share|Shadow/(Data|Preview)/{TypeName}/{id} and Show/UserFileUserIcon/{id};</item>
/// <item>the router body is exactly the stock fresh-install body {1 1, 2 "GOOGLEPLAY", 3 "v18.6.0", 4 "v0.0.0"} (field 1 changed only when the player chose
/// --router-language); an /api body is APIRequest with the token (field 1) ABSENT (probe) or exactly the session's
/// /api token (D4 token policy), field 2 an Any whose type_url
/// is exactly "type.googleapis.com/riovox.protocol.ugc.client.{M}Request", and an inner message with only that
/// message's fields, inside their bounds;</item>
/// <item>every id, systemTag, non-zero subType, paging position and magicNumbers echo comes from an earlier official answer
/// (<see cref="OfficialEvidence"/>);</item>
/// <item>exactly the fixed header set; GET without a body.</item>
/// </list>
/// <item>D4, with an attached session only: rule L1, the one account login of the stored guest at exactly the
/// FRONTEND's account login path, checked byte for byte by <see cref="GuestLoginRule"/> and limited by the run
/// budget.</item>
/// The legacy ugc WebRequest/SubRequest envelope, any other /api service or account method, the gateway and storage
/// paths and every write method are refused because nothing outside this allow list passes. The game-session (TCP)
/// handshake has its own gate (Kbe.KbeGate).
/// </summary>
public sealed class SendGate
{
    private static readonly Regex UrlShape = new(
        @"^(https?)://([a-z0-9.\-]+)(?::([0-9]{1,5}))?(/[A-Za-z0-9._~/\-]*)$", RegexOptions.CultureInvariant);
    private static readonly Regex IdShape = new(@"^[1-9][0-9]{0,19}$", RegexOptions.CultureInvariant);

    public GatePolicy Policy { get; }
    public ServerTarget Front { get; }
    public RouterTargets? Targets { get; private set; }
    public OfficialEvidence Evidence { get; }
    private Func<SessionToken?>? _currentToken;
    private GuestLoginRule? _l1;

    /// <param name="seen">Live only: the persistent seen-id sets (design §L.3.3), so ids the client remembers across
    /// restarts (follows, Focus, chat links) stay readable. Only official answers add to it.</param>
    public SendGate(GatePolicy policy, ServerTarget front, ISeenIds? seen = null)
    {
        Evidence = new OfficialEvidence(seen);
        // The front is the literal and nothing else (design §4 row A0, §5.2): there is no override.
        if (front.Scheme != "https" || front.PathPrefix.Length != 0 || front.Origin != Endpoints.FrontDefault)
            throw new ArgumentException("the front must be the literal " + Endpoints.FrontDefault);
        Policy = policy; Front = front;
    }

    /// <summary>Take FRONTEND and S3 from an accepted official router answer (the only source of those hosts).
    /// A later answer replaces them (a resumed run sends a fresh ServerCheck, design §8).</summary>
    public void AcceptRouter(RouterResult result)
    {
        if (result.Targets == null) throw new ArgumentException("the router answer has no usable FRONTEND/S3");
        Targets = result.Targets;
    }

    /// <summary>D4: the source of the /api token every read must carry, and the L1 rule (the one account login).
    /// Only under a policy with <see cref="GatePolicy.TokenRequired"/>; once per gate.</summary>
    public void UseSession(Func<SessionToken?> currentToken, GuestLoginRule l1)
    {
        if (!Policy.TokenRequired) throw new InvalidOperationException("this policy has no session (the probe never logs in)");
        if (_currentToken != null) throw new InvalidOperationException("the session is already attached");
        _currentToken = currentToken; _l1 = l1;
    }

    /// <summary>Throws <see cref="GateRefused"/> unless the request is on the allow list.</summary>
    public QueryShape? Check(OutboundRequest r)
    {
        try { return CheckCore(r); }
        catch (GateRefused) { throw; }
        catch (Exception e) when (e is FormatException or OverflowException or ArgumentException or IndexOutOfRangeException)
        {
            throw new GateRefused("malformed request: " + e.Message);
        }
    }

    public bool Allows(OutboundRequest r, out string reason)
    {
        try { Check(r); reason = ""; return true; }
        catch (GateRefused g) { reason = g.Reason; return false; }
    }

    private QueryShape? CheckCore(OutboundRequest r)
    {
        if (r is null || r.Url is null || r.Headers is null) throw new GateRefused("null request");
        if (r.Verb is not ("GET" or "POST")) throw new GateRefused($"verb {r.Verb} is not allowed");
        var m = UrlShape.Match(r.Url);
        if (!m.Success) throw new GateRefused("URL is not in the canonical allowed shape");
        string scheme = m.Groups[1].Value, host = m.Groups[2].Value, path = m.Groups[4].Value;
        int defPort = scheme == "https" ? 443 : 80, port = defPort;
        if (m.Groups[3].Success)
        {
            if (!HostPolicy.TryParsePort(m.Groups[3].Value, out port)) throw new GateRefused("bad port");
            if (port == defPort) throw new GateRefused("default port must not be written (canonical URL)");
        }
        if (host.EndsWith('.') || host.StartsWith('.') || host.Contains("..")) throw new GateRefused("bad host");
        if (path.Contains("//") || path.EndsWith('/') || path.Split('/').Any(s => s is "." or ".."))
            throw new GateRefused("path has '//', '.', '..' or a trailing '/'");
        if (!Uri.TryCreate(r.Url, UriKind.Absolute, out var uri) || uri.AbsoluteUri != r.Url)
            throw new GateRefused("URL is not canonical");

        bool Is(ServerTarget t) => t.Scheme == scheme && t.Host == host && t.Port == port;

        if (r.Verb == "POST")
        {
            CheckHeaders(r.Headers, post: true);
            if (r.Body is null) throw new GateRefused("POST without a body");
            if (Is(Front) && path == Endpoints.RouterPath)
            {
                CheckRouterBody(r.Body);
                return null;
            }
            if (Targets == null) throw new GateRefused("no accepted router answer yet: only the front's ServerCheck may be sent");
            if (!Is(Targets.Frontend)) throw new GateRefused($"POST host {host}:{port} is not the router's FRONTEND");
            if (path == GuestConstants.ReqLoginPath)
            {
                // rule L1 (design §6A.5): only with an attached session; the rule checks the bytes and the budget
                if (_l1 == null) throw new GateRefused("rule L1 is not enabled for this run");
                _l1.Check(r.Body);
                return null;
            }
            if (!path.StartsWith(Endpoints.ApiPathPrefix, StringComparison.Ordinal))
                throw new GateRefused("POST path is not /api/ugc/");
            string name = path[Endpoints.ApiPathPrefix.Length..];
            if (!Endpoints.MethodByName.TryGetValue(name, out var method))
                throw new GateRefused($"method {name} is not on the allow list");
            if (!Policy.Methods.Contains(method)) throw new GateRefused($"method {name} is not enabled for this run");
            return CheckApiBody(method, r.Body);
        }

        // GET
        CheckHeaders(r.Headers, post: false);
        if (r.Body != null) throw new GateRefused("GET must not carry a body");
        if (Targets == null) throw new GateRefused("no accepted router answer yet: no S3 GET may be sent");
        var s3 = Targets.S3;
        if (!Is(s3)) throw new GateRefused($"GET host {host}:{port} is not the router's S3");
        string basePath = s3.PathPrefix + "/";
        if (!path.StartsWith(basePath, StringComparison.Ordinal)) throw new GateRefused("GET path is outside the S3 base");
        CheckBlobPath(path[basePath.Length..]);
        return null;
    }

    private static void CheckHeaders(IReadOnlyList<KeyValuePair<string, string>> headers, bool post)
    {
        var expected = new List<KeyValuePair<string, string>>
        {
            new("User-Agent", Endpoints.UserAgent),
            new("X-Unity-Version", Endpoints.UnityVersion),
        };
        if (post) expected.Add(new("Content-Type", Endpoints.PostContentType));
        if (headers.Count != expected.Count) throw new GateRefused("header set is not exactly the fixed set");
        foreach (var e in expected)
            if (headers.Count(h => string.Equals(h.Key, e.Key, StringComparison.Ordinal) && h.Value == e.Value) != 1)
                throw new GateRefused($"header {e.Key} missing or changed");
    }

    // ------------------------------------------------------------------ router body (A0)

    private void CheckRouterBody(byte[] body)
    {
        var fields = StrictProto.ReadStrict(body);
        string? platform = null, version = null, agreement = null; ulong? lang = null;
        foreach (var f in fields)
        {
            switch (f.Number)
            {
                case 1 when f.Wire == 0 && lang == null: lang = f.Varint; break;
                case 2 when f.Wire == 2 && platform == null: platform = Utf8(f.Bytes!); break;
                case 3 when f.Wire == 2 && version == null: version = Utf8(f.Bytes!); break;
                case 4 when f.Wire == 2 && agreement == null: agreement = Utf8(f.Bytes!); break;
                default: throw new GateRefused($"router body field {f.Number} is not allowed");
            }
        }
        if (platform != Endpoints.RouterPlatform) throw new GateRefused("router platform must be the constant");
        if (version != Endpoints.RouterGameVersion) throw new GateRefused("router gameVersion must be the constant");
        if (agreement != Endpoints.RouterAgreementVersion) throw new GateRefused("router lastAgreementVersion must be the constant");
        if (lang != (ulong)(Policy.RouterLanguage ?? Endpoints.RouterLanguageCode))
            throw new GateRefused("router languageCode must be the stock constant (or the player's --router-language)");
        if (!body.AsSpan().SequenceEqual(CanonicalRouterBody(Policy.RouterLanguage)))
            throw new GateRefused("router body is not the canonical constant body");
    }

    /// <summary>The router body a fresh install of the stock client sends (device log: lang=1 platform=GOOGLEPLAY
    /// version=v18.6.0 agreement=v0.0.0, 31 bytes): only constants, so the probe looks exactly like a new install.</summary>
    internal static byte[] CanonicalRouterBody(int? lang)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, (ulong)(lang ?? Endpoints.RouterLanguageCode));
        w.OptString(2, Endpoints.RouterPlatform);
        w.OptString(3, Endpoints.RouterGameVersion);
        w.OptString(4, Endpoints.RouterAgreementVersion);
        return w.ToArray();
    }

    // ------------------------------------------------------------------ /api bodies (A1-A8)

    private enum K { UserFileType, Rank, SubRank, Recommend, ShadowRank, Int32, UInt32, UInt64, Bool, PackedU64, String }

    private static readonly Dictionary<ApiMethod, (int Field, K Kind)[]> Schemas = new()
    {
        [ApiMethod.GetShareFileRank] = [(1, K.UserFileType), (2, K.Rank), (3, K.SubRank), (4, K.Int32), (5, K.Int32), (6, K.Int32), (7, K.PackedU64)],
        [ApiMethod.GetShareFileBySystemTags] = [(1, K.UserFileType), (2, K.Int32), (3, K.UInt32), (4, K.Rank), (5, K.Int32), (6, K.Int32)],
        [ApiMethod.GetRecommends] = [(1, K.Recommend), (2, K.UserFileType), (3, K.Int32), (4, K.Int32), (5, K.Int32)],
        [ApiMethod.GetSystemRecommends] = [(1, K.UserFileType), (2, K.Int32), (3, K.Int32)],
        [ApiMethod.GetShadowRank] = [(1, K.ShadowRank), (2, K.Int32), (3, K.Int32)],
        [ApiMethod.GetShareFile] = [(1, K.PackedU64)],
        [ApiMethod.GetUserInfoByIds] = [(1, K.PackedU64)],
        [ApiMethod.GetShareFileVersionInfo] = [(1, K.UInt64), (2, K.Bool), (3, K.UInt32), (4, K.Int32)],
        [ApiMethod.SearchShareFile] = [(1, K.UserFileType), (2, K.Int32), (3, K.String), (4, K.UInt64), (5, K.UInt64), (6, K.Int32)],
    };

    private QueryShape CheckApiBody(ApiMethod method, byte[] body)
    {
        // APIRequest{1 token, 2 content Any}. Probe policy: the token must be ABSENT, field 2 exactly once, nothing
        // else. Token policy (D4): field 1 must be exactly the session's current /api token, then field 2.
        var outer = StrictProto.ReadStrict(body);
        SessionToken? token = null;
        if (Policy.TokenRequired)
        {
            token = _currentToken?.Invoke() ?? throw new GateRefused("no session token: a read needs the guest's /api token under this policy");
            if (outer.Count != 2 || outer[0].Number != 1 || outer[0].Wire != 2 || !token.Matches(outer[0].Bytes!))
                throw new GateRefused("APIRequest.token must be exactly the session's current /api token");
            outer.RemoveAt(0);
        }
        else if (outer.Any(f => f.Number == 1)) throw new GateRefused("APIRequest.token is present: it must be empty/absent");
        if (outer.Count != 1 || outer[0].Number != 2 || outer[0].Wire != 2)
            throw new GateRefused("APIRequest must hold exactly one Any (field 2)");
        var any = StrictProto.ReadStrict(outer[0].Bytes!);
        string? typeUrl = null; byte[]? value = null;
        foreach (var f in any)
        {
            if (f.Number == 1 && f.Wire == 2 && typeUrl == null) typeUrl = Utf8(f.Bytes!);
            else if (f.Number == 2 && f.Wire == 2 && value == null) value = f.Bytes!;
            else throw new GateRefused($"Any field {f.Number} is not allowed");
        }
        if (typeUrl != Endpoints.TypeUrl(method)) throw new GateRefused($"type_url {typeUrl} does not match the path's method");
        value ??= [];

        var schema = Schemas[method];
        var scalars = new Dictionary<int, ulong>();
        var packed = new Dictionary<int, List<ulong>>();
        var strings = new Dictionary<int, byte[]>();
        foreach (var f in StrictProto.ReadStrict(value))
        {
            int idx = Array.FindIndex(schema, s => s.Field == f.Number);
            if (idx < 0) throw new GateRefused($"{method} has no field {f.Number}");
            var kind = schema[idx].Kind;
            if (kind == K.PackedU64)
            {
                if (f.Wire != 2 || packed.ContainsKey(f.Number)) throw new GateRefused($"{method}.{f.Number} must be one packed block");
                packed[f.Number] = StrictProto.Varints([f], f.Number);
            }
            else if (kind == K.String)
            {
                if (f.Wire != 2 || strings.ContainsKey(f.Number)) throw new GateRefused($"{method}.{f.Number} must be one string");
                strings[f.Number] = f.Bytes!;
            }
            else
            {
                if (f.Wire != 0 || scalars.ContainsKey(f.Number)) throw new GateRefused($"{method}.{f.Number} must be one varint");
                scalars[f.Number] = f.Varint;
            }
        }

        foreach (var (field, kind) in schema)
            if (kind is not (K.PackedU64 or K.String)) CheckRange(method, field, kind, scalars.GetValueOrDefault(field));

        var shape = Validate(method, scalars, packed, strings);

        // Canonical re-encoding must equal the bytes that would leave: catches duplicates, field order, non-minimal
        // varints, empty-but-present fields and trailing garbage.
        var inner = new ProtoWriter();
        foreach (var (field, kind) in schema)
        {
            if (kind == K.PackedU64) StrictProto.PackedUInt64(inner, field, packed.GetValueOrDefault(field) ?? []);
            else if (kind == K.String) { if (strings.GetValueOrDefault(field) is { Length: > 0 } b) inner.LenField(field, b); }
            else inner.OptVarint(field, scalars.GetValueOrDefault(field));
        }
        if (!body.AsSpan().SequenceEqual(EncodeApiRequest(method, inner.ToArray(), token)))
            throw new GateRefused("body is not the canonical encoding of an allowed request");
        return shape;
    }

    /// <summary>The canonical APIRequest: field 1 only when a token is given (D4 token policy), then the Any.</summary>
    internal static byte[] EncodeApiRequest(ApiMethod method, byte[] inner, SessionToken? token = null)
    {
        var any = new ProtoWriter();
        any.OptString(1, Endpoints.TypeUrl(method));
        if (inner.Length > 0) any.LenField(2, inner);
        var req = new ProtoWriter();
        token?.Write(req, 1);
        req.LenField(2, any.ToArray());
        return req.ToArray();
    }

    private static void CheckRange(ApiMethod m, int field, K kind, ulong v)
    {
        bool ok = kind switch
        {
            K.UserFileType => v is >= 1 and <= 12,
            K.Rank => v is >= 1 and <= 11,
            K.SubRank => v <= 2,
            K.Recommend => v <= 1,
            K.ShadowRank => v == 1,
            K.Int32 => StrictProto.TryInt32(v, out _),
            K.UInt32 => v <= uint.MaxValue,
            K.Bool => v <= 1,
            _ => true,
        };
        if (!ok) throw new GateRefused($"{m}.{field} = {v} is out of range");
    }

    private QueryShape Validate(ApiMethod m, Dictionary<int, ulong> s, Dictionary<int, List<ulong>> p, Dictionary<int, byte[]> str)
    {
        int I(int f) { StrictProto.TryInt32(s.GetValueOrDefault(f), out int v); return v; }
        UserFileType T(int f) => (UserFileType)(int)s.GetValueOrDefault(f);
        void Count(int f) { int c = I(f); if (c is < 1 or > Endpoints.MaxCount) throw new GateRefused($"{m} count {c} outside 1..{Endpoints.MaxCount}"); }
        void SubType(UserFileType t, int f)
        {
            int st = I(f);
            if (st == 0) return;
            if (Policy.LiveRanges)
            {
                if (st is < 0 or > Endpoints.MaxLiveSubType) throw new GateRefused($"{m} subType {st} is outside 0..{Endpoints.MaxLiveSubType}");
            }
            else if (!Evidence.HasSubType(t, st)) throw new GateRefused($"{m} subType {st} was never seen for {t}");
        }
        void Position(string key, int f)
        {
            int pos = I(f);
            if (pos < 0) throw new GateRefused($"{m} position {pos} is negative");
            if (!Evidence.AllowsPosition(key, pos)) throw new GateRefused($"{m} position {pos} was not handed out by an official answer for this list");
        }

        switch (m)
        {
            case ApiMethod.GetShareFileRank:
            {
                var t = T(1); SubType(t, 4); Count(6);
                string key = $"A1|{(int)t}|{s.GetValueOrDefault(2)}|{s.GetValueOrDefault(3)}|{I(4)}";
                Position(key, 5);
                // magicNumbers (7) echo exactly the nextMagicNumbers (GetShareFileRankResponse field 3, V all.fds) of the
                // answer that handed out this cursor for this list; none on page 1 (V, the client's <LoadRankData>b__1).
                if (!Evidence.MagicMatches(key, I(5), p.GetValueOrDefault(7) ?? []))
                    throw new GateRefused($"{m} magicNumbers are not exactly the previous page's nextMagicNumbers for this list");
                return new(m, key, PositionKind.Cursor, I(5), I(6), t, []);
            }
            case ApiMethod.GetShareFileBySystemTags:
            {
                var t = T(1); SubType(t, 2); Count(6);
                uint tag = (uint)s.GetValueOrDefault(3);
                if (Policy.LiveRanges)
                {
                    // checker C5: the tag comes from the client's own picker (no player data); a range check, not provenance
                    if (tag is < 1 or > Endpoints.MaxLiveSystemTag) throw new GateRefused($"{m} systemTag {tag} is outside 1..{Endpoints.MaxLiveSystemTag}");
                }
                else if (!Evidence.HasTag(t, tag)) throw new GateRefused($"{m} systemTag {tag} was never seen for {t}");
                string key = $"A2|{(int)t}|{I(2)}|{tag}|{s.GetValueOrDefault(4)}";
                Position(key, 5);
                return new(m, key, PositionKind.Cursor, I(5), I(6), t, []);
            }
            case ApiMethod.GetRecommends:
            {
                var t = T(2); SubType(t, 3); Count(5);
                string key = $"A3|{s.GetValueOrDefault(1)}|{(int)t}|{I(3)}";
                Position(key, 4);
                return new(m, key, PositionKind.Start, I(4), I(5), t, []);
            }
            case ApiMethod.GetSystemRecommends:
            {
                var t = T(1); Count(3);
                string key = $"A4|{(int)t}";
                Position(key, 2);
                return new(m, key, PositionKind.Start, I(2), I(3), t, []);
            }
            case ApiMethod.GetShadowRank:
            {
                Count(3);
                string key = $"A5|{s.GetValueOrDefault(1)}";
                Position(key, 2);
                return new(m, key, PositionKind.Start, I(2), I(3), null, []);
            }
            case ApiMethod.GetShareFile:
            case ApiMethod.GetUserInfoByIds:
            {
                var ids = p.GetValueOrDefault(1) ?? [];
                if (ids.Count is < 1 or > Endpoints.MaxIdsPerRequest) throw new GateRefused($"{m} needs 1..{Endpoints.MaxIdsPerRequest} ids");
                if (ids.Distinct().Count() != ids.Count) throw new GateRefused($"{m} has duplicate ids");
                foreach (var id in ids)
                {
                    bool seen = m == ApiMethod.GetShareFile ? Evidence.HasShare(id) : Evidence.HasAvatar(id);
                    if (!seen) throw new GateRefused($"{m} id {id} was never seen in an official answer");
                }
                return new(m, null, PositionKind.None, 0, ids.Count, null, ids);
            }
            case ApiMethod.GetShareFileVersionInfo:
            {
                ulong id = s.GetValueOrDefault(1);
                if (!Evidence.HasShare(id)) throw new GateRefused($"{m} shareId {id} was never seen in an official answer");
                Count(4);
                long cursor = (long)s.GetValueOrDefault(3);
                string key = $"A8|{id}|{s.GetValueOrDefault(2)}";
                if (!Evidence.AllowsPosition(key, cursor)) throw new GateRefused($"{m} cursor {cursor} was not handed out by an official answer");
                return new(m, key, PositionKind.Start, cursor, I(4), null, [id]);
            }
            case ApiMethod.SearchShareFile:
            {
                // A9 (design §L.3.2): without a keyword only an official creator's page (a userId from an official
                // answer); a keyword only when the player turned live search on (LU1), 1..32 characters, no control
                // characters, and then userId 0 or an official creator.
                var t = T(1); SubType(t, 2); Count(6);
                ulong user = s.GetValueOrDefault(4);
                byte[]? kw = str.GetValueOrDefault(3);
                if (kw != null)
                {
                    if (!Policy.SearchKeyword) throw new GateRefused($"{m}: a search keyword may not leave the phone (live search is off)");
                    if (!SearchKeyword.IsValid(Utf8(kw))) throw new GateRefused($"{m}: the keyword must be 1..{Endpoints.MaxKeywordChars} characters without control characters");
                    if (user != 0 && !Evidence.HasAvatar(user)) throw new GateRefused($"{m} userId {user} was never seen in an official answer");
                }
                else if (user == 0 || !Evidence.HasAvatar(user))
                    throw new GateRefused($"{m} without a keyword is only an official creator's page (a userId seen in an official answer)");
                ulong cur = s.GetValueOrDefault(5);
                if (cur > long.MaxValue) throw new GateRefused($"{m} cursor {cur} is out of range");
                string key = $"A9|{(int)t}|{I(2)}|{user}|{(kw == null ? "" : Convert.ToHexString(kw))}";
                if (!Evidence.AllowsPosition(key, (long)cur)) throw new GateRefused($"{m} cursor {cur} was not handed out by an official answer for this list");
                return new(m, key, PositionKind.Cursor, (long)cur, I(6), t, []);
            }
        }
        throw new GateRefused($"{m} has no validator");
    }

    // ------------------------------------------------------------------ S3 GETs (G1-G3)

    private void CheckBlobPath(string rest)
    {
        var seg = rest.Split('/');
        if (seg.Length == 4 && seg[0] is "Share" or "Shadow")
        {
            bool share = seg[0] == "Share";
            if (seg[1] is not ("Data" or "Preview")) throw new GateRefused("blob kind must be Data or Preview");
            bool preview = seg[1] == "Preview";
            if (!TryType(seg[2], out var type)) throw new GateRefused($"type segment {seg[2]} is not allowed");
            ulong id = ParseId(seg[3]);
            if (share)
            {
                if (preview ? !Policy.SharePreview : !Policy.ShareData) throw new GateRefused($"Share/{seg[1]} is not enabled for this run");
                if (!Evidence.HasShare(id, type)) throw new GateRefused($"share {id} of type {type} was never seen in an official answer");
            }
            else
            {
                if (!Policy.ShadowBlobs) throw new GateRefused("Shadow GETs are not enabled for this run");
                if (!Evidence.HasShadow(id, type)) throw new GateRefused($"shadow {id} of type {type} was never seen in an official answer");
            }
            return;
        }
        if (seg.Length == 3 && seg[0] == "Show" && seg[1] == Endpoints.TypeSegment(UserFileType.UserIcon))
        {
            if (!Policy.CreatorIcons) throw new GateRefused("creator icons are not enabled for this run");
            ulong id = ParseId(seg[2]);
            if (!Evidence.HasAvatar(id)) throw new GateRefused($"avatar {id} was never seen in an official answer");
            return;
        }
        throw new GateRefused("GET path family is not allowed (only Share/, Shadow/ and Show/UserFileUserIcon/)");
    }

    private bool TryType(string segment, out UserFileType type) =>
        Endpoints.TypeBySegment.TryGetValue(segment, out type)
        || (Policy.UnderscoreSpelling && Endpoints.TypeByUnderscoreSegment.TryGetValue(segment, out type));

    private static ulong ParseId(string s)
    {
        if (!IdShape.IsMatch(s) || !ulong.TryParse(s, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var id))
            throw new GateRefused($"id {s} is not a u64 without leading zeros");
        return id;
    }

    private static string Utf8(byte[] b) => new UTF8Encoding(false, true).GetString(b);
}
