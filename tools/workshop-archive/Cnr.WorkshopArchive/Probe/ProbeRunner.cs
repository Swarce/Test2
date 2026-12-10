using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cnr.WorkshopArchive.Official;

namespace Cnr.WorkshopArchive.Probe;

/// <summary>Options of the <c>probe</c> command. There is no front option: the front is the literal
/// <see cref="Endpoints.FrontDefault"/> (design §4 row A0).</summary>
public sealed record ProbeOptions(string OutDir, int? RouterLanguage, bool Reprobe, bool DryRun);

/// <summary>One request as recorded in probe-decision.json (no user data: official URLs, sizes, hashes of our own
/// constant bodies, statuses, and for a transport failure only its kind with a fixed text; the full message, which
/// can name the player's proxy, goes to the console only).</summary>
public sealed class RequestRecord
{
    public string Label = "", Verb = "", Url = "";
    public int BodyLength;
    public string? BodySha256;
    public int? HttpStatus, ResponseLength, ApiErrorCode;
    public string? Error;
}

/// <summary>The outcome of a probe run (also what the tests inspect).</summary>
public sealed class ProbeOutcome
{
    public Decision? Decision;
    public int ExitCode;
    public string Detail = "";
    public List<RequestRecord> Requests = new();
    public RouterResult? Router;
    public int? RouterHttpStatus;
    public string? AnyTypeUrl;
    public int? FilesOnPage1, NextCursorId, NextMagicNumbersCount;
    public IReadOnlyList<int>? ShareFileDataFields;
    public ulong? FirstItemId;
    public string? JsonPath;
}

