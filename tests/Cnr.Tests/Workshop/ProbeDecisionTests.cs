using System.Text;
using System.Text.Json;
using Cnr.Tests.Workshop.Fakes;
using Cnr.WorkshopArchive;
using Cnr.WorkshopArchive.Official;
using Cnr.WorkshopArchive.Probe;
using static Cnr.Tests.Workshop.Fakes.SyntheticUgc;

namespace Cnr.Tests.Workshop;

/// <summary>
/// Design §17.4: every row of the §6.2 decision table from synthetic fake answers. Each checks the decision, the
/// exit code, the JSON, the number of requests that reached the fake, and that no output holds the test machine's
/// host name, user name or home path. Fakes only: no request leaves the test.
/// </summary>
public sealed class ProbeDecisionTests : IDisposable
{
    private static readonly DateTimeOffset Today = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cnr-probe-test-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private sealed record Run(ProbeOutcome Outcome, FakeOfficial Fake, string Console, JsonElement? Json);

    private async Task<Run> Probe(Action<FakeOfficial>? setup = null, DateTimeOffset? now = null, bool reprobe = false,
        bool dryRun = false, int? lang = null)
    {
        var fake = new FakeOfficial();
        setup?.Invoke(fake);
        var sw = new StringWriter();
        var opts = new ProbeOptions(_dir, Front, lang, reprobe, dryRun);
        var outcome = await new ProbeRunner(opts, fake, () => now ?? Today, sw, (_, _) => Task.CompletedTask).RunAsync(CancellationToken.None);
        JsonElement? json = null;
        var path = Path.Combine(_dir, ProbeRunner.DecisionFile);
        if (outcome.JsonPath != null && File.Exists(path))
            json = JsonDocument.Parse(File.ReadAllBytes(path)).RootElement.Clone();
        string console = sw.ToString();
        AssertNoPersonalData(console);
        if (File.Exists(path)) AssertNoPersonalData(File.ReadAllText(path));
        return new Run(outcome, fake, console, json);
    }

