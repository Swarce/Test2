using Cnr.Core;
using Cnr.Services.Account;
using Cnr.Services.Frontend;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Guild;
using Cnr.Services.Online.Notify;
using Cnr.Services.Profile;

namespace Cnr.Services.Online.Social;

/// <summary>
/// The <c>/api social/*</c> friend and guild endpoints and <c>push/UploadDeviceToken</c> (design §2.8, onl_guild_social
/// §4). Friends are roster bots (none by default; the recommend page lists bots, AddFriendReq auto-accepts and pushes
/// friendAdded); guilds are the player's own guild or a joined copy of one of three NPC guilds. Every XxxResponse.code
/// has Success = 1. GetAvatarsShareData / GetAvatarsAllData stay in <see cref="ProfileApiHandlers"/> (extended to bots and
/// the guild fields). Pushes (alias 29 / 35 / 79) go on the live KBE connection before the HTTP answer; without one the
/// next login carries the state. Field numbers from the client's descriptors. Expected; to be confirmed on a device.
/// </summary>
public sealed class SocialApi
{
    public const string Pkg = "riovox.protocol.social.client.";
    public const string PushPkg = "riovox.protocol.push.client.";

    // AddFriendReqResponse.ErrorCode
    public const int AddFriendInvalid = 2, AddFriendFull = 3;
    // AgreeFriendReqResponse.ErrorCode
    public const int AgreeFriendInvalid = 3, AgreeSelfFull = 5, AgreeAlreadyFriend = 6;
    // RemoveFriendReqResponse / DeleteFriendResponse / EditFriendExtraInfoResponse
    public const int RemoveFriendReqInvalid = 3, FriendNotExist = 3;
    // AddGuildReqResponse.ErrorCode
    public const int AddGuildInvalid = 2, AddGuildInGuild = 4, AddGuildPunishment = 5, AddGuildFull = 6;
    // AgreeGuildReqResponse.ErrorCode
    public const int AgreeGuildInvalid = 2, AgreeGuildNoPermissions = 6, AgreeGuildFull = 7;
    // RemoveGuildReqResponse / SetGuildJoinLimitResponse
    public const int RemoveGuildInvalid = 2, RemoveGuildNoPermissions = 3, JoinLimitInvalid = 2, JoinLimitNoPermissions = 3;
    // InitiateGuildImpeachResponse.NotSatisfied, VoteGuildImpeachResponse.Expire
    public const int ImpeachNotSatisfied = 5, VoteExpire = 5;
    /// <summary>FriendReqType.Received.</summary>
    public const int ReqReceived = 1;
    /// <summary>Default and largest page sizes.</summary>
    public const int DefaultCount = 20, MaxCount = 50;

    internal static TimeSpan PushTimeout = TimeSpan.FromSeconds(2);

    private readonly AccountStore _store;
    private readonly IKbeSessions? _sessions;
    private readonly OnlineServices _online;

    public SocialApi(AccountStore store, IKbeSessions? sessions, OnlineServices online)
    {
        _store = store;
        _sessions = sessions;
        _online = online;
    }

    public static SocialApi Register(FrontendService api, AccountStore store, IKbeSessions? sessions, OnlineServices online)
    {
        var h = new SocialApi(store, sessions, online);
        void R(string method, Func<ApiCall, ApiResult> fn) => api.Register(new ApiHandler("social", method, fn));
        R("GetFriendList", h.GetFriendList);
        R("GetFriendReqCount", h.GetFriendReqCount);
        R("GetFriendUnReadMessageCount", h.GetFriendUnReadMessageCount);
        R("GetFriendReqList", h.GetFriendReqList);
        R("GetFriendRecommendList", h.GetFriendRecommendList);
        R("AddFriendReq", h.AddFriendReq);
        R("AgreeFriendReq", h.AgreeFriendReq);
        R("RemoveFriendReq", h.RemoveFriendReq);
        R("DeleteFriend", h.DeleteFriend);
        R("EditFriendExtraInfo", h.EditFriendExtraInfo);
        R("GetFriendReqClosed", h.GetFriendReqClosed);
        R("SetFriendReqClosed", h.SetFriendReqClosed);
        R("GetFriendMessages", h.GetFriendMessages);
        R("SetFriendMessageReaded", h.SetFriendMessageReaded);
        R("GetAvatarsState", h.GetAvatarsState);
        R("GetAvatarGuildInfo", h.GetAvatarGuildInfo);
        R("GetGuildRecommendList", h.GetGuildRecommendList);
        R("GetGuildInfos", h.GetGuildInfos);
        R("AddGuildReq", h.AddGuildReq);
        R("GetGuildMembersInfo", h.GetGuildMembersInfo);
        R("GetGuildReqList", h.GetGuildReqList);
        R("AgreeGuildReq", h.AgreeGuildReq);
        R("RemoveGuildReq", h.RemoveGuildReq);
        R("GetGuildJoinLimit", h.GetGuildJoinLimit);
        R("SetGuildJoinLimit", h.SetGuildJoinLimit);
        R("GetGuildLogList", h.GetGuildLogList);
        R("InitiateGuildImpeach", c => h.Code(c, "InitiateGuildImpeachResponse", ImpeachNotSatisfied, "NotSatisfied (the captain is active)"));
        R("GetGuildImpeachInfo", c => h.Empty(c, "GetGuildImpeachInfoResponse", "no impeachment"));
        R("VoteGuildImpeach", c => h.Code(c, "VoteGuildImpeachResponse", VoteExpire, "Expire (no impeachment)"));
        api.Register(new ApiHandler("push", "UploadDeviceToken", h.UploadDeviceToken));
        return h;
    }

