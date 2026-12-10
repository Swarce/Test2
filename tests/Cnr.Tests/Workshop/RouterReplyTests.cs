using Cnr.Tests.Workshop.Fakes;
using Cnr.WorkshopArchive.Official;
using static Cnr.Tests.Workshop.Fakes.SyntheticUgc;

namespace Cnr.Tests.Workshop;

/// <summary>Design §8: router answer parsing, group choice and FRONTEND / S3 validation (synthetic shapes only).</summary>
public sealed class RouterReplyTests
{
    [Fact]
    public void Default_reply_gives_frontend_and_s3_with_prefix()
    {
        var r = RouterReply.Parse(DefaultRouterReply());
        Assert.Null(r.Failure);
        Assert.Equal(1, r.Code);
        Assert.Equal("product", r.Chosen!.Name);
        Assert.Equal("https://frontend.example:8443", r.Targets!.Frontend.Origin);
        Assert.Equal("https://s3.example/ugc/", r.Targets.S3.BaseWithSlash);
        Assert.Equal("/ugc", r.Targets.S3.PathPrefix);
        Assert.Equal(443, r.Targets.S3.Port); // address only: the ServerUrl port is ignored, as by the client
    }

    [Fact]
    public void Other_router_keys_never_become_send_targets()
    {
        var f = new GateFixture().Seeded();
        foreach (var origin in new[] { "https://gateway.example:16001", "https://storage.example", "http://ugc.example:84", "https://kbe.example:20013", "https://kbe-proxy.example:20013" })
        {
            Assert.False(f.Gate.Allows(SendGateTableTests.Req("POST", origin + "/api/ugc/GetShareFileRank", SendGateTableTests.ValidRequests(f)["A1"].Body), out _), origin);
            Assert.False(f.Gate.Allows(SendGateTableTests.Req("GET", origin + "/Storage/palette/summary/7001", null), out _), origin);
            Assert.False(f.Gate.Allows(SendGateTableTests.Req("GET", origin + "/ugc/Share/Preview/UserFileWeapon/1001", null), out _), origin);
        }
    }

    [Fact]
    public void Group_choice_prefers_a_normal_product_group()
    {
        var r = RouterReply.Parse(RouterReplyBytes(1,
            Group(1, "9", "product-old", DefaultServers("old.example")),
            Group(0, "2", "develop", DefaultServers("dev.example")),
            Group(0, "3", "product", DefaultServers("prod.example"))));
        Assert.Equal("3", r.Chosen!.Id);
        Assert.Equal("prod.example", r.Targets!.Frontend.Host);
        Assert.Equal(3, r.Groups.Count);

        var r2 = RouterReply.Parse(RouterReplyBytes(1, Group(1, "1", "product", DefaultServers()), Group(0, "2", "audit", DefaultServers("audit.example"))));
        Assert.Equal("2", r2.Chosen!.Id);
    }

    [Fact]
    public void Maintenance_when_no_group_is_normal()
    {
        var r = RouterReply.Parse(RouterReplyBytes(1, Group(1, "1", "product", DefaultServers())));
        Assert.True(r.Maintenance);
        Assert.Null(r.Targets);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(0)]
    [InlineData(6)]
    [InlineData(16)]
    public void Non_success_code_fails(int code)
    {
        var r = RouterReply.Parse(RouterReplyBytes(code, Group(0, "1", "product", DefaultServers())));
        Assert.Null(r.Targets);
        Assert.Contains("not Success", r.Failure);
    }

    [Fact]
    public void Garbage_and_empty_replies_fail()
    {
        Assert.NotNull(RouterReply.Parse([0xFF, 0xFF, 0xFF]).Failure);
        Assert.NotNull(RouterReply.Parse([]).Failure);
        Assert.NotNull(RouterReply.Parse("<html>maintenance</html>"u8.ToArray()).Failure);
        Assert.Contains("no server group", RouterReply.Parse(RouterReplyBytes(1)).Failure);
    }

    [Theory]
    [InlineData("FRONTEND")]
    [InlineData("S3")]
    public void Missing_keys_fail(string key)
    {
        var servers = DefaultServers().Where(s => s.Key != key).ToArray();
        var r = RouterReply.Parse(RouterReplyBytes(1, Group(0, "1", "product", servers)));
        Assert.Null(r.Targets);
        Assert.Contains(key, r.Failure);
    }

    [Theory]
    [InlineData("10.0.0.5")]
    [InlineData("127.0.0.1")]
    [InlineData("192.168.1.2")]
    [InlineData("172.20.0.1")]
    [InlineData("169.254.169.254")]
    [InlineData("100.64.1.1")]
    [InlineData("0.0.0.0")]
    [InlineData("239.1.1.1")]
    [InlineData("localhost")]
    [InlineData("nas.local")]
    [InlineData("db.internal")]
    [InlineData("intranet")]
    [InlineData("2130706433")]
    [InlineData("0x7f.0.0.1")]
    [InlineData("frontend.example/api")]
    [InlineData("user@frontend.example")]
    [InlineData("frontend.example:8443")]
    [InlineData("front end.example")]
    [InlineData("")]
    [InlineData("[::1]")]
    public void Unusable_frontend_addresses_fail(string address)
    {
        var r = RouterReply.Parse(RouterReplyBytes(1, Group(0, "1", "product", DefaultServers(frontendHost: address))));
        Assert.Null(r.Targets);
        Assert.Contains("FRONTEND", r.Failure);
    }

