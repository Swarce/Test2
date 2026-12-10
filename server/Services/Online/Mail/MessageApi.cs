using Cnr.Core;
using Cnr.Services.Account;
using Cnr.Services.Frontend;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Rewards;

namespace Cnr.Services.Online.Mail;

/// <summary>
/// The <c>/api message/*</c> mailbox (online-full.md §3.8, onl_guild_social §5; package riovox.protocol.message.client). The mail
/// UI never applies attachments itself: the first ReadMessage of a mail with attachments (sent only by the Collect button)
/// is the claim, applied by the reward engine and pushed once as alias 1 notifyReceiveReward on the live connection
/// (the only in-session apply path); TakeAllRewards claims every uncollected mail with one merged alias 1. A collected
/// mail answers OPERATION_DUPLICATED and grants nothing. Expected; to be confirmed on a device.
/// </summary>
public sealed class MessageApi
{
    public const string Pkg = "riovox.protocol.message.client.";
    // ReadMessageResponse.ErrorCode
    public const int Success = 0, NotExists = 1, Duplicated = 2;
    public const int DefaultCount = 12, MaxCount = 50;

    internal static TimeSpan PushTimeout = TimeSpan.FromSeconds(2);

    private readonly AccountStore _store;
    private readonly IKbeSessions? _sessions;
    private readonly OnlineServices _online;

    public MessageApi(AccountStore store, IKbeSessions? sessions, OnlineServices online)
    {
        _store = store;
        _sessions = sessions;
        _online = online;
    }

    public static MessageApi Register(FrontendService api, AccountStore store, IKbeSessions? sessions, OnlineServices online)
    {
        var h = new MessageApi(store, sessions, online);
        void R(string method, Func<ApiCall, ApiResult> fn) => api.Register(new ApiHandler("message", method, fn));
        R("GetUnReadMessageCount", h.GetUnReadMessageCount);
        R("GetMessages", h.GetMessages);
        R("ReadMessage", h.ReadMessage);
        R("TakeAllRewards", h.TakeAllRewards);
        R("ClearMessages", h.ClearMessages);
        return h;
    }

    private CommonCtx Ctx(ulong accountId) => new(accountId, _store, _store.Clock, _online.Config, _online.Settings);

    /// <summary>The account after its migration (the welcome mail is seeded there; a fresh save can poll the mailbox
    /// before its world login).</summary>
    private LocalAccount? Account(ApiCall c)
    {
        var a = _store.ForApi(c.Token);
        if (a == null || a.Online.SchemaVersion >= OnlineMigration.Current) return a;
        Ctx(a.AccountId).Mutate(_ => false);
        return _store.Get(a.AccountId) ?? a;
    }

    private string Push(ulong accountId, List<KbePush> pushes)
    {
        if (pushes.Count == 0) return "";
        if (_sessions == null) return ", no session (next login carries the items)";
        var t = OnlinePush.TrySend(_sessions, accountId, pushes);
        try
        {
            if (!t.Wait(PushTimeout)) return $", push still pending after {PushTimeout.TotalSeconds:0.#} s (the items are saved either way)";
            return t.Result ? ", alias 1 pushed" : ", not in the world (next login carries the items)";
        }
        catch (AggregateException) { return ", push failed (next login carries the items)"; }
    }

    /// <summary>GetUnReadMessageCountResponse{1 count}: mails not read (collected) yet.</summary>
    public ApiResult GetUnReadMessageCount(ApiCall c)
    {
        var a = Account(c);
        int n = a != null ? MailBox.Unread(a.Online.Mail) : 0;
        Log.Info("api", $"<- message/GetUnReadMessageCount -> {n}");
        var w = new ProtoWriter();
        w.OptInt32(1, n);
        return ApiResult.Ok(Pkg + "GetUnReadMessageCountResponse", w.ToArray());
    }

    /// <summary>MessageDetail{1 id, 2 hasRead, 3 createTime, 4 expiryTime, 5 attachments (always set: the list reads its
    /// count), 6 content{1 title, 2 header, 3 body [MessageItem{1 MI_Text{1 content}}]} (always set: the title is
    /// dereferenced), 7 tag "" (system mail)}.</summary>
    public static byte[] Detail(MailEntry m)
    {
        var text = new ProtoWriter();
        text.OptString(1, m.Body);
        var item = new ProtoWriter();
        item.LenField(1, text.ToArray());
        var content = new ProtoWriter();
        content.OptString(1, m.Title);
        content.OptString(2, m.Header);
        content.LenField(3, item.ToArray());
        var w = new ProtoWriter();
        w.OptVarint(1, m.Id);
        w.OptBool(2, m.Read);
        CommonCodec.WriteInt32(w, 3, (int)Math.Min(m.Time, int.MaxValue));
        CommonCodec.WriteInt32(w, 4, (int)Math.Min(m.Expiry, int.MaxValue));
        CommonCodec.WriteRewards(w, 5, m.Attachments);
        w.LenField(6, content.ToArray());
        return w.ToArray();
    }

