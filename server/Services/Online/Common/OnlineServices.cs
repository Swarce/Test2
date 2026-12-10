using Cnr.Core;
using Cnr.Services.Online.Config;

namespace Cnr.Services.Online.Common;

/// <summary>
/// The online wave's services for one server: game config, settings and the two request registries plus the match
/// hooks. The KBE listener holds one; tests build their own (synthetic config, custom handlers).
/// </summary>
public sealed class OnlineServices(GameConfig config, OnlineSettings settings, CommonRegistry common, KbeMethodRegistry methods,
                                   IReadOnlyList<IMatchHook> matchHooks)
{
    public GameConfig Config { get; } = config;
    public OnlineSettings Settings { get; } = settings;
    public CommonRegistry Common { get; } = common;
    public KbeMethodRegistry Methods { get; } = methods;
    public IReadOnlyList<IMatchHook> MatchHooks { get; } = matchHooks;

    /// <summary>This build's registrations (<see cref="OnlineHandlers"/>) over <paramref name="config"/>.</summary>
    public static OnlineServices Create(GameConfig? config = null, OnlineSettings? settings = null)
        => new(config ?? GameConfig.Empty, settings ?? new OnlineSettings(), CommonRegistry.Default(),
               new KbeMethodRegistry(OnlineHandlers.KbeMethods), OnlineHandlers.MatchHooks);

    public LoginContext LoginContext(ulong now) => new(now, Config, Settings);
}
