using Cnr.Core;
using Cnr.Services.Account;
using Cnr.Services.Online.Notify;

namespace Cnr.Services.Online.Common;

/// <summary>
/// A feature's one-time seed (homeland space, welcome mail, ...). Run at every migration call; each seeder must be
/// idempotent by its own flag (e.g. HomelandState.HasGenerated, MailState.SeededKeys), so a seeder added by a later
/// build also reaches accounts that were migrated before it existed. Returns true when it changed the account.
/// </summary>
public interface IOnlineSeeder
{
    bool Seed(LocalAccount a, DateTimeOffset now, OnlineSettings settings);
}

/// <summary>
/// Brings <c>LocalAccount.Online</c> to the current schema (online-full.md §1.1). Called under the store lock at the world login
/// (AccountStore.ForWorld) and before every online handler (CommonCtx.Mutate). Idempotent: a migrated account is left
/// untouched (only the seeders' own checks run). <c>AccountFile.Version</c> stays 1: the file shape is additive.
/// </summary>
public static class OnlineMigration
{
    /// <summary>The schema this build writes.</summary>
    public const int Current = 1;

    /// <summary>Feature seeders, in order. Each feature step appends ONE line here.</summary>
    public static readonly List<IOnlineSeeder> Seeders =
    [
        new Weapons.ModifierTopUpSeeder(),
        new Events.EventDailySeeder(),
        new BattlePass.BattlePassSeeder(),
        new Homeland.HomelandSeeder(),
        new Mail.WelcomeMailSeeder(),
        new Guild.GuildDailySeeder(),
    ];

    /// <summary>Run <paramref name="change"/> on the live account under the store lock, after bringing its online state to
    /// the current schema; persisted when either changed something. Returns false only for an unknown account. The
    /// single body behind <see cref="CommonCtx.Mutate"/>, <see cref="KbeMethodCtx.Mutate"/> and
    /// <see cref="MatchCtx.Mutate"/>.</summary>
    public static bool MigrateAndMutate(AccountStore store, ulong accountId, IClock clock, OnlineSettings settings, Func<LocalAccount, bool> change)
    {
        var now = clock.Now;
        return store.MutateIf(accountId, a => Run(a, now, settings) | change(a));
    }

    /// <summary>Migrate <paramref name="a"/>; true when anything changed (the caller saves).</summary>
    public static bool Run(LocalAccount a, DateTimeOffset now, OnlineSettings settings)
    {
        var o = a.Online ??= new OnlineState();
        bool changed = false;
        if (o.SchemaVersion < 1)
        {
            // v0 -> v1: the per-account RNG, the feature epoch (event windows, weekly retain, battle-pass season), the
            // weekly-retain origin, the battle-pass starting state and the coupon balance (the offline payment rail).
            ulong t = Periods.Unix(now);
            if (o.RngSeed == 0) o.RngSeed = AccountRng.SeedFor(a.AvatarId, a.CreateTime);
            if (o.FeatureEpoch == 0) o.FeatureEpoch = Periods.WeekStart(t);
            if (o.Benefit.RetainStart == 0) o.Benefit.RetainStart = Periods.DayStart(t);
            if (o.BattlePass.Exp == 0) o.BattlePass.Exp = settings.BattlePassStartExp;
            o.BattlePass.GoldenUnlocked |= settings.BattlePassPremium;
            if (o.Props.Coupons < settings.StartingCoupons) o.Props.Coupons = settings.StartingCoupons;
            o.SchemaVersion = 1;
            changed = true;
        }
        // Each seeder is isolated (review LOGIN-1): one that throws is logged and skipped, so the world login and every
        // online handler still go on (the seeder retries at the next call, by its own idempotency flag).
        foreach (var s in Seeders)
            changed |= FeatureGuard.Run($"online seeder {FeatureGuard.Name(s)}", () => s.Seed(a, now, settings), false);
        return changed;
    }

    /// <summary>
    /// Per-login upkeep (world login only, after <see cref="Run"/>): refill the coupon balance to the starting value when
    /// it fell below the threshold (it never reaches 0, online-full.md §0), and roll the feature epoch forward once its
    /// one-year window has passed. True when anything changed.
    /// </summary>
    public static bool Login(LocalAccount a, DateTimeOffset now, OnlineSettings settings)
    {
        var o = a.Online;
        bool changed = false;
        if (o.Props.Coupons < settings.CouponRefillBelow && o.Props.Coupons < settings.StartingCoupons)
        {
            o.Props.Coupons = settings.StartingCoupons;
            changed = true;
        }
        changed |= FeatureGuard.Run("online epoch roll", () => ServerSwitchesBuilder.RollEpoch(o, Periods.Unix(now)), false);
        return changed;
    }
}
