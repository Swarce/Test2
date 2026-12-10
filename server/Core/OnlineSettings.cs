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

    /// <summary>Event windows (event VIP, Colee shop, event slot, game battle counter) are always open: their ServerSwitches fields are set to a rolling one-year window.</summary>
    public bool EventsAlwaysOn { get; set; } = true;

    /// <summary>The premium (golden) battle-pass track is unlocked for every account.</summary>
    public bool BattlePassPremium { get; set; } = true;

    /// <summary>Battle-pass exp a migrated account starts with (8900 = level 90).</summary>
    public uint BattlePassStartExp { get; set; } = 8900;

    /// <summary>Weapon-rebuild modifiers per WeaponType: raised to this value once per UTC day (on any online request),
    /// never lowered (0 = no top-up).</summary>
    public uint RebuildModifierTopUp { get; set; } = 99;

    /// <summary>Coupon balance (the client's offline payment rail) granted at migration and refilled at login when it
    /// falls below <see cref="CouponRefillBelow"/>. No real payment is ever involved.</summary>
    public int StartingCoupons { get; set; } = 1_000_000;

    /// <summary>Refill threshold for the coupon balance at login.</summary>
    public int CouponRefillBelow { get; set; } = 10_000;

    /// <summary>The handbook event (needs its generated level table).</summary>
    public bool Handbook { get; set; }

    /// <summary>Opens the theme (candy treasure) chest window (ServerSwitches 64/65) only: the chests themselves are not
    /// implemented (no extracted table) and SlotCandyTreasureBox stays refused, so leave this off.</summary>
    public bool ThemeChests { get; set; }

    /// <summary>Optional local redemption codes: code -> reward list text (parsed by the benefit feature).</summary>
    public Dictionary<string, string> RedemptionCodes { get; set; } = new();

    /// <summary>The live official workshop on the phone (design §L.3.8). Only the embedded server with the loader's
    /// HTTPS bridge ever uses it; the desktop host has no live feature whatever this says.</summary>
    public LiveWorkshopSettings LiveWorkshop { get; set; } = new();
}

/// <summary>
/// <c>online.json</c> → <c>LiveWorkshop</c> (design §L.3.8): the switches of the live, read-only official workshop. The
/// kill-switch marker <c>cnr_no_live_workshop</c> and the end-of-life dates override every value here. Expected; to be
/// confirmed on a device.
/// </summary>
public sealed class LiveWorkshopSettings
{
    /// <summary>Show the official workshop live while the player browses (until the official shutdown).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Send the player's typed search keyword to the official server (open user decision LU1; default off:
    /// searches are answered from own shares and items already seen).</summary>
    public bool Search { get; set; }

    /// <summary>Fetch official creators' icons (Show/UserFileUserIcon).</summary>
    public bool CreatorIcons { get; set; } = true;

    /// <summary>The disk cache of previews, icons and Data (MiB; clamped to 16..1024).</summary>
    public int CacheMiB { get; set; } = 200;

    /// <summary>Official custom-mode maps (shadow files: GetSystemRecommends, GetShadowRank, Shadow/ GETs).</summary>
    public bool Shadows { get; set; } = true;
}
