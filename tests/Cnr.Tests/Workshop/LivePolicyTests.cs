using System.Text;
using Cnr.Official;
using Cnr.Official.Guest;
using Cnr.Services.Kbe;
using Cnr.Tests.Workshop.Fakes;
using static Cnr.Tests.Workshop.Fakes.SyntheticUgc;

namespace Cnr.Tests.Workshop;

/// <summary>
/// Design §L.3.2 / §L.4.5 and checker C5: the phone's <see cref="GatePolicy.Live"/>: the reads A1-A9 with the guest
/// token, G1-G3, never a write; A9 (SearchShareFile) only as an official creator's page or, with live search on, with
/// a short keyword; systemTag / subType by range; the persistent seen-id sets. Fakes only.
/// </summary>
public sealed class LivePolicyTests
{
    private sealed class Live
    {
        public SendGate Gate { get; }
        public FakeOfficial Fake { get; } = new();
        public GatedTransport Transport { get; }
        public SessionToken Token { get; }
        public ServerTarget Fe => Gate.Targets!.Frontend;
        public ServerTarget S3 => Gate.Targets!.S3;
        private DateTimeOffset _now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

        public Live(bool search = false, ISeenIds? seen = null)
        {
            Gate = new SendGate(GatePolicy.Live(search), Front, seen);
            Assert.True(SessionToken.TryCreate(SyntheticGuest.ApiToken, out var t));
            Token = t!;
            var guest = GuestIdentity.ForTest("0123456789abcdef0123456789abcdef", SyntheticGuest.BusinessId, _now);
            var dir = Path.Combine(Path.GetTempPath(), "cnr-live-none-" + Guid.NewGuid().ToString("N")); // never written
            Gate.UseSession(() => Token, new GuestLoginRule(guest, new RunBudget(guest, new SessionStore(dir, () => _now), () => _now, () => { })));
            Gate.AcceptRouter(DefaultRouter());
            Transport = new GatedTransport(Gate, Fake, new RateLimiter(() => _now, (d, _) => { _now += d; return Task.CompletedTask; }));
        }

        public ShareListPage Feed(OutboundRequest req, byte[] answer)
        {
            Fake.Api = _ => new RawHttpResponse(200, answer);
            var resp = Transport.SendAsync(req, CancellationToken.None).GetAwaiter().GetResult();
            return ResponseParsers.ShareList(Gate.Evidence, resp, ResponseParsers.ParseApiResponse(resp.Http.Body));
        }

        public Live Seeded()
        {
            Feed(OfficialRequests.GetShareFileRank(Fe, UserFileType.Weapon, RankType.Hot, SubRankType.All, 0, 0, 12, token: Token), DefaultRankAnswer());
            return this;
        }

        public OutboundRequest Search(SearchKeyword? kw, ulong user, ulong cursor = 0, int subType = 0) =>
            OfficialRequests.SearchShareFile(Fe, UserFileType.Weapon, subType, kw, user, cursor, 12, Token);
    }