    // ---- plumbing ----------------------------------------------------------------------------------------------------

    private ulong Now => Periods.Unix(_store.Clock.Now);

    private CommonCtx Ctx(ulong accountId) => new(accountId, _store, _store.Clock, _online.Config, _online.Settings);

    /// <summary>The account after its migration (an /api call can come before the world login of a fresh save).</summary>
    private LocalAccount? Account(ApiCall c)
    {
        var a = _store.ForApi(c.Token);
        if (a == null || a.Online.SchemaVersion >= OnlineMigration.Current) return a;
        Ctx(a.AccountId).Mutate(_ => false);
        return _store.Get(a.AccountId) ?? a;
    }

    private static ApiResult Ok(string response, byte[] value) => ApiResult.Ok(Pkg + response, value);

    private ApiResult Empty(ApiCall c, string response, string log)
    {
        Log.Info("api", $"<- social/{c.Method} -> {log}");
        return Ok(response, []);
    }

    private ApiResult Code(ApiCall c, string response, int code, string log)
    {
        Log.Info("api", $"<- social/{c.Method} -> code={code} {log}");
        var w = new ProtoWriter();
        w.OptInt32(1, code);
        return Ok(response, w.ToArray());
    }

    private static ProtoWriter CodeWriter(int code)
    {
        var w = new ProtoWriter();
        w.OptInt32(1, code);
        return w;
    }

    /// <summary>Send <paramref name="pushes"/> on the live connection, waiting up to <see cref="PushTimeout"/>.</summary>
    private string Push(ulong accountId, List<KbePush> pushes)
    {
        if (pushes.Count == 0) return "";
        if (_sessions == null) return " (no session; next login carries it)";
        var t = OnlinePush.TrySend(_sessions, accountId, pushes);
        bool sent;
        try { sent = t.Wait(PushTimeout) && t.Result; }
        catch (AggregateException) { sent = false; }
        return sent ? $" (+{pushes.Count} push(es))" : " (not in the world; next login carries it)";
    }

    private static int Count(ulong requested) => requested == 0 ? DefaultCount : (int)Math.Min(requested, MaxCount);

    /// <summary>Run <paramref name="change"/> under the lock on the caller's account; false for an unknown token.</summary>
    private bool Mutate(LocalAccount? a, Func<LocalAccount, bool> change) => a != null && Ctx(a.AccountId).Mutate(change);

    // ---- friends -------------------------------------------------------------------------------------------------------

    /// <summary>GetFriendListResponse{1 avatars (AvatarShareData), 2 friendExtraInfos map&lt;u64, FriendExtraInfo{1 nickName}&gt;}.</summary>
    public ApiResult GetFriendList(ApiCall c)
    {
        var a = Account(c);
        var w = new ProtoWriter();
        int n = 0;
        if (a != null)
        {
            ulong now = Now;
            foreach (var id in a.Online.Social.Friends)
                if (SocialCodec.ShareOf(a, id, now) is { } share) { w.LenField(1, share); n++; }
            foreach (var (id, nick) in a.Online.Social.FriendExtra.OrderBy(kv => kv.Key))
            {
                var info = new ProtoWriter();
                info.OptString(1, nick);
                var e = new ProtoWriter();
                e.VarintField(1, id);
                e.LenField(2, info.ToArray());
                w.LenField(2, e.ToArray());
            }
        }
        Log.Info("api", $"<- social/GetFriendList -> {n} friend(s)");
        return Ok("GetFriendListResponse", w.ToArray());
    }

    /// <summary>GetFriendReqCountResponse{1 count}: the stored received requests (0 by default).</summary>
    public ApiResult GetFriendReqCount(ApiCall c)
    {
        int n = Account(c)?.Online.Social.FriendRequests.Count ?? 0;
        Log.Info("api", $"<- social/GetFriendReqCount -> {n}");
        return Ok("GetFriendReqCountResponse", CodeWriter(n).ToArray());
    }

