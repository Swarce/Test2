namespace Cnr.Services.Online.Tasks;

/// <summary>Achievements and daily tasks (the `task` table; TaskNotify at login, online-full.md §3.4).</summary>
public sealed class TaskState
{
    public int AchievementPoint { get; set; }
    /// <summary>Permanent tasks: taskId -> progress (tasks whose progress is derived from the account are not stored).</summary>
    public Dictionary<uint, uint> Progress { get; set; } = new();
    public List<uint> Received { get; set; } = [];
    /// <summary>Day stamp of the daily-task progress below (daily tasks reset at DayStart).</summary>
    public ulong DailyStamp { get; set; }
    public Dictionary<uint, uint> DailyProgress { get; set; } = new();
    public List<uint> DailyReceived { get; set; } = [];
}
