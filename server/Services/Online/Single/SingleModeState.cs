namespace Cnr.Services.Online.Single;

/// <summary>Single (story) mode progress (AvatarData 12 SingleModeData, online-full.md §3.10).</summary>
public sealed class SingleModeState
{
    public int HighestScore { get; set; }
    public int TotalPoint { get; set; }
    public int PassDifficulty { get; set; }
    /// <summary>The level in progress; null = no record (record cleared).</summary>
    public SingleModeRecordState? Record { get; set; }
}

/// <summary>SingleModeRecord{1 level, 2 difficulty, 3 point, 4 respawnLimit, 5 bloodPakNum, 6 bulletPakNum, 7 exp}.</summary>
public sealed class SingleModeRecordState
{
    public int Level { get; set; }
    public int Difficulty { get; set; }
    public int Point { get; set; }
    public int RespawnLimit { get; set; }
    public int BloodPakNum { get; set; }
    public int BulletPakNum { get; set; }
    public int Exp { get; set; }
}