    [Theory]
    [InlineData("10.0.0.5/ugc")]
    [InlineData("127.0.0.1:15030")]
    [InlineData("s3.example/../ugc")]
    [InlineData("s3.example//ugc")]
    [InlineData("s3.example/ugc?x=1")]
    [InlineData("s3.example/u%2fgc")]
    [InlineData("s3.example:0/ugc")]
    [InlineData("s3.example:99999")]
    [InlineData("localhost/ugc")]
    public void Unusable_s3_addresses_fail(string address)
    {
        var r = RouterReply.Parse(RouterReplyBytes(1, Group(0, "1", "product", DefaultServers(s3Address: address))));
        Assert.Null(r.Targets);
        Assert.Contains("S3", r.Failure);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void Frontend_protocol_must_be_http_or_https(int proto)
    {
        var r = RouterReply.Parse(RouterReplyBytes(1, Group(0, "1", "product", DefaultServers(frontendProto: proto))));
        Assert.Null(r.Targets);
    }

    [Fact]
    public void Frontend_port_zero_fails_and_names_are_normalised()
    {
        Assert.Null(RouterReply.Parse(RouterReplyBytes(1, Group(0, "1", "product", DefaultServers(frontendPort: 0)))).Targets);
        var r = RouterReply.Parse(RouterReplyBytes(1, Group(0, "1", "product", DefaultServers(frontendHost: "FrontEnd.Example.", s3Address: "S3.Example:8080/Prefix/v1/"))));
        Assert.Equal("frontend.example", r.Targets!.Frontend.Host);
        Assert.Equal("s3.example", r.Targets.S3.Host);
        Assert.Equal(8080, r.Targets.S3.Port);
        Assert.Equal("/Prefix/v1", r.Targets.S3.PathPrefix);
        Assert.Equal("https://s3.example:8080/Prefix/v1/", r.Targets.S3.BaseWithSlash);
    }

    [Fact]
    public void Http_is_allowed_only_where_the_router_says_http()
    {
        var f = new GateFixture(routerReply: RouterReplyBytes(1, Group(0, "1", "product", DefaultServers(frontendProto: 1, s3Proto: 1)))).Seeded();
        Assert.Equal("http://frontend.example:8443", f.Targets.Frontend.Origin);
        Assert.Equal("http://s3.example/ugc/", f.Targets.S3.BaseWithSlash);
        var v = SendGateTableTests.ValidRequests(f);
        Assert.True(f.Gate.Allows(v["A1"], out var why), why);
        Assert.True(f.Gate.Allows(v["G1p"], out why), why);
        // the https form of an http target is not the advertised target
        Assert.False(f.Gate.Allows(v["A1"] with { Url = v["A1"].Url.Replace("http://", "https://") }, out _));
        // the front itself is https only
        Assert.False(f.Gate.Allows(v["A0"] with { Url = v["A0"].Url.Replace("https://", "http://") }, out _));
    }

    [Fact]
    public void A_new_router_answer_replaces_the_hosts()
    {
        var f = new GateFixture().Seeded();
        var v = SendGateTableTests.ValidRequests(f);
        f.Gate.AcceptRouter(RouterReply.Parse(RouterReplyBytes(1, Group(0, "1", "product", DefaultServers("frontend2.example", s3Address: "s3b.example")))));
        Assert.False(f.Gate.Allows(v["A1"], out _));
        Assert.False(f.Gate.Allows(v["G1p"], out _));
        Assert.Throws<ArgumentException>(() => f.Gate.AcceptRouter(RouterReply.Parse(RouterReplyBytes(2))));
    }

    [Theory]
    [InlineData("https://cnrfps-ga.jdgames.us:15030", true)]
    [InlineData("https://cnrfps-ga.jdgames.us:15030/", true)]
    [InlineData("https://front.example", true)]
    [InlineData("http://cnrfps-ga.jdgames.us:15030", false)]
    [InlineData("https://192.168.0.1:15030", false)]
    [InlineData("https://localhost:15030", false)]
    [InlineData("https://cnrfps-ga.jdgames.us:15030/router", false)]
    [InlineData("https://u@cnrfps-ga.jdgames.us:15030", false)]
    [InlineData("https://cnrfps-ga.jdgames.us:0", false)]
    [InlineData("cnrfps-ga.jdgames.us:15030", false)]
    public void Front_override_is_https_and_public_only(string url, bool ok)
    {
        Assert.Equal(ok, ServerTarget.TryParseFront(url, out _, out _));
    }
}
