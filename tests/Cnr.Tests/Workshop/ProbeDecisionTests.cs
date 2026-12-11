using System.Text;
using System.Text.Json;
using Cnr.Tests.Workshop.Fakes;
using Cnr.WorkshopArchive;
using Cnr.Official;
using Cnr.WorkshopArchive.Probe;
using static Cnr.Tests.Workshop.Fakes.SyntheticUgc;

namespace Cnr.Tests.Workshop;

/// <summary>
/// Design §17.4: every row of the §6.2 decision table from synthetic fake answers. Each checks the decision, the
/// exit code, the JSON, that exactly two requests (or one, when the router fails) reached the fake, and that no
/// output holds the test machine's host name, user name or home path. Fakes only: no request leaves the test.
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
        var opts = new ProbeOptions(_dir, lang, reprobe, dryRun);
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

    /// <summary>A synthetic proxy name as .NET puts it into a proxy failure message (it stands for the player's
    /// network, e.g. their employer's proxy).</summary>
    private const string ProxyName = "proxy.employer-corp.example";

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
        Assert.InRange(requests, 1, 2); // design §6.1: exactly two requests, or one when the router fails
        Assert.Equal(requests, j.GetProperty("requests").GetArrayLength());
        Assert.All(r.Fake.Requests, q => Assert.Equal("POST", q.Verb)); // the probe makes no GET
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
    public async Task Accepted_sends_exactly_two_requests_and_writes_the_decision()
    {
        var r = await Probe();
        AssertDecision(r, Decision.ACCEPTED, 0, 2);
        var j = r.Json!.Value;
        Assert.Equal(3, j.GetProperty("probe").GetProperty("filesOnPage1").GetInt32());
        Assert.Equal("1001", j.GetProperty("probe").GetProperty("firstWeaponShareId").GetString());
        Assert.Equal(36, j.GetProperty("probe").GetProperty("nextCursorId").GetInt32());
        Assert.Equal(DefaultMagic.Length, j.GetProperty("probe").GetProperty("nextMagicNumbersCount").GetInt32());
        Assert.Equal("https://frontend.example:8443", j.GetProperty("router").GetProperty("frontend").GetString());
        Assert.Equal("https://s3.example/ugc/", j.GetProperty("router").GetProperty("s3").GetString());
        Assert.False(j.TryGetProperty("download", out _));
        Assert.Empty(Directory.GetFiles(_dir, "preview_*"));
        // the JSON holds no creation names, creator names or raw replies
        string text = j.GetRawText();
        Assert.DoesNotContain("Synthetic", text);
        // fields of the list items are recorded (O2: does the list carry property / config / creator?)
        Assert.Contains(2, j.GetProperty("probe").GetProperty("shareFileDataFieldsSeen").EnumerateArray().Select(e => e.GetInt32()));
        Assert.Contains("Requests sent: 2.", r.Console);
    }

    [Fact]
    public async Task The_probe_page_carries_no_magicNumbers()
    {
        var r = await Probe();
        var inner = SendGateFuzzTests.DecodeApi(r.Fake.Requests[1].Body!).Inner;
        Assert.DoesNotContain(inner, b => b == 0x3A); // field 7 tag
        Assert.Equal(new byte[] { 0x08, 0x01, 0x10, 0x01, 0x30, 0x0C }, inner);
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
    public async Task Router_param_error_asks_for_the_decision_file()
    {
        var r = await Probe(f => f.Router = _ => Ok(RouterReplyBytes(2)));
        AssertDecision(r, Decision.ROUTER_FAILED, 11, 1);
        Assert.Contains("stock fresh-install body", r.Console);
        Assert.Equal(2, r.Json!.Value.GetProperty("router").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task Router_language_option_is_sent_only_when_chosen()
    {
        var r = await Probe(lang: 3);
        AssertDecision(r, Decision.ACCEPTED, 0, 2);
        Assert.Equal(new byte[] { 0x08, 0x03 }, r.Fake.Requests[0].Body![..2]);
        var plain = await Probe(reprobe: true);
        Assert.Equal(new byte[] { 0x08, 0x01 }, plain.Fake.Requests[0].Body![..2]); // stock default languageCode 1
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
    public async Task A_non_utf8_type_url_is_rejected_other_not_a_crash()
    {
        // APIResponse{1 errorCode 1, 2 Any{1 type_url = 0xFF}}: invalid UTF-8
        var r = await Probe(f => f.Api = _ => Ok([0x08, 0x01, 0x12, 0x03, 0x0a, 0x01, 0xff]));
        AssertDecision(r, Decision.REJECTED_OTHER, 14, 2);
        var r2 = await Probe(f => f.Api = _ => Ok([0x12, 0x03, 0x0a, 0x01, 0xff]), reprobe: true);
        AssertDecision(r2, Decision.REJECTED_OTHER, 14, 2);
        Assert.Contains("not an APIResponse", r2.Outcome.Detail);
    }

    [Fact]
    public async Task A_huge_length_prefix_is_rejected_not_a_crash()
    {
        // field 2 (LEN) with a length varint near long.MaxValue: must not wrap past the bounds check
        byte[] huge = [0x12, 0xFE, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x7F, 0x00];
        var r = await Probe(f => f.Api = _ => Ok(huge));
        AssertDecision(r, Decision.REJECTED_OTHER, 14, 2);
        // inside the GetShareFileRankResponse too
        var page = new byte[] { 0x12, 0xFE, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x7F };
        var r2 = await Probe(f => f.Api = _ => Ok(ApiResponse(1, Endpoints.ResponseTypeUrl(ApiMethod.GetShareFileRank), page)), reprobe: true);
        AssertDecision(r2, Decision.REJECTED_OTHER, 14, 2);
        // and in the router answer
        var r3 = await Probe(f => f.Router = _ => Ok(huge), reprobe: true);
        AssertDecision(r3, Decision.ROUTER_FAILED, 11, 1);
    }

    [Theory]
    [InlineData(FailureKind.Other, "request failed: The proxy tunnel request to proxy 'http://" + ProxyName + ":8080/' failed with status code '407'.")]
    [InlineData(FailureKind.Dns, "DNS lookup of " + ProxyName + " failed: HostNotFound")]
    [InlineData(FailureKind.Connect, "connection lost while reading the answer: proxy " + ProxyName + " closed the connection")]
    public async Task Transport_failure_text_stays_out_of_the_decision_file(FailureKind kind, string message)
    {
        var r = await Probe(f => f.Router = FakeOfficial.Throws(kind, message));
        AssertDecision(r, Decision.UNREACHABLE, 12, 1);
        string json = File.ReadAllText(Path.Combine(_dir, ProbeRunner.DecisionFile));
        Assert.DoesNotContain(ProxyName, json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("employer", json, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(kind + ": " + TransportText.FailureText(kind), r.Json!.Value.GetProperty("requests")[0].GetProperty("error").GetString());
        Assert.Contains(message, r.Console); // the player still sees the full reason on the screen

        var r2 = await Probe(f => f.Api = FakeOfficial.Throws(kind, message), reprobe: true);
        AssertDecision(r2, Decision.UNREACHABLE, 12, 2);
        Assert.DoesNotContain(ProxyName, File.ReadAllText(Path.Combine(_dir, ProbeRunner.DecisionFile)), StringComparison.OrdinalIgnoreCase);
        Assert.Contains(message, r2.Console);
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

    [Theory]
    [InlineData("{\"decision\": \"REJECTED_AUTH\", \"utc\": 5}")]
    [InlineData("{\"decision\": 7, \"utc\": \"2026-12-10T11:00:00Z\"}")]
    [InlineData("[\"REJECTED_AUTH\"]")]
    [InlineData("{ not json")]
    public async Task A_malformed_earlier_decision_file_neither_blocks_nor_crashes_the_probe(string earlier)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, ProbeRunner.DecisionFile), earlier);
        var r = await Probe();
        Assert.Equal(Decision.ACCEPTED, r.Outcome.Decision);
        Assert.DoesNotContain("REFUSED", r.Console);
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
        Assert.DoesNotContain("GET ", r.Console);
        Assert.DoesNotContain("[3]", r.Console);
        Assert.Contains("token: ABSENT", r.Console);
        Assert.Contains("send gate: allowed", r.Console);
    }

    [Fact]
    public void Cli_parses_options_and_rejects_bad_ones()
    {
        var sw = new StringWriter();
        Assert.True(Cli.TryParse(["probe", "--out", "x", "--router-language", "1", "--reprobe", "--dry-run"], sw, out var c, out _));
        var o = c!.Probe;
        Assert.Equal("x", o!.OutDir);
        Assert.Equal(1, o.RouterLanguage);
        Assert.True(o.Reprobe && o.DryRun);
        Assert.DoesNotContain("--front", Cli.Usage);
        // user decisions (1) and (2): the one guest is the phone's; the tool has no login command and no login option
        Assert.DoesNotContain("guest-check", Cli.Usage);
        Assert.DoesNotContain("--game-file", Cli.Usage);
        Assert.DoesNotContain("--business-id", Cli.Usage);
        foreach (var bad in new[] { new[] { "probe", "--router-language", "0" }, ["probe", "--router-language", "14"],
                     ["probe", "--front", "http://x.example"], ["probe", "--front", "https://10.0.0.1"], ["probe", "--token", "x"],
                     ["probe", "--front", "https://cnrfps-ga.jdgames.us:15030"], ["probe", "--front", "https://public.example:443"],
                     ["probe", "--game-file", "x"], ["probe", "--business-id", "0123456789abcdef0123456789abcdef"],
                     ["login"], ["login", "--dry-run"], ["guest-check"], ["guest-check", "--out", "y"], ["login", "--token", "x"],
                     ["guest-check", "--business-id", "ffffffffffffffffffffffffffffffff"], ["probe", "--device-id", "x"], ["probe", "--account", "x"],
                     ["run"], ["crawl"], ["probe", "--insecure"] })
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
        Assert.Equal(new[] { "format", "formatVersion", "tool", "utc", "note", "decision", "exitCode", "detail", "router", "requests", "probe" }, names);
        Assert.Equal("2026-12-10T12:00:00Z", r.Json.Value.GetProperty("utc").GetString());
        // request bodies are recorded by length and hash only
        var allowed = new HashSet<string> { "label", "verb", "url", "bodyLength", "bodySha256", "httpStatus", "responseLength", "apiErrorCode", "error" };
        foreach (var q in r.Json.Value.GetProperty("requests").EnumerateArray())
            foreach (var p in q.EnumerateObject()) Assert.Contains(p.Name, allowed);
        Assert.DoesNotContain(Encoding.UTF8.GetString(DefaultRouterReply()), File.ReadAllText(Path.Combine(_dir, ProbeRunner.DecisionFile)));
    }

    [Fact]
    public async Task An_output_folder_that_cannot_be_written_ends_with_its_exit_code_and_sends_nothing()
    {
        Directory.CreateDirectory(_dir);
        var blocked = Path.Combine(_dir, "a-file");
        File.WriteAllText(blocked, "not a folder");                                 // --out names an existing file
        var fake = new FakeOfficial();
        var sw = new StringWriter();
        var runner = new ProbeRunner(new ProbeOptions(blocked, null, false, false), fake, () => Today, sw, (_, _) => Task.CompletedTask);
        Assert.Equal(ExitCodes.LocalIo, await Program.Run(runner, blocked, sw, CancellationToken.None));
        Assert.Contains("error: cannot write to " + blocked, sw.ToString());
        Assert.Empty(fake.Requests);
        Assert.Equal(5, ExitCodes.LocalIo);
        Assert.Equal(30, ExitCodes.Cancelled);                                       // the documented Ctrl-C code
    }
}
