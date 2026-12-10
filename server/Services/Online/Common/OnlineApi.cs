using Cnr.Services.Account;

namespace Cnr.Services.Online.Common;

/// <summary>Shared plumbing of the online /api services (battle-pass, benefit, social, ugc, bytes-storage): the CommonCtx
/// of an account and the migrate-before-use step.</summary>
public static class OnlineApi
{
    /// <summary>The mutation context of <paramref name="accountId"/> over <paramref name="store"/>.</summary>
    public static CommonCtx Ctx(AccountStore store, OnlineServices online, ulong accountId)
        => new(accountId, store, store.Clock, online.Config, online.Settings);

    /// <summary>The account after its migration (an /api call can come before the world login of a fresh save).</summary>
    public static LocalAccount Migrated(AccountStore store, OnlineServices online, LocalAccount a)
    {
        if (a.Online.SchemaVersion >= OnlineMigration.Current) return a;
        Ctx(store, online, a.AccountId).Mutate(_ => false);
        return store.Get(a.AccountId) ?? a;
    }
}
