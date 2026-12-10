using Cnr.Services.Account;
using Cnr.Services.Online.Common;

namespace Cnr.Services.Kbe;

/// <summary>
/// Daily login rewards (research R-4, with its verifier's corrections): the persisted state behind the client's 30-day
/// sign-in panel, the alias 87 push that hands it back at login, and the utype 117 claim.
/// <list type="bullet">
/// <item>State, in the client's own units (NewUserDataPrefs.SetPlayerLoginsParameters): lastReceivedDate = unix second of
/// UTC 00:00 of the last claim's day (the client tests exact equality with its GetStartServerTime(0), which is UTC
/// midnight on this non-CN build), count = claims this month, year / month = the UTC month they belong to.</item>
/// <item><see cref="Normalize"/> is the client's LocallyRefreshPlayerLogins: a different UTC year/month resets to
/// (0, 0, year, month). Run at request time, so a session crossing midnight or a month boundary agrees with the client.</item>
/// <item>The claim is day <c>count + 1</c> (not the day of the month), at most once per UTC day and 30 per month.</item>
/// <item>The client applies the RewardList itself; on this client only WeaponGradeStone (28) and WeaponGradeCore (32)
/// land in its data (AddRewardsToUserData), so only those are persisted (and come back at login as AvatarPropsData
/// fields 16 / 15). Coin, the debris types and TreasureBox are display-only.</item>
/// </list>
/// The panel opens only when ServerSwitches.playerLoginsStartTime/EndTime (alias 79 config) cover now. The login's alias 79
/// ServerSwitches push sets that window (ServerSwitchesBuilder; on by default, OnlineSettings.PushServerSwitches), so the
/// panel opens and utype 117 is expected to arrive. Expected; to be confirmed on a device.
/// </summary>
public static class PlayerLogins
{
    /// <summary>One RewardList entry: Reward{type=1 PropsType, num=2, itemId=3, level=5}.</summary>
    public readonly record struct LoginReward(uint Type, uint Num, uint ItemId, uint Level);

    public const uint PropsCoin = 1, PropsWeaponDebris = 17, PropsArmorDebris = 18, PropsSkinDebris = 19;
    public const uint PropsWeaponGradeStone = 28, PropsWeaponGradeCore = 32, PropsTreasureBox = 38;

    /// <summary>The non-200 code a refused claim gets (any non-200 works: the client tests == 200 only).</summary>
    public const int FailCode = -1;

    /// <summary>
    /// The 30 sign-in rewards, day 1 first: (PropsType, num, itemId, level). Numbers only, transcribed from the constants
    /// the client's panel builds its own list from (research R-4 section 3, re-extracted by its verifier). Types: 1 Coin,
    /// 17 WeaponDebris, 18 ArmorDebris, 19 SkinDebris, 28 WeaponGradeStone, 32 WeaponGradeCore (itemId = core id),
    /// 38 TreasureBox (itemId = box kind). The box days (6, 12, 18, 24, 30) echo the box itself: no skin / inlay-card ids
    /// exist offline to open it into.
    /// </summary>
    public static readonly LoginReward[] Table =
    [
        new(1, 300, 0, 0), new(28, 240, 0, 0), new(19, 80, 0, 0), new(32, 12, 4, 0), new(17, 90, 0, 0), new(38, 1, 2, 0),
        new(1, 400, 0, 0), new(28, 320, 0, 0), new(19, 120, 0, 0), new(32, 16, 4, 0), new(17, 120, 0, 0), new(38, 1, 3, 2),
        new(1, 500, 0, 0), new(28, 400, 0, 0), new(18, 80, 0, 0), new(32, 20, 4, 0), new(17, 150, 0, 0), new(38, 1, 2, 0),
        new(1, 600, 0, 0), new(28, 480, 0, 0), new(18, 100, 0, 0), new(32, 24, 4, 0), new(17, 180, 0, 0), new(38, 1, 2, 0),
        new(1, 700, 0, 0), new(28, 560, 0, 0), new(18, 120, 0, 0), new(32, 28, 4, 0), new(17, 210, 0, 0), new(38, 1, 3, 1),
    ];

    /// <summary>Days in the table; a month with this many claims refuses the next one.</summary>
    public static int MaxDays => Table.Length;

    /// <summary>UTC 00:00 of <paramref name="now"/>'s day, in unix seconds (the client's GetStartServerTime(0)).</summary>
    public static uint TodayUtc(DateTimeOffset now) => (uint)Periods.DayStart((ulong)now.ToUnixTimeSeconds());

    /// <summary>The client's LocallyRefreshPlayerLogins: a stored year/month other than <paramref name="now"/>'s UTC
    /// year/month resets the state to (0, 0, year, month). Returns true when the account changed.</summary>
    public static bool Normalize(LocalAccount a, DateTimeOffset now)
    {
        var d = now.UtcDateTime;
        uint y = (uint)d.Year, m = (uint)d.Month;
        if (a.LoginsYear == y && a.LoginsMonth == m) return false;
        a.LoginsLastReceivedDate = 0;
        a.LoginsCount = 0;
        a.LoginsYear = y;
        a.LoginsMonth = m;
        return true;
    }

