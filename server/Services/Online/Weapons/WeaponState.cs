namespace Cnr.Services.Online.Weapons;

/// <summary>Weapon progression the reward engine and the weapon feature persist (online-full.md §3.2).</summary>
public sealed class WeaponState
{
    /// <summary>weaponId -> owned nameplate serial numbers (AvatarData 31 SystemWeaponPlates{1 numbers}).</summary>
    public Dictionary<uint, List<uint>> Plates { get; set; } = new();

    /// <summary>weaponId -> equipped nameplate number (WeaponExtraData 5 plateNumber).</summary>
    public Dictionary<uint, uint> EquippedPlate { get; set; } = new();

    /// <summary>weaponId -> relation value and received reward levels (AvatarData 38 SystemWeaponRelationData).</summary>
    public Dictionary<uint, WeaponRelation> Relations { get; set; } = new();

    /// <summary>WeaponType -> rebuild modifiers owned (AvatarPropsData 35).</summary>
    public Dictionary<uint, uint> Modifiers { get; set; } = new();

    /// <summary>weaponId -> rebuild record (AvatarData 39 SystemWeaponModifiedRecord).</summary>
    public Dictionary<uint, WeaponModifiedRecord> ModifiedRecords { get; set; } = new();

    /// <summary>monsterId -> mutation-monster data (AvatarData 25 MutationMonsterData{2 retrofitPoints, 3 skinId}).</summary>
    public Dictionary<uint, MonsterInfo> Monsters { get; set; } = new();

    /// <summary>UTC day of the last rebuild-modifier top-up (<see cref="ModifierTopUpSeeder"/>); 0 = never.</summary>
    public ulong ModifierTopUpDay { get; set; }
}

/// <summary>MutationMonsterData{1 proficiency, 2 retrofitPoints map&lt;u32,u32&gt;, 3 skinId}.</summary>
public sealed class MonsterInfo
{
    public uint Proficiency { get; set; }
    public Dictionary<uint, uint> RetrofitPoints { get; set; } = new();
    public uint SkinId { get; set; }
}

public sealed class WeaponRelation
{
    public uint Value { get; set; }
    public List<uint> Received { get; set; } = [];
}

/// <summary>SystemWeaponModifiedRecord{1 properties map&lt;PropertyType, int32&gt;, 2 waiting_add, 3 waiting_sub}.</summary>
public sealed class WeaponModifiedRecord
{
    public Dictionary<uint, int> Properties { get; set; } = new();
    public uint WaitingAdd { get; set; }
    public uint WaitingSub { get; set; }
}
