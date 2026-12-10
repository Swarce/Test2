namespace Cnr.Services.Online.Social;

/// <summary>Bot friends, friend requests and the private chat log (design §2.8). Bots come from <see cref="BotRoster"/>.</summary>
public sealed class SocialState
{
    public List<ulong> Friends { get; set; } = [];
    public List<ulong> FriendRequests { get; set; } = [];
    public bool FriendReqClosed { get; set; }
    /// <summary>friend id -> extra info text (EditFriendExtraInfo).</summary>
    public Dictionary<ulong, string> FriendExtra { get; set; } = new();
    /// <summary>friend id -> messages, newest last (bounded to 100 per friend).</summary>
    public Dictionary<ulong, List<ChatLine>> Chats { get; set; } = new();
    public string Address { get; set; } = "";
}

public sealed class ChatLine
{
    public ulong Id { get; set; }
    public ulong From { get; set; }
    public string Text { get; set; } = "";
    public ulong Time { get; set; }
    public bool Read { get; set; }
}
