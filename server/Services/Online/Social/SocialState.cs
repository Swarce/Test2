namespace Cnr.Services.Online.Social;

/// <summary>Bot friends, friend requests and the private chat log (online-full.md §3.8). Bots come from <see cref="BotRoster"/>.
/// Bounded: friends by the const table's cap (50), chat 100 lines per friend.</summary>
public sealed class SocialState
{
    public List<ulong> Friends { get; set; } = [];
    /// <summary>Received friend requests (bot ids); none by default.</summary>
    public List<ulong> FriendRequests { get; set; } = [];
    public bool FriendReqClosed { get; set; }
    /// <summary>friend id -> remark name (EditFriendExtraInfo).</summary>
    public Dictionary<ulong, string> FriendExtra { get; set; } = new();
    /// <summary>friend id -> messages, oldest first (bounded to 100 per friend).</summary>
    public Dictionary<ulong, List<ChatLine>> Chats { get; set; } = new();
    public ulong NextChatId { get; set; } = 1;
    public ulong NextNotifyId { get; set; } = 1;
    /// <summary>AvatarAddressInfo{1 name, 2 phone, 3 address} (GetAvatarAddress / UploadAvatarAddress).</summary>
    public string AddressName { get; set; } = "";
    public string AddressPhone { get; set; } = "";
    public string Address { get; set; } = "";
}

public sealed class ChatLine
{
    public ulong Id { get; set; }
    public ulong From { get; set; }
    public ulong To { get; set; }
    public string Text { get; set; } = "";
    public ulong Time { get; set; }
    public bool Read { get; set; }
}
