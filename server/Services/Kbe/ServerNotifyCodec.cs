namespace Cnr.Services.Kbe;

/// <summary>
/// The alias 79 <c>onServerNotifyList(BLOB ServerNotifyList)</c> push (avatar_table.txt:184
/// <c>79 184 onServerNotifyList BLOB</c>). Only one notify is ever sent: <c>RemoveConfig{"BattleSeason"}</c> (research
/// R-6, option A). Message shapes from the client's own descriptors: <c>ServerNotifyList{list=1 repeated ServerNotify}</c>,
/// <c>ServerNotify{config=4 ConfigNotify}</c> (oneof), <c>ConfigNotify{removeConfig=1 RemoveConfig}</c> (oneof),
/// <c>RemoveConfig{configKey=1 string}</c>.
/// <para>
/// What it does on the client: <c>HomePageIAPController.OnServerNotify</c> turns the RemoveConfig into
/// <c>battleSeason = new BattleSeason()</c> (index 0, no times, empty maps) where it was null before. Every profile and
/// return-home reader is gated on <c>battleSeason != null</c>, so this is what makes the client send the
/// battle-statistic requests the profile handlers already answer (GetAvatarsBattleLevel / SoloLevel /
/// LastBattleResultList, seasonIndex 0); and <c>BattleCtrl::CheckBattleScore</c> stops raising its caught
/// NullReferenceException on every return home. The ranked-season UI stays closed (it is gated on index != 0), and the
/// NewUserDataPrefs copy is already an empty season (its .cctor), so nothing changes there. Idempotent.
/// Never send a real BattleSeason config (index != 0): that opens season UI nothing here serves.
/// Expected; to be confirmed on a device.
/// </para>
/// </summary>
public static class ServerNotifyCodec
{
    /// <summary>The config key HomePageIAPController matches for the battle season.</summary>
    public const string BattleSeasonKey = "BattleSeason";

    /// <summary>ServerNotifyList{list{config{removeConfig{configKey=<paramref name="configKey"/>}}}}.</summary>
    public static byte[] RemoveConfigList(string configKey)
    {
        var remove = new ProtoWriter();
        remove.LenField(1, System.Text.Encoding.UTF8.GetBytes(configKey)); // RemoveConfig.configKey
        var config = new ProtoWriter();
        config.LenField(1, remove.ToArray());                              // ConfigNotify.removeConfig
        var notify = new ProtoWriter();
        notify.LenField(4, config.ToArray());                              // ServerNotify.config
        var list = new ProtoWriter();
        list.LenField(1, notify.ToArray());                                // ServerNotifyList.list
        return list.ToArray();
    }

    /// <summary>The onServerNotifyList arguments (one BLOB) removing the BattleSeason config.</summary>
    public static byte[] BattleSeasonRemovedArgs()
    {
        var a = new KbeWriter();
        a.Blob(RemoveConfigList(BattleSeasonKey));
        return a.ToArray();
    }
}
