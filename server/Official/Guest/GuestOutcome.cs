namespace Cnr.Official.Guest;

/// <summary>The failure outcomes of one guest login (<see cref="GuestLogin"/>, design §6A.3); success is a null
/// outcome. Only the phone's embedded server logs in (LiveSession maps these to its live-feature states); the PC tool
/// has no login path (user decisions (1) and (2)).</summary>
public enum GuestOutcome
{
    /// <summary>L1 not Success (HTTP error, APIResponse error, LoginRes.code != 1, no token).</summary>
    GUEST_REFUSED,
    /// <summary>The account name in the L1 answer is not the stored id (no value recorded).</summary>
    ACCOUNT_NAME_MISMATCH,
    KBE_LOGIN_FAILED, KBE_BASEAPP_FAILED, KBE_KICKED, KBE_VERSION, KBE_PROTOCOL, KBE_TIMEOUT,
    /// <summary>alias 23 came without LoginExtraData field 3.</summary>
    NO_TOKEN,
    /// <summary>A login is needed but this process's slots, the daily cap (3 per 24 h) or an unusable guest stop it;
    /// nothing was sent.</summary>
    LOGIN_BUDGET,
    /// <summary>The account login got no answer.</summary>
    UNREACHABLE,
}
