using Cnr.Services.Online.Rewards;

namespace Cnr.Services.Online.Config;

// Client-baked tables (in the game's code, not in a TextAsset; design §1.6 "Generated partials"). They are GAME DATA,
// so they are never committed: tools/gen_baked_tables.py writes git-ignored *.g.cs partials next to this file from the
// research extractors' output of the player's own copy (scripts/build.sh runs it when CNR_BAKED is set). Each generated
// partial implements its class's Load; without it the table is empty and every consumer uses its documented fallback.
// The Reward objects are shared: copy them (Reward.Copy) before handing them to the reward engine or a reply.

/// <summary>Battle-pass tier rewards per season (the client's LocallyInitTempConfigs tables): season -> max level and,
/// per BattlePassRewardType (Silver 1, Golden 2) and level, the rewards.</summary>
public static partial class BattlePassTiers
{
    public sealed record Season(uint Id, uint MaxLevel, IReadOnlyDictionary<(uint Type, uint Level), IReadOnlyList<Reward>> Tiers);

    public static IReadOnlyDictionary<uint, Season> Seasons { get; } = Build();
    public static bool IsAvailable => Seasons.Count > 0;

    /// <summary>Copies of the rewards of one tier; empty when the season or tier is unknown.</summary>
    public static List<Reward> Rewards(uint season, uint type, uint level) =>
        Seasons.TryGetValue(season, out var s) && s.Tiers.TryGetValue((type, level), out var r) ? r.Select(x => x.Copy()).ToList() : [];

    public sealed class Builder
    {
        internal readonly Dictionary<uint, uint> MaxLevels = new();
        internal readonly Dictionary<uint, Dictionary<(uint, uint), List<Reward>>> Tiers = new();
        public void Season(uint season, uint maxLevel) { MaxLevels[season] = maxLevel; Tiers.TryAdd(season, new()); }
        public void Tier(uint season, uint type, uint level, uint t, uint num, uint itemId, uint limit, uint lv)
        {
            if (!Tiers.TryGetValue(season, out var s)) Tiers[season] = s = new();
            if (!s.TryGetValue((type, level), out var list)) s[(type, level)] = list = [];
            list.Add(Baked.R(t, num, itemId, limit, lv));
        }
    }

    private static Dictionary<uint, Season> Build()
    {
        var b = new Builder();
        Load(b);
        return b.Tiers.ToDictionary(kv => kv.Key, kv => new Season(kv.Key, b.MaxLevels.GetValueOrDefault(kv.Key),
            kv.Value.ToDictionary(t => t.Key, t => (IReadOnlyList<Reward>)t.Value)));
    }

    static partial void Load(Builder b);
}

/// <summary>Newbie level rewards (the client's NewbieGiftPacks tables): config version -> level -> rewards.</summary>
public static partial class NewbieRewards
{
    public static IReadOnlyDictionary<uint, IReadOnlyDictionary<uint, IReadOnlyList<Reward>>> Versions { get; } = Build();
    public static bool IsAvailable => Versions.Count > 0;

    /// <summary>Copies of one level's rewards; empty when unknown.</summary>
    public static List<Reward> Rewards(uint version, uint level) =>
        Versions.TryGetValue(version, out var v) && v.TryGetValue(level, out var r) ? r.Select(x => x.Copy()).ToList() : [];

    public sealed class Builder
    {
        internal readonly Dictionary<uint, Dictionary<uint, List<Reward>>> Data = new();
        public void Add(uint version, uint level, uint t, uint num, uint itemId, uint limit, uint lv)
        {
            if (!Data.TryGetValue(version, out var v)) Data[version] = v = new();
            if (!v.TryGetValue(level, out var list)) v[level] = list = [];
            list.Add(Baked.R(t, num, itemId, limit, lv));
        }
    }

    private static Dictionary<uint, IReadOnlyDictionary<uint, IReadOnlyList<Reward>>> Build()
    {
        var b = new Builder();
        Load(b);
        return b.Data.ToDictionary(kv => kv.Key,
            kv => (IReadOnlyDictionary<uint, IReadOnlyList<Reward>>)kv.Value.ToDictionary(l => l.Key, l => (IReadOnlyList<Reward>)l.Value));
    }

    static partial void Load(Builder b);
}