    /// <summary>GetFriendUnReadMessageCountResponse{1 unReadCount map&lt;u64, i32&gt;}: unread bot lines per friend.</summary>
    public ApiResult GetFriendUnReadMessageCount(ApiCall c)
    {
        var a = Account(c);
        var w = new ProtoWriter();
        int total = 0;
        if (a != null)
            foreach (var (friend, log) in a.Online.Social.Chats.OrderBy(kv => kv.Key))
            {
                int n = log.Count(l => l.From == friend && !l.Read);
                if (n == 0) continue;
                total += n;
                var e = new ProtoWriter();
                e.VarintField(1, friend);
                e.VarintField(2, (ulong)n);
                w.LenField(1, e.ToArray());
            }
        Log.Info("api", $"<- social/GetFriendUnReadMessageCount -> {total} unread");
        return Ok("GetFriendUnReadMessageCountResponse", w.ToArray());
    }

    /// <summary>GetFriendReqListRequest{1 type, 2 beginId, 3 count} -&gt; {1 reqs FriendReqInfo{1 id, 2 avatarInfo, 3 reqInfo,
    /// 4 createTime}, 2 nextId 0}: the received requests (Sent is always empty: requests to bots are accepted at once).</summary>
    public ApiResult GetFriendReqList(ApiCall c)
    {
        var req = ProfileApiHandlers.Fields.Parse(c, out _);
        var a = Account(c);
        var w = new ProtoWriter();
        int n = 0;
        if (a != null && (int)req.Varint(1) == ReqReceived)
        {
            ulong now = Now;
            foreach (var id in a.Online.Social.FriendRequests.Take(Count(req.Varint(3))))
            {
                if (SocialCodec.Info(a, id, now) is not { } info) continue;
                var r = new ProtoWriter();
                r.OptVarint(1, id);
                r.LenField(2, info);
                r.OptVarint(4, now);
                w.LenField(1, r.ToArray());
                n++;
            }
        }
        Log.Info("api", $"<- social/GetFriendReqList(type={req.Varint(1)}) -> {n} request(s)");
        return Ok("GetFriendReqListResponse", w.ToArray());
    }

    /// <summary>GetFriendRecommendListRequest{1 count} -&gt; {1 avatars}: bots that are not friends yet.</summary>
    public ApiResult GetFriendRecommendList(ApiCall c)
    {
        var req = ProfileApiHandlers.Fields.Parse(c, out _);
        var a = Account(c);
        var w = new ProtoWriter();
        int n = 0;
        if (a != null)
        {
            ulong now = Now;
            foreach (var b in BotRoster.All.Where(b => !a.Online.Social.Friends.Contains(b.Id)).Take(Count(req.Varint(1))))
            {
                w.LenField(1, SocialCodec.BotShare(b, now));
                n++;
            }
        }
        Log.Info("api", $"<- social/GetFriendRecommendList -> {n} bot(s)");
        return Ok("GetFriendRecommendListResponse", w.ToArray());
    }

    /// <summary>Add <paramref name="id"/> as a friend and build the friendAdded notify (call inside the lock).</summary>
    private static byte[] AddFriend(SocialState s, ulong id)
    {
        if (!s.Friends.Contains(id)) s.Friends.Add(id);
        s.FriendRequests.Remove(id);
        return SocialCodec.FriendAdded(s.NextNotifyId++, id);
    }

    private static List<KbePush> FriendPushes(params byte[][] notifies)
    {
        var b = new ServerNotifyBuilder();
        foreach (var n in notifies) b.Friend(n);
        return b.Pushes();
    }

    /// <summary>AddFriendReqRequest{1 toId, 2 reqInfo} -&gt; {1 code}: a bot is accepted at once (Success + friendAdded push);
    /// Invaild 2 for any other id, FriendFull 3 at the const table's cap.</summary>
    public ApiResult AddFriendReq(ApiCall c)
    {
        var req = ProfileApiHandlers.Fields.Parse(c, out _);
        ulong to = req.Varint(1);
        var a = Account(c);
        int code = AddFriendInvalid;
        byte[]? notify = null;
        Mutate(a, x =>
        {
            var s = x.Online.Social;
            if (!BotRoster.IsBot(to)) { code = AddFriendInvalid; return false; }
            if (!s.Friends.Contains(to) && s.Friends.Count >= _online.Config.Const.FriendCap) { code = AddFriendFull; return false; }
            notify = AddFriend(s, to);
            code = 1;
            return true;
        });
        string push = notify != null ? Push(a!.AccountId, FriendPushes(notify)) : "";
        return Code(c, "AddFriendReqResponse", code, $"(to {to}){push}");
    }