    private static byte[] SearchAnswer(ulong next, params byte[][] files)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, next);
        foreach (var f in files) w.LenField(2, f);
        return ApiResponse(1, Endpoints.ResponseTypeUrl(ApiMethod.SearchShareFile), w.ToArray());
    }

    [Fact]
    public void Live_allows_the_reads_with_the_token_and_the_GETs_of_seen_items()
    {
        var l = new Live().Seeded();
        Assert.True(l.Gate.Allows(OfficialRequests.GetShareFile(l.Fe, [1001, 1002], l.Token), out var why), why);
        Assert.True(l.Gate.Allows(OfficialRequests.GetUserInfoByIds(l.Fe, [7001], l.Token), out why), why);
        Assert.True(l.Gate.Allows(OfficialRequests.GetShareFileVersionInfo(l.Fe, 1001, false, 0, 10, l.Token), out why), why);
        Assert.True(l.Gate.Allows(OfficialRequests.GetRecommends(l.Fe, RecommendType.DailyNew, UserFileType.Weapon, 0, 0, 12, l.Token), out why), why);
        Assert.True(l.Gate.Allows(OfficialRequests.GetSystemRecommends(l.Fe, UserFileType.Map, 0, 10, l.Token), out why), why);
        Assert.True(l.Gate.Allows(OfficialRequests.GetShadowRank(l.Fe, ShadowRankType.Highlight, 0, 10, l.Token), out why), why);
        Assert.True(l.Gate.Allows(OfficialRequests.ShareBlob(l.S3, BlobKind.Data, UserFileType.Weapon, 1001), out why), why);
        Assert.True(l.Gate.Allows(OfficialRequests.ShareBlob(l.S3, BlobKind.Preview, UserFileType.Weapon, 1002), out why), why);
        Assert.True(l.Gate.Allows(OfficialRequests.CreatorIcon(l.S3, 7003), out why), why);
        // page 2 with the official cursor and magicNumbers
        Assert.True(l.Gate.Allows(OfficialRequests.GetShareFileRank(l.Fe, UserFileType.Weapon, RankType.Hot, SubRankType.All, 0, 36, 12, DefaultMagic, l.Token), out why), why);
        // without the token, or for an unseen id: refused
        Assert.False(l.Gate.Allows(OfficialRequests.GetShareFile(l.Fe, [1001]), out _));
        Assert.False(l.Gate.Allows(OfficialRequests.GetShareFile(l.Fe, [4242], l.Token), out _));
        Assert.False(l.Gate.Allows(OfficialRequests.ShareBlob(l.S3, BlobKind.Data, UserFileType.Skin, 1001), out _));
    }

    [Fact]
    public void Live_never_allows_a_write_on_any_path()
    {
        var l = new Live().Seeded();
        foreach (var w in WorkshopNames.Writes.Concat(WorkshopNames.ReadNo).Concat(WorkshopNames.LegacyEnvelope))
        {
            var any = new ProtoWriter(); any.OptString(1, Endpoints.TypeUrlPrefix + w + "Request");
            var inner = new ProtoWriter(); inner.OptVarint(1, 1001);
            any.LenField(2, inner.ToArray());
            var body = new ProtoWriter(); body.OptString(1, SyntheticGuest.ApiToken); body.LenField(2, any.ToArray());
            var r = new OutboundRequest("POST", l.Fe.Origin + "/api/ugc/" + w, OfficialRequests.FixedHeaders(post: true), body.ToArray(), w);
            Assert.False(l.Gate.Allows(r, out _), w);
        }
        foreach (var (svc, m) in WorkshopNames.OtherApi.Where(x => !(x.Service == "account" && x.Method == "ReqLogin")))
        {
            var r = new OutboundRequest("POST", l.Fe.Origin + $"/api/{svc}/{m}", OfficialRequests.FixedHeaders(post: true), [0x12, 0x00], m);
            Assert.False(l.Gate.Allows(r, out _), $"{svc}/{m}");
        }
    }

    [Fact]
    public void A9_without_a_keyword_is_only_an_official_creators_page()
    {
        var l = new Live().Seeded();
        Assert.True(l.Gate.Allows(l.Search(null, 7001), out var why), why);
        Assert.False(l.Gate.Allows(l.Search(null, 0), out why));
        Assert.Contains("creator", why);
        Assert.False(l.Gate.Allows(l.Search(null, 9999), out _));   // never seen
        Assert.False(l.Gate.Allows(l.Search(null, 7001, cursor: 5), out _)); // a cursor no answer handed out
    }

    [Fact]
    public void A9_pages_with_the_u64_cursor_the_official_answer_handed_out()
    {
        var l = new Live().Seeded();
        ulong big = 1UL << 40; // over int32: the client would truncate it, the live list keeps it
        var page = l.Feed(l.Search(null, 7001), SearchAnswer(big, ShareFileData(2001, 1, 0, 7001)));
        Assert.Equal((long)big, page.NextCursor64);
        Assert.True(l.Gate.Evidence.HasShare(2001));
        Assert.True(l.Gate.Allows(l.Search(null, 7001, cursor: big), out var why), why);
        Assert.False(l.Gate.Allows(l.Search(null, 7002, cursor: big), out _)); // the cursor belongs to 7001's list
    }

    [Fact]
    public void A9_keyword_only_with_live_search_on_and_never_long_or_with_control_characters()
    {
        Assert.True(SearchKeyword.TryCreate("dragon", out var kw));
        var off = new Live().Seeded();
        Assert.False(off.Gate.Allows(off.Search(kw, 0), out var why));
        Assert.Contains("live search is off", why);
        Assert.False(off.Gate.Allows(off.Search(kw, 7001), out _));

        var on = new Live(search: true).Seeded();
        Assert.True(on.Gate.Allows(on.Search(kw, 0), out why), why);
        Assert.True(on.Gate.Allows(on.Search(kw, 7001), out why), why);
        Assert.False(on.Gate.Allows(on.Search(kw, 9999), out _));
        Assert.True(SearchKeyword.TryCreate("épée ✓", out var unicode));
        Assert.True(on.Gate.Allows(on.Search(unicode, 0), out why), why);
        Assert.False(SearchKeyword.TryCreate(new string('a', 33), out _));
        Assert.False(SearchKeyword.TryCreate("a\nb", out _));
        Assert.False(SearchKeyword.TryCreate("", out _));
        Assert.False(SearchKeyword.TryCreate("\ud800x", out _));
        Assert.Equal("keyword (6 chars)", kw!.ToString());

        // the same bytes built by hand: the gate checks the final bytes, not the builder
        foreach (var raw in new[] { "a\u0007b", new string('x', 40) })
        {
            var inner = new ProtoWriter(); inner.OptVarint(1, 1); inner.OptString(3, raw); inner.OptVarint(6, 12);
            var any = new ProtoWriter(); any.OptString(1, Endpoints.TypeUrl(ApiMethod.SearchShareFile)); any.LenField(2, inner.ToArray());
            var body = new ProtoWriter(); body.OptString(1, SyntheticGuest.ApiToken); body.LenField(2, any.ToArray());
            var r = new OutboundRequest("POST", on.Fe.Origin + "/api/ugc/SearchShareFile", OfficialRequests.FixedHeaders(post: true), body.ToArray(), "x");
            Assert.False(on.Gate.Allows(r, out _), raw);
        }
    }

    [Fact]
    public void Live_checks_systemTag_and_subType_by_range_and_the_PC_crawl_by_provenance()
    {
        var l = new Live().Seeded();
        Assert.True(l.Gate.Allows(OfficialRequests.GetShareFileBySystemTags(l.Fe, UserFileType.Weapon, 0, 77, RankType.Hot, 0, 12, l.Token), out var why), why);
        Assert.False(l.Gate.Allows(OfficialRequests.GetShareFileBySystemTags(l.Fe, UserFileType.Weapon, 0, 0, RankType.Hot, 0, 12, l.Token), out _));
        Assert.False(l.Gate.Allows(OfficialRequests.GetShareFileBySystemTags(l.Fe, UserFileType.Weapon, 0, 5000, RankType.Hot, 0, 12, l.Token), out _));
        Assert.True(l.Gate.Allows(OfficialRequests.GetShareFileRank(l.Fe, UserFileType.Weapon, RankType.Hot, SubRankType.All, 3, 0, 12, token: l.Token), out why), why);
        Assert.False(l.Gate.Allows(OfficialRequests.GetShareFileRank(l.Fe, UserFileType.Weapon, RankType.Hot, SubRankType.All, -1, 0, 12, token: l.Token), out _));
        Assert.False(l.Gate.Allows(OfficialRequests.GetShareFileRank(l.Fe, UserFileType.Weapon, RankType.Hot, SubRankType.All, 1001, 0, 12, token: l.Token), out _));

        var crawl = new GateFixture().Seeded();
        Assert.False(crawl.Gate.Allows(OfficialRequests.GetShareFileBySystemTags(crawl.Targets.Frontend, UserFileType.Weapon, 0, 77, RankType.Hot, 0, 12), out _));
        Assert.False(crawl.Gate.Allows(OfficialRequests.GetShareFileRank(crawl.Targets.Frontend, UserFileType.Weapon, RankType.Hot, SubRankType.All, 3, 0, 12), out _));
    }

    [Fact]
    public void Live_counts_follow_the_stock_page_sizes()
    {
        var l = new Live().Seeded();
        foreach (int c in new[] { 5, 10, 12, 30 })
            Assert.True(l.Gate.Allows(OfficialRequests.GetShareFileRank(l.Fe, UserFileType.Weapon, RankType.Hot, SubRankType.All, 0, 0, c, token: l.Token), out var why), why);
        Assert.False(l.Gate.Allows(OfficialRequests.GetShareFileRank(l.Fe, UserFileType.Weapon, RankType.Hot, SubRankType.All, 0, 0, 31, token: l.Token), out _));
    }

    [Fact]
    public void The_persistent_seen_ids_keep_official_ids_readable_in_the_next_process_and_nothing_else()
    {
        var seen = new MemorySeenIds();
        new Live(seen: seen).Seeded();
        Assert.True(seen.HasShare(1001, UserFileType.Weapon));
        Assert.True(seen.HasAvatar(7002));

        var next = new Live(seen: seen); // a new process: no answer yet, only the stored ids
        Assert.True(next.Gate.Allows(OfficialRequests.GetShareFile(next.Fe, [1001], next.Token), out var why), why);
        Assert.True(next.Gate.Allows(OfficialRequests.ShareBlob(next.S3, BlobKind.Data, UserFileType.Weapon, 1003), out why), why);
        Assert.True(next.Gate.Allows(next.Search(null, 7001), out why), why);
        Assert.False(next.Gate.Allows(OfficialRequests.ShareBlob(next.S3, BlobKind.Data, UserFileType.Skin, 1003), out _));
        Assert.False(next.Gate.Allows(OfficialRequests.GetShareFile(next.Fe, [5555], next.Token), out _));
        // positions are per process: page 2 of the list needs a fresh official answer
        Assert.False(next.Gate.Allows(OfficialRequests.GetShareFileRank(next.Fe, UserFileType.Weapon, RankType.Hot, SubRankType.All, 0, 36, 12, DefaultMagic, next.Token), out _));
    }

    private sealed class MemorySeenIds : ISeenIds
    {
        private readonly Dictionary<ulong, UserFileType> _s = new(), _sh = new();
        private readonly HashSet<ulong> _a = new();
        public bool HasShare(ulong id, UserFileType? type) => _s.TryGetValue(id, out var t) && (type == null || t == type);
        public bool HasShadow(ulong id, UserFileType type) => _sh.TryGetValue(id, out var t) && t == type;
        public bool HasAvatar(ulong id) => _a.Contains(id);
        public void AddShare(ulong id, UserFileType type) => _s.TryAdd(id, type);
        public void AddShadow(ulong id, UserFileType type) => _sh.TryAdd(id, type);
        public void AddAvatar(ulong id) => _a.Add(id);
    }
}
