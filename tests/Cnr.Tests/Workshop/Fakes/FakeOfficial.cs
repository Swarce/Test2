using Cnr.Official;

namespace Cnr.Tests.Workshop.Fakes;

/// <summary>
/// A fake official server BELOW the gate (it implements <see cref="IHttpSender"/>, so every request reaching it has
/// passed <see cref="SendGate.Check"/>). It never opens a socket. By default it answers the router check, the
/// GetShareFileRank page and Share/Preview GETs with <see cref="SyntheticUgc"/> shapes.
/// </summary>
internal sealed class FakeOfficial : IHttpSender
{
    public List<OutboundRequest> Requests { get; } = new();
    public Func<OutboundRequest, RawHttpResponse>? Router { get; set; }
    public Func<OutboundRequest, RawHttpResponse>? Api { get; set; }
    public Func<OutboundRequest, RawHttpResponse>? Blob { get; set; }
    /// <summary>D4: the account login (L1). Default: a recorded-SHAPE success that echoes the request's account name
    /// (<see cref="SyntheticGuest.LoginAnswerFor"/>).</summary>
    public Func<OutboundRequest, RawHttpResponse>? Account { get; set; }

    public Task<RawHttpResponse> SendAsync(OutboundRequest request, TimeSpan timeout, int maxBodyBytes, CancellationToken ct)
    {
        Requests.Add(request);
        RawHttpResponse r;
        if (request.Url.EndsWith(Endpoints.RouterPath, StringComparison.Ordinal))
            r = (Router ?? (_ => new RawHttpResponse(200, SyntheticUgc.DefaultRouterReply())))(request);
        else if (request.Url.EndsWith(Cnr.Official.Guest.GuestConstants.ReqLoginPath, StringComparison.Ordinal))
            r = (Account ?? (q => new RawHttpResponse(200, SyntheticGuest.LoginAnswerFor(q))))(request);
        else if (request.Verb == "POST")
            r = (Api ?? (_ => new RawHttpResponse(200, SyntheticUgc.DefaultRankAnswer())))(request);
        else
            r = (Blob ?? (q => new RawHttpResponse(200, SyntheticUgc.PreviewBytes(ulong.Parse(q.Url[(q.Url.LastIndexOf('/') + 1)..])), ContentType: "image/png")))(request);
        Assert.True(r.Body.Length <= maxBodyBytes);
        return Task.FromResult(r);
    }

    public static Func<OutboundRequest, RawHttpResponse> Throws(FailureKind kind, string? message = null) =>
        _ => throw new TransportFailure(kind, message ?? $"synthetic {kind} failure");
}

/// <summary>The token an owner holds in memory (the phone's held game session), for tests that attach a session.</summary>
internal sealed class TokenBox
{
    public Cnr.Official.Guest.SessionToken? Value { get; set; }
}

/// <summary>Gate policies that exist only for tests (the product has <see cref="GatePolicy.Live"/> and
/// <see cref="GatePolicy.Probe"/>).</summary>
internal static class TestPolicies
{
    /// <summary>Token-free reads for gate tests: A1-A7, A8 with <paramref name="withHistory"/>, the share and shadow
    /// GETs, G3 with <paramref name="withCreatorIcons"/>; no session, no A9.</summary>
    public static GatePolicy Reads(bool withHistory, bool withCreatorIcons)
    {
        var m = new HashSet<ApiMethod>
        {
            ApiMethod.GetShareFileRank, ApiMethod.GetShareFileBySystemTags, ApiMethod.GetRecommends,
            ApiMethod.GetSystemRecommends, ApiMethod.GetShadowRank, ApiMethod.GetShareFile, ApiMethod.GetUserInfoByIds,
        };
        if (withHistory) m.Add(ApiMethod.GetShareFileVersionInfo);
        return new(m, SharePreview: true, ShareData: true, ShadowBlobs: true, CreatorIcons: withCreatorIcons, RouterLanguage: null);
    }
}

/// <summary>A gate with an accepted synthetic router answer, fed only through the gated transport + fake.</summary>
internal sealed class GateFixture
{
    public SendGate Gate { get; }
    public FakeOfficial Fake { get; } = new();
    public GatedTransport Transport { get; }
    public RouterTargets Targets => Gate.Targets!;
    private DateTimeOffset _now = DateTimeOffset.UnixEpoch;

    public GateFixture(GatePolicy? policy = null, byte[]? routerReply = null)
    {
        Gate = new SendGate(policy ?? TestPolicies.Reads(withHistory: true, withCreatorIcons: true), SyntheticUgc.Front);
        // a fake clock that the limiter's waits advance (no real sleeping)
        Transport = new GatedTransport(Gate, Fake, new RateLimiter(() => _now, (d, _) => { _now += d; return Task.CompletedTask; }));
        var router = RouterReply.Parse(routerReply ?? SyntheticUgc.DefaultRouterReply());
        Assert.NotNull(router.Targets);
        Gate.AcceptRouter(router);
    }

    /// <summary>Send a request through the gate and let the fake answer with <paramref name="answer"/>; parse it so
    /// the evidence is filled the only way it can be: from an official answer.</summary>
    public OfficialResponse Feed(OutboundRequest req, byte[] answer)
    {
        Fake.Api = _ => new RawHttpResponse(200, answer);
        var resp = Transport.SendAsync(req, CancellationToken.None).GetAwaiter().GetResult();
        var a = ResponseParsers.ParseApiResponse(resp.Http.Body);
        switch (resp.Shape!.Method)
        {
            case ApiMethod.GetSystemRecommends or ApiMethod.GetShadowRank: ResponseParsers.ShadowList(Gate.Evidence, resp, a); break;
            case ApiMethod.GetUserInfoByIds: ResponseParsers.UserInfos(Gate.Evidence, resp, a); break;
            case ApiMethod.GetShareFileVersionInfo: ResponseParsers.VersionInfo(Gate.Evidence, resp, a); break;
            default: ResponseParsers.ShareList(Gate.Evidence, resp, a); break;
        }
        return resp;
    }

    /// <summary>Probe page 1 of Weapon/Hot (cursor 36 handed out; shares 1001-1003 type Weapon, subType 2, tags 5 and
    /// 9, creators 7001-7003) plus one shadow list (shadow 5001, Map).</summary>
    public GateFixture Seeded()
    {
        Feed(OfficialRequests.GetShareFileRank(Targets.Frontend, UserFileType.Weapon, RankType.Hot, SubRankType.All, 0, 0, 12),
            SyntheticUgc.DefaultRankAnswer());
        if (Gate.Policy.Methods.Contains(ApiMethod.GetSystemRecommends))
            Feed(OfficialRequests.GetSystemRecommends(Targets.Frontend, UserFileType.Map, 0, 10),
                SyntheticUgc.ApiResponse(1, Endpoints.ResponseTypeUrl(ApiMethod.GetSystemRecommends),
                    SyntheticUgc.FilesPage(SyntheticUgc.ShadowFileData(5001))));
        return this;
    }
}
