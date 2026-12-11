namespace Cnr.WorkshopArchive.Probe;

/// <summary>The probe's verdict (design §6.2).</summary>
public enum Decision
{
    /// <summary>The empty-token list answered with at least one weapon: listing works without a login.</summary>
    ACCEPTED,
    /// <summary>Accepted, but the page held no usable item: ambiguous for an anonymous caller; stop and report.</summary>
    ACCEPTED_EMPTY,
    /// <summary>HTTP 401/403, APIResponse PermissionDenied (4) or a ugc TOKEN_INVALID (5): listing needs a session.
    /// The probe stops; it never logs in (the tool has no login at all: the one guest lives on the phone).</summary>
    REJECTED_AUTH,
    /// <summary>Any other refusal or an unexpected answer.</summary>
    REJECTED_OTHER,
    /// <summary>The router answer was unusable (HTTP != 200, code != Success, no group, no or bad FRONTEND/S3).</summary>
    ROUTER_FAILED,
    /// <summary>The router listed groups but none is Normal.</summary>
    MAINTENANCE,
    /// <summary>No HTTP answer at all (DNS, TCP, TLS, timeout).</summary>
    UNREACHABLE,
}

/// <summary>Process exit codes (design §6.2, plus the tool's own refusals).</summary>
public static class ExitCodes
{
    public const int Accepted = 0;
    public const int Usage = 2;
    /// <summary>Refused locally before sending anything: date guard, or a recent REJECTED/EMPTY probe without --reprobe.</summary>
    public const int RefusedLocally = 3;
    /// <summary>The gate refused one of the tool's own requests: a bug, nothing was sent.</summary>
    public const int InternalGateRefusal = 4;
    /// <summary>The output folder or a file in it could not be written (read-only, a file of that name, no permission).</summary>
    public const int LocalIo = 5;
    /// <summary>Cancelled with Ctrl-C.</summary>
    public const int Cancelled = 30;

    public static int For(Decision d) => d switch
    {
        Decision.ACCEPTED => 0,
        Decision.REJECTED_AUTH => 10,
        Decision.ROUTER_FAILED => 11,
        Decision.UNREACHABLE => 12,
        Decision.MAINTENANCE => 13,
        Decision.REJECTED_OTHER => 14,
        Decision.ACCEPTED_EMPTY => 15,
        _ => 1,
    };

    /// <summary>One plain-words line per decision for the console and the JSON.</summary>
    public static string Explain(Decision d) => d switch
    {
        Decision.ACCEPTED =>
            "The official workshop answered a list without any login or token. Please send probe-decision.json to the project.",
        Decision.ACCEPTED_EMPTY =>
            "The official workshop accepted the request without a token but returned no usable item. That is ambiguous; the tool stops here. Please send probe-decision.json to the project.",
        Decision.REJECTED_AUTH =>
            "The official server wants a login session for listing. The probe will not log in (it never does). Nothing else was sent. Please send probe-decision.json to the project. The official workshop is shown live on the phone instead (the tool has no login).",
        Decision.REJECTED_OTHER =>
            "The official server refused the request or answered something unexpected. The tool stops here. Please send probe-decision.json to the project.",
        Decision.ROUTER_FAILED =>
            "The official router answer could not be used (see the details above). The tool stops here. Try again later; if it repeats, send probe-decision.json.",
        Decision.MAINTENANCE =>
            "The official servers report maintenance. Try again later.",
        Decision.UNREACHABLE =>
            "The official server could not be reached. Outgoing port 15030 must be open: office and school networks often block it. Try a home network or a phone hotspot. There is no insecure fallback.",
        _ => "",
    };
}
