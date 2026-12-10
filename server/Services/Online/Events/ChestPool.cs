using Cnr.Services.Account;
using Cnr.Services.Online.Benefit;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Config;
using Cnr.Services.Online.Rewards;

namespace Cnr.Services.Online.Events;

/// <summary>
/// Weighted draws for the chests and gachas of the events group. A pool is a list of candidate rewards (a client-baked
/// preview list when its generated partial exists, else an authored fallback over the config tables and materials).
/// Unique items the account already owns weigh <see cref="OwnedWeight"/> instead of <see cref="BaseWeight"/>, so
/// duplicates are rare (INFERRED: the real odds are server-side and unknown). Draws use the per-account RNG inside the
/// store lock. Entries a baked table could not recover (itemId 0 for an item type) are skipped; num 0 counts as 1.
/// </summary>
public static class ChestPool
{
    public const int BaseWeight = 10, OwnedWeight = 1;

    /// <summary>The basic chest (home "Treasure" chest, CommonSlots): the client's own preview list, else the fallback.</summary>
    public static List<Reward> Basic(GameConfig cfg) => Usable(BasicChest.Items) is { Count: > 0 } l ? l : Fallback(cfg);

    /// <summary>The COCGacha (light event) pool: the partially recovered preview list, else the fallback.</summary>
    public static List<Reward> CocGachaPool(GameConfig cfg) => Usable(CocGacha.Items) is { Count: > 0 } l ? l : Fallback(cfg);

    /// <summary>Recovered entries of a baked list (copies, nums normalized).</summary>
    public static List<Reward> Usable(IEnumerable<Reward> items)
        => items.Where(r => r.Type != 0 && !(Grants.NeedsItemId(r.Type) && r.ItemId == 0)).Select(Grants.Normalized).ToList();

    /// <summary>
    /// The authored fallback pool (no baked list): the config's weapons, armors, sprays and armor cards (each at most
    /// <see cref="FallbackPerFamily"/>, lowest ids first) plus grade stones x500, Grade_A cores x5 and Grade_S cores x2.
    /// With no config it is the three materials alone.
    /// </summary>
    public static List<Reward> Fallback(GameConfig cfg)
    {
        var l = new List<Reward>
        {
            new(RewardEngine.WeaponGradeStone, 500),
            new(RewardEngine.WeaponGradeCore, 5, 4),
            new(RewardEngine.WeaponGradeCore, 2, 5),
        };
        l.AddRange(cfg.SystemWeapons.Keys.OrderBy(x => x).Take(FallbackPerFamily).Select(id => new Reward(RewardEngine.Weapon, 1, id, 1)));
        l.AddRange(cfg.SystemArmors.Keys.OrderBy(x => x).Take(FallbackPerFamily).Select(id => new Reward(RewardEngine.Armor, 1, id)));
        l.AddRange(cfg.Ids(CosmeticTable.Sprays).Select(r => r.Id).OrderBy(x => x).Take(FallbackPerFamily).Select(id => new Reward(RewardEngine.Spray, 1, id)));
        l.AddRange(cfg.ArmorInlays.Keys.OrderBy(x => x).Take(FallbackPerFamily).Select(id => new Reward(RewardEngine.ArmorInlayCard, 1, id)));
        return l;
    }

    public const int FallbackPerFamily = 30;

    /// <summary><paramref name="count"/> weighted draws from <paramref name="pool"/>: (reward copy, index in the pool).
    /// Owned unique items (including ones drawn earlier in the same call) weigh less.</summary>
    public static List<(Reward Reward, int Index)> Draw(LocalAccount a, IReadOnlyList<Reward> pool, int count)
    {
        var picks = new List<(Reward, int)>();
        if (pool.Count == 0) return picks;
        var drawn = new HashSet<(uint, uint)>();
        for (int n = 0; n < count; n++)
        {
            var weights = pool.Select(r => Grants.IsOwned(a, r) || (IsUnique(r) && drawn.Contains((r.Type, r.ItemId))) ? OwnedWeight : BaseWeight).ToList();
            int i = AccountRng.Weighted(a.Online, weights);
            if (i < 0) i = 0;
            var r = pool[i].Copy();
            if (IsUnique(r)) drawn.Add((r.Type, r.ItemId));
            picks.Add((r, i));
        }
        return picks;
    }

    private static bool IsUnique(Reward r) => r.Type is RewardEngine.Weapon or RewardEngine.Skin or RewardEngine.Armor
        or RewardEngine.WeaponSkin or RewardEngine.FlyEffect or RewardEngine.Spray or RewardEngine.MonsterSkin;
}