    /// <summary>AgreeFriendReqRequest{1 fromId} -&gt; {1 code, 2 fromId}.</summary>
    public ApiResult AgreeFriendReq(ApiCall c)
    {
        var req = ProfileApiHandlers.Fields.Parse(c, out _);
        ulong from = req.Varint(1);
        var a = Account(c);
        int code = AgreeFriendInvalid;
        byte[]? notify = null;
        Mutate(a, x =>
        {
            var s = x.Online.Social;
            if (s.Friends.Contains(from)) { code = AgreeAlreadyFriend; s.FriendRequests.Remove(from); return true; }
            if (!s.FriendRequests.Contains(from) || !BotRoster.IsBot(from)) { code = AgreeFriendInvalid; return false; }
            if (s.Friends.Count >= _online.Config.Const.FriendCap) { code = AgreeSelfFull; return false; }
            notify = AddFriend(s, from);
            code = 1;
            return true;
        });
        string push = notify != null ? Push(a!.AccountId, FriendPushes(notify)) : "";
        var w = CodeWriter(code);
        w.OptVarint(2, from);
        Log.Info("api", $"<- social/AgreeFriendReq({from}) -> code={code}{push}");
        return Ok("AgreeFriendReqResponse", w.ToArray());
    }

    /// <summary>RemoveFriendReqRequest{1 reqType, 2 avatarId} -&gt; {1 code, 2 avatarId}.</summary>
    public ApiResult RemoveFriendReq(ApiCall c)
    {
        var req = ProfileApiHandlers.Fields.Parse(c, out _);
        ulong id = req.Varint(2);
        int code = RemoveFriendReqInvalid;
        Mutate(Account(c), x => { bool ok = x.Online.Social.FriendRequests.Remove(id); if (ok) code = 1; return ok; });
        var w = CodeWriter(code);
        w.OptVarint(2, id);
        Log.Info("api", $"<- social/RemoveFriendReq({id}) -> code={code}");
        return Ok("RemoveFriendReqResponse", w.ToArray());
    }

    /// <summary>DeleteFriendRequest{1 friendId} -&gt; {1 code, 2 friendId} + friendDeleted push; FriendNotExist 3.</summary>
    public ApiResult DeleteFriend(ApiCall c)
    {
        var req = ProfileApiHandlers.Fields.Parse(c, out _);
        ulong id = req.Varint(1);
        var a = Account(c);
        int code = FriendNotExist;
        byte[]? notify = null;
        Mutate(a, x =>
        {
            var s = x.Online.Social;
            if (!s.Friends.Remove(id)) return false;
            s.FriendExtra.Remove(id);
            s.Chats.Remove(id);
            notify = SocialCodec.FriendDeleted(s.NextNotifyId++, id);
            code = 1;
            return true;
        });
        string push = notify != null ? Push(a!.AccountId, FriendPushes(notify)) : "";
        var w = CodeWriter(code);
        w.OptVarint(2, id);
        Log.Info("api", $"<- social/DeleteFriend({id}) -> code={code}{push}");
        return Ok("DeleteFriendResponse", w.ToArray());
    }

    /// <summary>EditFriendExtraInfoRequest{1 friendId, 2 FriendExtraInfo{1 nickName}} -&gt; {1 code}.</summary>
    public ApiResult EditFriendExtraInfo(ApiCall c)
    {
        var req = ProfileApiHandlers.Fields.Parse(c, out _);
        ulong id = req.Varint(1);
        string nick = KbeMsg.ClampUtf8(ProfileApiHandlers.Fields.ParseBytes(req.Bytes(2)).String(1), AvatarProfileCodec.NameMaxBytes);
        int code = FriendNotExist;
        Mutate(Account(c), x =>
        {
            var s = x.Online.Social;
            if (!s.Friends.Contains(id)) return false;
            if (nick.Length == 0) s.FriendExtra.Remove(id); else s.FriendExtra[id] = nick;
            code = 1;
            return true;
        });
        return Code(c, "EditFriendExtraInfoResponse", code, $"(friend {id})");
    }

    /// <summary>GetFriendReqClosedRequest{1 avatar_ids} -&gt; {1 closed_avatar_ids}: the player when requests are closed.</summary>
    public ApiResult GetFriendReqClosed(ApiCall c)
    {
        var req = ProfileApiHandlers.Fields.Parse(c, out _);
        var ids = req.Ids(1);
        var a = Account(c);
        var w = new ProtoWriter();
        bool closed = a != null && a.Online.Social.FriendReqClosed && (ids.Count == 0 || ids.Contains(a.AvatarId));
        if (closed) w.VarintField(1, a!.AvatarId);
        Log.Info("api", $"<- social/GetFriendReqClosed -> {(closed ? "closed" : "open")}");
        return Ok("GetFriendReqClosedResponse", w.ToArray());
    }

