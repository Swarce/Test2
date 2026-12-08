using Cnr.Core;
using Cnr.Services.Kbe;

namespace Cnr.Services.Account;

/// <summary>Sums over a set of matches. Losses are every non-win (CompetitionResult carries no draw flag).</summary>
public readonly record struct MatchTotals(uint Total, uint Wins, uint Kills, uint Deaths, uint Assists, uint Time, uint Mvp, ulong LastShownTime)
{
    public uint Losses => Total - Wins;

    /// <summary>A 0..1 fraction (the client shows Round(x,2)*100 "%"), never a percentage.</summary>
    public float WinRate => Total == 0 ? 0f : (float)Wins / Total;

    /// <summary>kills / max(deaths, 1).</summary>
    public float Kd => (float)Kills / Math.Max(Deaths, 1u);

    public static MatchTotals Of(IEnumerable<MatchRecord> records)
    {
        uint total = 0, wins = 0, kills = 0, deaths = 0, assists = 0, time = 0, mvp = 0;
        ulong last = 0;
        foreach (var m in records)
        {
            total++;
            if (m.IsWin) wins++;
            kills += m.Kills; deaths += m.Deaths; assists += m.Assists; time += m.LastTime;
            if (m.IsMvp) mvp++;
            last = Math.Max(last, m.ShownTime);
        }
        return new MatchTotals(total, wins, kills, deaths, assists, time, mvp, last);
    }
}

/// <summary>
/// The local match history: one <see cref="MatchRecord"/> per finished match, appended from CompetitionResultRequest.
/// The client resends that request every 5 s (up to 12 times) until it is answered, with the same body, so a record is
/// de-duplicated on (createTime, mode, kills). When the client sent no createTime (0), the key cannot tell two
/// matches apart, so only a repeat of the newest record within <see cref="ResendWindowSeconds"/> counts as a resend.
/// Bounded to <see cref="Max"/> records (oldest dropped); the per-mode running totals
/// (<see cref="LocalAccount.ModeCounters"/>) are not.
/// </summary>
public static class MatchHistory
{
    public const int Max = 200;

    /// <summary>12 resends 5 s apart, plus slack.</summary>
    public const ulong ResendWindowSeconds = 90;

    /// <summary>The GameMode values the aggregates single out.</summary>
    public const uint ModeSurvival = 8;

    /// <summary>
    /// Append the match unless it is a resend of one already recorded. Returns true when a record was added. Unknown
    /// account: nothing is stored, returns false.
    /// </summary>
    public static bool Record(AccountStore store, ulong accountId, ResultCodec.MatchResult r)
    {
        ulong now = store.Clock.UnixSeconds();
        bool added = false;
        store.MutateIf(accountId, a =>
        {
            if (IsResend(a.MatchHistory, r, now)) return false;     // a resend changes nothing: no save, no backup rotation
            // A save from before the running totals: seed them once from the history it still holds.
            a.ModeCounters ??= ByMode(a.MatchHistory).ToDictionary(kv => kv.Key, kv => ModeCounters.From(kv.Value));
            var rec = new MatchRecord
            {
                Id = a.NextMatchId++,
                Mode = r.Mode, MapName = r.MapName, IsWin = r.IsWin, Kills = r.Kills, HeadShots = r.HeadShots,
                Assists = r.Assists, MaxKill = r.MaxKill, Deaths = r.Deaths, Damage = r.Damage, Hurt = r.Hurt,
                CreateTime = r.CreateTime, LastTime = r.LastTime, Rating = r.Rating, IsAIBattle = r.IsAIBattle,
                IsMvp = r.IsMvp, RecordedAt = now,
            };
            a.MatchHistory.Add(rec);
            if (rec.Mode != 0)
            {
                if (!a.ModeCounters.TryGetValue(rec.Mode, out var c)) a.ModeCounters[rec.Mode] = c = new ModeCounters();
                c.Add(rec);
            }
            if (a.MatchHistory.Count > Max) a.MatchHistory.RemoveRange(0, a.MatchHistory.Count - Max);
            added = true;
            return true;
        });
        return added;
    }

    internal static bool IsResend(List<MatchRecord> history, ResultCodec.MatchResult r, ulong now)
    {
        if (r.CreateTime != 0)
            return history.Any(m => m.CreateTime == r.CreateTime && m.Mode == r.Mode && m.Kills == r.Kills);
        if (history.Count == 0) return false;
        var last = history[^1];
        return last.CreateTime == 0 && last.Mode == r.Mode && last.Kills == r.Kills && last.IsWin == r.IsWin &&
               now >= last.RecordedAt && now - last.RecordedAt <= ResendWindowSeconds;
    }

    /// <summary>Per-mode totals (AllMode 0 skipped), ascending by mode: AvatarData.achievements.modeAchievements.</summary>
    public static SortedDictionary<uint, MatchTotals> ByMode(IEnumerable<MatchRecord> history)
    {
        var d = new SortedDictionary<uint, MatchTotals>();
        foreach (var g in history.Where(m => m.Mode != 0).GroupBy(m => m.Mode)) d[g.Key] = MatchTotals.Of(g);
        return d;
    }

    /// <summary>
    /// Per-mode totals for AvatarData.achievements (field 5) and the alias 42 push, ascending by mode: the running
    /// <see cref="LocalAccount.ModeCounters"/>, which keep counting past <see cref="Max"/>; for a save that has not
    /// recorded a match since they were added, <see cref="ByMode"/> over the history (what it read before).
    /// </summary>
    public static SortedDictionary<uint, MatchTotals> ModeTotalsOf(LocalAccount a)
    {
        if (a.ModeCounters == null) return ByMode(a.MatchHistory);
        var d = new SortedDictionary<uint, MatchTotals>();
        foreach (var (mode, c) in a.ModeCounters)
            if (mode != 0 && c.Total != 0) d[mode] = c.ToTotals();
        return d;
    }

    /// <summary>Newest first.</summary>
    public static IEnumerable<MatchRecord> Newest(IEnumerable<MatchRecord> history) => history.OrderByDescending(m => m.Id);

    /// <summary>The matches recorded in the same UTC calendar month as <paramref name="now"/> (monthly boards).</summary>
    public static IEnumerable<MatchRecord> InMonth(IEnumerable<MatchRecord> history, DateTimeOffset now) =>
        history.Where(m =>
        {
            var t = DateTimeOffset.FromUnixTimeSeconds((long)Math.Min(m.RecordedAt, (ulong)int.MaxValue));
            return t.Year == now.UtcDateTime.Year && t.Month == now.UtcDateTime.Month;
        });
}
