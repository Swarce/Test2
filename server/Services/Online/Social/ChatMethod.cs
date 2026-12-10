using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Guild;
using Cnr.Services.Online.Notify;

namespace Cnr.Services.Online.Social;

/// <summary>
/// reqSendMessage(INT32 type, UINT64 target, UNICODE msg) (base utype 8, avatar_table.txt:25), KBEMessageType:
/// <list type="bullet">
/// <item>3 private chat: alias 78 onSendMessageResult(200, 3, target, msg, msgId) as before (the client's local echo);
/// a line to a bot is stored in the chat log (GetFriendMessages), and a bot friend answers with one canned line pushed
/// as alias 79 friend{friendMessage} and stored unread (GetFriendUnReadMessageCount).</item>
/// <item>4 guild chat: alias 79 guild{chat{avatarId = self, message, createTime}} (the only way a guild line shows).</item>
/// <item>others (world, invites, homeland visits): dropped, no other humans.</item>
/// </list>
/// Expected; to be confirmed on a device.
/// </summary>
public sealed class ChatMethod : IKbeMethodHandler
{
    public const ushort UtypeSendMessage = AvatarDef.Req.SendMessage;
    public const int PrivateChat = 3, GuildChat = 4;
    /// <summary>Lines kept per friend.</summary>
    public const int MaxLines = 100;

    /// <summary>Canned bot answers (invented, neutral).</summary>
    public static readonly string[] Replies =
    [
        "Hey! Good to see you.", "Nice one!", "Want to play a round later?", "GG!", "Haha, sure.", "On my way to the lobby.",
    ];

    public ushort Utype => UtypeSendMessage;

    public KbeMethodResult Handle(KbeMethodCtx ctx, KbeReader args)
    {
        int type = args.I32();
        ulong target = args.U64();
        string msg = KbeMsg.ClampUtf8(args.Unicode(), AvatarProfileCodec.MessageMaxBytes);
        if (type == PrivateChat) return Private(ctx, target, msg);
        if (type == GuildChat) return Guild(ctx, msg);
        return new KbeMethodResult($"reqSendMessage(type={type}, target={target}, len={msg.Length}) -> dropped (no other players)");
    }

    private static KbeMethodResult Private(KbeMethodCtx ctx, ulong target, string msg)
    {
        ulong msgId = 0;
        ChatLine? reply = null;
        ulong notifyId = 0;
        ctx.Mutate(a =>
        {
            var s = a.Online.Social;
            ulong now = ctx.UnixNow;
            msgId = s.NextChatId++;
            if (!BotRoster.IsBot(target)) return true;
            var log = Log(s, target);
            Append(log, new ChatLine { Id = msgId, From = a.AvatarId, To = target, Text = msg, Time = now, Read = true });
            if (s.Friends.Contains(target))
            {
                reply = new ChatLine { Id = s.NextChatId++, From = target, To = a.AvatarId, Text = Replies[(int)(msgId % (ulong)Replies.Length)], Time = now };
                Append(log, reply);
                notifyId = s.NextNotifyId++;
            }
            return true;
        });
        var pushes = new List<KbePush>
        {
            new(AvatarDef.Method_onSendMessageResult, AvatarProfileCodec.SendMessageResult(AvatarDef.SuccessCode, PrivateChat, target, msg, msgId)),
        };
        if (reply != null) pushes.AddRange(new ServerNotifyBuilder().Friend(SocialCodec.FriendMessage(notifyId, target, reply)).Pushes());
        return new KbeMethodResult($"reqSendMessage(type=3, target={target}, len={msg.Length}) -> onSendMessageResult(200, msgId={msgId}){(reply != null ? " + bot reply" : "")}", [.. pushes]);
    }

    private static KbeMethodResult Guild(KbeMethodCtx ctx, string msg)
    {
        var a = ctx.Store.Get(ctx.AccountId);
        var g = a?.Online.Guild;
        if (a == null || g == null) return new KbeMethodResult("reqSendMessage(type=4) -> dropped (not in a guild)");
        return new KbeMethodResult($"reqSendMessage(type=4, len={msg.Length}) -> guild chat line",
            [.. GuildCodec.Pushes(GuildCodec.Chat(g.GuildId, a.AvatarId, msg, ctx.UnixNow))]);
    }

    public static List<ChatLine> Log(SocialState s, ulong friend)
    {
        if (!s.Chats.TryGetValue(friend, out var log)) s.Chats[friend] = log = [];
        return log;
    }

    public static void Append(List<ChatLine> log, ChatLine line)
    {
        log.Add(line);
        if (log.Count > MaxLines) log.RemoveRange(0, log.Count - MaxLines);
    }
}
