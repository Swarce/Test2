namespace Cnr.Services.Online.Equip;

/// <summary>
/// Equipped cosmetics and armor plans (EquippedData fields 3, 4 and 10-27, online-full.md §3.1). 0 / empty = nothing
/// equipped (omitted at login). Filled by the equip feature.
/// </summary>
public sealed class EquipState
{
    public uint SkinId { get; set; }                         // EquippedData 3 (one item)
    public bool SkinIsSystem { get; set; } = true;
    public uint TexturePkgId { get; set; }                   // 4
    public uint PlayerBadgeId { get; set; }                  // 10
    public uint MonsterBadgeId { get; set; }                 // 11
    public uint SurvivalStrategyToolId { get; set; }         // 12
    public uint SurvivalGuardId { get; set; }                // 13
    public uint SurvivalGliderId { get; set; }               // 14
    public uint SurvivalDiveEffectId { get; set; }           // 15
    public uint SprayId { get; set; }                        // 16
    public List<EquippedRef> Weapons2 { get; set; } = [];    // 17 EquippedList
    public uint ArmorPlanInUse { get; set; }                 // 18 (0 = stored none; emitted as 1)
    public List<ArmorPlan> ArmorPlans { get; set; } = [new(), new()]; // 19 (always 2 entries on the wire)
    public uint HunterItemId { get; set; }                   // 20
    public uint BackgroundFrameId { get; set; }              // 21
    public List<uint> HonorMedals { get; set; } = [];        // 22 (the request list, in order)
    public Dictionary<uint, EquippedRef> ArmorInlayCards { get; set; } = new();   // 23 armorType -> card
    public Dictionary<uint, EquippedRef> DefenseModules { get; set; } = new();    // 24 armorType -> module
    public uint EntranceEffectId { get; set; }               // 25
    public uint KillIconId { get; set; }                     // 26
    public List<uint> HiddenArmorTypes { get; set; } = [];   // 27
    /// <summary>Strategy tool id -> equipped tool skin (SurvivalModeProps.strategyTools[tool].skinId, StrategyTool 2).</summary>
    public Dictionary<uint, uint> ToolSkins { get; set; } = new();
    /// <summary>Custom (UGC) armor id -> ArmorType, from reqActiveCustomArmorNew (utype 70); resolves a custom armor's slot
    /// in EquipPlannedArmorRequest (system armors use the system_armor table).</summary>
    public Dictionary<uint, uint> CustomArmorTypes { get; set; } = new();
    /// <summary>System armor id -> attributes changed by reforge / save / inlay / exchange (<see cref="ArmorReforge"/>);
    /// an absent armor has its initial attributes.</summary>
    public Dictionary<uint, ArmorAttributes> SystemArmorAttributes { get; set; } = new();
}

/// <summary>An EquippedItem{1 id, 2 isSystem}.</summary>
public sealed class EquippedRef
{
    public uint Id { get; set; }
    public bool IsSystem { get; set; } = true;
}

/// <summary>One armor plan: armorType -> equipped armor (EquippedMap).</summary>
public sealed class ArmorPlan
{
    public Dictionary<uint, EquippedRef> Slots { get; set; } = new();
}