    /// <summary>SetFriendReqClosedRequest{1 is_closed} -&gt; {} (persisted).</summary>
    public ApiResult SetFriendReqClosed(ApiCall c)
    {
        bool closed = ProfileApiHandlers.Fields.Parse(c, out _).Varint(1) != 0;
        Mutate(Account(c), x => { x.Online.Social.FriendReqClosed = closed; return true; });
        return Empty(c, "SetFriendReqClosedResponse", $"closed={closed}");
    }

    /// <summary>GetFriendMessagesRequest{1 avatarId, 2 beginId, 3 count} -&gt; {1 msgs FriendMessage, 2 nextId}: the newest
    /// <c>count</c> lines below beginId (0 = from the newest), oldest first; nextId = the oldest id returned while older
    /// lines remain, else 0.</summary>
    public ApiResult GetFriendMessages(ApiCall c)
    {
        var req = ProfileApiHandlers.Fields.Parse(c, out _);
        ulong friend = req.Varint(1), begin = req.Varint(2);
        int count = Count(req.Varint(3));
        var a = Account(c);
        var log = a?.Online.Social.Chats.GetValueOrDefault(friend) ?? [];
        var below = log.Where(l => begin == 0 || l.Id < begin).ToList();
        var page = below.Skip(Math.Max(0, below.Count - count)).ToList();
        var w = new ProtoWriter();
        foreach (var l in page) w.LenField(1, SocialCodec.FriendMessageRow(l));
        if (below.Count > page.Count && page.Count > 0) w.OptVarint(2, page[0].Id);
        Log.Info("api", $"<- social/GetFriendMessages(friend={friend}, begin={begin}) -> {page.Count} line(s)");
        return Ok("GetFriendMessagesResponse", w.ToArray());
    }

    /// <summary>SetFriendMessageReadedRequest{1 avatarId, 2 readedMaxMsgId} -&gt; {}: the friend's lines up to that id are read.</summary>
    public ApiResult SetFriendMessageReaded(ApiCall c)
    {
        var req = ProfileApiHandlers.Fields.Parse(c, out _);
        ulong friend = req.Varint(1), max = req.Varint(2);
        int n = 0;
        Mutate(Account(c), x =>
        {
            foreach (var l in x.Online.Social.Chats.GetValueOrDefault(friend) ?? [])
                if (l.From == friend && !l.Read && l.Id <= max) { l.Read = true; n++; }
            return n > 0;
        });
        return Empty(c, "SetFriendMessageReadedResponse", $"{n} line(s) read (friend {friend})");
    }

    /// <summary>GetAvatarsStateRequest{1 avatarIds} -&gt; {1 states map&lt;u64, AvatarState&gt;}: the player and bots are Idle.</summary>
    public ApiResult GetAvatarsState(ApiCall c)
    {
        var ids = ProfileApiHandlers.Fields.Parse(c, out _).Ids(1);
        var a = Account(c);
        var w = new ProtoWriter();
        int n = 0;
        foreach (var id in ids.Distinct())
        {
            byte[]? state = BotRoster.Get(id) is { } b ? SocialCodec.State(b.State, b.PhotonVersion)
                : a != null && id == a.AvatarId ? SocialCodec.State(BotRoster.StateIdle, "") : null;
            if (state == null) continue;
            var e = new ProtoWriter();
            e.VarintField(1, id);
            e.LenField(2, state);
            w.LenField(1, e.ToArray());
            n++;
        }
        Log.Info("api", $"<- social/GetAvatarsState(ids={ids.Count}) -> {n} state(s)");
        return Ok("GetAvatarsStateResponse", w.ToArray());
    }

    /// <summary>The guild an avatar is in, as far as this server knows: the player's guild for the player and its
    /// members, else the NPC guild a bot belongs to.</summary>
    public static GuildState? GuildOf(LocalAccount a, ulong id)
    {
        var g = a.Online.Guild;
        if (g != null && g.Members.Any(m => m.AvatarId == id)) return g;
        if (id == a.AvatarId) return null;
        return GuildRules.NpcGuilds().FirstOrDefault(n => n.Members.Any(m => m.AvatarId == id));
    }

    /// <summary>GetAvatarGuildInfoRequest{1 avatarIds} -&gt; {1 infos AvatarGuildInfo{1 info, 2 guildId, 3 guildName,
    /// 4 guildLevel, 5 guildIconId, 6 guildIconMd5}} for the player and bots.</summary>
    public ApiResult GetAvatarGuildInfo(ApiCall c)
    {
        var ids = ProfileApiHandlers.Fields.Parse(c, out _).Ids(1);
        var a = Account(c);
        var w = new ProtoWriter();
        int n = 0;
        if (a != null)
        {
            ulong now = Now;
            foreach (var id in ids.Distinct())
            {
                if (SocialCodec.Info(a, id, now) is not { } info) continue;
                var e = new ProtoWriter();
                e.LenField(1, info);
                if (GuildOf(a, id) is { } g)
                {
                    e.OptVarint(2, g.GuildId);
                    e.OptString(3, g.Name);
                    e.OptInt32(4, g.Level);
                    e.OptInt32(5, g.IconId);
                    e.OptString(6, g.Icon);
                }
                w.LenField(1, e.ToArray());
                n++;
            }
        }
        Log.Info("api", $"<- social/GetAvatarGuildInfo(ids={ids.Count}) -> {n} info(s)");
        return Ok("GetAvatarGuildInfoResponse", w.ToArray());
    }