/// <summary>
/// Step 1 of the archive (design §6, decision D1): exactly two requests, ONE router check and ONE Weapon/Hot
/// GetShareFileRank page with an empty (absent) APIRequest token, then a decision with an exit code and
/// probe-decision.json. Nothing else is sent (no S3 GET: the design allows two requests). On any rejection it stops:
/// there is no login code in the tool.
/// </summary>
public sealed class ProbeRunner(ProbeOptions options, IHttpSender sender, Func<DateTimeOffset> clock, TextWriter output,
    Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    public const string DecisionFile = "probe-decision.json";
    private static readonly Decision[] StopDecisions = [Decision.REJECTED_AUTH, Decision.REJECTED_OTHER, Decision.ACCEPTED_EMPTY];

    public async Task<ProbeOutcome> RunAsync(CancellationToken ct)
    {
        var o = new ProbeOutcome();
        var now = clock();
        output.WriteLine($"{ToolInfo.Name} {ToolInfo.Version} probe: read-only; no login, no account, no token, no device id.");
        if (now >= Endpoints.RefuseFrom)
        {
            output.WriteLine("REFUSED: it is past 1 February 2027. The official servers closed on 16 January 2027 and their");
            output.WriteLine("certificate has expired; the domain could now belong to someone else. Nothing was sent.");
            o.ExitCode = ExitCodes.RefusedLocally;
            return o;
        }
        if (now >= Endpoints.WarnFrom)
            output.WriteLine("WARNING: the official servers were announced to close on 16 January 2027; this will most likely fail.");

        if (options.DryRun) { DryRun(); o.ExitCode = 0; return o; }

        if (!options.Reprobe && RecentStop(now, out var prev))
        {
            output.WriteLine($"REFUSED: a probe less than 24 hours ago ended with {prev}. To avoid hammering the official");
            output.WriteLine("server the tool does not probe again within 24 hours. Use --reprobe to override. Nothing was sent.");
            o.ExitCode = ExitCodes.RefusedLocally;
            return o;
        }

        Directory.CreateDirectory(options.OutDir);
        var gate = new SendGate(GatePolicy.Probe(options.RouterLanguage), ServerTarget.Front);
        var transport = new GatedTransport(gate, sender, new RateLimiter(clock, delay));
        try
        {
            await RunSteps(o, gate, transport, ct).ConfigureAwait(false);
        }
        catch (GateRefused g)
        {
            output.WriteLine($"INTERNAL ERROR: the send gate refused one of the tool's own requests ({g.Reason}). It was NOT sent.");
            o.Decision = null;
            o.Detail = "internal: " + g.Reason;
            o.ExitCode = ExitCodes.InternalGateRefusal;
        }
        if (o.Decision is Decision d) o.ExitCode = ExitCodes.For(d);
        o.JsonPath = Path.Combine(options.OutDir, DecisionFile);
        File.WriteAllBytes(o.JsonPath, ToJson(o, now));
        Report(o);
        return o;
    }

    private async Task RunSteps(ProbeOutcome o, SendGate gate, GatedTransport transport, CancellationToken ct)
    {
        // ---- request 1: router check (constants only)
        var req1 = OfficialRequests.ServerCheck(ServerTarget.Front, options.RouterLanguage);
        var rec1 = Record(req1);
        o.Requests.Add(rec1);
        output.WriteLine($"[1/2] POST {req1.Url} ({req1.Body!.Length} bytes: platform {Endpoints.RouterPlatform}, version {Endpoints.RouterGameVersion}) ...");
        OfficialResponse r1;
        try { r1 = await transport.SendAsync(req1, ct).ConfigureAwait(false); }
        catch (TransportFailure tf)
        {
            rec1.Error = PublicError(tf);
            output.WriteLine($"      no answer: {tf.Message}");
            if (tf.Kind == FailureKind.TooLarge) Stop(o, Decision.ROUTER_FAILED, $"the router answer was refused ({FailureText(tf.Kind)})");
            else Stop(o, Decision.UNREACHABLE, $"the front {Endpoints.FrontDefault} did not answer ({FailureText(tf.Kind)})");
            return;
        }
        Fill(rec1, r1.Http);
        o.RouterHttpStatus = r1.Http.Status;
        if (r1.Http.Body.Length > 0) File.WriteAllBytes(Path.Combine(options.OutDir, "router_reply.bin"), r1.Http.Body);
        output.WriteLine($"      HTTP {r1.Http.Status}, {r1.Http.Body.Length} bytes");
        if (r1.Http.Status != 200)
        {
            string loc = r1.Http.Status is >= 300 and < 400 ? $" (redirect to {r1.Http.Location}, not followed)" : "";
            Stop(o, Decision.ROUTER_FAILED, $"the router answered HTTP {r1.Http.Status}{loc}");
            return;
        }
        var router = RouterReply.Parse(r1.Http.Body);
        o.Router = router;
        foreach (var g in router.Groups)
            output.WriteLine($"      group \"{g.Name}\" (id {g.Id}, {(g.State == 0 ? "Normal" : "Maintain")})");
        if (router.Maintenance) { Stop(o, Decision.MAINTENANCE, "no server group is in the Normal state"); return; }
        if (router.Targets == null)
        {
            string hint = router.Code == RouterReply.StateCodeParamError
                ? " The router rejected the stock fresh-install body; please send probe-decision.json back so the request can be checked."
                : "";
            Stop(o, Decision.ROUTER_FAILED, (router.Failure ?? "unusable router answer") + "." + hint);
            return;
        }
        gate.AcceptRouter(router);
        output.WriteLine($"      router code 1 Success; chosen group \"{router.Chosen!.Name}\"; FRONTEND {router.Targets.Frontend}; S3 {router.Targets.S3.BaseWithSlash}");

        // ---- request 2: the one empty-token list page
        var req2 = OfficialRequests.GetShareFileRank(router.Targets.Frontend, UserFileType.Weapon, RankType.Hot,
            SubRankType.All, subType: 0, cursorId: 0, count: Endpoints.ProbeCount);
        var rec2 = Record(req2);
        o.Requests.Add(rec2);
        output.WriteLine($"[2/2] POST {req2.Url} ({req2.Body!.Length} bytes; token: none; Weapon / Hot, first page of {Endpoints.ProbeCount}) ...");
        OfficialResponse r2;
        try { r2 = await transport.SendAsync(req2, ct).ConfigureAwait(false); }
        catch (TransportFailure tf)
        {
            rec2.Error = PublicError(tf);
            output.WriteLine($"      no answer: {tf.Message}");
            if (tf.Kind == FailureKind.TooLarge) Stop(o, Decision.REJECTED_OTHER, $"the workshop answer was refused ({FailureText(tf.Kind)})");
            else Stop(o, Decision.UNREACHABLE, $"the workshop service (FRONTEND) did not answer ({FailureText(tf.Kind)})");
            return;
        }
        Fill(rec2, r2.Http);
        if (r2.Http.Body.Length > 0) File.WriteAllBytes(Path.Combine(options.OutDir, "probe_reply.bin"), r2.Http.Body);
        var (decision, detail, page) = Classify(gate, r2, rec2, o);
        output.WriteLine($"      HTTP {r2.Http.Status}, {r2.Http.Body.Length} bytes" +
                         (rec2.ApiErrorCode is int c ? $", errorCode {c} {ApiAnswer.CodeName(c)}" : "") +
                         (page != null ? $", {page.Files.Count} items" : ""));
        if (decision == Decision.ACCEPTED)
            o.FirstItemId = page!.Files.First(f => f.Id != 0 && f.Type == (int)UserFileType.Weapon).Id;
        // design §6.1: exactly two requests; nothing more is sent, whatever the decision
        Stop(o, decision, detail);
    }

    private static (Decision, string, ShareListPage?) Classify(SendGate gate, OfficialResponse r, RequestRecord rec, ProbeOutcome o)
    {
        int st = r.Http.Status;
        if (st is 401 or 403) return (Decision.REJECTED_AUTH, $"HTTP {st}", null);
        if (st != 200)
        {
            string loc = st is >= 300 and < 400 ? $" (redirect to {r.Http.Location}, not followed)" : "";
            return (Decision.REJECTED_OTHER, $"HTTP {st}{loc}", null);
        }
        ApiAnswer a;
        try { a = ResponseParsers.ParseApiResponse(r.Http.Body); }
        catch (Exception e) when (IsGarbled(e)) { return (Decision.REJECTED_OTHER, "the answer is not an APIResponse: " + e.Message, null); }
        rec.ApiErrorCode = a.ErrorCode;
        o.AnyTypeUrl = a.TypeUrl.Length > 0 ? a.TypeUrl : null;
        if (ResponseParsers.UgcWebResponseCode(a) == Endpoints.UgcWebResponseTokenInvalid)
            return (Decision.REJECTED_AUTH, "the ugc answer says TOKEN_INVALID (5)", null);
        if (a.ErrorCode == ApiAnswer.PermissionDenied) return (Decision.REJECTED_AUTH, "APIResponse errorCode 4 PermissionDenied", null);
        if (a.ErrorCode != ApiAnswer.Success)
            return (Decision.REJECTED_OTHER, $"APIResponse errorCode {a.ErrorCode} {ApiAnswer.CodeName(a.ErrorCode)}", null);
        if (a.TypeUrl != Endpoints.ResponseTypeUrl(ApiMethod.GetShareFileRank))
            return (Decision.REJECTED_OTHER, $"unexpected Any type_url \"{a.TypeUrl}\"", null);
        ShareListPage page;
        try { page = ResponseParsers.ShareList(gate.Evidence, r, a); }
        catch (Exception e) when (IsGarbled(e)) { return (Decision.REJECTED_OTHER, "GetShareFileRankResponse did not decode: " + e.Message, null); }
        o.FilesOnPage1 = page.Files.Count;
        o.NextCursorId = page.NextCursorId;
        o.NextMagicNumbersCount = page.NextMagicNumbers.Count;
        o.ShareFileDataFields = page.Files.SelectMany(f => f.FieldNumbers).Distinct().Order().ToList();
        if (page.Files.Count == 0) return (Decision.ACCEPTED_EMPTY, "errorCode 1 Success, but the page is empty", page);
        if (!page.Files.Any(f => f.Id != 0 && f.Type == (int)UserFileType.Weapon))
            return (Decision.ACCEPTED_EMPTY, $"errorCode 1 Success, {page.Files.Count} items, but none is a weapon with an id", page);
        return (Decision.ACCEPTED, $"errorCode 1 Success, {page.Files.Count} items without a token", page);
    }

    /// <summary>What a garbled official answer can throw while it is decoded (design §6.2: any unexpected answer is
    /// REJECTED_OTHER with the decision file written, never a crash).</summary>
    private static bool IsGarbled(Exception e) =>
        e is FormatException or OverflowException or ArgumentException or OutOfMemoryException;

    /// <summary>The kind of a transport failure with a fixed text, for probe-decision.json. The exception message is
    /// NOT written there: it can name the player's proxy (a DNS or CONNECT failure of the proxy hop), which can
    /// identify their employer or network. The console shows the full message.</summary>
    internal static string PublicError(TransportFailure tf) => tf.Kind + ": " + FailureText(tf.Kind);

    internal static string FailureText(FailureKind k) => k switch
    {
        FailureKind.Dns => "a server name could not be resolved",
        FailureKind.Connect => "no connection could be made, or it was lost",
        FailureKind.Tls => "the secure (TLS) connection failed",
        FailureKind.Timeout => "no complete answer in time",
        FailureKind.TooLarge => "the answer was over the size cap",
        FailureKind.Refused => "refused locally: a server name resolved to a non-public address",
        _ => "the request failed",
    };

    private static void Stop(ProbeOutcome o, Decision d, string detail) { o.Decision = d; o.Detail = detail; }

    private static RequestRecord Record(OutboundRequest r) => new()
    {
        Label = r.Label, Verb = r.Verb, Url = r.Url, BodyLength = r.Body?.Length ?? 0,
        BodySha256 = r.Body == null ? null : Convert.ToHexStringLower(SHA256.HashData(r.Body)),
    };

    private static void Fill(RequestRecord rec, RawHttpResponse h) { rec.HttpStatus = h.Status; rec.ResponseLength = h.Body.Length; }

    private bool RecentStop(DateTimeOffset now, out string previous)
    {
        previous = "";
        var path = Path.Combine(options.OutDir, DecisionFile);
        if (!File.Exists(path)) return false;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            var root = doc.RootElement;
            if (!root.TryGetProperty("decision", out var d) || d.ValueKind != JsonValueKind.String) return false;
            if (!Enum.TryParse<Decision>(d.GetString(), out var dec) || !StopDecisions.Contains(dec)) return false;
            if (!root.TryGetProperty("utc", out var u) || !DateTimeOffset.TryParse(u.GetString(), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var when)) return false;
            previous = dec.ToString();
            return now - when < TimeSpan.FromHours(24) && now >= when;
        }
        catch (JsonException) { return false; }
    }

    // ------------------------------------------------------------------ output

    private void Report(ProbeOutcome o)
    {
        output.WriteLine();
        if (o.Decision is Decision d)
        {
            output.WriteLine($"RESULT: {d} (exit code {o.ExitCode})");
            output.WriteLine($"  {o.Detail}");
            output.WriteLine($"  {ExitCodes.Explain(d)}");
        }
        else output.WriteLine($"RESULT: tool error (exit code {o.ExitCode}): {o.Detail}");
        output.WriteLine($"Requests sent: {o.Requests.Count(r => r.HttpStatus != null || r.Error != null)}. Nothing else was sent.");
        output.WriteLine($"Send back to the project: {DecisionFile} from the output folder. It holds no personal data");
        output.WriteLine("(no IP address, no PC or user name, no account, no token). Keep the other files to yourself.");
    }

    internal static byte[] ToJson(ProbeOutcome o, DateTimeOffset now)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteString("format", "cnr-workshop-probe");
            w.WriteNumber("formatVersion", 1);
            w.WriteString("tool", $"{ToolInfo.Name} {ToolInfo.Version}");
            w.WriteString("utc", now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
            w.WriteString("note", "No personal data: no IP address, no PC or user name, no account, no token, no device id.");
            w.WriteString("decision", o.Decision?.ToString() ?? "TOOL_ERROR");
            w.WriteNumber("exitCode", o.ExitCode);
            w.WriteString("detail", o.Detail);
            w.WriteStartObject("router");
            if (o.RouterHttpStatus is int rs) w.WriteNumber("httpStatus", rs); else w.WriteNull("httpStatus");
            if (o.Router != null)
            {
                w.WriteNumber("code", o.Router.Code);
                w.WriteString("codeName", RouterReply.CodeName(o.Router.Code));
                w.WriteStartArray("groups");
                foreach (var g in o.Router.Groups)
                {
                    w.WriteStartObject();
                    w.WriteString("id", g.Id); w.WriteString("name", g.Name); w.WriteNumber("state", g.State);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                if (o.Router.Chosen != null) w.WriteString("chosenGroupId", o.Router.Chosen.Id);
                if (o.Router.Targets != null)
                {
                    w.WriteString("frontend", o.Router.Targets.Frontend.ToString());
                    w.WriteString("s3", o.Router.Targets.S3.BaseWithSlash);
                }
                if (o.Router.Failure != null) w.WriteString("failure", o.Router.Failure);
            }
            w.WriteEndObject();
            w.WriteStartArray("requests");
            foreach (var r in o.Requests)
            {
                w.WriteStartObject();
                w.WriteString("label", r.Label);
                w.WriteString("verb", r.Verb);
                w.WriteString("url", r.Url);
                w.WriteNumber("bodyLength", r.BodyLength);
                if (r.BodySha256 != null) w.WriteString("bodySha256", r.BodySha256);
                if (r.HttpStatus is int s) w.WriteNumber("httpStatus", s); else w.WriteNull("httpStatus");
                if (r.ResponseLength is int l) w.WriteNumber("responseLength", l);
                if (r.ApiErrorCode is int e) w.WriteNumber("apiErrorCode", e);
                if (r.Error != null) w.WriteString("error", r.Error);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteStartObject("probe");
            if (o.AnyTypeUrl != null) w.WriteString("anyTypeUrl", o.AnyTypeUrl);
            if (o.FilesOnPage1 is int n) w.WriteNumber("filesOnPage1", n); else w.WriteNull("filesOnPage1");
            if (o.NextCursorId is int nc) w.WriteNumber("nextCursorId", nc);
            if (o.NextMagicNumbersCount is int nm) w.WriteNumber("nextMagicNumbersCount", nm);
            if (o.ShareFileDataFields != null)
            {
                w.WriteStartArray("shareFileDataFieldsSeen");
                foreach (var f in o.ShareFileDataFields) w.WriteNumberValue(f);
                w.WriteEndArray();
            }
            if (o.FirstItemId is ulong id) w.WriteString("firstWeaponShareId", id.ToString(CultureInfo.InvariantCulture));
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return ms.ToArray();
    }

    /// <summary>Print every request a probe run could send, in order, with headers and body bytes; send nothing.</summary>
    private void DryRun()
    {
        output.WriteLine("DRY RUN: nothing is sent and no file is written. A probe run sends at most these two requests, in this order:");
        output.WriteLine();
        var req1 = OfficialRequests.ServerCheck(ServerTarget.Front, options.RouterLanguage);
        var gate = new SendGate(GatePolicy.Probe(options.RouterLanguage), ServerTarget.Front);
        string verdict = gate.Allows(req1, out var why) ? "allowed" : "REFUSED: " + why;
        PrintRequest("[1]", req1, req1.Url,
            $"GetServerAddrRequest{{languageCode {options.RouterLanguage ?? Endpoints.RouterLanguageCode}, platform \"{Endpoints.RouterPlatform}\", gameVersion \"{Endpoints.RouterGameVersion}\", lastAgreementVersion \"{Endpoints.RouterAgreementVersion}\"}} (the stock fresh-install body; no wrapper, no token)",
            "send gate: " + verdict);

        var placeholder = new ServerTarget("https", "frontend.placeholder", 443, "");
        var req2 = OfficialRequests.GetShareFileRank(placeholder, UserFileType.Weapon, RankType.Hot, SubRankType.All, 0, 0, Endpoints.ProbeCount);
        PrintRequest("[2]", req2, "{FRONTEND}" + req2.Url[placeholder.Origin.Length..],
            $"APIRequest{{token: ABSENT, content: Any{{type_url \"{Endpoints.TypeUrl(ApiMethod.GetShareFileRank)}\", GetShareFileRankRequest{{userfile 1 Weapon, rank 1 Hot, count {Endpoints.ProbeCount}}}}}}}",
            "FRONTEND (scheme, host, port) comes only from the router's answer to [1]; the send gate checks this request again then.");

        output.WriteLine("Never sent: any login, account, game-session, token, device id, write, upload, rating, view, follow, report,");
        output.WriteLine("search or file download (the probe makes no S3 request).");
    }

    private void PrintRequest(string n, OutboundRequest r, string url, string decoded, string note)
    {
        output.WriteLine($"{n} {r.Verb} {url}");
        foreach (var (k, v) in r.Headers) output.WriteLine($"    {k}: {v}");
        if (r.Body != null)
        {
            output.WriteLine($"    body ({r.Body.Length} bytes): {Hex(r.Body)}");
        }
        output.WriteLine($"    decoded: {decoded}");
        output.WriteLine($"    {note}");
        output.WriteLine();
    }

    private static string Hex(byte[] b)
    {
        var sb = new StringBuilder(b.Length * 3);
        foreach (var x in b) sb.Append(x.ToString("x2", CultureInfo.InvariantCulture)).Append(' ');
        return sb.ToString().TrimEnd();
    }
}