    /// <summary>
    /// Claim today's reward on a normalized account (call <see cref="Normalize"/> first, under the store lock): refused
    /// (null, nothing changed) when today is already claimed or the month's 30 days are used; otherwise count + 1, the
    /// date stamped, the stones / cores grant persisted, and the day's reward returned.
    /// </summary>
    public static LoginReward? TryClaim(LocalAccount a, DateTimeOffset now)
    {
        uint today = TodayUtc(now);
        if (a.LoginsLastReceivedDate == today || a.LoginsCount >= MaxDays) return null;
        a.LoginsCount++;
        a.LoginsLastReceivedDate = today;
        var r = Table[a.LoginsCount - 1];
        Grant(a, r);
        return r;
    }

    /// <summary>Persist what the client's AddRewardsToUserData applies: 28 adds to the stones, 32 to cores[itemId].
    /// Saturating (the client's uint would wrap; unreachable in practice).</summary>
    public static void Grant(LocalAccount a, LoginReward r)
    {
        if (r.Type == PropsWeaponGradeStone) a.WeaponGradeStones = Add(a.WeaponGradeStones, r.Num);
        else if (r.Type == PropsWeaponGradeCore) a.WeaponGradeCores[r.ItemId] = Add(a.WeaponGradeCores.GetValueOrDefault(r.ItemId), r.Num);
    }

    private static uint Add(uint a, uint b) => (uint)Math.Min((ulong)a + b, uint.MaxValue);

    /// <summary>A detached account carrying only the four sign-in values (taken under the store lock, read outside it).</summary>
    public static LocalAccount StateCopy(LocalAccount a) => new()
    {
        LoginsLastReceivedDate = a.LoginsLastReceivedDate, LoginsCount = a.LoginsCount,
        LoginsYear = a.LoginsYear, LoginsMonth = a.LoginsMonth,
    };

    /// <summary>RewardList{rewards=1 Reward{type=1, num=2, itemId=3, level=5}} with one entry; zero fields omitted.</summary>
    public static byte[] RewardList(LoginReward r)
    {
        var e = new ProtoWriter();
        e.OptVarint(1, r.Type);
        e.OptVarint(2, r.Num);
        e.OptVarint(3, r.ItemId);
        e.OptVarint(5, r.Level);
        var w = new ProtoWriter();
        w.LenField(1, e.ToArray());
        return w.ToArray();
    }

    /// <summary>onSyncPlayerLogins(UINT32 lastReceivedDate, UINT32 count, UINT32 year, UINT32 month) arguments (alias 87,
    /// avatar_table.txt:192 <c>87 216 onSyncPlayerLogins UINT32,UINT32,UINT32,UINT32</c>). The client stores the four
    /// values as they are (SetPlayerLoginsParameters).</summary>
    public static byte[] SyncArgs(LocalAccount a)
    {
        var w = new KbeWriter();
        w.U32(a.LoginsLastReceivedDate); w.U32(a.LoginsCount); w.U32(a.LoginsYear); w.U32(a.LoginsMonth);
        return w.ToArray();
    }

    /// <summary>onReqReceivePlayerLoginsRewards(INT32 result, UINT32 x4, BLOB RewardList) arguments (alias 70,
    /// avatar_table.txt:175 <c>70 217 onReqReceivePlayerLoginsRewards INT32,UINT32,UINT32,UINT32,UINT32,BLOB</c>). The
    /// client writes the four values on ANY result, so a refusal must carry the real state too; the blob is parsed only on
    /// 200 (an empty one is legal there and reads as an empty list).</summary>
    public static byte[] ResultArgs(int result, LocalAccount a, byte[] rewardList)
    {
        var w = new KbeWriter();
        w.I32(result);
        w.U32(a.LoginsLastReceivedDate); w.U32(a.LoginsCount); w.U32(a.LoginsYear); w.U32(a.LoginsMonth);
        w.Blob(rewardList);
        return w.ToArray();
    }
}

/// <summary>
/// The weapon-grade upgrade cost the client deducts itself on a 200 onReqUpgradeWeaponGrade, for a weapon it finds in
/// its own systemWeapons (research R-4 verifier, correction 1): grade 3 costs 1000 stones; grade 4 1000 stones and 100
/// of core 4; grade 5 2000 stones and 100 of core 5; other grades nothing. Stones clamp at 0; a core count of 100 or less
/// is removed. Mirrored on the persisted totals so a relogin does not restore what was spent.
/// </summary>
public static class WeaponGradeMaterials
{
    /// <summary>Apply the cost of reaching <paramref name="grade"/>; returns true when the account changed.</summary>
    public static bool Spend(LocalAccount a, uint grade)
    {
        (uint stones, uint coreId) = grade switch
        {
            3 => (1000u, 0u),
            4 => (1000u, 4u),
            5 => (2000u, 5u),
            _ => (0u, 0u),
        };
        if (stones == 0) return false;
        uint before = a.WeaponGradeStones;
        a.WeaponGradeStones = before > stones ? before - stones : 0;
        bool changed = before != a.WeaponGradeStones;
        if (coreId != 0 && a.WeaponGradeCores.TryGetValue(coreId, out var n))
        {
            if (n > 100) a.WeaponGradeCores[coreId] = n - 100;
            else a.WeaponGradeCores.Remove(coreId);
            changed = true;
        }
        return changed;
    }
}
