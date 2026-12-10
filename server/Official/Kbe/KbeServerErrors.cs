namespace Cnr.Official.Kbe;

/// <summary>
/// The names of the KBEngine server error codes the game-session login can answer with (503 onLoginFailed, 505
/// onLoginBaseappFailed, 517 onKicked), for log lines only. Codes 1-24 are identical in the client's built-in table
/// (<c>KBEngine.ServerErrorDescrs::.ctor</c>, V) and upstream <c>server_errors.h</c> (V); the meaning of 8 at
/// loginBaseapp is from upstream <c>Baseapp::loginBaseapp</c> (the account is still listed online but its proxy is gone
/// or being destroyed; I for the official server's fork). Protocol constants only.
/// </summary>
public static class KbeServerErrors
{
    public const int Busy = 8, AccountIsOnline = 10;

    private static readonly string[] Names =
    [
        "SUCCESS", "SRV_NO_READY", "SRV_OVERLOAD", "ILLEGAL_LOGIN", "NAME_PASSWORD", "NAME", "PASSWORD",
        "ACCOUNT_CREATE_FAILED", "BUSY", "ACCOUNT_LOGIN_ANOTHER", "ACCOUNT_IS_ONLINE", "PROXY_DESTROYED",
        "ENTITYDEFS_NOT_MATCH", "IN_SHUTTINGDOWN", "NAME_MAIL", "ACCOUNT_LOCK", "ACCOUNT_DEADLINE",
        "ACCOUNT_NOT_ACTIVATED", "VERSION_NOT_MATCH", "OP_FAILED", "SRV_STARTING", "ACCOUNT_REGISTER_NOT_AVAILABLE",
        "CANNOT_USE_MAIL", "NOT_FOUND_ACCOUNT", "DB",
    ];

    /// <summary>"SERVER_ERR_BUSY" etc., or "unknown" outside 0-24.</summary>
    public static string Name(int code) => code >= 0 && code < Names.Length ? "SERVER_ERR_" + Names[code] : "unknown";

    /// <summary>True for the answers that mean "the previous game session is still held or being released" (8, 10).</summary>
    public static bool MeansStillHeld(int? code) => code is Busy or AccountIsOnline;
}
