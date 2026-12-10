using System.Globalization;
using System.Text.Json;
using Cnr.Official;
using Cnr.Official.Guest;
using Cnr.WorkshopArchive.Probe;

namespace Cnr.WorkshopArchive.Guest;

/// <summary>Exit codes of the guest commands (design §6A.9; 22 is this slice's own "setup needed").</summary>
public static class GuestExitCodes
{
    /// <summary>The token expired during a crawl (the later <c>run</c> command; resumable).</summary>
    public const int SessionEnded = 32;

    public static int For(GuestOutcome o) => o switch
    {
        GuestOutcome.OK or GuestOutcome.ACCEPTED => 0,
        GuestOutcome.ACCEPTED_EMPTY => 15,
        GuestOutcome.GUEST_REFUSED or GuestOutcome.ACCOUNT_NAME_MISMATCH => 16,
        GuestOutcome.KBE_LOGIN_FAILED or GuestOutcome.KBE_BASEAPP_FAILED or GuestOutcome.KBE_KICKED or GuestOutcome.KBE_VERSION
            or GuestOutcome.KBE_PROTOCOL or GuestOutcome.KBE_TIMEOUT => 17,
        GuestOutcome.NO_TOKEN => 18,
        GuestOutcome.TOKEN_REJECTED => 19,
        GuestOutcome.GUEST_UNUSABLE => 20,
        GuestOutcome.LOGIN_BUDGET => 21,
        GuestOutcome.SETUP_NEEDED => 22,
        GuestOutcome.UNREACHABLE => 12,
        GuestOutcome.ROUTER_FAILED => 11,
        GuestOutcome.MAINTENANCE => 13,
        GuestOutcome.REJECTED_OTHER => 14,
        _ => 1,
    };

    /// <summary>One plain-words line per outcome (expected; to be confirmed wording where it is about the official side).</summary>
    public static string Explain(GuestOutcome o) => o switch
    {
        GuestOutcome.OK => "The guest has a reading pass (stored in the guest folder). Nothing else was sent.",
        GuestOutcome.ACCEPTED => "The official workshop answered a list for the guest's reading pass. The full archive run should work (expected; to be confirmed by the run).",
        GuestOutcome.ACCEPTED_EMPTY => "The workshop accepted the reading pass but returned no usable item. That is ambiguous; the tool stops. Please send guest-decision.json to the project.",
        GuestOutcome.GUEST_REFUSED => "The official account service refused the guest login. The tool stops and does not retry. Please send guest-decision.json to the project.",
        GuestOutcome.ACCOUNT_NAME_MISMATCH => "The official account service answered for a different name than the guest's. The tool stops. Please send guest-decision.json to the project.",
        GuestOutcome.KBE_LOGIN_FAILED or GuestOutcome.KBE_BASEAPP_FAILED or GuestOutcome.KBE_KICKED or GuestOutcome.KBE_VERSION or GuestOutcome.KBE_PROTOCOL =>
            "The game-session login of the guest failed (see the code above). The tool stops and does not retry. A later run may try once more (at most 3 logins per 24 hours).",
        GuestOutcome.KBE_TIMEOUT => "The game-session server did not answer in time, or its ports are blocked on this network (TCP 20013 and the server's second port must be open). Try a home network or a phone hotspot.",
        GuestOutcome.NO_TOKEN => "The game session came up but handed out no reading pass. The tool stops. Please send guest-decision.json to the project.",
        GuestOutcome.TOKEN_REJECTED => "The reading pass stopped working when the tool hung up, as the rules require. Tell the project: the next step needs your decision.",
        GuestOutcome.GUEST_UNUSABLE => "The official server locked this folder's guest earlier. Nothing was sent. Do not make a new folder to get around it; tell the project.",
        GuestOutcome.LOGIN_BUDGET => "A guest login is needed, but this folder already used its logins for now (one per run, at most 3 per 24 hours). Nothing more was sent. Try again later.",
        GuestOutcome.SETUP_NEEDED => "No guest exists yet and the tool needs the game's public Greetings constant once: give your own game file with --game-file (or set CNR_XAPK), or --business-id. Nothing was sent.",
        GuestOutcome.UNREACHABLE => "An official server could not be reached. Outgoing ports 15030 and 15443 must be open. Try a home network or a phone hotspot. There is no insecure fallback.",
        GuestOutcome.ROUTER_FAILED => "The official router answer could not be used (see above). Try again later; if it repeats, send guest-decision.json.",
        GuestOutcome.MAINTENANCE => "The official servers report maintenance. Try again later.",
        GuestOutcome.REJECTED_OTHER => "The official workshop answered something unexpected. The tool stops. Please send guest-decision.json to the project.",
        _ => "",
    };
}

