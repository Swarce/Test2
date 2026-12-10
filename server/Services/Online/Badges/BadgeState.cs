namespace Cnr.Services.Online.Badges;

/// <summary>Owned badges (AvatarPropsData 19 map badgeId -> BadgeInfo{1 grade, 2 durability, 3 debris}, online-full.md §3.3).</summary>
public sealed class BadgeState
{
    public Dictionary<uint, BadgeEntry> Owned { get; set; } = new();
}

/// <summary>One BadgeInfo. Grade 0 with debris &gt; 0 = only debris collected (not activated).</summary>
public sealed class BadgeEntry
{
    public uint Grade { get; set; }
    public uint Durability { get; set; }
    public uint Debris { get; set; }
}