/// <summary>Weekly-retain (7-day) rewards (the client's WeeklyRetainConfig): stage key (e.g. "firstStage[0]") -> day
/// 0..6 -> PriorityReward groups (per group the client grants the first reward not yet owned).</summary>
public static partial class WeeklyRetain
{
    public static IReadOnlyDictionary<string, IReadOnlyList<IReadOnlyList<IReadOnlyList<Reward>>>> Stages { get; } = Build();
    public static bool IsAvailable => Stages.Count > 0;

    /// <summary>The groups of one day (shared objects: copy before granting); empty when unknown.</summary>
    public static IReadOnlyList<IReadOnlyList<Reward>> Day(string stage, int day) =>
        Stages.TryGetValue(stage, out var s) && day >= 0 && day < s.Count ? s[day] : [];

    public sealed class Builder
    {
        internal readonly Dictionary<string, List<List<List<Reward>>>> Data = new(StringComparer.Ordinal);
        public void Add(string stage, int day, int group, uint t, uint num, uint itemId, uint limit, uint lv)
        {
            if (!Data.TryGetValue(stage, out var s)) Data[stage] = s = [];
            while (s.Count <= day) s.Add([]);
            while (s[day].Count <= group) s[day].Add([]);
            s[day][group].Add(Baked.R(t, num, itemId, limit, lv));
        }
    }

    private static Dictionary<string, IReadOnlyList<IReadOnlyList<IReadOnlyList<Reward>>>> Build()
    {
        var b = new Builder();
        Load(b);
        return b.Data.ToDictionary(kv => kv.Key,
            kv => (IReadOnlyList<IReadOnlyList<IReadOnlyList<Reward>>>)kv.Value.Select(d => (IReadOnlyList<IReadOnlyList<Reward>>)d.Select(g => (IReadOnlyList<Reward>)g).ToList()).ToList(),
            StringComparer.Ordinal);
    }

    static partial void Load(Builder b);
}

/// <summary>The basic chest's preview list (the client's SlotUIModel basic-box item list), in client order: the index
/// is the slot index. A 0 num/itemId means the extractor could not recover it (consumers treat num 0 as 1).</summary>
public static partial class BasicChest
{
    public static IReadOnlyList<Reward> Items { get; } = Build();
    public static bool IsAvailable => Items.Count > 0;

    private static List<Reward> Build() { var l = new List<Reward>(); Load(l); return l; }
    private static void Add(List<Reward> l, uint t, uint num, uint itemId, uint limit, uint lv) => l.Add(Baked.R(t, num, itemId, limit, lv));
    static partial void Load(List<Reward> l);
}

/// <summary>The COCGacha (light event) preview pool, as far as the extractor recovered it (partial: the client builds
/// it in a constructor that still needs an emulator pass). Same conventions as <see cref="BasicChest"/>.</summary>
public static partial class CocGacha
{
    public static IReadOnlyList<Reward> Items { get; } = Build();
    public static bool IsAvailable => Items.Count > 0;

    private static List<Reward> Build() { var l = new List<Reward>(); Load(l); return l; }
    private static void Add(List<Reward> l, uint t, uint num, uint itemId, uint limit, uint lv) => l.Add(Baked.R(t, num, itemId, limit, lv));
    static partial void Load(List<Reward> l);
}

internal static class Baked
{
    public static Reward R(uint type, uint num, uint itemId, uint limit, uint level) => new(type, num, itemId, level) { Limit = limit };
}

/// <summary>Build-time snapshot of system_armor's armor types (armor id -> ArmorType 1..5), generated by
/// tools/gen_armor_types.py from the player's own copy into the git-ignored SystemArmorTypes.g.cs. Used only when the
/// run-time system_armor table is empty (the config bundle could not be read on the device), so EquipPlannedArmor
/// still knows which plan slot an armor takes. Empty without the generated partial.</summary>
public static partial class SystemArmorTypes
{
    public static IReadOnlyDictionary<uint, uint> Table { get; } = Build();
    public static bool IsAvailable => Table.Count > 0;

    private static Dictionary<uint, uint> Build()
    {
        var t = new Dictionary<uint, uint>();
        Load(t);
        return t;
    }

    static partial void Load(Dictionary<uint, uint> t);
}
