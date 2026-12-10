namespace Cnr.Services.Online.Tasks;

/// <summary>Achievements and daily tasks (the `task` table; TaskNotify at login, design §2.4).</summary>
public sealed class TaskState
{
    public int AchievementPoint { get; set; }
    /// <summary>taskId -> progress.</summary>
    public Dictionary<uint, uint> Progress { get; set; } = new();
    public List<uint> Received { get; set; } = [];
    /// <summary>Day stamp of the daily-task progress (daily tasks reset at DayStart).</summary>
    public ulong DailyStamp { get; set; }
}
