namespace Cnr.Services.Kbe;

/// <summary>
/// Per-weapon config needed to hand a freshly-owned system weapon to the client the way its own buy handler
/// does: the weapon's <c>defaultGrade</c> (a GradeType; 0 = Grade_Empty, which the inventory treats as
/// not-owned) and its minimum level (<c>GetSystemWeaponMinLv</c>). The table is GAME CONFIG, so it is not
/// committed: a build step extracts it from the player's own copy (the <c>system_weapon</c> config asset) into
/// the generated, git-ignored <c>WeaponGrades.g.cs</c>, which fills <see cref="Table"/> via the partial
/// <see cref="Load"/>. When the generated file is absent (e.g. a plain checkout with no game copy), the table is
/// empty and <see cref="For"/> falls back to a valid lowest grade so the build still compiles and runs.
/// </summary>
public static partial class WeaponGrades
{
    // Grade_D (1) + level 1: a valid, owned, lowest-grade weapon. Only used for an id missing from the table.
    private const uint FallbackGrade = 1;
    private const uint FallbackLevel = 1;

    /// <summary>weaponId -> (defaultGrade, minLevel). Filled by the generated partial, else empty.</summary>
    public static readonly Dictionary<uint, (uint Grade, uint Level)> Table = BuildTable();

    private static Dictionary<uint, (uint, uint)> BuildTable()
    {
        var t = new Dictionary<uint, (uint, uint)>();
        Load(t);
        return t;
    }

    // Implemented by the generated WeaponGrades.g.cs; a no-op when that file is absent.
    static partial void Load(Dictionary<uint, (uint, uint)> t);

    /// <summary>The (grade, level) from the runtime game config (the player's own system_weapon: defaultGrade, lowest
    /// lvInfos level) when it has the weapon, else from the build-time table / fallback (<see cref="For(uint)"/>). With an
    /// empty config this is exactly <see cref="For(uint)"/>.</summary>
    public static (uint grade, uint level) For(Online.Config.GameConfig cfg, uint weaponId) => For(cfg.SystemWeapons, weaponId);

    /// <summary>As above from an already-loaded system_weapon table.</summary>
    public static (uint grade, uint level) For(IReadOnlyDictionary<uint, Online.Config.SystemWeaponRow> table, uint weaponId)
    {
        if (table.TryGetValue(weaponId, out var row) && row.DefaultGrade != 0)
            return (row.DefaultGrade, Math.Max(row.MinLv, 1));
        return For(weaponId);
    }

    /// <summary>The (grade, level) to stamp on a newly-owned weapon, from config or the fallback.</summary>
    public static (uint grade, uint level) For(uint weaponId)
        => Table.TryGetValue(weaponId, out var v) ? v : (FallbackGrade, FallbackLevel);
}
