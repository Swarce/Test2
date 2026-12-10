using Cnr.Services.Account;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Config;

namespace Cnr.Services.Online.Weapons;

/// <summary>
/// Small numeric constants of the weapon features (transcribed from client code or INFERRED where the client has none,
/// as marked) and the pools derived from the player's own config at runtime.
/// </summary>
public static class WeaponTables
{
    /// <summary>
    /// The weapon-skin chest pools A..D (chestNum 0..3): the client's static <c>SlotUIModel.WeaponSkinSlotA..D</c> lists
    /// (14 skin ids each, SlotUIModel .cctor 0x3EE816C). Used only when the runtime system_weapon_skin table has no
    /// <c>source == "ChestOnly#N"</c> rows (the two agree on 18.6.0).
    /// </summary>
    public static readonly uint[][] SkinChestFallback =
    [
        [552, 62, 34, 814, 44, 864, 23, 813, 43, 863, 32, 812, 42, 862],
        [224, 114, 804, 822, 514, 442, 803, 513, 113, 123, 802, 512, 112, 122],
        [234, 443, 64, 244, 204, 314, 203, 223, 103, 213, 202, 222, 102, 212],
        [4522, 4172, 1944, 1634, 1623, 1652, 233, 413, 313, 303, 232, 412, 312, 302],
    ];

    /// <summary>Add <paramref name="n"/> to the relation value of <paramref name="weapon"/> (the client's
    /// AddSystemWeaponRelationValue / SetSystemWeaponRelationValue): only weapons that have relations, clamped at their
    /// highest threshold. Returns the new total, or null when the weapon has no relations (nothing stored).</summary>
    public static uint? AddRelation(OnlineState o, GameConfig cfg, uint weapon, uint n)
    {
        if (!cfg.SystemWeapons.TryGetValue(weapon, out var row) || row.MaxRelationValue == 0) return null;
        var rel = o.Weapons.Relations.GetValueOrDefault(weapon) ?? new WeaponRelation();
        rel.Value = (uint)Math.Min((ulong)rel.Value + n, row.MaxRelationValue);
        o.Weapons.Relations[weapon] = rel;
        return rel.Value;
    }

    /// <summary>The pool of skin chest <paramref name="chest"/> (0..3): runtime ChestOnly#(chest+1) rows, else the client list.</summary>
    public static IReadOnlyList<uint> SkinChestPool(GameConfig cfg, uint chest)
    {
        if (chest >= SkinChestFallback.Length) return [];
        string source = $"ChestOnly#{chest + 1}";
        var ids = cfg.WeaponSkins.Values.Where(r => r.Source == source).Select(r => r.Id).OrderBy(x => x).ToList();
        return ids.Count > 0 ? ids : SkinChestFallback[chest];
    }

    /// <summary>Draw weight of a skin of <paramref name="grade"/> in a skin chest (INFERRED: the odds panel text lives in a
    /// prefab; lower grades are more common). Grade 0 (unknown) weighs like a middle grade.</summary>
    public static int SkinGradeWeight(uint grade) => grade switch { 1 => 40, 2 => 30, 3 => 18, 4 => 9, 5 => 3, 6 => 1, _ => 20 };

    /// <summary>Weapon debris for a duplicate skin of <paramref name="grade"/> (INFERRED: D 10, C 20, B 40, A 80, S 160, SS 320).</summary>
    public static uint SkinDuplicateDebris(uint grade) => grade switch { 2 => 20, 3 => 40, 4 => 80, 5 => 160, 6 => 320, _ => 10 };

    /// <summary>Inlay-card debris per destroyed card of <paramref name="grade"/> (INFERRED: D 1, C 2, B 5, A 10, S 20, SS 40).</summary>
    public static uint CardDebris(uint grade) => grade switch { 2 => 2, 3 => 5, 4 => 10, 5 => 20, 6 => 40, _ => 1 };

    /// <summary>Draw weight of an inlay card of <paramref name="grade"/> in the card chest (INFERRED).</summary>
    public static int CardGradeWeight(uint grade) => grade switch { 1 => 50, 2 => 30, 3 => 15, 4 => 4, 5 => 1, 6 => 1, _ => 20 };

    /// <summary>Inlay debris one reqExchangeWeaponInlayDebrisForCards costs (INFERRED: no client constant).</summary>
    public const uint CardExchangeCost = 50;

    /// <summary>Weapon types the rebuild modifiers are counted by (WeaponType enum 1..18 of the client's descriptor).</summary>
    public const uint FirstWeaponType = 1, LastWeaponType = 18;

    /// <summary>WeaponType.Sniper and the weapon whose Clip cannot be rebuilt (CheckInvalidAttribute, INFERRED from the
    /// client's warehouse check).</summary>
    public const uint WeaponTypeSniper = 3, NoClipWeapon = 283;
    /// <summary>PropertyType draw range of a rebuild (ReloadTime 1 .. Arp 8; 0 means "nothing pending").</summary>
    public const uint FirstProperty = 1, LastProperty = 8, PropertyAccuracy = 2, PropertyClip = 5;

    /// <summary>reqExchangeSystemWeaponComponent rates (INFERRED from the exchange window's labels): component grade ->
    /// (grade stones, Grade_A cores, Grade_S cores) per component. Grade_A (4): 120 / 12 / 6; Grade_S (5): 300 / 30 / 15.</summary>
    public static (uint Stones, uint CoreA, uint CoreS)? ComponentRate(uint componentGrade) => componentGrade switch
    {
        4 => (120, 12, 6),
        5 => (300, 30, 15),
        _ => null,
    };

    /// <summary>Inlay-card slots per weapon grade (WeaponInlayCardConfigManager::GetMaxWeaponInlayCardSlots: 1,1,2,2,2 for
    /// grades 2..6; 0 below).</summary>
    public static int InlaySlots(uint grade) => grade switch { >= 4 => 2, 2 or 3 => 1, _ => 0 };

    /// <summary>(defaultGrade, minLevel) of a weapon: the runtime system_weapon row, else the build-time table.</summary>
    public static (uint grade, uint level) Info(GameConfig cfg, uint weaponId) => Kbe.WeaponGrades.For(cfg, weaponId);
}

/// <summary>
/// Weapon-rebuild modifier top-up (online-full.md §1.6, setting <c>RebuildModifierTopUp</c>, default 99): once per UTC day each
/// WeaponType's count is raised to the setting (never lowered), so the rebuild tab is usable in single player (the only
/// other source is a coupon pack). Runs with every migration call; idempotent by <see cref="WeaponState.ModifierTopUpDay"/>.
/// </summary>
public sealed class ModifierTopUpSeeder : IOnlineSeeder
{
    public bool Seed(LocalAccount a, DateTimeOffset now, Cnr.Core.OnlineSettings settings)
    {
        uint topUp = settings.RebuildModifierTopUp;
        var w = a.Online.Weapons;
        ulong day = Periods.DayStart(Periods.Unix(now));
        if (topUp == 0 || w.ModifierTopUpDay == day) return false;
        w.ModifierTopUpDay = day;
        for (uint t = WeaponTables.FirstWeaponType; t <= WeaponTables.LastWeaponType; t++)
            if (w.Modifiers.GetValueOrDefault(t) < topUp) w.Modifiers[t] = topUp;
        return true;
    }
}
