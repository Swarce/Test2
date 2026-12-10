namespace Cnr.Services.Online.Common;

/// <summary>
/// The registration lists of the online request handlers. Each feature step appends ONE line per handler here (the
/// only shared edit), so feature folders never edit each other's files. The refusal table is not listed: it is the
/// CommonRegistry fallback.
/// </summary>
public static class OnlineHandlers
{
    /// <summary>CommonRequest handlers (reqCommonRequest, utype 126).</summary>
    public static readonly List<ICommonHandler> Common =
    [
    ];

    /// <summary>Avatar base-method handlers (Base::onRemoteMethodCall 301), by utype.</summary>
    public static readonly List<IKbeMethodHandler> KbeMethods =
    [
    ];

    /// <summary>Hooks run once per newly recorded match (CompetitionResultRequest), after the alias 42 push.</summary>
    public static readonly List<IMatchHook> MatchHooks =
    [
    ];
}
