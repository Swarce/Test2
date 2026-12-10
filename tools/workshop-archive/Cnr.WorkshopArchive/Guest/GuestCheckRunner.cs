using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Cnr.Official.Kbe;
using Cnr.Official;
using Cnr.Official.Guest;
using Cnr.Official.Platform;
using Cnr.WorkshopArchive.Net;
using Cnr.WorkshopArchive.Probe;

namespace Cnr.WorkshopArchive.Guest;

/// <summary>Which guest command runs: <c>login</c> (router check + the login if needed) or <c>guest-check</c>
/// (router check + the login if needed + ONE Weapon / Hot page with the token).</summary>
public enum GuestCommand { Login, Check }

/// <summary>Options of <c>login</c> / <c>guest-check</c>. <paramref name="BusinessId"/> / <paramref name="GameFile"/>
/// are needed only once, to create the guest (the stock Greetings channel; design §21 O1b).</summary>
public sealed record GuestOptions(GuestCommand Command, string OutDir, int? RouterLanguage, bool DryRun,
    string? BusinessId = null, string? GameFile = null);

/// <summary>
/// The D4 commands (design §6A.9, user decision of 2026-12-10): A0 -> (one guest login only when no valid /api token is
/// stored, §6A.6) -> for <c>guest-check</c> ONE A1 page (Weapon / Hot, count 12) with the token. Writes
/// guest-decision.json (no user data, no guest identifier) and exits. A stored token rejected on the first read is
/// deleted and replaced by one login (within the budget) and that read is resent once; this run's own new token being
/// rejected ends the run with TOKEN_REJECTED and no second login. The probe (D1) is unchanged and never logs in.
/// </summary>
public sealed class GuestCheckRunner(GuestOptions options, IHttpSender sender, IKbeConnector connector,
    Func<DateTimeOffset> clock, TextWriter output, Func<TimeSpan, CancellationToken, Task>? delay = null,
    IRandomSource? random = null)
{
    /// <summary>The environment variable the other repo tools use for the player's own game file.</summary>
    public const string GameFileVariable = "CNR_XAPK";

    /// <summary>The folder's guest folder (guest.json, session.json).</summary>
    private string GuestDir => Path.Combine(options.OutDir, GuestConstants.GuestFolder);

    private string CommandName => options.Command == GuestCommand.Login ? "login" : "guest-check";

    public async Task<GuestRunOutcome> RunAsync(CancellationToken ct)
    {
        var o = new GuestRunOutcome { Command = CommandName };
        var now = clock();
        output.WriteLine($"{ToolInfo.Name} {ToolInfo.Version} {CommandName}: read-only browsing with the folder's one throwaway guest (never your account).");
        if (now >= Endpoints.RefuseFrom)
        {
            output.WriteLine("REFUSED: it is past 1 February 2027. The official servers closed on 16 January 2027 and their");
            output.WriteLine("certificate has expired; the domain could now belong to someone else. Nothing was sent.");
            o.ExitCode = ExitCodes.RefusedLocally;
            return o;
        }
        if (now >= Endpoints.WarnFrom)
            output.WriteLine("WARNING: the official servers were announced to close on 16 January 2027; this will most likely fail.");
        if (options.DryRun) { DryRun(); return o; }

        Directory.CreateDirectory(options.OutDir);
        using var lck = WorkDirLock.TryAcquire(options.OutDir);
        if (lck == null)
        {
            output.WriteLine("REFUSED: another run of the tool is using this output folder. Nothing was sent.");
            o.ExitCode = ExitCodes.RefusedLocally;
            return o;
        }

        GuestIdentity? guest;
        try { guest = GuestIdentity.Load(GuestDir); }
        catch (GuestFileInvalid e)
        {
            output.WriteLine($"REFUSED: {e.Message}. The file is never replaced automatically (one guest per folder). Nothing was sent.");
            o.ExitCode = ExitCodes.RefusedLocally;
            return o;
        }
        var session = new SessionStore(GuestDir, clock);
        try
        {
            if (guest?.Unusable is { } un)
            {
                Stop(o, GuestOutcome.GUEST_UNUSABLE, $"the guest was marked unusable on {GuestIdentity.Iso(un.Utc)} ({un.StateCode})");
            }
            else
            {
                if (guest == null)
                {
                    session.Invalidate(); // a token without its guest is never presented
                    var biz = ResolveBusinessId(out var why);
                    if (biz == null) Stop(o, GuestOutcome.SETUP_NEEDED, why);
                    else { guest = GuestIdentity.Create(biz, now, random ?? new CsprngRandomSource()); o.GuestCreated = true; } // saved right before L1 only
                }
                if (guest != null && o.Outcome == null)
                {
                    if (!session.HasFreshStoredToken && guest.LoginsInLast24h(now) >= GuestConstants.LoginsPer24h)
                        Stop(o, GuestOutcome.LOGIN_BUDGET, "a login is needed, but this folder already logged in 3 times in the last 24 hours");
                    else await RunSteps(o, guest, session, ct).ConfigureAwait(false);
                }
            }
        }
        catch (GateRefused g)
        {
            output.WriteLine($"INTERNAL ERROR: a send gate refused one of the tool's own requests ({g.Reason}). It was NOT sent.");
            o.Outcome = null;
            o.Detail = "internal: " + g.Reason;
            o.ExitCode = ExitCodes.InternalGateRefusal;
        }
        if (o.Outcome is GuestOutcome d) o.ExitCode = GuestExitCodes.For(d);
        o.TokenPresent = session.Current != null;
        if (guest != null && File.Exists(GuestIdentity.PathIn(GuestDir)))
        {
            if (o.Outcome is GuestOutcome oc) guest.SetLastOutcome(oc.ToString());
            guest.Save(GuestDir);
        }
        o.JsonPath = Path.Combine(options.OutDir, GuestRunOutcome.DecisionFile);
        File.WriteAllBytes(o.JsonPath, o.ToJson(now));
        Report(o);
        return o;
    }

    private string? ResolveBusinessId(out string why)
    {
        why = "";
        if (options.BusinessId != null)
        {
            if (BusinessIdSource.IsStock(options.BusinessId)) return options.BusinessId;
            why = "--business-id is not the game's stock value (it must match exactly)";
            return null;
        }
        string? file = options.GameFile ?? Environment.GetEnvironmentVariable(GameFileVariable);
        if (string.IsNullOrEmpty(file))
        {
            why = "no guest exists yet: give your own game file with --game-file <.xapk|.apk> (or set CNR_XAPK), or --business-id, once";
            return null;
        }
        if (!File.Exists(file)) { why = "the game file given with --game-file / CNR_XAPK does not exist"; return null; }
        output.WriteLine("Reading the game's public Greetings constant from your game file (nothing else is read or kept) ...");
        try
        {
            var v = BusinessIdSource.FromGameFile(file);
            if (v != null) return v;
            why = "the stock Greetings constant was not found in that game file (is it version 18.6.0?)";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            why = "the game file could not be read: " + e.Message;
        }
        return null;
    }

    private async Task RunSteps(GuestRunOutcome o, GuestIdentity guest, SessionStore session, CancellationToken ct)
    {
        o.Shape = guest.KbeLoginCompleted ? "signin" : "first-launch";
        var gate = new SendGate(options.Command == GuestCommand.Login ? GatePolicy.SessionLogin(options.RouterLanguage)
            : GatePolicy.SessionCheck(options.RouterLanguage), ServerTarget.Front);
        var budget = new RunBudget(guest, session, clock, () => guest.Save(GuestDir));
        gate.UseSession(() => session.Current, new GuestLoginRule(guest, budget));
        var transport = new GatedTransport(gate, sender, new RateLimiter(clock, delay));

        // ---- A0: router check (unchanged from the probe)
        var req0 = OfficialRequests.ServerCheck(ServerTarget.Front, options.RouterLanguage);
        var rec0 = new RequestRecord { Label = req0.Label, Verb = req0.Verb, Url = req0.Url, BodyLength = req0.Body!.Length,
            BodySha256 = Convert.ToHexStringLower(SHA256.HashData(req0.Body)) };
        o.Requests.Add(rec0);
        output.WriteLine($"[A0] POST {req0.Url} ({req0.Body.Length} bytes: the stock fresh-install router check) ...");
        OfficialResponse r0;
        try { r0 = await transport.SendAsync(req0, ct).ConfigureAwait(false); }
        catch (TransportFailure tf)
        {
            rec0.Error = ProbeRunner.PublicError(tf);
            output.WriteLine($"      no answer: {tf.Message}");
            Stop(o, tf.Kind == FailureKind.TooLarge ? GuestOutcome.ROUTER_FAILED : GuestOutcome.UNREACHABLE,
                $"the front {Endpoints.FrontDefault} did not answer ({ProbeRunner.FailureText(tf.Kind)})");
            return;
        }
        rec0.HttpStatus = r0.Http.Status; rec0.ResponseLength = r0.Http.Body.Length;
        o.RouterHttpStatus = r0.Http.Status;
        if (r0.Http.Body.Length > 0) File.WriteAllBytes(Path.Combine(options.OutDir, "router_reply.bin"), r0.Http.Body);
        output.WriteLine($"      HTTP {r0.Http.Status}, {r0.Http.Body.Length} bytes");
        if (r0.Http.Status != 200) { Stop(o, GuestOutcome.ROUTER_FAILED, $"the router answered HTTP {r0.Http.Status}"); return; }
        var router = RouterReply.Parse(r0.Http.Body);
        o.Router = router;
        if (router.Maintenance) { Stop(o, GuestOutcome.MAINTENANCE, "no server group is in the Normal state"); return; }
        if (router.Targets == null) { Stop(o, GuestOutcome.ROUTER_FAILED, router.Failure ?? "unusable router answer"); return; }
        gate.AcceptRouter(router);
        output.WriteLine($"      router code 1 Success; FRONTEND {router.Targets.Frontend}; game session {(router.SessionTargets?.Loginapp.ToString() ?? "missing")}");

        // ---- session: the stored token (bound to this FRONTEND origin) or one login
        session.Bind(router.Targets.Frontend.Origin);
        var login = new GuestLogin(GuestDir, guest, session, budget, transport, connector, clock, output, delay);
        GuestLoginResult? lr = null;
        if (session.Current == null)
        {
            lr = await login.RunAsync(router, o.Requests, ct).ConfigureAwait(false);
            Note(o, lr, budget);
            if (lr.Outcome is GuestOutcome failed) { Stop(o, failed, lr.Detail); return; }
        }
        else output.WriteLine($"      stored {session.Current}; no login needed");

        if (options.Command == GuestCommand.Login)
        {
            Stop(o, GuestOutcome.OK, lr == null ? "a valid token was already stored; no login was sent" : "one guest login; token stored");
            return;
        }

        // ---- A1: one Weapon / Hot page with the token
        var (outcome, detail, rejected) = await ReadOnce(o, gate, transport, router, session, ct).ConfigureAwait(false);
        if (rejected)
        {
            if (session.CurrentFromThisRun)
            {
                MarkRejected(o, lr);
                session.Invalidate();
                Stop(o, GuestOutcome.TOKEN_REJECTED, "this run's new token was refused on its first read (" + detail + "); no second login in the same run");
                return;
            }
            // a stored token from an earlier run: delete it, log in once (if the budget allows), resend that read once
            output.WriteLine("      the stored token was refused; it is deleted. One login, then the same read once more.");
            session.Invalidate();
            lr = await login.RunAsync(router, o.Requests, ct).ConfigureAwait(false);
            Note(o, lr, budget);
            if (lr.Outcome is GuestOutcome failed) { Stop(o, failed, lr.Detail); return; }
            (outcome, detail, rejected) = await ReadOnce(o, gate, transport, router, session, ct).ConfigureAwait(false);
            if (rejected)
            {
                MarkRejected(o, lr);
                session.Invalidate();
                Stop(o, GuestOutcome.TOKEN_REJECTED, "this run's new token was refused on its first read (" + detail + "); no second login in the same run");
                return;
            }
        }
        Stop(o, outcome, detail);
    }

    private void MarkRejected(GuestRunOutcome o, GuestLoginResult? lr)
    {
        o.TokenRejectedAfterDisconnect = true;
        if (lr?.Kbe?.ClosedUtc is DateTimeOffset closed) o.SecondsSinceDisconnect = (clock() - closed).TotalSeconds;
    }

    private static void Note(GuestRunOutcome o, GuestLoginResult lr, RunBudget budget)
    {
        o.AccountStep = lr.AccountStep;
        o.LoginsThisRun = budget.LoginsThisRun;
        o.KbeFramesSent.AddRange(lr.KbeFramesSent);
        if (lr.Kbe != null)
        {
            o.KbeStep = lr.Kbe.Outcome.ToString();
            o.KbeCode = lr.Kbe.Code;
        }
    }

    /// <summary>A1 with the current token. Returns the classification and whether it was an auth rejection.</summary>
    private async Task<(GuestOutcome, string, bool)> ReadOnce(GuestRunOutcome o, SendGate gate, GatedTransport transport,
        RouterResult router, SessionStore session, CancellationToken ct)
    {
        var req = OfficialRequests.GetShareFileRank(router.Targets!.Frontend, UserFileType.Weapon, RankType.Hot, SubRankType.All,
            subType: 0, cursorId: 0, count: Endpoints.ProbeCount, token: session.Current);
        var rec = new RequestRecord { Label = req.Label + " (with the guest token)", Verb = req.Verb, Url = req.Url, BodyLength = req.Body!.Length };
        o.Requests.Add(rec);
        output.WriteLine($"[A1] POST {req.Url} ({req.Body.Length} bytes; {session.Current}; Weapon / Hot, first page of {Endpoints.ProbeCount}) ...");
        OfficialResponse r;
        try { r = await transport.SendAsync(req, ct).ConfigureAwait(false); }
        catch (TransportFailure tf)
        {
            rec.Error = ProbeRunner.PublicError(tf);
            output.WriteLine($"      no answer: {tf.Message}");
            return (tf.Kind == FailureKind.TooLarge ? GuestOutcome.REJECTED_OTHER : GuestOutcome.UNREACHABLE,
                $"the workshop service (FRONTEND) did not answer ({ProbeRunner.FailureText(tf.Kind)})", false);
        }
        rec.HttpStatus = r.Http.Status; rec.ResponseLength = r.Http.Body.Length;
        o.A1HttpStatus = r.Http.Status;
        int st = r.Http.Status;
        output.WriteLine($"      HTTP {st}, {r.Http.Body.Length} bytes");
        if (st is 401 or 403) return (GuestOutcome.TOKEN_REJECTED, $"HTTP {st}", true);
        if (st != 200) return (GuestOutcome.REJECTED_OTHER, $"HTTP {st}", false);
        ApiAnswer a;
        try { a = ResponseParsers.ParseApiResponse(r.Http.Body); }
        catch (Exception e) when (e is FormatException or OverflowException or ArgumentException) { return (GuestOutcome.REJECTED_OTHER, "the answer is not an APIResponse", false); }
        rec.ApiErrorCode = a.ErrorCode; o.A1ApiErrorCode = a.ErrorCode;
        if (ResponseParsers.UgcWebResponseCode(a) == Endpoints.UgcWebResponseTokenInvalid) return (GuestOutcome.TOKEN_REJECTED, "the ugc answer says TOKEN_INVALID (5)", true);
        if (a.ErrorCode == ApiAnswer.PermissionDenied) return (GuestOutcome.TOKEN_REJECTED, "APIResponse errorCode 4 PermissionDenied", true);
        if (a.ErrorCode != ApiAnswer.Success) return (GuestOutcome.REJECTED_OTHER, $"APIResponse errorCode {a.ErrorCode} {ApiAnswer.CodeName(a.ErrorCode)}", false);
        if (a.TypeUrl != Endpoints.ResponseTypeUrl(ApiMethod.GetShareFileRank)) return (GuestOutcome.REJECTED_OTHER, "unexpected Any type_url", false);
        ShareListPage page;
        try { page = ResponseParsers.ShareList(gate.Evidence, r, a); }
        catch (Exception e) when (e is FormatException or OverflowException or ArgumentException) { return (GuestOutcome.REJECTED_OTHER, "GetShareFileRankResponse did not decode", false); }
        o.FilesOnPage1 = page.Files.Count;
        output.WriteLine($"      errorCode 1 Success, {page.Files.Count} items");
        if (!page.Files.Any(f => f.Id != 0 && f.Type == (int)UserFileType.Weapon))
            return (GuestOutcome.ACCEPTED_EMPTY, $"errorCode 1 Success, {page.Files.Count} items, none a weapon with an id", false);
        return (GuestOutcome.ACCEPTED, $"errorCode 1 Success, {page.Files.Count} items with the guest token", false);
    }

    private static void Stop(GuestRunOutcome o, GuestOutcome d, string detail) { o.Outcome = d; o.Detail = detail; }

    private void Report(GuestRunOutcome o)
    {
        output.WriteLine();
        if (o.Outcome is GuestOutcome d)
        {
            output.WriteLine($"RESULT: {d} (exit code {o.ExitCode})");
            output.WriteLine($"  {o.Detail}");
            output.WriteLine($"  {GuestExitCodes.Explain(d)}");
        }
        else output.WriteLine($"RESULT: tool error (exit code {o.ExitCode}): {o.Detail}");
        output.WriteLine($"Guest logins in this run: {o.LoginsThisRun}. Nothing else was sent: no upload, rating, view, follow, report, copy,");
        output.WriteLine("purchase, mail, chat or reward claim, and no game-session call beyond the login handshake.");
        output.WriteLine($"Send back to the project: {GuestRunOutcome.DecisionFile} from the output folder. It holds no personal data and no");
        output.WriteLine("guest id or token. Keep the guest folder to yourself.");
    }

    // ------------------------------------------------------------------ dry run

    /// <summary>The placeholders the dry run prints instead of the guest's values (same lengths where it matters).</summary>
    internal const string PlaceholderId = "00000000000000000000000000000000";
    internal const string PlaceholderAccountToken = "ACCOUNT-TOKEN-FROM-L1";
    internal const string PlaceholderAccountName = "ACCOUNT-NAME-FROM-502";
    internal const string PlaceholderApiToken = "API-TOKEN-FROM-ALIAS-23";
    internal const ulong PlaceholderCreateTime = 1;

    /// <summary>Print every request and frame a run could send, in order, with all bytes; send nothing, write nothing.</summary>
    private void DryRun()
    {
        output.WriteLine($"DRY RUN: nothing is sent and no file is written. A {CommandName} run sends at most these, in this order.");
        output.WriteLine("The guest's id and the tokens are shown as placeholders; their lengths are as on the wire.");
        output.WriteLine();
        GuestIdentity? stored = null;
        try { stored = GuestIdentity.Load(GuestDir); } catch (GuestFileInvalid) { }
        string? biz = stored?.BusinessId ?? (BusinessIdSource.IsStock(options.BusinessId) ? options.BusinessId : null);
        if (biz == null && options.GameFile != null && File.Exists(options.GameFile))
        {
            try { biz = BusinessIdSource.FromGameFile(options.GameFile); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { biz = null; }
        }
        var guest = GuestIdentity.ForTest(PlaceholderId, biz ?? PlaceholderId, DateTimeOffset.UnixEpoch, stored?.KbeLoginCompleted ?? false);

        var req0 = OfficialRequests.ServerCheck(ServerTarget.Front, options.RouterLanguage);
        var gate = new SendGate(GatePolicy.SessionCheck(options.RouterLanguage), ServerTarget.Front);
        PrintHttp("[A0]", req0, req0.Url, "GetServerAddrRequest (the stock fresh-install body; no wrapper, no token)",
            "send gate: " + (gate.Allows(req0, out var why) ? "allowed" : "REFUSED: " + why));

        var fe = new ServerTarget("https", "frontend.placeholder", 443, "");
        var l1 = GuestRequests.ReqLogin(fe, guest);
        string l1Note = biz == null
            ? "the Greetings channel is shown as zeros: no guest exists yet and no usable --business-id / --game-file was given"
            : "send gate rule L1: " + L1Verdict(guest, l1.Body!);
        PrintHttp("[L1]", l1, "{FRONTEND}" + l1.Url[fe.Origin.Length..],
            $"APIRequest{{token: ABSENT, Any{{\"{GuestConstants.LoginReqTypeUrl}\", LoginReq{{2 accountName = R, 3 password = R, 5 autoCreate = true, " +
            (guest.KbeLoginCompleted ? "" : "6 countryCode = 1 (US), ") + "7 deviceId = R, 8 platform = 2, 9 extraData = Greetings{3 channel}, 10 \"GOOGLEPLAY\"}}}} " +
            $"({(guest.KbeLoginCompleted ? "sign-in" : "first-launch")} shape, {l1.Body!.Length} bytes); sent only when no valid token is stored",
            l1Note);

        AccountToken.TryCreate(PlaceholderAccountToken, out var at);
        KbeAccountName.TryCreate(PlaceholderAccountName, out var an);
        output.WriteLine("[K1] TCP to the router's game-session (KBE) loginapp, only after an accepted L1:");
        PrintFrame("hello (4)", KbeGate.HelloFrame(KbeRole.Loginapp), "\"1.1.10\", \"0.1.0\", empty key");
        PrintFrame("login (3), after the loginapp's onHelloCB", KbeGate.LoginFrame(guest, at!, PlaceholderCreateTime),
            "int8 7, blob LoginReq{1 account token, 2 \"v18.6.0\", 3 regTime = account createTime, 4 platform 2, 7-8 and 10-11 the guest's generic device strings, 9 R, 12 \"GOOGLEPLAY\"}, \"Riovox\", \"Riovox\"");
        PrintFrame("tick (10), only if more than 15 s pass without one", KbeGate.TickFrame(KbeRole.Loginapp), "bare id");
        output.WriteLine("[K2] TCP to the baseapp named in onLoginSuccessfully (or the router's KBE_PROXY), public addresses only:");
        PrintFrame("hello (200)", KbeGate.HelloFrame(KbeRole.Baseapp), "\"1.1.10\", \"0.1.0\", empty key");
        PrintFrame("loginBaseapp (202), after the baseapp's onHelloCB", KbeGate.LoginBaseappFrame(an!), "the account name from onLoginSuccessfully, \"Riovox\"");
        PrintFrame("tick (206), only if more than 15 s pass without one", KbeGate.TickFrame(KbeRole.Baseapp), "bare id");
        output.WriteLine("    then only reading until onConnectInitSuccessNew (alias 23) brings the token; both connections are closed at once.");
        output.WriteLine();

        if (options.Command == GuestCommand.Check)
        {
            SessionToken.TryCreate(PlaceholderApiToken, out var t);
            var a1 = OfficialRequests.GetShareFileRank(fe, UserFileType.Weapon, RankType.Hot, SubRankType.All, 0, 0, Endpoints.ProbeCount, token: t);
            PrintHttp("[A1]", a1, "{FRONTEND}" + a1.Url[fe.Origin.Length..],
                $"APIRequest{{token: the guest's /api token, content: Any{{\"{Endpoints.TypeUrl(ApiMethod.GetShareFileRank)}\", GetShareFileRankRequest{{userfile 1 Weapon, rank 1 Hot, count {Endpoints.ProbeCount}}}}}}}",
                "a refused stored token is deleted, one login is made (within the budget) and this read is sent once more");
        }
        output.WriteLine("Never sent: your account or any id of your phone or PC, any write (upload, rating, view, follow, report, copy,");
        output.WriteLine("purchase, mail, chat, reward claim), any search keyword, any file download, and no game-session message other");
        output.WriteLine("than the six handshake ids above (4, 3, 10, 200, 202, 206).");
    }

    private static string L1Verdict(GuestIdentity guest, byte[] body)
    {
        var tmpSession = new SessionStore(Path.Combine(Path.GetTempPath(), "cnr-dry-" + Guid.NewGuid().ToString("N")), () => DateTimeOffset.UnixEpoch);
        var budget = new RunBudget(guest, tmpSession, () => DateTimeOffset.UnixEpoch, () => { });
        try { new GuestLoginRule(guest, budget).Check(body); return "allowed"; }
        catch (GateRefused g) { return "REFUSED: " + g.Reason; }
    }

    private void PrintHttp(string n, OutboundRequest r, string url, string decoded, string note)
    {
        output.WriteLine($"{n} {r.Verb} {url}");
        foreach (var (k, v) in r.Headers) output.WriteLine($"    {k}: {v}");
        if (r.Body != null) output.WriteLine($"    body ({r.Body.Length} bytes): {Hex(r.Body)}");
        output.WriteLine($"    decoded: {decoded}");
        output.WriteLine($"    {note}");
        output.WriteLine();
    }

    private void PrintFrame(string what, byte[] frame, string decoded)
    {
        output.WriteLine($"    {what}: {frame.Length} bytes: {Hex(frame)}");
        output.WriteLine($"        {decoded}");
    }

    internal static string Hex(byte[] b)
    {
        var sb = new StringBuilder(b.Length * 3);
        foreach (var x in b) sb.Append(x.ToString("x2", CultureInfo.InvariantCulture)).Append(' ');
        return sb.ToString().TrimEnd();
    }
}

/// <summary>One run per output folder at a time (design §6A.3 preconditions): an exclusive lock file.</summary>
internal sealed class WorkDirLock : IDisposable
{
    private readonly FileStream _fs;
    private WorkDirLock(FileStream fs) { _fs = fs; }

    public static WorkDirLock? TryAcquire(string outDir)
    {
        try
        {
            return new WorkDirLock(new FileStream(Path.Combine(outDir, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.None, 1, FileOptions.DeleteOnClose));
        }
        catch (IOException) { return null; }
    }

    public void Dispose() => _fs.Dispose();
}