    private static void AssertNoPersonalData(string text)
    {
        foreach (var s in new[] { Environment.MachineName, Environment.UserName, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) })
            if (!string.IsNullOrEmpty(s) && s.Length >= 3) Assert.DoesNotContain(s, text, StringComparison.OrdinalIgnoreCase);
    }

    private static RawHttpResponse Ok(byte[] b) => new(200, b);

    private void AssertDecision(Run r, Decision d, int exit, int requests)
    {
        Assert.Equal(d, r.Outcome.Decision);
        Assert.Equal(exit, r.Outcome.ExitCode);
        Assert.Equal(requests, r.Fake.Requests.Count);
        Assert.NotNull(r.Json);
        var j = r.Json!.Value;
        Assert.Equal(d.ToString(), j.GetProperty("decision").GetString());
        Assert.Equal(exit, j.GetProperty("exitCode").GetInt32());
        Assert.Equal("cnr-workshop-probe", j.GetProperty("format").GetString());
        Assert.Equal(Math.Min(requests, 3), j.GetProperty("requests").GetArrayLength());
        Assert.Contains($"RESULT: {d}", r.Console);
        // every request that reached the fake was a gate-allowed one, and the router check went first
        Assert.EndsWith(Endpoints.RouterPath, r.Fake.Requests[0].Url);
        if (requests >= 2)
        {
            Assert.Equal("https://frontend.example:8443/api/ugc/GetShareFileRank", r.Fake.Requests[1].Url);
            // the token is absent: APIRequest holds field 2 only
            Assert.Equal(0x12, r.Fake.Requests[1].Body![0]);
            Assert.Null(SendGateFuzzTests.DecodeApi(r.Fake.Requests[1].Body!).Token);
        }
    }

    [Fact]
    public async Task Accepted_downloads_one_preview_and_writes_the_decision()
    {
        var r = await Probe();
        AssertDecision(r, Decision.ACCEPTED, 0, 3);
        var j = r.Json!.Value;
        Assert.Equal(3, j.GetProperty("probe").GetProperty("filesOnPage1").GetInt32());
        Assert.Equal("1001", j.GetProperty("probe").GetProperty("firstWeaponShareId").GetString());
        Assert.Equal("https://frontend.example:8443", j.GetProperty("router").GetProperty("frontend").GetString());
        Assert.Equal("https://s3.example/ugc/", j.GetProperty("router").GetProperty("s3").GetString());
        var dl = j.GetProperty("download");
        Assert.Equal(200, dl.GetProperty("httpStatus").GetInt32());
        Assert.Equal("png", dl.GetProperty("kind").GetString());
        Assert.True(dl.GetProperty("previewMd5Match").GetBoolean());
        Assert.Equal("GET", r.Fake.Requests[2].Verb);
        Assert.Equal("https://s3.example/ugc/Share/Preview/UserFileWeapon/1001", r.Fake.Requests[2].Url);
        Assert.Null(r.Fake.Requests[2].Body);
        Assert.Equal(PreviewBytes(1001), File.ReadAllBytes(Path.Combine(_dir, "preview_1001.png")));
        // the JSON holds no creation names, creator names or raw replies
        string text = j.GetRawText();
        Assert.DoesNotContain("Synthetic", text);
        // fields of the list items are recorded (O2: does the list carry property / config / creator?)
        Assert.Contains(2, j.GetProperty("probe").GetProperty("shareFileDataFieldsSeen").EnumerateArray().Select(e => e.GetInt32()));
    }

    [Fact]
    public async Task Accepted_with_a_failed_preview_stays_accepted()
    {
        var r = await Probe(f => f.Blob = _ => new RawHttpResponse(404, []));
        AssertDecision(r, Decision.ACCEPTED, 0, 3);
        Assert.Equal(404, r.Json!.Value.GetProperty("download").GetProperty("httpStatus").GetInt32());
        Assert.False(File.Exists(Path.Combine(_dir, "preview_1001.png")));
        var r2 = await Probe(f => f.Blob = FakeOfficial.Throws(FailureKind.Timeout), reprobe: true);
        AssertDecision(r2, Decision.ACCEPTED, 0, 3);
        Assert.Contains("Timeout", r2.Json!.Value.GetProperty("download").GetProperty("error").GetString());
    }

    [Theory]
    [InlineData(FailureKind.Dns)]
    [InlineData(FailureKind.Connect)]
    [InlineData(FailureKind.Tls)]
    [InlineData(FailureKind.Timeout)]
    public async Task Unreachable_front(FailureKind kind)
    {
        var r = await Probe(f => f.Router = FakeOfficial.Throws(kind));
        AssertDecision(r, Decision.UNREACHABLE, 12, 1);
        Assert.Contains("15030", r.Console);
    }

    [Fact]
    public async Task Oversized_answers_are_not_unreachable()
    {
        var r = await Probe(f => f.Router = FakeOfficial.Throws(FailureKind.TooLarge));
        AssertDecision(r, Decision.ROUTER_FAILED, 11, 1);
        var r2 = await Probe(f => f.Api = FakeOfficial.Throws(FailureKind.TooLarge), reprobe: true);
        AssertDecision(r2, Decision.REJECTED_OTHER, 14, 2);
    }

    [Fact]
    public async Task Unreachable_frontend()
    {
        var r = await Probe(f => f.Api = FakeOfficial.Throws(FailureKind.Connect));
        AssertDecision(r, Decision.UNREACHABLE, 12, 2);
    }

    [Theory]
    [InlineData(500)]
    [InlineData(404)]
    [InlineData(302)]
    [InlineData(403)]
    public async Task Router_http_error(int status)
    {
        var r = await Probe(f => f.Router = _ => new RawHttpResponse(status, "<html/>"u8.ToArray(), Location: status == 302 ? "https://elsewhere.example/" : null));
        AssertDecision(r, Decision.ROUTER_FAILED, 11, 1);
        Assert.True(File.Exists(Path.Combine(_dir, "router_reply.bin")));
    }

    [Fact]
    public async Task Router_param_error_suggests_the_language_option()
    {
        var r = await Probe(f => f.Router = _ => Ok(RouterReplyBytes(2)));
        AssertDecision(r, Decision.ROUTER_FAILED, 11, 1);
        Assert.Contains("--router-language", r.Console);
        Assert.Equal(2, r.Json!.Value.GetProperty("router").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task Router_language_option_is_sent_only_when_chosen()
    {
        var r = await Probe(lang: 1);
        AssertDecision(r, Decision.ACCEPTED, 0, 3);
        Assert.Equal(new byte[] { 0x08, 0x01 }, r.Fake.Requests[0].Body![..2]);
        var plain = await Probe(reprobe: true);
        Assert.Equal(0x12, plain.Fake.Requests[0].Body![0]);
    }

    [Theory]
    [InlineData("S3")]
    [InlineData("FRONTEND")]
    public async Task Router_without_a_key(string key)
    {
        var reply = RouterReplyBytes(1, Group(0, "1", "product", DefaultServers().Where(s => s.Key != key).ToArray()));
        var r = await Probe(f => f.Router = _ => Ok(reply));
        AssertDecision(r, Decision.ROUTER_FAILED, 11, 1);
    }

    [Fact]
    public async Task Router_with_a_private_frontend()
    {
        var r = await Probe(f => f.Router = _ => Ok(RouterReplyBytes(1, Group(0, "1", "product", DefaultServers(frontendHost: "192.168.0.10")))));
        AssertDecision(r, Decision.ROUTER_FAILED, 11, 1);
        Assert.Contains("not a public address", r.Outcome.Detail);
    }

    [Fact]
    public async Task Maintenance()
    {
        var r = await Probe(f => f.Router = _ => Ok(RouterReplyBytes(1, Group(1, "1", "product", DefaultServers()))));
        AssertDecision(r, Decision.MAINTENANCE, 13, 1);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public async Task Rejected_auth_by_http(int status)
    {
        var r = await Probe(f => f.Api = _ => new RawHttpResponse(status, []));
        AssertDecision(r, Decision.REJECTED_AUTH, 10, 2);
        Assert.Contains("will not log in", r.Console);
    }

    [Fact]
    public async Task Rejected_auth_by_permission_denied()
    {
        var r = await Probe(f => f.Api = _ => Ok(ApiResponse(4, null, null)));
        AssertDecision(r, Decision.REJECTED_AUTH, 10, 2);
        Assert.Equal(4, r.Json!.Value.GetProperty("requests")[1].GetProperty("apiErrorCode").GetInt32());
    }

    [Fact]
    public async Task Rejected_auth_by_token_invalid()
    {
        var web = new Cnr.Services.Kbe.ProtoWriter(); web.OptVarint(1, 5);
        var r = await Probe(f => f.Api = _ => Ok(ApiResponse(1, Endpoints.UgcWebResponseTypeUrl, web.ToArray())));
        AssertDecision(r, Decision.REJECTED_AUTH, 10, 2);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(404)]
    [InlineData(405)]
    [InlineData(500)]
    [InlineData(503)]
    [InlineData(301)]
    public async Task Rejected_other_by_http(int status)
    {
        var r = await Probe(f => f.Api = _ => new RawHttpResponse(status, "x"u8.ToArray()));
        AssertDecision(r, Decision.REJECTED_OTHER, 14, 2);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(7)]
    [InlineData(2)]
    [InlineData(0)]
    public async Task Rejected_other_by_error_code(int code)
    {
        var r = await Probe(f => f.Api = _ => Ok(ApiResponse(code, null, null)));
        AssertDecision(r, Decision.REJECTED_OTHER, 14, 2);
    }

    [Fact]
    public async Task Rejected_other_by_wrong_type_url_or_garbage()
    {
        var r = await Probe(f => f.Api = _ => Ok(ApiResponse(1, "type.googleapis.com/riovox.protocol.ugc.client.GetShareFileResponse", CursorPage(0))));
        AssertDecision(r, Decision.REJECTED_OTHER, 14, 2);
        var r2 = await Probe(f => f.Api = _ => Ok("<html>error</html>"u8.ToArray()), reprobe: true);
        AssertDecision(r2, Decision.REJECTED_OTHER, 14, 2);
        var r3 = await Probe(f => f.Api = _ => Ok([]), reprobe: true);
        AssertDecision(r3, Decision.REJECTED_OTHER, 14, 2);
    }

    [Fact]
    public async Task Accepted_empty()
    {
        var r = await Probe(f => f.Api = _ => Ok(RankAnswer(0)));
        AssertDecision(r, Decision.ACCEPTED_EMPTY, 15, 2);
        Assert.Equal(0, r.Json!.Value.GetProperty("probe").GetProperty("filesOnPage1").GetInt32());
        var r2 = await Probe(f => f.Api = _ => Ok(RankAnswer(0, ShareFileData(0), ShareFileData(5, type: 2))), reprobe: true);
        AssertDecision(r2, Decision.ACCEPTED_EMPTY, 15, 2);
    }

    [Fact]
    public async Task A_recent_stop_decision_blocks_a_second_probe_for_24_hours()
    {
        var first = await Probe(f => f.Api = _ => new RawHttpResponse(401, []));
        Assert.Equal(Decision.REJECTED_AUTH, first.Outcome.Decision);
        var second = await Probe(now: Today.AddHours(23));
        Assert.Equal(ExitCodes.RefusedLocally, second.Outcome.ExitCode);
        Assert.Empty(second.Fake.Requests);
        var forced = await Probe(now: Today.AddHours(23), reprobe: true);
        Assert.Equal(Decision.ACCEPTED, forced.Outcome.Decision);
        var later = await Probe(f => f.Api = _ => new RawHttpResponse(401, []), now: Today.AddHours(25));
        Assert.Equal(Decision.REJECTED_AUTH, later.Outcome.Decision);
    }

    [Fact]
    public async Task Date_guard_refuses_from_1_February_2027_and_warns_after_the_shutdown()
    {
        var refused = await Probe(now: new DateTimeOffset(2027, 2, 1, 0, 0, 0, TimeSpan.Zero));
        Assert.Equal(ExitCodes.RefusedLocally, refused.Outcome.ExitCode);
        Assert.Empty(refused.Fake.Requests);
        Assert.False(File.Exists(Path.Combine(_dir, ProbeRunner.DecisionFile)));
        var warned = await Probe(now: new DateTimeOffset(2027, 1, 20, 0, 0, 0, TimeSpan.Zero));
        Assert.Contains("WARNING", warned.Console);
        Assert.Equal(Decision.ACCEPTED, warned.Outcome.Decision);
    }

    [Fact]
    public async Task Dry_run_prints_every_request_and_sends_nothing()
    {
        var r = await Probe(dryRun: true);
        Assert.Empty(r.Fake.Requests);
        Assert.Equal(0, r.Outcome.ExitCode);
        Assert.False(Directory.Exists(_dir));
        Assert.Contains("POST https://cnrfps-ga.jdgames.us:15030/router/ServerCheck", r.Console);
        Assert.Contains("12 0a 47 4f 4f 47 4c 45 50 4c 41 59 1a 07 76 31 38 2e 36 2e 30", r.Console);
        Assert.Contains("POST {FRONTEND}/api/ugc/GetShareFileRank", r.Console);
        Assert.Contains("GET {S3}Share/Preview/UserFileWeapon/", r.Console);
        Assert.Contains("token: ABSENT", r.Console);
        Assert.Contains("send gate: allowed", r.Console);
    }

    [Fact]
    public void Cli_parses_options_and_rejects_bad_ones()
    {
        var sw = new StringWriter();
        Assert.True(Cli.TryParse(["probe", "--out", "x", "--router-language", "1", "--reprobe", "--dry-run"], sw, out var o, out _));
        Assert.Equal("x", o!.OutDir);
        Assert.Equal(1, o.RouterLanguage);
        Assert.True(o.Reprobe && o.DryRun);
        Assert.Equal("cnrfps-ga.jdgames.us", o.Front.Host);
        Assert.Equal(15030, o.Front.Port);
        foreach (var bad in new[] { new[] { "probe", "--router-language", "0" }, ["probe", "--router-language", "14"],
                     ["probe", "--front", "http://x.example"], ["probe", "--front", "https://10.0.0.1"], ["probe", "--token", "x"],
                     ["login"], ["run"], ["probe", "--insecure"] })
        {
            Assert.False(Cli.TryParse(bad, sw, out _, out int code), string.Join(' ', bad));
            Assert.Equal(ExitCodes.Usage, code);
        }
    }

    [Fact]
    public void Exit_codes_match_the_design()
    {
        Assert.Equal(0, ExitCodes.For(Decision.ACCEPTED));
        Assert.Equal(10, ExitCodes.For(Decision.REJECTED_AUTH));
        Assert.Equal(11, ExitCodes.For(Decision.ROUTER_FAILED));
        Assert.Equal(12, ExitCodes.For(Decision.UNREACHABLE));
        Assert.Equal(13, ExitCodes.For(Decision.MAINTENANCE));
        Assert.Equal(14, ExitCodes.For(Decision.REJECTED_OTHER));
        Assert.Equal(15, ExitCodes.For(Decision.ACCEPTED_EMPTY));
        foreach (var d in Enum.GetValues<Decision>()) Assert.False(string.IsNullOrEmpty(ExitCodes.Explain(d)));
    }

    [Fact]
    public async Task Decision_json_has_only_the_documented_top_level_fields()
    {
        var r = await Probe();
        var names = r.Json!.Value.EnumerateObject().Select(p => p.Name).ToArray();
        Assert.Equal(new[] { "format", "formatVersion", "tool", "utc", "note", "decision", "exitCode", "detail", "router", "requests", "probe", "download" }, names);
        Assert.Equal("2026-12-10T12:00:00Z", r.Json.Value.GetProperty("utc").GetString());
        // request bodies are recorded by length and hash only
        var allowed = new HashSet<string> { "label", "verb", "url", "bodyLength", "bodySha256", "httpStatus", "responseLength", "apiErrorCode", "error" };
        foreach (var q in r.Json.Value.GetProperty("requests").EnumerateArray())
            foreach (var p in q.EnumerateObject()) Assert.Contains(p.Name, allowed);
        Assert.DoesNotContain(Encoding.UTF8.GetString(DefaultRouterReply()), File.ReadAllText(Path.Combine(_dir, ProbeRunner.DecisionFile)));
    }
}
