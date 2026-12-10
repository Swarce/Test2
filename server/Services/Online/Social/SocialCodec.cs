using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Profile;

namespace Cnr.Services.Online.Social;

/// <summary>
/// Encoders shared by the friend, guild and profile answers (riovox.protocol.common.client, field numbers from the
/// client's descriptors): AvatarInfo{1 id, 2 name, 3 level, 4 iconId, 7 lastLoginTime, ...}, AvatarShareData{1 info,
/// 2 state}, AvatarState{1 state (Idle 1), 3 photonVersion}, and the FriendNotify cases {1 notifyId, 2 friendAdded{1
/// friendId}, 3 friendDeleted{1 friendId}, 6 friendMessage{1 friendId, 2 chat FriendChatMsg{1 message, 2 msgId, 3
/// createTime}}}. The player's own info comes from <see cref="ProfileApiCodec.AvatarInfo"/>; bots from the roster.
/// </summary>
public static class SocialCodec
{
    /// <summary>A bot's AvatarInfo (default icon 0, no frame).</summary>
    public static byte[] BotInfo(BotRoster.Bot b, ulong now)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, b.Id);
        w.OptString(2, b.Name);
        w.OptInt32(3, b.Level);
        w.OptInt32(4, b.IconId);
        w.OptVarint(7, b.LastLoginTime(now));
        w.OptInt32(10, b.IconFrameId);
        return w.ToArray();
    }

    /// <summary>AvatarState{1 state, 3 photonVersion}.</summary>
    public static byte[] State(int state, string photonVersion)
    {
        var w = new ProtoWriter();
        w.OptInt32(1, state);
        w.OptString(3, photonVersion);
        return w.ToArray();
    }

    private static byte[] Share(byte[] info, byte[] state)
    {
        var w = new ProtoWriter();
        w.LenField(1, info);
        w.LenField(2, state);
        return w.ToArray();
    }

    public static byte[] BotShare(BotRoster.Bot b, ulong now) => Share(BotInfo(b, now), State(b.State, b.PhotonVersion));

    /// <summary>The player's own AvatarShareData (state Idle, as the profile answer).</summary>
    public static byte[] OwnShare(LocalAccount a) => Share(ProfileApiCodec.AvatarInfo(a), State(BotRoster.StateIdle, ""));

    /// <summary>AvatarInfo of the player or a bot; null for an unknown id.</summary>
    public static byte[]? Info(LocalAccount a, ulong id, ulong now)
        => id == a.AvatarId ? ProfileApiCodec.AvatarInfo(a) : BotRoster.Get(id) is { } b ? BotInfo(b, now) : null;

    /// <summary>AvatarShareData of the player or a bot; null for an unknown id.</summary>
    public static byte[]? ShareOf(LocalAccount a, ulong id, ulong now)
        => id == a.AvatarId ? OwnShare(a) : BotRoster.Get(id) is { } b ? BotShare(b, now) : null;

    /// <summary>Display name of the player or a bot ("" for an unknown id).</summary>
    public static string NameOf(LocalAccount a, ulong id)
        => id == a.AvatarId ? AvatarProfileCodec.DisplayName(a) : BotRoster.Get(id)?.Name ?? "";

    /// <summary>Level of the player (the pinned level property) or a bot.</summary>
    public static int LevelOf(LocalAccount a, ulong id)
        => id == a.AvatarId ? AvatarDef.Int32Default("level") : BotRoster.Get(id)?.Level ?? 1;

    /// <summary>Icon id of the player or a bot.</summary>
    public static int IconOf(LocalAccount a, ulong id) => id == a.AvatarId ? a.IconId : BotRoster.Get(id)?.IconId ?? 0;

    // ---- FriendNotify (alias 79 ServerNotify.friend) -----------------------------------------------------------------

    private static byte[] Notify(ulong notifyId, int oneofCase, byte[] body)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, notifyId);
        w.LenField(oneofCase, body);
        return w.ToArray();
    }

    private static byte[] Id(ulong id)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, id);
        return w.ToArray();
    }

    public static byte[] FriendAdded(ulong notifyId, ulong friendId) => Notify(notifyId, 2, Id(friendId));
    public static byte[] FriendDeleted(ulong notifyId, ulong friendId) => Notify(notifyId, 3, Id(friendId));

    /// <summary>friendMessage{1 friendId, 2 chat{1 message, 2 msgId, 3 createTime}}.</summary>
    public static byte[] FriendMessage(ulong notifyId, ulong friendId, ChatLine line)
    {
        var chat = new ProtoWriter();
        chat.OptString(1, line.Text);
        chat.OptVarint(2, line.Id);
        chat.OptVarint(3, line.Time);
        var m = new ProtoWriter();
        m.OptVarint(1, friendId);
        m.LenField(2, chat.ToArray());
        return Notify(notifyId, 6, m.ToArray());
    }

    /// <summary>social FriendMessage{1 id, 2 fromId, 3 toId, 4 message, 5 createTime, 6 isRead}.</summary>
    public static byte[] FriendMessageRow(ChatLine l)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, l.Id);
        w.OptVarint(2, l.From);
        w.OptVarint(3, l.To);
        w.OptString(4, l.Text);
        w.OptVarint(5, l.Time);
        w.OptBool(6, l.Read);
        return w.ToArray();
    }
}