    /// <summary>GetMessagesRequest{1 languageCode, 2 cursorId (2^64-1 = first page), 3 count} -&gt; {1 hasMoreData,
    /// 2 nextCursorId = the last id returned, 3 details}: mails below the cursor, newest first.</summary>
    public ApiResult GetMessages(ApiCall c)
    {
        var req = Profile.ProfileApiHandlers.Fields.Parse(c, out _);
        ulong cursor = req.Varint(2);
        if (cursor == 0) cursor = ulong.MaxValue;
        int count = req.Varint(3) == 0 ? DefaultCount : (int)Math.Min(req.Varint(3), MaxCount);
        var a = Account(c);
        var below = (a?.Online.Mail.Mails ?? []).Where(m => m.Id < cursor).OrderByDescending(m => m.Id).ToList();
        var page = below.Take(count).ToList();
        var w = new ProtoWriter();
        w.OptBool(1, below.Count > page.Count);
        if (page.Count > 0) w.OptVarint(2, page[^1].Id);
        foreach (var m in page) w.LenField(3, Detail(m));
        Log.Info("api", $"<- message/GetMessages(cursor={cursor}, count={count}) -> {page.Count} mail(s){(below.Count > page.Count ? ", more" : "")}");
        return ApiResult.Ok(Pkg + "GetMessagesResponse", w.ToArray());
    }

    /// <summary>ReadMessageRequest{1 id} -&gt; {1 errorCode SUCCESS 0 / MESSAGE_NOT_EXISTS 1 / OPERATION_DUPLICATED 2,
    /// 2 attachments}. First read = mark read and, with attachments, the claim (engine apply + alias 1).</summary>
    public ApiResult ReadMessage(ApiCall c)
    {
        ulong id = Profile.ProfileApiHandlers.Fields.Parse(c, out _).Varint(1);
        var a = Account(c);
        int code = NotExists;
        AppliedRewards? res = null;
        if (a != null)
        {
            var ctx = Ctx(a.AccountId);
            ctx.Mutate(x =>
            {
                var m = x.Online.Mail.Mails.FirstOrDefault(e => e.Id == id);
                if (m == null) { code = NotExists; return false; }
                if (m.Read) { code = Duplicated; return false; }
                m.Read = true;
                if (m.Attachments.Count > 0 && !m.Claimed)
                {
                    m.Claimed = true;
                    res = RewardEngine.Apply(x, m.Attachments, RewardSource.ServerPush, ctx.Now, ctx.Config);
                }
                code = Success;
                return true;
            });
        }
        string push = res != null ? Push(a!.AccountId, [.. res.Before, .. res.After]) : "";
        var w = new ProtoWriter();
        w.OptInt32(1, code);
        if (code == Success) CommonCodec.WriteRewards(w, 2, res?.Granted ?? []);
        Log.Info("api", $"<- message/ReadMessage({id}) -> errorCode={code}{(res != null ? $" claimed [{string.Join(" ", res.Granted)}]" : "")}{push}");
        return ApiResult.Ok(Pkg + "ReadMessageResponse", w.ToArray());
    }

    /// <summary>TakeAllRewardsResponse{1 results MessageResult{1 id, 2 attachments}}: every uncollected mail with
    /// attachments is claimed and marked read; one merged alias 1.</summary>
    public ApiResult TakeAllRewards(ApiCall c)
    {
        var a = Account(c);
        var claimed = new List<MailEntry>();
        AppliedRewards? res = null;
        if (a != null)
        {
            var ctx = Ctx(a.AccountId);
            ctx.Mutate(x =>
            {
                var all = new List<Reward>();
                foreach (var m in x.Online.Mail.Mails.Where(m => !m.Read && !m.Claimed && m.Attachments.Count > 0).OrderByDescending(m => m.Id))
                {
                    m.Read = m.Claimed = true;
                    all.AddRange(m.Attachments);
                    claimed.Add(m);
                }
                if (claimed.Count == 0) return false;
                res = RewardEngine.Apply(x, all, RewardSource.ServerPush, ctx.Now, ctx.Config);
                return true;
            });
        }
        string push = res != null ? Push(a!.AccountId, [.. res.Before, .. res.After]) : "";
        var w = new ProtoWriter();
        foreach (var m in claimed)
        {
            var r = new ProtoWriter();
            r.OptVarint(1, m.Id);
            CommonCodec.WriteRewards(r, 2, m.Attachments);
            w.LenField(1, r.ToArray());
        }
        Log.Info("api", $"<- message/TakeAllRewards -> {claimed.Count} mail(s) claimed{push}");
        return ApiResult.Ok(Pkg + "TakeAllRewardsResponse", w.ToArray());
    }

    /// <summary>ClearMessagesResponse{1 isSuccess = true}: every read mail is deleted.</summary>
    public ApiResult ClearMessages(ApiCall c)
    {
        var a = Account(c);
        int n = 0;
        if (a != null) Ctx(a.AccountId).Mutate(x => { n = x.Online.Mail.Mails.RemoveAll(m => m.Read); return n > 0; });
        Log.Info("api", $"<- message/ClearMessages -> {n} read mail(s) deleted");
        var w = new ProtoWriter();
        w.OptBool(1, true);
        return ApiResult.Ok(Pkg + "ClearMessagesResponse", w.ToArray());
    }
}
