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
    /// <summary>onLoginFailed / onLoginBaseappFailed with code 8 SERVER_ERR_BUSY or 10 ACCOUNT_IS_ONLINE: the official
    /// server still holds (or is still releasing) the guest's previous game session (embLIVE2, live_relogin §1). A known
    /// transient, not a failure: no breaker count, a bounded backoff (RunBudget.NoteStillHeld).</summary>
    KBE_SESSION_STILL_HELD,
    /// <summary>alias 23 came without LoginExtraData field 3.</summary>
    NO_TOKEN,
    /// <summary>A login is needed but this process's slots, the 60 s spacing, the daily cap (16 per 24 h) or an unusable
    /// guest stop it; nothing was sent.</summary>
    LOGIN_BUDGET,
    /// <summary>The account login got no answer.</summary>
    UNREACHABLE,
    /// <summary>The owner stopped the login (the live workshop was switched off meanwhile); nothing more was sent.</summary>
    CANCELLED,
}
