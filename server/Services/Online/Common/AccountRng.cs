namespace Cnr.Services.Online.Common;

/// <summary>
/// Per-account deterministic randomness: SplitMix64(seed + counter++). The seed is set once at migration and the
/// counter is persisted with the account, so a roll is never replayed by a relogin and tests can fix the seed. Call
/// only inside the store lock (the counter is part of the account state). Used by chests, gachas, fishing, prayers,
/// weapon rebuild draws, battle-pass task picks and special offers.
/// </summary>
public static class AccountRng
{
    /// <summary>The SplitMix64 output for <paramref name="x"/> (Steele, Lea, Flood 2014).</summary>
    public static ulong Mix(ulong x)
    {
        x += 0x9E3779B97F4A7C15UL;
        x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
        x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
        return x ^ (x >> 31);
    }

    /// <summary>The next 64 random bits for this account; advances the persisted counter.</summary>
    public static ulong Next(OnlineState s) => Mix(s.RngSeed + s.RngCounter++);

    /// <summary>Uniform in [0, <paramref name="n"/>) (0 when n is 0). Rejection sampling, so no modulo bias.</summary>
    public static uint Below(OnlineState s, uint n)
    {
        if (n <= 1) return 0;
        ulong limit = ulong.MaxValue - ulong.MaxValue % n;
        ulong r;
        do r = Next(s); while (r >= limit);
        return (uint)(r % n);
    }

    /// <summary>Uniform in [<paramref name="min"/>, <paramref name="max"/>] (inclusive; swapped when reversed).</summary>
    public static uint Range(OnlineState s, uint min, uint max)
    {
        if (max < min) (min, max) = (max, min);
        return min + Below(s, max - min + 1);
    }

    /// <summary>Index of a weighted pick (weights &lt;= 0 never chosen); -1 when no weight is positive.</summary>
    public static int Weighted(OnlineState s, IReadOnlyList<int> weights)
    {
        long total = 0;
        foreach (var w in weights) if (w > 0) total += w;
        if (total <= 0) return -1;
        long r = (long)(Next(s) % (ulong)total);
        for (int i = 0; i < weights.Count; i++)
        {
            if (weights[i] <= 0) continue;
            if (r < weights[i]) return i;
            r -= weights[i];
        }
        return weights.Count - 1;
    }

    /// <summary>The seed a migration gives an account: a hash of its avatar id and creation time.</summary>
    public static ulong SeedFor(ulong avatarId, ulong createTime) => Mix(Mix(avatarId) ^ createTime);

    /// <summary>The stable 16-hex per-account token sent as KBE property 14 <c>secret</c> (the Photon UGC download path
    /// aborts on an empty one). Derived from the avatar id alone, not stored, so every login sends the same value.</summary>
    public static string Secret(ulong avatarId) => Mix(Mix(avatarId) ^ 0x5EC2E7UL).ToString("x16");
}