/// <summary>Everything a guest run reports (also what the tests inspect). No user data and no guest identifier:
/// no R, no token, no account name, no baseapp address; only router-published hosts.</summary>
public sealed class GuestRunOutcome
{
    public string Command = "";
    public GuestOutcome? Outcome;
    public int ExitCode;
    public string Detail = "";
    public List<RequestRecord> Requests = new();
    public RouterResult? Router;
    public int? RouterHttpStatus;
    public bool GuestCreated;
    public string? Shape;
    public string? AccountStep;
    public string? KbeStep;
    public int? KbeCode;
    public List<ushort> KbeFramesSent = new();
    public bool TokenPresent;
    public int LoginsThisRun;
    public bool TokenRejectedAfterDisconnect;
    public double? SecondsSinceDisconnect;
    public int? A1HttpStatus, A1ApiErrorCode, FilesOnPage1;
    public string? JsonPath;

    public const string Format = "cnr-workshop-guest-check";
    public const string DecisionFile = "guest-decision.json";

    internal byte[] ToJson(DateTimeOffset now)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteString("format", Format);
            w.WriteNumber("formatVersion", 1);
            w.WriteString("tool", $"{ToolInfo.Name} {ToolInfo.Version}");
            w.WriteString("command", Command);
            w.WriteString("utc", GuestIdentity.Iso(now));
            w.WriteString("note", "No personal data and no guest identifier: no IP address, no PC or user name, no account, no guest id, no token, no account name, no baseapp address.");
            w.WriteString("outcome", Outcome?.ToString() ?? "TOOL_ERROR");
            w.WriteNumber("exitCode", ExitCode);
            w.WriteString("detail", Detail);
            w.WriteStartObject("router");
            if (RouterHttpStatus is int rs) w.WriteNumber("httpStatus", rs); else w.WriteNull("httpStatus");
            if (Router != null)
            {
                w.WriteNumber("code", Router.Code);
                w.WriteString("codeName", RouterReply.CodeName(Router.Code));
                w.WriteStartArray("groups");
                foreach (var g in Router.Groups)
                {
                    w.WriteStartObject();
                    w.WriteString("id", g.Id); w.WriteString("name", g.Name); w.WriteNumber("state", g.State);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                if (Router.Chosen != null) w.WriteString("chosenGroupId", Router.Chosen.Id);
                if (Router.Targets != null)
                {
                    w.WriteString("frontend", Router.Targets.Frontend.ToString());
                    w.WriteString("s3", Router.Targets.S3.BaseWithSlash);
                }
                if (Router.SessionTargets != null)
                {
                    w.WriteString("gameSessionLoginapp", Router.SessionTargets.Loginapp.ToString());
                    w.WriteBoolean("gameSessionProxy", Router.SessionTargets.ProxyHost != null || Router.SessionTargets.ProxyPort != 0);
                }
                else if (Router.SessionTargetsFailure != null) w.WriteString("gameSessionFailure", Router.SessionTargetsFailure);
                if (Router.Failure != null) w.WriteString("failure", Router.Failure);
            }
            w.WriteEndObject();
            w.WriteBoolean("guestCreated", GuestCreated);
            if (Shape != null) w.WriteString("shape", Shape); else w.WriteNull("shape");
            w.WriteStartArray("requests");
            foreach (var r in Requests)
            {
                w.WriteStartObject();
                w.WriteString("label", r.Label);
                w.WriteString("verb", r.Verb);
                w.WriteString("url", r.Url);
                w.WriteNumber("bodyLength", r.BodyLength);
                if (r.BodySha256 != null) w.WriteString("bodySha256", r.BodySha256); // A0 only: L1 and reads would fingerprint the guest
                if (r.HttpStatus is int s) w.WriteNumber("httpStatus", s); else w.WriteNull("httpStatus");
                if (r.ResponseLength is int l) w.WriteNumber("responseLength", l);
                if (r.ApiErrorCode is int e) w.WriteNumber("apiErrorCode", e);
                if (r.Error != null) w.WriteString("error", r.Error);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            if (AccountStep != null) w.WriteString("accountStep", AccountStep); else w.WriteNull("accountStep");
            if (KbeStep != null) w.WriteString("kbeStep", KbeStep); else w.WriteNull("kbeStep");
            if (KbeCode is int kc) w.WriteNumber("kbeCode", kc);
            w.WriteStartArray("kbeFramesSent");
            foreach (var id in KbeFramesSent) w.WriteNumberValue(id);
            w.WriteEndArray();
            w.WriteString("token", TokenPresent ? "present" : "absent");
            w.WriteNumber("loginsThisRun", LoginsThisRun);
            w.WriteBoolean("tokenRejectedAfterDisconnect", TokenRejectedAfterDisconnect);
            if (SecondsSinceDisconnect is double sec) w.WriteNumber("secondsSinceDisconnect", Math.Round(sec, 1));
            w.WriteStartObject("a1");
            if (A1HttpStatus is int ah) w.WriteNumber("httpStatus", ah); else w.WriteNull("httpStatus");
            if (A1ApiErrorCode is int ae) w.WriteNumber("apiErrorCode", ae);
            if (FilesOnPage1 is int f) w.WriteNumber("filesOnPage1", f); else w.WriteNull("filesOnPage1");
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return ms.ToArray();
    }

    internal static string Seconds(double s) => s.ToString("0.0", CultureInfo.InvariantCulture);
}
