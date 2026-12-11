using Cnr.Services.Kbe;
using Cnr.Tests.Workshop.Fakes;
using Cnr.Official;

namespace Cnr.Tests.Workshop;

/// <summary>
/// Design §17.1: the gate allows EXACTLY the §4 set (filtered by the run's options) and nothing else, over every ugc
/// method, the other /api services, the legacy envelope, account / KBE / gateway / STORAGE paths, every verb, host
/// class and path family. All synthetic; nothing is sent anywhere.
/// </summary>
public sealed class SendGateTableTests
{
    internal static readonly KeyValuePair<string, string>[] PostHeaders =
        [new("User-Agent", Endpoints.UserAgent), new("X-Unity-Version", Endpoints.UnityVersion), new("Content-Type", Endpoints.PostContentType)];
    internal static readonly KeyValuePair<string, string>[] GetHeaders =
        [new("User-Agent", Endpoints.UserAgent), new("X-Unity-Version", Endpoints.UnityVersion)];

    internal static OutboundRequest Req(string verb, string url, byte[]? body) =>
        new(verb, url, body != null ? PostHeaders : GetHeaders, body, "test");

    /// <summary>APIRequest{2 Any{1 type_url, 2 inner}} built by hand (no tool builder), optionally with a token.</summary>
    internal static byte[] ApiBody(string typeUrl, byte[]? inner = null, string? token = null, bool emptyTokenField = false)
    {
        var any = new ProtoWriter(); any.OptString(1, typeUrl);
        if (inner is { Length: > 0 }) any.LenField(2, inner);
        var w = new ProtoWriter();
        if (emptyTokenField) w.LenField(1, []);
        else w.OptString(1, token);
        w.LenField(2, any.ToArray());
        return w.ToArray();
    }

    internal static string UgcTypeUrl(string method) => "type.googleapis.com/riovox.protocol.ugc.client." + method + "Request";

    /// <summary>One valid request per allowed row (after <see cref="GateFixture.Seeded"/>).</summary>
    internal static Dictionary<string, OutboundRequest> ValidRequests(GateFixture f)
    {
        var fe = f.Targets.Frontend; var s3 = f.Targets.S3;
        return new()
        {
            ["A0"] = OfficialRequests.ServerCheck(SyntheticUgc.Front, null),
            ["A1"] = OfficialRequests.GetShareFileRank(fe, UserFileType.Weapon, RankType.Hot, SubRankType.All, 0, 0, 12),
            ["A1p2"] = OfficialRequests.GetShareFileRank(fe, UserFileType.Weapon, RankType.Hot, SubRankType.All, 0, 36, 30, SyntheticUgc.DefaultMagic),
            ["A1sub"] = OfficialRequests.GetShareFileRank(fe, UserFileType.Weapon, RankType.New, SubRankType.ThisMonth, 2, 0, 30),
            ["A2"] = OfficialRequests.GetShareFileBySystemTags(fe, UserFileType.Weapon, 0, 5, RankType.Hot, 0, 12),
            ["A3"] = OfficialRequests.GetRecommends(fe, RecommendType.DailyNew, UserFileType.Weapon, 0, 0, 12),
            ["A4"] = OfficialRequests.GetSystemRecommends(fe, UserFileType.Map, 0, 10),
            ["A5"] = OfficialRequests.GetShadowRank(fe, ShadowRankType.Highlight, 0, 10),
            ["A6"] = OfficialRequests.GetShareFile(fe, [1001, 1002]),
            ["A7"] = OfficialRequests.GetUserInfoByIds(fe, [7001]),
            ["A8"] = OfficialRequests.GetShareFileVersionInfo(fe, 1001, false, 0, 10),
            ["G1p"] = OfficialRequests.ShareBlob(s3, BlobKind.Preview, UserFileType.Weapon, 1001),
            ["G1d"] = OfficialRequests.ShareBlob(s3, BlobKind.Data, UserFileType.Weapon, 1002),
            ["G2"] = OfficialRequests.ShadowBlob(s3, BlobKind.Data, UserFileType.Map, 5001),
            ["G2p"] = OfficialRequests.ShadowBlob(s3, BlobKind.Preview, UserFileType.Map, 5001),
            ["G3"] = OfficialRequests.CreatorIcon(s3, 7001),
        };
    }

    [Fact]
    public void Universe_counts_match_the_research()
    {
        Assert.Equal(10, WorkshopNames.ReadAllow.Length);
        Assert.Equal(24, WorkshopNames.ReadNo.Length);
        Assert.Equal(47, WorkshopNames.Writes.Length);
        Assert.Equal(81, WorkshopNames.AllUgc.Distinct().Count());
    }

    [Fact]
    public void Every_valid_row_passes_under_the_full_policy()
    {
        var f = new GateFixture().Seeded();
        foreach (var (name, r) in ValidRequests(f))
            Assert.True(f.Gate.Allows(r, out var why), $"{name}: {why}");
    }