    // ---- guilds --------------------------------------------------------------------------------------------------------

    /// <summary>GetGuildRecommendListRequest{1 count} -&gt; {1 guilds GuildData}: the NPC guilds other than the player's.</summary>
    public ApiResult GetGuildRecommendList(ApiCall c)
    {
        var req = ProfileApiHandlers.Fields.Parse(c, out _);
        var a = Account(c);
        var w = new ProtoWriter();
        int n = 0;
        if (a != null)
            foreach (var g in GuildRules.NpcGuilds().Where(g => g.GuildId != a.Online.Guild?.GuildId).Take(Count(req.Varint(1))))
            {
                w.LenField(1, GuildCodec.GuildData(a, g));
                n++;
            }
        Log.Info("api", $"<- social/GetGuildRecommendList -> {n} guild(s)");
        return Ok("GetGuildRecommendListResponse", w.ToArray());
    }

    /// <summary>GetGuildInfosRequest{1 guildIds, 2 guildNames} -&gt; {1 guilds}: the player's guild and the NPC guilds whose
    /// id matches or whose name contains a requested name (case-insensitive).</summary>
    public ApiResult GetGuildInfos(ApiCall c)
    {
        var a = Account(c);
        var ids = new HashSet<ulong>();
        var names = new List<string>();
        try
        {
            var pr = new ProtoReader(c.Request);
            while (pr.ReadTag(out int f, out int wire))
            {
                if (f == 1 && wire == 0) ids.Add(pr.Varint());
                else if (f == 1 && wire == 2) { var sub = new ProtoReader(pr.Bytes()); while (!sub.End) ids.Add(sub.Varint()); }
                else if (f == 2 && wire == 2) names.Add(System.Text.Encoding.UTF8.GetString(pr.Bytes()).Trim());
                else pr.Skip(wire);
            }
        }
        catch (FormatException) { Log.Warn("api", "social/GetGuildInfos: malformed request; answered as empty"); }
        var w = new ProtoWriter();
        int n = 0;
        if (a != null)
        {
            var all = (a.Online.Guild is { } own ? new[] { own } : []).Concat(GuildRules.NpcGuilds().Where(g => g.GuildId != a.Online.Guild?.GuildId));
            foreach (var g in all)
            {
                bool hit = ids.Contains(g.GuildId) || names.Any(s => s.Length > 0 && g.Name.Contains(s, StringComparison.OrdinalIgnoreCase));
                if (!hit) continue;
                w.LenField(1, GuildCodec.GuildData(a, g));
                n++;
            }
        }
        Log.Info("api", $"<- social/GetGuildInfos(ids={ids.Count}, names={names.Count}) -> {n} guild(s)");
        return Ok("GetGuildInfosResponse", w.ToArray());
    }

    /// <summary>AddGuildReqRequest{1 guildId, 2 reqInfo} -&gt; {1 code}: an NPC guild accepts at once (auto-join): Success,
    /// then alias 29 (200, GUILD_INFOS) + alias 35 make the client InGuild. InGuild 4, Punishment 5 within an hour of a
    /// normal quit, GuildFull 6, Invaild 2 for an unknown guild.</summary>
    public ApiResult AddGuildReq(ApiCall c)
    {
        var req = ProfileApiHandlers.Fields.Parse(c, out _);
        ulong guildId = req.Varint(1);
        var a = Account(c);
        int code = AddGuildInvalid;
        List<KbePush> pushes = [];
        Mutate(a, x =>
        {
            ulong now = Now;
            if (x.Online.Guild != null) { code = AddGuildInGuild; return false; }
            if (x.Online.LastLeftGuildTime != 0 && now < x.Online.LastLeftGuildTime + GuildRules.RejoinPunishment) { code = AddGuildPunishment; return false; }
            var npc = GuildRules.NpcById(guildId);
            if (npc == null) { code = AddGuildInvalid; return false; }
            if (npc.Members.Count >= GuildRules.Cap(npc.Level)) { code = AddGuildFull; return false; }
            var g = GuildOps.JoinNpc(x, npc, now);
            pushes = GuildCodec.EnterPushes(x, g);
            code = 1;
            return true;
        });
        string push = Push(a?.AccountId ?? 0, pushes);
        return Code(c, "AddGuildReqResponse", code, $"(guild {guildId:x}){push}");
    }

