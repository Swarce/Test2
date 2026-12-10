using Cnr.Official.Kbe;
using Cnr.Official;

namespace Cnr.Official.Guest;

/// <summary>The result of one guest login (design §6A.3). <see cref="Outcome"/> is null on success.</summary>
public sealed class GuestLoginResult
{
    public GuestOutcome? Outcome { get; init; }
    public string Detail { get; init; } = "";
    public string? AccountStep { get; init; }
    public KbeResult? Kbe { get; init; }
    public SessionToken? Token { get; init; }
    /// <summary>The game-session frames that left, in order (ids only; empty when the handshake never started).</summary>
    public IReadOnlyList<ushort> KbeFramesSent { get; init; } = [];
}

/// <summary>
/// One login of the stored guest (design §6A.3 steps 1-8, the same code on the PC and the phone): the identity is on
/// disk (in <paramref name="guestDir"/>) before anything is sent; L1
/// through the gated HTTP transport (the SendGate's L1 rule consumes the run's login slot and saves the login time
/// first); the L1 answer with the echo check; the game-session handshake through <see cref="KbeGate"/>; then
/// guest.json (kbeLoginCompleted, lastOutcome) and, without <paramref name="hold"/>, session.json (the token). With
/// <paramref name="hold"/> (the phone, design §K, D6) the token is not stored anywhere by this class: it comes back in
/// the result together with the still-open baseapp connection (<see cref="KbeResult.Held"/>), whose owner keeps it in
/// memory only for as long as that game session lives. The account token and createTime live only in memory for these
/// seconds. No retry anywhere. <paramref name="onGate"/> gets the game-session gate as soon as it exists (so the owner
/// can seal it mid-handshake); a cancelled token stops the login with CANCELLED or an <see cref="OperationCanceledException"/>.
/// </summary>
public sealed class GuestLogin(string guestDir, GuestIdentity guest, SessionStore? session, RunBudget budget,
    GatedTransport transport, IKbeConnector connector, Func<DateTimeOffset> clock, TextWriter output,
    Func<TimeSpan, CancellationToken, Task>? delay = null, bool hold = false, Action<KbeGate>? onGate = null,
    Func<TimeSpan>? monotonic = null)
{
    public async Task<GuestLoginResult> RunAsync(RouterResult router, List<RequestRecord> records, CancellationToken ct)
    {
        try { return await RunCoreAsync(router, records, ct).ConfigureAwait(false); }
        finally { budget.EndLogin(); }          // every exit, also before the handshake took its slot (UNREACHABLE, cancel, ...)
    }

    private async Task<GuestLoginResult> RunCoreAsync(RouterResult router, List<RequestRecord> records, CancellationToken ct)
    {
        var frontend = router.Targets!.Frontend;
        // design §8: a missing or invalid game-session entry ends the run before L1, so no account call is wasted
        if (router.SessionTargets == null)
            return new() { Outcome = GuestOutcome.KBE_PROTOCOL, Detail = router.SessionTargetsFailure ?? "the router named no game-session server" };
        if (!hold && session == null) throw new ArgumentNullException(nameof(session), "a login without hold stores its token in session.json");
        if (budget.LoginDenial is { } denied)
            return new() { Outcome = GuestOutcome.LOGIN_BUDGET, Detail = "a login is needed, but it is not permitted now: " + denied };

        // step 1: the identity is on disk before step 2 (a lost R after a successful L1 would orphan an account)
        guest.Save(guestDir);

        // step 2: L1
        var l1 = GuestRequests.ReqLogin(frontend, guest);
        var rec = new RequestRecord { Label = l1.Label, Verb = l1.Verb, Url = l1.Url, BodyLength = l1.Body!.Length }; // no body hash: it would fingerprint the guest
        records.Add(rec);
        output.WriteLine($"[L1] POST {l1.Url} ({l1.Body.Length} bytes, {(guest.KbeLoginCompleted ? "sign-in" : "first-launch")} shape; the folder's guest, never your account) ...");
        OfficialResponse resp;
        try { resp = await transport.SendAsync(l1, ct).ConfigureAwait(false); }
        catch (TransportFailure tf)
        {
            rec.Error = TransportText.PublicError(tf);
            output.WriteLine($"      no answer: {tf.Message}");
            return Persist(new() { Outcome = GuestOutcome.UNREACHABLE, AccountStep = "no answer", Detail = $"the account login got no answer ({TransportText.FailureText(tf.Kind)})" });
        }
        rec.HttpStatus = resp.Http.Status; rec.ResponseLength = resp.Http.Body.Length;

        // step 3: the answer (keep only the account token and createTime, in memory)
        var acc = AccountLoginReply.Parse(resp.Http, guest);
        output.WriteLine($"      HTTP {resp.Http.Status}, {resp.Http.Body.Length} bytes: account step {acc.Step}");
        if (!acc.Ok)
        {
            if (acc.MarksUnusable) guest.MarkUnusable(acc.Step, clock());
            var o = acc.NameMismatch ? GuestOutcome.ACCOUNT_NAME_MISMATCH : GuestOutcome.GUEST_REFUSED;
            string detail = acc.NameMismatch ? "the account name in the answer differs from the stored guest id (no value recorded)"
                : acc.StateCode is int c && c != AccountLoginReply.Success ? $"code={acc.Step}" : acc.HttpStatus is int h && h != 200 ? $"http={h}" : acc.Step;
            if (acc.MarksUnusable) detail += "; the guest is now marked unusable";
            return Persist(new() { Outcome = o, AccountStep = acc.Step, Detail = detail });
        }

        // steps 4-7: the game-session handshake, sealed and closed as soon as the token arrives
        var gate = new KbeGate(router.SessionTargets, budget, guest, connector, clock, monotonic);
        gate.BindAccountLogin(acc.Token!, acc.CreateTime);
        onGate?.Invoke(gate);
        var kbe = await new KbeGuestClient(gate, clock, output, delay, hold).RunAsync(ct).ConfigureAwait(false);
        var sent = gate.SentIds;
        if (kbe.Outcome != KbeOutcome.OK || kbe.Token == null)
        {
            var o = kbe.Outcome switch
            {
                KbeOutcome.KBE_LOGIN_FAILED or KbeOutcome.KBE_BASEAPP_FAILED when KbeServerErrors.MeansStillHeld(kbe.Code) => GuestOutcome.KBE_SESSION_STILL_HELD,
                KbeOutcome.KBE_LOGIN_FAILED => GuestOutcome.KBE_LOGIN_FAILED,
                KbeOutcome.KBE_BASEAPP_FAILED => GuestOutcome.KBE_BASEAPP_FAILED,
                KbeOutcome.KBE_KICKED => GuestOutcome.KBE_KICKED,
                KbeOutcome.KBE_VERSION => GuestOutcome.KBE_VERSION,
                KbeOutcome.KBE_TIMEOUT => GuestOutcome.KBE_TIMEOUT,
                KbeOutcome.NO_TOKEN => GuestOutcome.NO_TOKEN,
                KbeOutcome.CANCELLED => GuestOutcome.CANCELLED,
                _ => GuestOutcome.KBE_PROTOCOL,
            };
            return Persist(new() { Outcome = o, AccountStep = "OK", Kbe = kbe, KbeFramesSent = sent.ToArray(), Detail = kbe.Detail + (kbe.Code is int k ? $" (code {k} {KbeServerErrors.Name(k)})" : "") });
        }

        // step 8: persist and continue (the account token and createTime go out of scope here)
        try
        {
            guest.MarkKbeLoginCompleted();
            if (hold)
                output.WriteLine($"      {kbe.Token}; memory only; game session held open after {sent.Count} frames sent (keep-alive only from now on)");
            else
            {
                session!.Save(kbe.Token, frontend.Origin);
                output.WriteLine($"      {kbe.Token}; stored in the guest folder; game session closed after {sent.Count} frames sent");
            }
            return Persist(new() { AccountStep = "OK", Kbe = kbe, Token = kbe.Token, KbeFramesSent = sent.ToArray(), Detail = "token received" });
        }
        catch
        {
            // a storage failure after the handshake handed its connection over: nobody would own it, so close it here
            kbe.Held?.Close();
            gate.Seal();
            throw;
        }
    }

    private GuestLoginResult Persist(GuestLoginResult r)
    {
        guest.SetLastOutcome(r.Outcome?.ToString() ?? "OK");
        guest.Save(guestDir);
        return r;
    }
}
