using Cnr.Core;

namespace Cnr.Services.Online.Common;

/// <summary>
/// Fault isolation for the login path (review LOGIN-1 / F2 / RT-1). Every online feature hook that runs at login (login
/// push sources, AvatarData / LoginExtraData contributors, migration seeders) goes through <see cref="Run"/>: an exception
/// is logged and only that feature is skipped, so the device-confirmed base login (AvatarData base bytes, the -105
/// guild-init release, the weapon replay) never depends on new feature code or on a feature's persisted state.
/// </summary>
public static class FeatureGuard
{
    /// <summary>Run <paramref name="action"/>; true on success, false (logged) when it threw.</summary>
    public static bool Run(string what, Action action)
    {
        try { action(); return true; }
        catch (Exception e)
        {
            Log.Warn("online", $"{what} failed and was skipped: {e.GetType().Name}: {e.Message}");
            return false;
        }
    }

    /// <summary>Run <paramref name="f"/>; its result, or <paramref name="fallback"/> (logged) when it threw.</summary>
    public static T Run<T>(string what, Func<T> f, T fallback)
    {
        T result = fallback;
        return Run(what, () => result = f()) ? result : fallback;
    }

    /// <summary>A short name for a feature hook in the log (its type name).</summary>
    public static string Name(object hook) => hook.GetType().Name;
}