    /// <summary>GetGuildMembersInfoRequest{1 memberIds} -&gt; {1 members GuildMemberInfo{1 shareData, 2 type, 3 activity,
    /// 4 recentlyActivity}}: the requested members of the player's guild (all when none is named). The only source of the
    /// member names / levels / icons (alias 35 carries ids, types and activity only).</summary>
    public ApiResult GetGuildMembersInfo(ApiCall c)
    {
        var ids = ProfileApiHandlers.Fields.Parse(c, out _).Ids(1);
        var a = Account(c);
        var w = new ProtoWriter();
        int n = 0;
        if (a?.Online.Guild is { } g)
        {
            ulong now = Now;
            foreach (var m in g.Members.Where(m => ids.Count == 0 || ids.Contains(m.AvatarId)))
            {
                if (SocialCodec.ShareOf(a, m.AvatarId, now) is not { } share) continue;
                var e = new ProtoWriter();
                e.LenField(1, share);
                e.OptInt32(2, m.Type);
                e.OptInt32(3, m.Atp);
                e.OptInt32(4, m.Atp);
                w.LenField(1, e.ToArray());
                n++;
            }
        }
        Log.Info("api", $"<- social/GetGuildMembersInfo(ids={ids.Count}) -> {n} member(s)");
        return Ok("GetGuildMembersInfoResponse", w.ToArray());
    }

    /// <summary>GetGuildReqListRequest{1 beginId, 2 count} -&gt; {1 reqs GuildReqInfo{1 id, 2 avatarInfo, 3 reqInfo,
    /// 4 createTime}, 2 nextId 0}: the bot applicants of the player's own guild.</summary>
    public ApiResult GetGuildReqList(ApiCall c)
    {
        var req = ProfileApiHandlers.Fields.Parse(c, out _);
        var a = Account(c);
        var w = new ProtoWriter();
        int n = 0;
        if (a?.Online.Guild is { } g && GuildRules.CanManage(a))
        {
            ulong now = Now;
            foreach (var ap in g.Applicants.Take(Count(req.Varint(2))))
            {
                if (SocialCodec.Info(a, ap.AvatarId, now) is not { } info) continue;
                var r = new ProtoWriter();
                r.OptVarint(1, ap.AvatarId);
                r.LenField(2, info);
                r.OptString(3, ap.ReqInfo);
                r.OptVarint(4, ap.Time);
                w.LenField(1, r.ToArray());
                n++;
            }
        }
        Log.Info("api", $"<- social/GetGuildReqList -> {n} applicant(s)");
        return Ok("GetGuildReqListResponse", w.ToArray());
    }

    /// <summary>AgreeGuildReqRequest{1 avatarId} -&gt; {1 code}: the applicant becomes a member (guildMemberJoined +
    /// guildReqDeleted pushes); NoPermissions 6 for a plain member, GuildFull 7 at the level's cap, Invaild 2.</summary>
    public ApiResult AgreeGuildReq(ApiCall c)
    {
        ulong id = ProfileApiHandlers.Fields.Parse(c, out _).Varint(1);
        var a = Account(c);
        int code = AgreeGuildInvalid;
        List<KbePush> pushes = [];
        Mutate(a, x =>
        {
            var g = x.Online.Guild;
            if (g == null) { code = AgreeGuildInvalid; return false; }
            if (!GuildRules.CanManage(x)) { code = AgreeGuildNoPermissions; return false; }
            var ap = g.Applicants.FirstOrDefault(p => p.AvatarId == id);
            if (ap == null) { code = AgreeGuildInvalid; return false; }
            if (g.Members.Count >= GuildRules.Cap(g.Level)) { code = AgreeGuildFull; return false; }
            ulong now = Now;
            g.Applicants.Remove(ap);
            g.Members.Add(new GuildMember { AvatarId = id, Type = GuildRules.Member, JoinTime = now });
            GuildRules.AddLog(g, GuildRules.LogJoin, x.AvatarId, id, now);
            pushes = GuildCodec.Pushes(GuildCodec.MemberJoined(g.GuildId, id), GuildCodec.ReqDeleted(g.GuildId, id));
            code = 1;
            return true;
        });
        string push = Push(a?.AccountId ?? 0, pushes);
        return Code(c, "AgreeGuildReqResponse", code, $"(applicant {id}){push}");
    }

