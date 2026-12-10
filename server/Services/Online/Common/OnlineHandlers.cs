namespace Cnr.Services.Online.Common;

/// <summary>
/// The registration lists of the online request handlers. Each feature step appends ONE line per handler here (the
/// only shared edit), so feature folders never edit each other's files. The refusal table is not listed: it is the
/// CommonRegistry fallback.
/// </summary>
public static class OnlineHandlers
{
    /// <summary>CommonRequest handlers (reqCommonRequest, utype 126).</summary>
    public static readonly List<ICommonHandler> Common =
    [
        new Equip.EquipHandlers(),
        new Badges.BadgeHandlers(),
        new Weapons.WeaponHandlers(),
        new Benefit.BenefitHandlers(),
        new Events.ChestHandlers(),
        new Events.CouponHandlers(),
        new Events.EventHandlers(),
        new BattlePass.BattlePassHandlers(),
        new Tasks.TaskHandlers(),
        new Homeland.HomelandHandlers(),
        new Guild.GuildHandlers(),
        new Social.AddressHandlers(),
        new Ugc.UgcCommonHandlers(),
    ];

    /// <summary>Avatar base-method handlers (Base::onRemoteMethodCall 301), by utype.</summary>
    public static readonly List<IKbeMethodHandler> KbeMethods =
    [
        new Equip.EquippedSkinMethod(),
        new Equip.EquippedTexturePkgMethod(),
        new Weapons.ExchangeInlayDebrisMethod(),
        new Weapons.SlotInlayCardMethod(),
        new Weapons.PropsExpiredMethod(),
        new Single.LoadSingleGameMethod(),
        new Single.SingleModeActionMethod(),
        new Single.SingleModeCashGiftboxMethod(),
        new Single.CancelMatchMethod(),
        new Single.ReqMatchMethod(),
        new Single.CustomModeResultMethod(),
        new Benefit.CustomActionMethod(),
        new Guild.CreateGuildMethod(),
        new Guild.QuitGuildMethod(),
        new Guild.KickGuildMethod(),
        new Guild.AppointGuildAvatarMethod(),
        new Guild.DisbandGuildMethod(),
        new Guild.UpdateGuildTextMethod(bulletin: false),
        new Guild.UpdateGuildTextMethod(bulletin: true),
        new Guild.UpgradeGuildMethod(),
        new Guild.AddGuildFundsMethod(),
        new Guild.GuildSignInMethod(),
        new Guild.BuyGuildItemMethod(),
        new Social.ChatMethod(),
        new Ugc.UgcCustomItemMethod(66),
        new Ugc.UgcCustomItemMethod(67),
        new Ugc.UgcCustomItemMethod(68),
        new Ugc.UgcCustomItemMethod(70),
    ];

    /// <summary>Hooks run once per newly recorded match (CompetitionResultRequest), after the alias 42 push.</summary>
    public static readonly List<IMatchHook> MatchHooks =
    [
        new Events.SpecialBossMatchHook(),
        new BattlePass.BattlePassMatchHook(),
        new Tasks.TaskMatchHook(),
    ];
}
