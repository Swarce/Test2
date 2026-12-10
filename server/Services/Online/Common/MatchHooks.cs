using Cnr.Core;
using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Config;

namespace Cnr.Services.Online.Common;

/// <summary>
/// Extension point in the CompetitionResult case (design §2.4 "match hook"): called once per NEWLY recorded match
/// (resends excluded), after the CommonResponse and the alias 42 onModeAchievementUpdate push. A hook updates its
/// counters under the store lock (<see cref="MatchCtx.Mutate"/>) and returns the pushes to send (CommonNotify /
/// TaskNotify / props notifies), in order. Battle-pass tasks, game battle counter, elite key 4, achievement tasks and
/// special-boss daily items plug in here.
/// </summary>
public interface IMatchHook
{
    List<KbePush> OnMatchRecorded(MatchCtx ctx, ResultCodec.MatchResult match);
}

public sealed record MatchCtx(ulong AccountId, AccountStore Store, IClock Clock, GameConfig Config, OnlineSettings Settings)
{
    public ulong UnixNow => Periods.Unix(Clock.Now);

    /// <summary>As <see cref="CommonCtx.Mutate"/>.</summary>
    public bool Mutate(Func<LocalAccount, bool> change)
    {
        var now = Clock.Now;
        var settings = Settings;
        return Store.MutateIf(AccountId, a => OnlineMigration.Run(a, now, settings) | change(a));
    }
}