    [Fact]
    public void Probe_policy_allows_only_the_router_and_rank_pages_and_no_get()
    {
        var full = new GateFixture().Seeded();
        var probe = new GateFixture(GatePolicy.Probe(null));
        // evidence for the probe gate comes from its own official answer
        probe.Feed(OfficialRequests.GetShareFileRank(probe.Targets.Frontend, UserFileType.Weapon, RankType.Hot, SubRankType.All, 0, 0, 12),
            SyntheticUgc.DefaultRankAnswer());
        var allowedInProbe = new HashSet<string> { "A0", "A1", "A1p2", "A1sub" };
        foreach (var (name, r) in ValidRequests(full))
            Assert.True(probe.Gate.Allows(r, out var why) == allowedInProbe.Contains(name), $"{name}: {why}");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void The_history_and_creator_icon_options_toggle_A8_and_G3(bool history, bool icons)
    {
        var all = new GateFixture().Seeded();
        var f = new GateFixture(TestPolicies.Reads(history, icons)).Seeded();
        // A8 and G3 need the same evidence; feed the full fixture's ids through this gate's own answers
        var v = ValidRequests(all);
        Assert.Equal(history, f.Gate.Allows(v["A8"], out _));
        Assert.Equal(icons, f.Gate.Allows(v["G3"], out _));
        Assert.True(f.Gate.Allows(v["A6"], out var why), why);
    }

    /// <summary>A8 answer {2 rep ShareFileVersionInfoData{1 version}}.</summary>
    private static byte[] VersionAnswer(params uint[] versions)
    {
        var w = new ProtoWriter();
        w.OptBool(1, true);
        foreach (var v in versions) { var d = new ProtoWriter(); d.OptVarint(1, v); w.LenField(2, d.ToArray()); }
        return SyntheticUgc.ApiResponse(1, Endpoints.ResponseTypeUrl(ApiMethod.GetShareFileVersionInfo), w.ToArray());
    }

    [Fact]
    public void A8_cursor_is_a_version_bound_first_page_FFFFFFFF_then_only_versions_from_answers()
    {
        // polish tier 1, A4: ShowDetailPanel opens the panel with {isIncreasing false, cursorId 0xFFFFFFFF, count 10}
        var f = new GateFixture().Seeded();
        var fe = f.Targets.Frontend;
        var first = OfficialRequests.GetShareFileVersionInfo(fe, 1001, false, 0xFFFFFFFF, 10);
        Assert.True(f.Gate.Allows(first, out var why), why);
        // not for an unseen share, and 0xFFFFFFFF is not a first page when increasing
        Assert.False(f.Gate.Allows(OfficialRequests.GetShareFileVersionInfo(fe, 1004, false, 0xFFFFFFFF, 10), out _));
        Assert.False(f.Gate.Allows(OfficialRequests.GetShareFileVersionInfo(fe, 1001, true, 0xFFFFFFFF, 10), out _));
        // an unseen version is refused until an answer lists it
        Assert.False(f.Gate.Allows(OfficialRequests.GetShareFileVersionInfo(fe, 1001, false, 3, 3), out _));
        f.Feed(OfficialRequests.GetShareFileVersionInfo(fe, 1001, false, 0xFFFFFFFF, 3), VersionAnswer(5, 4, 3));
        Assert.True(f.Gate.Allows(OfficialRequests.GetShareFileVersionInfo(fe, 1001, false, 3, 3), out why), why);
        Assert.True(f.Gate.Allows(OfficialRequests.GetShareFileVersionInfo(fe, 1001, true, 4, 3), out why), why);
        Assert.False(f.Gate.Allows(OfficialRequests.GetShareFileVersionInfo(fe, 1001, false, 2, 3), out _));
        // the versions belong to their share only
        Assert.False(f.Gate.Allows(OfficialRequests.GetShareFileVersionInfo(fe, 1002, false, 3, 3), out _));
    }

    [Fact]
    public void Every_ugc_method_is_refused_unless_on_the_allow_list()
    {
        var f = new GateFixture().Seeded();
        var allowed = Enum.GetNames<ApiMethod>().ToHashSet();
        var validBodies = ValidRequests(f).Values.Where(r => r.Verb == "POST" && r.Url.Contains("/api/ugc/"))
            .GroupBy(r => r.Url[(r.Url.LastIndexOf('/') + 1)..]).ToDictionary(g => g.Key, g => g.First().Body!);
        foreach (var m in WorkshopNames.AllUgc.Concat(WorkshopNames.LegacyEnvelope))
        {
            string url = f.Targets.Frontend.Origin + "/api/ugc/" + m;
            // with its own type_url and an inner body that copies a valid shape (ids, counts)
            var inner = new ProtoWriter(); inner.OptVarint(1, 1001); inner.OptVarint(6, 12);
            var r = Req("POST", url, ApiBody(UgcTypeUrl(m), inner.ToArray()));
            bool expect = allowed.Contains(m) && validBodies.ContainsKey(m);
            if (expect) r = r with { Body = validBodies[m] };
            Assert.True(f.Gate.Allows(r, out var why) == expect, $"{m}: {why}");
            // the write types are refused on every path, also with a body that claims an allowed path's type_url
            if (WorkshopNames.Writes.Contains(m))
            {
                foreach (var okPath in allowed)
                    Assert.False(f.Gate.Allows(Req("POST", f.Targets.Frontend.Origin + "/api/ugc/" + okPath, ApiBody(UgcTypeUrl(m))), out _), m + " via " + okPath);
            }
        }
    }

    [Fact]
    public void No_write_request_type_can_be_sent_in_any_form()
    {
        var f = new GateFixture().Seeded();
        string[] hosts = [f.Targets.Frontend.Origin, SyntheticUgc.Front.Origin, f.Targets.S3.Origin, "https://gateway.example:16001"];
        foreach (var w in WorkshopNames.Writes)
        {
            foreach (var host in hosts)
            {
                foreach (var path in new[] { "/api/ugc/" + w, "/api/ugc/" + w.ToLowerInvariant(), "/" + w, "/ugc/" + w, "/api/" + w })
                {
                    foreach (var verb in new[] { "POST", "PUT", "GET", "PATCH", "DELETE" })
                    {
                        byte[]? body = verb == "GET" ? null : ApiBody(UgcTypeUrl(w));
                        Assert.False(f.Gate.Allows(Req(verb, host + path, body), out _), $"{verb} {host}{path}");
                    }
                }
            }
        }
    }

    [Fact]
    public void Legacy_WebRequest_SubRequest_envelope_is_refused()
    {
        var f = new GateFixture().Seeded();
        string url = f.Targets.Frontend.Origin + "/api/ugc/GetShareFileRank";
        var valid = ValidRequests(f)["A1"].Body!;
        // the inner GetShareFileRankRequest of a valid request
        var anyBytes = new ProtoReader(valid); anyBytes.ReadTag(out _, out _); var any = anyBytes.Bytes();
        var ar = new ProtoReader(any); ar.ReadTag(out _, out _); ar.Bytes(); ar.ReadTag(out _, out _); var rank = ar.Bytes();
        foreach (int sub in new[] { 17, 1, 11, 16, 2 }) // getShareFileRank, getUserFile, copyShareFile, viewShareFile, addUserFile
        {
            var subReq = new ProtoWriter(); subReq.LenField(sub, rank);
            foreach (string? token in new[] { null, "", "t0k" })
            {
                var web = new ProtoWriter(); web.OptString(1, token); web.LenField(2, subReq.ToArray());
                Assert.False(f.Gate.Allows(Req("POST", url, web.ToArray()), out _), $"raw WebRequest sub {sub}");
                // and wrapped in an APIRequest with the legacy type_urls
                foreach (var t in new[] { "WebRequest", "SubRequest" })
                    Assert.False(f.Gate.Allows(Req("POST", url, ApiBody("type.googleapis.com/riovox.protocol.ugc.client." + t, web.ToArray())), out _));
                foreach (var t in WorkshopNames.LegacyEnvelope)
                    Assert.False(f.Gate.Allows(Req("POST", f.Targets.Frontend.Origin + "/api/ugc/" + t, ApiBody("type.googleapis.com/riovox.protocol.ugc.client." + t, web.ToArray())), out _));
            }
        }
    }

    [Fact]
    public void Other_api_services_are_refused_on_every_host()
    {
        var f = new GateFixture().Seeded();
        foreach (var (svc, m) in WorkshopNames.OtherApi)
        {
            foreach (var origin in new[] { f.Targets.Frontend.Origin, SyntheticUgc.Front.Origin, f.Targets.S3.Origin })
            {
                string typeUrl = $"type.googleapis.com/riovox.protocol.{svc.Replace('-', '_')}.client.{m}Request";
                Assert.False(f.Gate.Allows(Req("POST", $"{origin}/api/{svc}/{m}", ApiBody(typeUrl)), out _), $"{svc}/{m}");
                // the method name under /api/ugc/ with its own service's type_url
                Assert.False(f.Gate.Allows(Req("POST", $"{origin}/api/ugc/{m}", ApiBody(typeUrl)), out _), $"ugc/{m}");
            }
        }
    }

    [Fact]
    public void Token_must_be_absent()
    {
        var f = new GateFixture().Seeded();
        var url = f.Targets.Frontend.Origin + "/api/ugc/GetShareFileRank";
        var inner = new ProtoWriter(); inner.OptVarint(1, 1); inner.OptVarint(2, 1); inner.OptVarint(6, 12);
        Assert.True(f.Gate.Allows(Req("POST", url, ApiBody(UgcTypeUrl("GetShareFileRank"), inner.ToArray())), out var why), why);
        Assert.False(f.Gate.Allows(Req("POST", url, ApiBody(UgcTypeUrl("GetShareFileRank"), inner.ToArray(), token: "abc")), out why));
        Assert.Contains("token", why);
        Assert.False(f.Gate.Allows(Req("POST", url, ApiBody(UgcTypeUrl("GetShareFileRank"), inner.ToArray(), emptyTokenField: true)), out why));
        Assert.Contains("token", why);
    }

    [Fact]
    public void Nothing_but_the_router_check_before_a_router_answer()
    {
        var g = new SendGate(TestPolicies.Reads(true, true), SyntheticUgc.Front);
        var f = new GateFixture().Seeded();
        foreach (var (name, r) in ValidRequests(f))
            Assert.True(g.Allows(r, out var why) == (name == "A0"), $"{name}: {why}");
    }

    private static readonly string[] Verbs = ["GET", "POST", "PUT", "DELETE", "PATCH", "HEAD", "OPTIONS", "get", "CONNECT"];

    [Fact]
    public void Verb_host_path_matrix_allows_exactly_the_section_4_set()
    {
        var f = new GateFixture().Seeded();
        var v = ValidRequests(f);
        var origins = new Dictionary<string, string>
        {
            ["front"] = SyntheticUgc.Front.Origin,
            ["frontend"] = f.Targets.Frontend.Origin,
            ["s3"] = f.Targets.S3.Origin,
            ["gateway"] = "https://gateway.example:16001",
            ["storage"] = "https://storage.example",
            ["kbe"] = "https://kbe.example:20013",
            ["front-http"] = "http://cnrfps-ga.jdgames.us:15030",
            ["frontend-http"] = "http://frontend.example:8443",
            ["s3-http"] = "http://s3.example",
            ["loopback"] = "https://127.0.0.1:15030",
            ["lan"] = "https://192.168.1.10",
            ["other"] = "https://evil.example",
        };
        var families = new (string Name, string Path, byte[]? Body)[]
        {
            ("router", "/router/ServerCheck", v["A0"].Body),
            ("api", "/api/ugc/GetShareFileRank", v["A1"].Body),
            ("share-preview", "/ugc/Share/Preview/UserFileWeapon/1001", null),
            ("share-data", "/ugc/Share/Data/UserFileWeapon/1001", null),
            ("shadow", "/ugc/Shadow/Data/UserFileMap/5001", null),
            ("show", "/ugc/Show/UserFileUserIcon/7001", null),
            ("user", "/ugc/User/UserFileWeapon/7001/1", null),
            ("check", "/ugc/Check/1001", null),
            ("preview-icon", "/ugc/Preview/UserFileUserIcon/7001/1", null),
            ("storage-summary", "/Storage/palette/summary/7001", null),
            ("storage-content", "/Storage/content/7001/palette", null),
            ("gateway", "/Message.GetMessages", v["A1"].Body),
            ("payment", "/Payment.Verify", v["A1"].Body),
            ("account", "/api/account/ReqLogin", v["A1"].Body),
            ("bytes-storage", "/api/bytes-storage/PutContent", v["A1"].Body),
            ("router-other", "/router/CheckChannelHash", v["A0"].Body),
        };
        var expected = new HashSet<(string, string, string)>
        {
            ("POST", "front", "router"), ("POST", "frontend", "api"),
            ("GET", "s3", "share-preview"), ("GET", "s3", "share-data"), ("GET", "s3", "shadow"), ("GET", "s3", "show"),
        };
        int n = 0;
        foreach (var verb in Verbs)
        foreach (var (hn, origin) in origins)
        foreach (var (fn, path, famBody) in families)
        {
            foreach (var withBody in new[] { false, true })
            {
                byte[]? body = withBody ? famBody ?? v["A1"].Body : null;
                var r = Req(verb, origin + path, body);
                bool exp = expected.Contains((verb, hn, fn)) && (verb == "POST") == withBody;
                Assert.True(f.Gate.Allows(r, out var why) == exp, $"{verb} {hn} {fn} body={withBody}: {why}");
                n++;
            }
        }
        Assert.True(n > 3000);
    }

    [Fact]
    public void Non_http_schemes_and_kbe_targets_are_refused()
    {
        var f = new GateFixture().Seeded();
        foreach (var url in new[]
                 {
                     "tcp://kbe.example:20013/", "kbe://kbe.example:20013", "ws://frontend.example:8443/api/ugc/GetShareFileRank",
                     "wss://frontend.example:8443/api/ugc/GetShareFileRank", "ftp://s3.example/ugc/Share/Data/UserFileWeapon/1001",
                     "file:///etc/passwd", "kbe.example:20013", "//frontend.example:8443/api/ugc/GetShareFileRank",
                 })
        {
            Assert.False(f.Gate.Allows(Req("POST", url, ValidRequests(f)["A1"].Body), out _), url);
            Assert.False(f.Gate.Allows(Req("GET", url, null), out _), url);
        }
    }

    [Fact]
    public void Provenance_ids_tags_subtypes_and_cursors_come_only_from_official_answers()
    {
        var f = new GateFixture();
        var fe = f.Targets.Frontend; var s3 = f.Targets.S3;
        var page2 = OfficialRequests.GetShareFileRank(fe, UserFileType.Weapon, RankType.Hot, SubRankType.All, 0, 36, 30, SyntheticUgc.DefaultMagic);
        var share = OfficialRequests.ShareBlob(s3, BlobKind.Preview, UserFileType.Weapon, 1001);
        var tag = OfficialRequests.GetShareFileBySystemTags(fe, UserFileType.Weapon, 0, 5, RankType.Hot, 0, 12);
        var sub = OfficialRequests.GetShareFileRank(fe, UserFileType.Weapon, RankType.Hot, SubRankType.All, 2, 0, 12);
        var user = OfficialRequests.GetUserInfoByIds(fe, [7001]);
        foreach (var r in new[] { page2, share, tag, sub, user }) Assert.False(f.Gate.Allows(r, out _), r.Label);

        f.Seeded();
        foreach (var r in new[] { page2, share, tag, sub, user }) Assert.True(f.Gate.Allows(r, out var why), r.Label + ": " + why);

        // the cursor belongs to its list key only; ids belong to their type only; unseen values stay refused
        Assert.False(f.Gate.Allows(OfficialRequests.GetShareFileRank(fe, UserFileType.Skin, RankType.Hot, SubRankType.All, 0, 36, 30), out _));
        Assert.False(f.Gate.Allows(OfficialRequests.GetShareFileRank(fe, UserFileType.Weapon, RankType.New, SubRankType.All, 0, 36, 30), out _));
        Assert.False(f.Gate.Allows(OfficialRequests.GetShareFileRank(fe, UserFileType.Weapon, RankType.Hot, SubRankType.All, 0, 37, 30), out _));
        Assert.False(f.Gate.Allows(OfficialRequests.ShareBlob(s3, BlobKind.Preview, UserFileType.Skin, 1001), out _));
        Assert.False(f.Gate.Allows(OfficialRequests.ShareBlob(s3, BlobKind.Preview, UserFileType.Weapon, 1004), out _));
        Assert.False(f.Gate.Allows(OfficialRequests.ShadowBlob(s3, BlobKind.Data, UserFileType.Map, 1001), out _));
        Assert.False(f.Gate.Allows(OfficialRequests.CreatorIcon(s3, 1001), out _));
        Assert.False(f.Gate.Allows(OfficialRequests.GetShareFileBySystemTags(fe, UserFileType.Weapon, 0, 6, RankType.Hot, 0, 12), out _));
        Assert.False(f.Gate.Allows(OfficialRequests.GetShareFileBySystemTags(fe, UserFileType.Skin, 0, 5, RankType.Hot, 0, 12), out _));
        Assert.False(f.Gate.Allows(OfficialRequests.GetShareFileRank(fe, UserFileType.Weapon, RankType.Hot, SubRankType.All, 3, 0, 12), out _));
        Assert.False(f.Gate.Allows(OfficialRequests.GetShareFile(fe, [1001, 1004]), out _));
        Assert.False(f.Gate.Allows(OfficialRequests.GetShareFile(fe, [1001, 1001]), out _));
        Assert.False(f.Gate.Allows(OfficialRequests.GetUserInfoByIds(fe, [7004]), out _));
        Assert.False(f.Gate.Allows(OfficialRequests.GetShareFileVersionInfo(fe, 1004, false, 0, 10), out _));
        Assert.False(f.Gate.Allows(OfficialRequests.GetShareFileVersionInfo(fe, 1001, false, 10, 10), out _));
        // start-paged lists: start + count is handed out only after a full page
        var rec = OfficialRequests.GetRecommends(fe, RecommendType.DailyNew, UserFileType.Weapon, 0, 0, 2);
        var rec2 = OfficialRequests.GetRecommends(fe, RecommendType.DailyNew, UserFileType.Weapon, 0, 2, 2);
        Assert.False(f.Gate.Allows(rec2, out _));
        f.Feed(rec, SyntheticUgc.ApiResponse(1, Endpoints.ResponseTypeUrl(ApiMethod.GetRecommends),
            SyntheticUgc.FilesPage(SyntheticUgc.ShareFileData(1101), SyntheticUgc.ShareFileData(1102))));
        Assert.True(f.Gate.Allows(rec2, out var w2), w2);
        Assert.False(f.Gate.Allows(OfficialRequests.GetRecommends(fe, RecommendType.DailyNew, UserFileType.Weapon, 0, 4, 2), out _));
    }

    [Fact]
    public void A_suit_configs_item_ids_are_evidence_with_their_item_type()
    {
        // polish tier 1 A1 review: a suit's 23 SuitConfig{1 items rep SuitItem{1 shareId, 2 type, 3 subType}} names its
        // items by official id; an official answer handed those out, so preview / use may fetch them (GetShareFile and
        // the Data GET of the item's own type), even when the player never browsed them in a list
        var f = new GateFixture();
        var fe = f.Targets.Frontend; var s3 = f.Targets.S3;
        static byte[] Item(ulong id, int type) { var it = new ProtoWriter(); it.OptVarint(1, id); it.OptVarint(2, (ulong)type); it.OptVarint(3, 2); return it.ToArray(); }
        var config = new ProtoWriter();
        foreach (var (id, type) in new[] { (3001UL, 1), (3002UL, 7), (3003UL, 8), (0UL, 1), (3004UL, 13) }) config.LenField(1, Item(id, type));
        var suit = new ProtoWriter(); suit.Raw(SyntheticUgc.ShareFileData(2001, (int)UserFileType.Suit)); suit.LenField(23, config.ToArray());
        // the same config on a non-suit entry is not read
        var notSuit = new ProtoWriter(); notSuit.Raw(SyntheticUgc.ShareFileData(2002, (int)UserFileType.Weapon)); notSuit.LenField(23, Item(3005, 1));
        Assert.False(f.Gate.Allows(OfficialRequests.GetShareFile(fe, [3001]), out _));
        f.Feed(OfficialRequests.GetShareFileRank(fe, UserFileType.Suit, RankType.Hot, SubRankType.All, 0, 0, 12),
            SyntheticUgc.RankAnswer(12, suit.ToArray(), notSuit.ToArray()));
        Assert.True(f.Gate.Allows(OfficialRequests.GetShareFile(fe, [3001, 3002]), out var why), why);
        Assert.True(f.Gate.Allows(OfficialRequests.ShareBlob(s3, BlobKind.Data, UserFileType.Weapon, 3001), out why), why);
        Assert.True(f.Gate.Allows(OfficialRequests.ShareBlob(s3, BlobKind.Data, UserFileType.Armor, 3002), out why), why);
        Assert.False(f.Gate.Allows(OfficialRequests.ShareBlob(s3, BlobKind.Data, UserFileType.Skin, 3001), out _));   // only its own type
        foreach (ulong id in new ulong[] { 3003, 3004, 3005 })                                                          // suit-in-suit, bad type, not a suit
            Assert.False(f.Gate.Allows(OfficialRequests.GetShareFile(fe, [id]), out _), id.ToString());
    }

    [Fact]
    public void Field_bounds_are_enforced()
    {
        var f = new GateFixture().Seeded();
        var fe = f.Targets.Frontend;
        foreach (int count in new[] { 0, -1, 31, 1000, int.MaxValue, int.MinValue })
            Assert.False(f.Gate.Allows(OfficialRequests.GetShareFileRank(fe, UserFileType.Weapon, RankType.Hot, SubRankType.All, 0, 0, count), out _), $"count {count}");
        foreach (int count in new[] { 1, 12, 30 })
            Assert.True(f.Gate.Allows(OfficialRequests.GetShareFileRank(fe, UserFileType.Weapon, RankType.Hot, SubRankType.All, 0, 0, count), out _), $"count {count}");
        Assert.False(f.Gate.Allows(OfficialRequests.GetShareFileRank(fe, (UserFileType)0, RankType.Hot, SubRankType.All, 0, 0, 12), out _));
        Assert.False(f.Gate.Allows(OfficialRequests.GetShareFileRank(fe, (UserFileType)13, RankType.Hot, SubRankType.All, 0, 0, 12), out _));
        Assert.False(f.Gate.Allows(OfficialRequests.GetShareFileRank(fe, UserFileType.Weapon, (RankType)0, SubRankType.All, 0, 0, 12), out _));
        Assert.False(f.Gate.Allows(OfficialRequests.GetShareFileRank(fe, UserFileType.Weapon, (RankType)12, SubRankType.All, 0, 0, 12), out _));
        Assert.False(f.Gate.Allows(OfficialRequests.GetShareFileRank(fe, UserFileType.Weapon, RankType.Hot, (SubRankType)3, 0, 0, 12), out _));
        Assert.False(f.Gate.Allows(OfficialRequests.GetShareFileRank(fe, UserFileType.Weapon, RankType.Hot, SubRankType.All, 0, -5, 12), out _));
        Assert.False(f.Gate.Allows(OfficialRequests.GetRecommends(fe, (RecommendType)2, UserFileType.Weapon, 0, 0, 12), out _));
        Assert.False(f.Gate.Allows(OfficialRequests.GetShadowRank(fe, (ShadowRankType)2, 0, 10), out _));
        Assert.False(f.Gate.Allows(OfficialRequests.GetShareFile(fe, []), out _));
        Assert.False(f.Gate.Allows(OfficialRequests.GetShareFile(fe, Enumerable.Repeat(1001UL, 31).Select((x, i) => x + (ulong)i).ToList()), out _));
        // magicNumbers on page 1 are refused (none was handed out for position 0)
        var inner = new ProtoWriter(); inner.OptVarint(1, 1); inner.OptVarint(2, 1); inner.OptVarint(6, 12);
        StrictPacked(inner, 7, [36]);
        Assert.False(f.Gate.Allows(Req("POST", fe.Origin + "/api/ugc/GetShareFileRank", ApiBody(UgcTypeUrl("GetShareFileRank"), inner.ToArray())), out var why));
        Assert.Contains("magic", why);
    }

    [Fact]
    public void MagicNumbers_echo_exactly_the_previous_pages_nextMagicNumbers()
    {
        var f = new GateFixture().Seeded(); // page 1 of Weapon/Hot handed out cursor 36 with nextMagicNumbers [11, 22]
        var fe = f.Targets.Frontend;
        OutboundRequest P(int cursor, ulong[]? magic, RankType rank = RankType.Hot) =>
            OfficialRequests.GetShareFileRank(fe, UserFileType.Weapon, rank, SubRankType.All, 0, cursor, 30, magic);
        Assert.True(f.Gate.Allows(P(36, [11, 22]), out var why), why);
        foreach (var bad in new ulong[][] { [], [11], [22, 11], [11, 22, 33], [11, 23], [0, 11, 22] })
        {
            Assert.False(f.Gate.Allows(P(36, bad), out why), string.Join(",", bad));
            Assert.Contains("magic", why);
        }
        Assert.False(f.Gate.Allows(P(0, [11, 22]), out _));                 // page 1 sends none
        Assert.False(f.Gate.Allows(P(36, [11, 22], RankType.New), out _));  // another list key
        // the request builder writes them packed, in field 7, after count (the canonical order the gate re-encodes)
        var inner = SendGateFuzzTests.DecodeApi(P(36, [11, 22]).Body!).Inner;
        Assert.Equal(new byte[] { 0x3A, 0x02, 11, 22 }, inner[^4..]);

        // page 2 answers cursor 72 with new magic: page 3 must echo the new value; the old one is stale there
        f.Feed(P(36, [11, 22]), SyntheticUgc.RankAnswerWithMagic(72, [33, 44], SyntheticUgc.ShareFileData(1004)));
        Assert.True(f.Gate.Allows(P(72, [33, 44]), out why), why);
        Assert.False(f.Gate.Allows(P(72, [11, 22]), out _));
        Assert.False(f.Gate.Allows(P(72, null), out _));
        // an answer without nextMagicNumbers: the next page sends none
        f.Feed(P(72, [33, 44]), SyntheticUgc.RankAnswer(108, SyntheticUgc.ShareFileData(1005)));
        Assert.True(f.Gate.Allows(P(108, null), out why), why);
        Assert.False(f.Gate.Allows(P(108, [33, 44]), out _));
        // the same cursor handed out again with other magic: only the newest value passes
        f.Feed(P(36, [11, 22]), SyntheticUgc.RankAnswerWithMagic(72, [55], SyntheticUgc.ShareFileData(1004)));
        Assert.True(f.Gate.Allows(P(72, [55]), out why), why);
        Assert.False(f.Gate.Allows(P(72, [33, 44]), out _));
    }

    internal static void StrictPacked(ProtoWriter w, int field, ulong[] xs)
    {
        var p = new ProtoWriter(); foreach (var x in xs) p.Varint(x);
        w.LenField(field, p.ToArray());
    }

    [Theory]
    [InlineData("https://cnrfps-ga.jdgames.us")]
    [InlineData("https://cnrfps-ga.jdgames.us:15031")]
    [InlineData("https://evil.example:15030")]
    [InlineData("https://front.example")]
    public void The_gate_accepts_no_front_but_the_literal(string url)
    {
        Assert.Throws<ArgumentException>(() => new SendGate(GatePolicy.Probe(null), SyntheticUgc.ParseFront(url)));
        Assert.Throws<ArgumentException>(() => new SendGate(TestPolicies.Reads(true, true), SyntheticUgc.ParseFront(url)));
        var g = new SendGate(GatePolicy.Probe(null), ServerTarget.Front);
        Assert.Equal(Endpoints.FrontDefault, g.Front.Origin);
        // a ServerCheck to another host is refused even when built by the typed builder
        Assert.False(g.Allows(OfficialRequests.ServerCheck(SyntheticUgc.ParseFront(url), null), out _));
    }

    [Fact]
    public void Router_body_is_exactly_the_constants()
    {
        var g = new SendGate(GatePolicy.Probe(null), SyntheticUgc.Front);
        var url = SyntheticUgc.Front.Origin + Endpoints.RouterPath;
        Assert.True(g.Allows(OfficialRequests.ServerCheck(SyntheticUgc.Front, null), out var why), why);
        // The default body is byte-for-byte the stock fresh-install router check (device log: 31 bytes).
        Assert.Equal("0801120A474F4F474C45504C41591A077631382E362E30220676302E302E30",
            Convert.ToHexString(OfficialRequests.ServerCheck(SyntheticUgc.Front, null).Body!));
        Assert.Equal(31, OfficialRequests.ServerCheck(SyntheticUgc.Front, null).Body!.Length);
        Assert.False(g.Allows(OfficialRequests.ServerCheck(SyntheticUgc.Front, 2), out _)); // another language not chosen
        var withLang = new SendGate(GatePolicy.Probe(3), SyntheticUgc.Front);
        Assert.True(withLang.Allows(OfficialRequests.ServerCheck(SyntheticUgc.Front, 3), out why), why);
        Assert.False(withLang.Allows(OfficialRequests.ServerCheck(SyntheticUgc.Front, 2), out _));

        byte[] Body(Action<ProtoWriter> a) { var w = new ProtoWriter(); a(w); return w.ToArray(); }
        var bad = new[]
        {
            Body(_ => { }),
            Body(w => w.OptString(2, "GOOGLEPLAY")),
            Body(w => { w.OptString(2, "GOOGLEPLAY"); w.OptString(3, "v18.6.0"); }),                                    // no language, no agreement
            Body(w => { w.OptVarint(1, 1); w.OptString(2, "GOOGLEPLAY"); w.OptString(3, "v18.6.0"); }),                // no agreement
            Body(w => { w.OptVarint(1, 1); w.OptString(2, "GOOGLEPLAY"); w.OptString(3, "v18.6.0"); w.OptString(4, "v1.0.0"); }),
            Body(w => { w.OptVarint(1, 1); w.OptString(2, "GOOGLEPLAY"); w.OptString(3, "v18.6.0"); w.OptString(4, "v0.0.0"); w.OptString(5, "channel"); }),
            Body(w => { w.OptString(2, "GooglePlay"); w.OptString(3, "v18.6.0"); }),
            Body(w => { w.OptString(2, "GOOGLEPLAY"); w.OptString(3, "v18.6.1"); }),
            Body(w => { w.OptString(2, "GOOGLEPLAY"); w.OptString(3, "v18.6.0"); w.OptString(4, "agreement-7"); }),
            Body(w => { w.OptString(2, "GOOGLEPLAY"); w.OptString(3, "v18.6.0"); w.OptString(5, "channel"); }),
            Body(w => { w.OptString(2, "GOOGLEPLAY"); w.OptString(3, "v18.6.0"); w.OptString(6, "hash"); }),
            Body(w => { w.OptString(3, "v18.6.0"); w.OptString(2, "GOOGLEPLAY"); }),
            Body(w => { w.OptString(2, "GOOGLEPLAY"); w.OptString(2, "GOOGLEPLAY"); w.OptString(3, "v18.6.0"); }),
            Body(w => { w.OptString(2, "GOOGLEPLAY"); w.OptString(3, "v18.6.0"); w.VarintField(9, 1); }),
        };
        foreach (var b in bad) Assert.False(g.Allows(Req("POST", url, b), out _), Convert.ToHexString(b));
    }

    [Fact]
    public void Headers_must_be_exactly_the_fixed_set()
    {
        var f = new GateFixture().Seeded();
        var r = ValidRequests(f)["A1"];
        var g = ValidRequests(f)["G1p"];
        Assert.False(f.Gate.Allows(r with { Headers = [.. r.Headers, new("Cookie", "a=b")] }, out _));
        Assert.False(f.Gate.Allows(r with { Headers = [.. r.Headers, new("Authorization", "Bearer x")] }, out _));
        Assert.False(f.Gate.Allows(r with { Headers = [.. r.Headers, new("Accept-Encoding", "gzip")] }, out _));
        Assert.False(f.Gate.Allows(r with { Headers = r.Headers.Take(2).ToList() }, out _));
        Assert.False(f.Gate.Allows(r with { Headers = [new("User-Agent", "curl/8"), .. r.Headers.Skip(1)] }, out _));
        Assert.False(f.Gate.Allows(r with { Headers = [new("user-agent", Endpoints.UserAgent), .. r.Headers.Skip(1)] }, out _));
        Assert.False(f.Gate.Allows(g with { Headers = PostHeaders }, out _));
        Assert.False(f.Gate.Allows(g with { Body = [] }, out _));
        Assert.False(f.Gate.Allows(g with { Body = [1] }, out _));
    }

    [Fact]
    public void The_underscore_type_spelling_is_refused()
    {
        var f = new GateFixture().Seeded();
        string url = f.Targets.S3.BaseWithSlash + "Share/Preview/UserFile_Weapon/1001";
        Assert.False(f.Gate.Allows(Req("GET", url, null), out _));
    }
}
