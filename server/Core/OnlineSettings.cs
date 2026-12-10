namespace Cnr.Core;

/// <summary>
/// Switches and starting balances for the offline online/avatar features (battle pass, events, coupons, cosmetics,
/// homeland, guild, mail). JSON-configurable through <see cref="ServerSettings.Online"/>; every default is the
/// recommended offline behaviour. Lives in Core (not in the Online feature folders) because ServerSettings is here.
/// Expected; to be confirmed on a device.
/// </summary>
public sealed class OnlineSettings
{
    /// <summary>Master switch for the alias 79 ServerSwitches push at login (battle pass, event windows, Colee shop,
    /// 30-day sign-in panel). Off = the client keeps its empty default ServerSwitches, as before this wave.</summary>
    public bool PushServerSwitches { get; set; } = true;

    /// <summary>Emit every cosmetic id of the config tables as owned at login (sprays, frames, emotes, ...).</summary>
    public bool OwnAllCosmetics { get; set; } = true;

    /// <summary>Event windows (event VIP, special boss, light event, Colee shop, event slot, game battle counter) are
    /// always open: their ServerSwitches fields are set to a rolling one-year window.</summary>
    public bool EventsAlwaysOn { get; set; } = true;

    /// <summary>The premium (golden) battle-pass track is unlocked for every account.</summary>
    public bool BattlePassPremium { get; set; } = true;

    /// <summary>Battle-pass exp a migrated account starts with (8900 = level 90).</summary>
    public uint BattlePassStartExp { get; set; } = 8900;

    /// <summary>Weapon-rebuild modifiers topped up per WeaponType at login (0 = no top-up).</summary>
    public uint RebuildModifierTopUp { get; set; } = 99;

    /// <summary>Coupon balance (the client's offline payment rail) granted at migration and refilled at login when it
    /// falls below <see cref="CouponRefillBelow"/>. No real payment is ever involved.</summary>
    public int StartingCoupons { get; set; } = 1_000_000;

    /// <summary>Refill threshold for the coupon balance at login.</summary>
    public int CouponRefillBelow { get; set; } = 10_000;

    /// <summary>The handbook event (needs its generated level table).</summary>
    public bool Handbook { get; set; }

    /// <summary>Theme (candy treasure) chests (need their generated tables).</summary>
    public bool ThemeChests { get; set; }

    /// <summary>Optional local redemption codes: code -> reward list text (parsed by the benefit feature).</summary>
    public Dictionary<string, string> RedemptionCodes { get; set; } = new();
}
