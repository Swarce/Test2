namespace Cnr.Official;

/// <summary>One request as recorded in a decision file (probe-decision.json, guest-decision.json) (no user data: official URLs, sizes, hashes of our own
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
