namespace Cnr.Services.Online.Equip;

/// <summary>
/// Cosmetic families granted through rewards (persisted grants; the ownership seed derived from the config tables at
/// login is NOT stored, online-full.md §3.1). User icon frames (36) and chat bubbles (39) are kept in the existing
/// LocalAccount.UserIconFrames / ChatBubbles lists instead, so AvatarData fields 16 / 18 stay one canonical list.
/// </summary>
public sealed class CosmeticState
{
    public List<uint> ChatPhizs { get; set; } = [];          // PropsType 42 -> AvatarData 19
    public List<uint> HunterItems { get; set; } = [];        // 73 -> AvatarData 33
    public List<uint> BackgroundFrames { get; set; } = [];   // 74 -> AvatarData 34
    public List<uint> MonsterSkins { get; set; } = [];       // 81 -> AvatarData 37
    public List<uint> SystemMoulds { get; set; } = [];       // KBE 74 / ActiveSystemMould -> AvatarData 11
    public List<uint> Sprays { get; set; } = [];             // 70 -> props 28
    public List<uint> HonorMedals { get; set; } = [];        // 76 -> props 30
    public List<uint> EntranceEffects { get; set; } = [];    // 80 -> props 33
    public List<uint> KillIcons { get; set; } = [];          // 85 -> props 36
    public List<uint> SurvivalToolSkins { get; set; } = [];  // 61 -> SurvivalModeProps.strategyToolSkins (2)
}
