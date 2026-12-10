using System.Text;
using Cnr.Core;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;

namespace Cnr.Services.Online.Notify;

/// <summary>
/// The single owner of the <c>ServerSwitches</c> config (ConfigNotify case 12, pushed by alias 79 at login). The push
/// REPLACES the client's whole object, so every switch the offline server wants is set here and nowhere else. Field
/// numbers from the client's descriptor (online-full.md §1.5, onl_kbe_misc §4.2); the exact field set is pinned by a unit test.
/// <para>Windows: S = the account's FeatureEpoch (Monday 00:00 UTC of the first login after this wave), E = S + 364 days;
/// when E has passed, or when S lies in the future (the device clock was wrong at first launch, or the date was set
/// back), the window moves to S = WeekStart(now) (<see cref="RollEpoch"/>, persisted at login). Moving it resets the
/// battle-pass progress, as a season roll does (the progress counter is keyed by the window start).</para>
/// <para>Never set: 7 battle season, 16 survival, 61 time-limited modes, 64/65 unless theme chests are on, 71 puzzle
/// (must stay != 2), 73/74 check-ins (retired), 85-88 special boss and 94-97 light event (the Halloween "Pumpkin Party"
/// DailyBattle tab and "Lantern Wishing" COCGacha tab: removed, no menu assets in this build; both tabs and the home
/// special-mode button need lightEventName == "Halloween26Limited", which an unset name never matches), 101-104 gift-pack
/// event.</para>
/// Expected; to be confirmed on a device.
/// </summary>
public static class ServerSwitchesBuilder
{
    public const uint BattlePassSeasonId = 32;
    public const string ClientVersion = "v18.6.0";
    public const string EventVipName = "Xmas26Limited";
    /// <summary>Stable on purpose: the client wipes Colee progress when the name changes.</summary>
    public const string ColeeShopName = "IceFish2026";
    public const string XmasGiftBoxSwitch = "xmas26_special_gift_box_daily";
    public const ulong WindowLength = 364 * Periods.Day;

    // ServerSwitches field numbers.
    public const int FBattlePassSeasonId = 8, FBattlePassStart = 9, FBattlePassEnd = 10, FPlayerLoginsStart = 11,
        FPlayerLoginsEnd = 12, FIsC2Open = 22, FEventVipStart = 26, FEventVipEnd = 27, FEventVipName = 37,
        FCommonSwitches = 59, FCandySuperStart = 64, FCandySuperEnd = 65, FEventSlotStart = 80, FEventSlotEnd = 81,
        FGameBattleCounterStart = 83, FGameBattleCounterEnd = 84, FColeeShopName = 89, FColeeShopSupportVersion = 90,
        FColeeShopStart = 91, FColeeShopEnd = 92, FHandbookStart = 99, FHandbookEnd = 100;

    /// <summary>The (start, end) window for an epoch at <paramref name="now"/>: moved to this week when it has passed or
    /// has not started yet (a window in the future could never be reached; moving it resets battle-pass progress like a
    /// season roll).</summary>
    public static (ulong Start, ulong End) Window(ulong epoch, ulong now)
    {
        ulong s = epoch != 0 ? epoch : Periods.WeekStart(now);
        if (s > now || s + WindowLength <= now) s = Periods.WeekStart(now);
        return (s, s + WindowLength);
    }

    /// <summary>Persist the moved window start (FeatureEpoch) when the stored one has passed or lies in the future; true
    /// when changed.</summary>
    public static bool RollEpoch(OnlineState s, ulong now)
    {
        var (start, _) = Window(s.FeatureEpoch, now);
        if (start == s.FeatureEpoch) return false;
        s.FeatureEpoch = start;
        return true;
    }

    /// <summary>The ServerSwitches message for an account with FeatureEpoch <paramref name="epoch"/>.</summary>
    public static byte[] Build(ulong epoch, ulong now, OnlineSettings settings)
    {
        var (s, e) = Window(epoch, now);
        var w = new ProtoWriter();
        void U32(int f, ulong v) => w.VarintField(f, (uint)Math.Min(v, uint.MaxValue));
        void Str(int f, string v) => w.LenField(f, Encoding.UTF8.GetBytes(v));
        bool ev = settings.EventsAlwaysOn;

        // Battle pass season 32 (battlePassSupportVersion 31 stays "": IsVersionSupport("") is true).
        U32(FBattlePassSeasonId, BattlePassSeasonId);
        U32(FBattlePassStart, s);
        U32(FBattlePassEnd, e);
        // 30-day sign-in panel (its claim, reqReceivePlayerLoginsRewards, is already served: research R-4).
        U32(FPlayerLoginsStart, s);
        U32(FPlayerLoginsEnd, e);
        // isC2Open is XORed with 1 on arrival (0x3E6ECAC): true keeps the stored value false, as today.
        w.VarintField(FIsC2Open, 1);
        if (ev)
        {
            U32(FEventVipStart, s);
            U32(FEventVipEnd, e);
            Str(FEventVipName, EventVipName);                               // 32 eventVipSupportVersion stays ""
            var entry = new ProtoWriter();                                  // map<string,string> commonSwitches
            entry.LenField(1, Encoding.UTF8.GetBytes(XmasGiftBoxSwitch));
            entry.LenField(2, "true"u8.ToArray());
            w.LenField(FCommonSwitches, entry.ToArray());
        }
        if (settings.ThemeChests)
        {
            U32(FCandySuperStart, s);
            U32(FCandySuperEnd, e);
        }
        if (ev)
        {
            U32(FEventSlotStart, s);
            U32(FEventSlotEnd, e);
            U32(FGameBattleCounterStart, s);
            U32(FGameBattleCounterEnd, e);
            Str(FColeeShopName, ColeeShopName);
            Str(FColeeShopSupportVersion, ClientVersion);
            U32(FColeeShopStart, s - Periods.Day);                          // strictly before now (start < now)
            U32(FColeeShopEnd, e);
        }
        if (settings.Handbook)
        {
            U32(FHandbookStart, s);                                         // 98 handbookSupportVersion stays ""
            U32(FHandbookEnd, e);
        }
        return w.ToArray();
    }
}
