namespace Cnr.Services.Online.Rewards;

/// <summary>
/// The <c>AvatarPropsData</c> counters the server did not store before this wave (field numbers from the client's
/// descriptor). Nickname cards (2), weapon effects (8) and grade cores/stones (15/16) stay on LocalAccount where they
/// already were; badges (19) live in <see cref="Badges.BadgeState"/>, weapon modifiers (35) in
/// <see cref="Weapons.WeaponState"/>, the cosmetic id lists (28/30/33/36) in <see cref="Equip.CosmeticState"/>.
/// Every field is emitted at login only when non-default (<see cref="RewardStateContributor"/>).
/// </summary>
public sealed class PropsState
{
    public uint DoubleRewardCards { get; set; }                                     // 1
    public Dictionary<uint, TryCard> TryCards { get; set; } = new();                // 3 weaponId -> {level, expire}
    public Dictionary<uint, CutCard> CutCards { get; set; } = new();                // 4 weaponId -> {cut, expire}
    public uint WeaponDebris { get; set; }                                          // 5 (PropsType 17)
    public uint ArmorDebris { get; set; }                                           // 6 (18)
    public uint SkinDebris { get; set; }                                            // 7 (19)
    public Dictionary<uint, uint> ArmorEffects { get; set; } = new();               // 9 (22)
    public Dictionary<uint, uint> ArmorInlayCards { get; set; } = new();            // 10 cardId -> count (23)
    public Dictionary<uint, uint> WeaponInlayCards { get; set; } = new();           // 11 cardId -> count (30)
    public uint WeaponInlayDebris { get; set; }                                     // 12 (27)
    public Dictionary<uint, uint> WeaponSkinDebris { get; set; } = new();           // 13 itemId -> count (26)
    public Dictionary<uint, uint> SystemWeaponDebris { get; set; } = new();         // 14 itemId -> count (29)
    public Dictionary<uint, uint> WeaponComponents { get; set; } = new();           // 17 grade -> count (33)
    public uint CommemorativeCoins { get; set; }                                    // 18 (45)
    public uint MonsterFactors { get; set; }                                        // 20 (55)
    public Dictionary<uint, uint> FlyEffectDebris { get; set; } = new();            // 21 (57)
    public Dictionary<uint, uint> CharacterItemDebris { get; set; } = new();        // 22 (56)
    public uint GiftboxInBank { get; set; }                                         // 29 (72)
    public Dictionary<uint, bool> NewArmorInlayCards { get; set; } = new();         // 31 cardId -> "new" flag (23)
    public Dictionary<uint, uint> DefenseModules { get; set; } = new();             // 32 moduleId -> level (77)
    public int Coupons { get; set; }                                                // 34 (83), int32 on the wire
}

/// <summary>A weapon try card (AvatarPropsData.weaponTryCards value: WeaponTryCard{1 level, 2 expire uint64}).</summary>
public sealed class TryCard
{
    public uint Level { get; set; }
    public ulong Expire { get; set; }
}

/// <summary>A weapon cut (discount) card (WeaponCutCard{1 cut float, 2 expire uint64}).</summary>
public sealed class CutCard
{
    public float Cut { get; set; }
    public ulong Expire { get; set; }
}