    /// <summary>RemoveGuildReqRequest{1 avatarId} -&gt; {1 code, 2 avatarId} + guildReqDeleted.</summary>
    public ApiResult RemoveGuildReq(ApiCall c)
    {
        ulong id = ProfileApiHandlers.Fields.Parse(c, out _).Varint(1);
        var a = Account(c);
        int code = RemoveGuildInvalid;
        List<KbePush> pushes = [];
        Mutate(a, x =>
        {
            var g = x.Online.Guild;
            if (g == null) { code = RemoveGuildInvalid; return false; }
            if (!GuildRules.CanManage(x)) { code = RemoveGuildNoPermissions; return false; }
            if (g.Applicants.RemoveAll(p => p.AvatarId == id) == 0) { code = RemoveGuildInvalid; return false; }
            pushes = GuildCodec.Pushes(GuildCodec.ReqDeleted(g.GuildId, id));
            code = 1;
            return true;
        });
        string push = Push(a?.AccountId ?? 0, pushes);
        var w = CodeWriter(code);
        w.OptVarint(2, id);
        Log.Info("api", $"<- social/RemoveGuildReq({id}) -> code={code}{push}");
        return Ok("RemoveGuildReqResponse", w.ToArray());
    }

    /// <summary>GetGuildJoinLimitResponse{1 joinLvLimit, 2 autoJoinEnable, 3 autoJoinLvLimit}.</summary>
    public ApiResult GetGuildJoinLimit(ApiCall c)
    {
        var g = Account(c)?.Online.Guild;
        var w = new ProtoWriter();
        if (g != null)
        {
            w.OptInt32(1, g.JoinLvLimit);
            w.OptBool(2, g.AutoJoin);
            w.OptInt32(3, g.AutoJoinLvLimit);
        }
        Log.Info("api", $"<- social/GetGuildJoinLimit -> {(g != null ? $"lv {g.JoinLvLimit}, auto {g.AutoJoin} (lv {g.AutoJoinLvLimit})" : "no guild")}");
        return Ok("GetGuildJoinLimitResponse", w.ToArray());
    }

    /// <summary>SetGuildJoinLimitRequest{1 joinLvLimit, 2 autoJoinEnable, 3 autoJoinLvLimit} -&gt; {1 code} (captain / vice).</summary>
    public ApiResult SetGuildJoinLimit(ApiCall c)
    {
        var req = ProfileApiHandlers.Fields.Parse(c, out _);
        int lv = (int)req.Varint(1), autoLv = (int)req.Varint(3);
        bool auto = req.Varint(2) != 0;
        int code = JoinLimitInvalid;
        Mutate(Account(c), x =>
        {
            var g = x.Online.Guild;
            if (g == null || lv < 0 || autoLv < 0) { code = JoinLimitInvalid; return false; }
            if (!GuildRules.CanManage(x)) { code = JoinLimitNoPermissions; return false; }
            g.JoinLvLimit = lv;
            g.AutoJoin = auto;
            g.AutoJoinLvLimit = autoLv;
            code = 1;
            return true;
        });
        return Code(c, "SetGuildJoinLimitResponse", code, $"(lv {lv}, auto {auto}, auto lv {autoLv})");
    }

    /// <summary>GetGuildLogListRequest{1 beginId, 2 count} -&gt; {1 logs GuildLog{1 id, 2 type, 3 targetName, 4 extraInfo,
    /// 5 createTime, 6 operatorName}, 2 nextId}: newest first, below beginId (0 = from the newest).</summary>
    public ApiResult GetGuildLogList(ApiCall c)
    {
        var req = ProfileApiHandlers.Fields.Parse(c, out _);
        ulong begin = req.Varint(1);
        int count = Count(req.Varint(2));
        var a = Account(c);
        var w = new ProtoWriter();
        int n = 0;
        if (a?.Online.Guild is { } g)
        {
            var below = g.Log.Where(l => begin == 0 || l.Id < begin).OrderByDescending(l => l.Id).ToList();
            var page = below.Take(count).ToList();
            foreach (var l in page)
            {
                var e = new ProtoWriter();
                e.OptVarint(1, l.Id);
                e.OptVarint(2, l.Type);
                e.OptString(3, SocialCodec.NameOf(a, l.TargetId));
                e.OptInt32(4, l.Extra);
                e.OptVarint(5, l.Time);
                e.OptString(6, SocialCodec.NameOf(a, l.OperatorId));
                w.LenField(1, e.ToArray());
                n++;
            }
            if (below.Count > page.Count && page.Count > 0) w.OptVarint(2, page[^1].Id);
        }
        Log.Info("api", $"<- social/GetGuildLogList(begin={begin}) -> {n} log(s)");
        return Ok("GetGuildLogListResponse", w.ToArray());
    }

    // ---- push ----------------------------------------------------------------------------------------------------------

    /// <summary>push/UploadDeviceToken -&gt; {1 isSuccess = true} (no push service offline; the token is not stored).</summary>
    public ApiResult UploadDeviceToken(ApiCall c)
    {
        Log.Info("api", "<- push/UploadDeviceToken -> isSuccess=true (not stored)");
        var w = new ProtoWriter();
        w.OptBool(1, true);
        return ApiResult.Ok(PushPkg + "UploadDeviceTokenResponse", w.ToArray());
    }
}
