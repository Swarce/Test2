namespace Cnr.Official.Guest;

/// <summary>The outcomes of a guest login and of the PC tool's <c>login</c> / <c>guest-check</c> commands (design §6A.9).
/// The phone maps them to its live-feature states (part c).</summary>
public enum GuestOutcome
{
    /// <summary><c>login</c>: a valid /api token is stored (from this run's login or an earlier one).</summary>
    OK,
    /// <summary><c>guest-check</c>: the Weapon / Hot page with the token has at least one weapon with an id.</summary>
    ACCEPTED,
    ACCEPTED_EMPTY,
    /// <summary>L1 not Success (HTTP error, APIResponse error, LoginRes.code != 1, no token).</summary>
    GUEST_REFUSED,
    /// <summary>The account name in the L1 answer is not the stored id (no value recorded).</summary>
    ACCOUNT_NAME_MISMATCH,
    KBE_LOGIN_FAILED, KBE_BASEAPP_FAILED, KBE_KICKED, KBE_VERSION, KBE_PROTOCOL, KBE_TIMEOUT,
    /// <summary>alias 23 came without LoginExtraData field 3.</summary>
    NO_TOKEN,
    /// <summary>This run's new token was refused on its first read: stop; the next step needs the user's decision.</summary>
    TOKEN_REJECTED,
    /// <summary>The stored guest is marked unusable (a lock or ban code): nothing was sent.</summary>
    GUEST_UNUSABLE,
    /// <summary>A login is needed but this run's slot or the daily cap (3 per 24 h) is used.</summary>
    LOGIN_BUDGET,
    /// <summary>No guest exists yet and the stock Greetings channel was not supplied: nothing was sent.</summary>
    SETUP_NEEDED,
    UNREACHABLE, ROUTER_FAILED, MAINTENANCE, REJECTED_OTHER,
}
