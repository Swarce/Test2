using Cnr.Core;
using Cnr.Services.Account;

namespace Cnr.Services.Kbe;

/// <summary>The connection side the KBE handlers write to: one whole server-&gt;client message (id + payload). The
/// implementation frames it (uint16 id, uint16 length, payload) and writes it on the connection's send lock.</summary>
public interface IKbeOut
{
    Task Send(ushort msgId, byte[] payload);
}

/// <summary>
/// Avatar profile base methods (rename, signature, icon frame, chat bubble, records, custom actions, slot messages,
/// private-chat echo, weapon-slot unlock, quiet drops) and the two profile CommonRequests (OperateUserFlags,
/// NewExtendUgcItemLimit). Same shape as KbeListener's CommonRequest handling: the arguments are parsed
/// synchronously (before the first await), then the replies are awaited in order through <see cref="IKbeOut"/>.
/// Persisted state lives in <see cref="AccountStore"/> and comes back at login (AvatarDataBuilder, the login 511).
/// Every handled request logs one line "&lt;- name(args) -&gt; result"; device checks grep for it.
/// Expected behaviour of every reply here is from the client's disassembly; to be confirmed on a device.
/// </summary>
public sealed class AvatarProfileHandlers(AccountStore store)
{
    private long _msgId;

    // Bounds on the persisted collections whose keys the client chooses; each is re-saved on every request, and the
    // records, frames and bubbles go into every login AvatarData. Far above anything the client uses.
    /// <summary>Distinct record keys stored; a new key over the cap is not stored (an existing key still updates).</summary>
    public const int MaxRecords = 256;
    /// <summary>Distinct (flagType, key) user flags stored; a new flag over the cap is not stored.</summary>
    public const int MaxUserFlags = 256;
    /// <summary>Icon frames / chat bubbles listed for the login; the oldest drops out (the current one is the newest).</summary>
    public const int MaxIconFrames = 256, MaxChatBubbles = 256;

    /// <summary>CustomAction.WatchAdsForGem.</summary>
    public const int CustomActionWatchAdsForGem = 1;
    /// <summary>The code notifyCustomAction(WatchAdsForGem) gets; any non-200 works (the client tests == 200 only).</summary>
    public const int CustomActionRefusedCode = -1;

    /// <summary>Store records[key] = value under the store lock. Key 10 is never stored (D1); a new key over
    /// <see cref="MaxRecords"/> is refused. Returns true when the account changed.</summary>
    public static bool SetRecord(LocalAccount a, uint key, uint value)
    {
        if (key == AvatarDef.PinnedRecordKey) return false;
        if (a.Records.TryGetValue(key, out var old)) { a.Records[key] = value; return old != value; }
        if (a.Records.Count >= MaxRecords) return false;
        a.Records[key] = value;
        return true;
    }

    /// <summary>Add an id to a most-recent-last list, dropping the oldest past <paramref name="max"/>.</summary>
    private static bool AddBounded(List<uint> list, uint id, int max)
    {
        if (list.Contains(id)) return false;
        list.Add(id);
        if (list.Count > max) list.RemoveRange(0, list.Count - max);
        return true;
    }

    /// <summary>True for the base-method utypes this class answers or deliberately drops.</summary>
    public static bool Handles(ushort utype) => utype is
        AvatarDef.Req.ModifyAvatarNickName or AvatarDef.Req.ModifyAvatarIconFrame or AvatarDef.Req.ModifyChatBubble or
        AvatarDef.Req.ModifyIntroduction or AvatarDef.Req.UpdateAvatarStateNew or AvatarDef.Req.SendMessage or
        AvatarDef.Req.UnlockWeaponSlots or AvatarDef.Req.NotifyPropsExpired or AvatarDef.Req.NotifyCustomAction or
        AvatarDef.Req.ExtendUgcItemLimit or AvatarDef.Req.AddProps or AvatarDef.Req.GetSlotBroadcastMessages or
        AvatarDef.Req.UpdateAvatarRecord;

    private static Task Method(IKbeOut o, int eid, byte alias, byte[] args)
        => o.Send(KbeMsg.Client_onRemoteMethodCall, KbeMsg.RemoteMethodCall(eid, AvatarDef.UseMethodAlias, alias, args));

    private static Task Props(IKbeOut o, int eid, params (ushort, byte[])[] props)
        => o.Send(KbeMsg.Client_onUpdatePropertys, KbeMsg.UpdatePropertys(eid, AvatarDef.UsePropertyAlias, props));

    /// <summary>
    /// Handle one base call whose utype <see cref="Handles"/> accepted; <paramref name="r"/> is positioned at the
    /// arguments. A short body throws <see cref="KbeShort"/> and an over-long UNICODE length throws
    /// <see cref="FormatException"/>, both before anything is persisted or sent; the caller logs and ignores them.
    /// </summary>
    public async Task Handle(IKbeOut o, ulong accountId, int eid, ushort utype, KbeReader r)
    {
        const int ok = AvatarDef.SuccessCode;
        switch (utype)
        {
            case AvatarDef.Req.ModifyAvatarNickName:
            {
                // The client never writes Avatar.name itself: ReNameWindow re-reads it (property 13) when alias 43
                // arrives, so the property push MUST come first. On 200 the client also does records[4] += 1 and,
                // with useCard, nickNameCard -= 1; mirror both so the next login agrees.
                string name = KbeMsg.ClampUtf8(r.Unicode(), AvatarProfileCodec.NameMaxBytes);
                byte useCard = r.U8();
                if (string.IsNullOrWhiteSpace(name))
                {
                    await Method(o, eid, AvatarDef.Method_onModifyAvatarNickNameResult, AvatarProfileCodec.RenameResult(-1, name, useCard));
                    Log.Info("kbe", $"<- reqModifyAvatarNickName(len={name.Length}, useCard={useCard}) -> onModifyAvatarNickNameResult(-1) (blank name)");
                    break;
                }
                store.Mutate(accountId, a =>
                {
                    a.Nickname = name;
                    if (useCard != 0 && a.NickNameCards > 0) a.NickNameCards--;
                    SetRecord(a, 4, a.Records.GetValueOrDefault(4u) + 1);
                });
                await Props(o, eid, (AvatarDef.Prop_name, KbeMsg.StringProp(name, AvatarProfileCodec.NameMaxBytes)));
                await Method(o, eid, AvatarDef.Method_onModifyAvatarNickNameResult, AvatarProfileCodec.RenameResult(ok, name, useCard));
                // The chosen name is personal data: logged by length only, like every other user text.
                Log.Info("kbe", $"<- reqModifyAvatarNickName(len={name.Length}, useCard={useCard}) -> 511{{13}} + onModifyAvatarNickNameResult(200)");
                break;
            }
            case AvatarDef.Req.ModifyIntroduction:
            {
                // No client result method exists: property 11 is the only completion signal (its callback closes
                // the signature window and the spinner).
                string text = KbeMsg.ClampUtf8(r.Unicode(), AvatarProfileCodec.IntroductionMaxBytes);
                store.Mutate(accountId, a => a.Introduction = text);
                await Props(o, eid, (AvatarDef.Prop_introduction, KbeMsg.StringProp(text, AvatarProfileCodec.IntroductionMaxBytes)));
                Log.Info("kbe", $"<- reqModifyIntroduction(len={text.Length}) -> 511{{11}}");
                break;
            }
            case AvatarDef.Req.UpdateAvatarRecord:
            {
                uint key = r.U32(), value = r.U32();
                if (key == AvatarDef.PinnedRecordKey)
                {
                    // D1: record 10 stays 0 on the client (bot damage factor and AI map variant). No reply, no store.
                    Log.Info("kbe", $"<- reqUpdateAvatarRecord({key}, {value}) -> ignored (record {key} pinned 0)");
                    break;
                }
                bool kept = true;
                store.MutateIf(accountId, a =>
                {
                    kept = a.Records.ContainsKey(key) || a.Records.Count < MaxRecords;
                    return SetRecord(a, key, value);
                });
                // Over the cap the reply still goes out (the client applies it in-session); it only is not stored.
                await Method(o, eid, AvatarDef.Method_onUpdateAvatarRecordResult, AvatarProfileCodec.RecordResult(ok, key, value));
                Log.Info("kbe", $"<- reqUpdateAvatarRecord({key}, {value}) -> onUpdateAvatarRecordResult(200)" +
                                (kept ? "" : $" (not stored: {MaxRecords} record keys)"));
                break;
            }
            case AvatarDef.Req.ModifyAvatarIconFrame:
            {
                // The client re-reads Avatar.iconFrameId (property 9) when alias 65 arrives, and its getter zeroes it
                // unless the frame is in AvatarData.userIconFrames, so the frame is recorded for the next login too.
                int frameId = r.I32();
                store.Mutate(accountId, a =>
                {
                    a.IconFrameId = frameId;
                    if (frameId > 0) AddBounded(a.UserIconFrames, (uint)frameId, MaxIconFrames);
                });
                await Props(o, eid, (AvatarDef.Prop_iconFrameId, AvatarProfileCodec.Int32Prop(frameId)));
                await Method(o, eid, AvatarDef.Method_onReqModifyAvatarIconFrame, AvatarProfileCodec.IconFrameResult(ok, frameId));
                Log.Info("kbe", $"<- reqModifyAvatarIconFrame({frameId}) -> 511{{9}} + onReqModifyAvatarIconFrame(200)");
                break;
            }
            case AvatarDef.Req.ModifyChatBubble:
            {
                // On 200 the client writes equippeds.chatBubbleId itself; persist it for EquippedData field 6.
                int bubbleId = r.I32();
                store.Mutate(accountId, a =>
                {
                    a.ChatBubbleId = bubbleId;
                    if (bubbleId > 0) AddBounded(a.ChatBubbles, (uint)bubbleId, MaxChatBubbles);
                });
                await Method(o, eid, AvatarDef.Method_onReqModifyChatBubble, AvatarProfileCodec.ChatBubbleResult(ok, bubbleId));
                Log.Info("kbe", $"<- reqModifyChatBubble({bubbleId}) -> onReqModifyChatBubble(200)");
                break;
            }
            case AvatarDef.Req.NotifyCustomAction:
            {
                int action = r.I32();
                string text = r.Unicode();
                int extra = r.I32();
                r.I32(); r.I32();                     // a, b (unused by the reply)
                if (action == CustomActionWatchAdsForGem)
                {
                    // CommonCtrl::OnCustomActionResult (0x3F37DF0), action 1 on 200: AdsTimePrefs, then `cbz x19` on the
                    // RewardList (0x3F3804C), which the Avatar layer passes as null for an empty blob (0x3D69F9C) -> NRE.
                    // A non-200 still closes the spinner (RequestServerResultCtrl::Exit at 0x3F37FAC, before the 200 test)
                    // and the Avatar layer skips AddDailyLimitNum. No ads offline, so no gems.
                    await Method(o, eid, AvatarDef.Method_onCustomActionResultNew,
                        AvatarProfileCodec.CustomActionResult(CustomActionRefusedCode, action, extra, Array.Empty<byte>()));
                    Log.Info("kbe", $"<- notifyCustomAction(action={action}, extra={extra}, len={text.Length}) -> onCustomActionResultNew({CustomActionRefusedCode}) (WatchAdsForGem: no ads offline)");
                    break;
                }
                var rec = AvatarProfileCodec.CustomActionRecord(action, extra);
                if (rec is { } kv && kv.Key != AvatarDef.PinnedRecordKey)
                    store.MutateIf(accountId, a => SetRecord(a, kv.Key, kv.Value));
                await Method(o, eid, AvatarDef.Method_onCustomActionResultNew,
                    AvatarProfileCodec.CustomActionResult(ok, action, extra, Array.Empty<byte>()));
                Log.Info("kbe", $"<- notifyCustomAction(action={action}, extra={extra}, len={text.Length}) -> onCustomActionResultNew(200, no rewards)" +
                                (rec is { } p ? $" record[{p.Key}]={p.Value}" : ""));
                break;
            }
            case AvatarDef.Req.GetSlotBroadcastMessages:
                await Method(o, eid, AvatarDef.Method_onReqGetSlotBroadcastMessages, AvatarProfileCodec.SlotBroadcastMessagesResult(Array.Empty<byte>()));
                Log.Info("kbe", "<- reqGetSlotBroadcastMessages() -> onReqGetSlotBroadcastMessages(empty)");
                break;
            case AvatarDef.Req.SendMessage:
            {
                // Only type 3 (private chat) is acted on by the client (a local echo); the rest are ignored there.
                int type = r.I32();
                ulong target = r.U64();
                string msg = KbeMsg.ClampUtf8(r.Unicode(), AvatarProfileCodec.MessageMaxBytes);
                if (type != 3)
                {
                    Log.Info("kbe", $"<- reqSendMessage(type={type}, target={target}, len={msg.Length}) -> dropped (only type 3 is echoed)");
                    break;
                }
                ulong msgId = (ulong)Interlocked.Increment(ref _msgId);
                await Method(o, eid, AvatarDef.Method_onSendMessageResult, AvatarProfileCodec.SendMessageResult(ok, type, target, msg, msgId));
                Log.Info("kbe", $"<- reqSendMessage(type={type}, target={target}, len={msg.Length}) -> onSendMessageResult(200, msgId={msgId})");
                break;
            }
            case AvatarDef.Req.UnlockWeaponSlots:
            {
                // newLimit = current + 1, capped at the client's maximum (EquipCodec.MaxWeaponSlots); idempotent at the cap.
                uint newLimit = 0;
                if (!store.MutateIf(accountId, a =>
                    {
                        uint current = AvatarDataBuilder.WeaponLimit(a);
                        newLimit = Math.Min(current + 1, EquipCodec.MaxWeaponSlots);
                        if (a.WeaponLimitNum == newLimit) return false;     // already at the cap: no save
                        a.WeaponLimitNum = newLimit;
                        return true;
                    }))
                    newLimit = EquipCodec.MaxWeaponSlots;
                await Method(o, eid, AvatarDef.Method_onUnlockWeaponSlotsResult, AvatarProfileCodec.UnlockWeaponSlotsResult(ok, newLimit));
                Log.Info("kbe", $"<- reqUnlockWeaponSlots() -> onUnlockWeaponSlotsResult(200, {newLimit})");
                break;
            }
            case AvatarDef.Req.UpdateAvatarStateNew:
            case AvatarDef.Req.NotifyPropsExpired:
            case AvatarDef.Req.ExtendUgcItemLimit:
            case AvatarDef.Req.AddProps:
                // Fire-and-forget: the client has no reply method for these (5 presence, 53 try-card expiry) or no
                // live caller (65, 77). Debug level: utype 5 alone arrives dozens of times per session.
                Log.Debug("kbe", $"<- utype {utype} (no reply method) -> dropped");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(utype), utype, "not an avatar profile utype");
        }
    }

    /// <summary>
    /// OperateUserFlagsRequest{opType=1, flagType=2, key=3, value=4 int64}: the client has already applied the flag
    /// (SetUserFlagLocally) and passes a null callback, so nothing is sent back. Persist only. A malformed body is
    /// logged and ignored.
    /// </summary>
    public void OperateUserFlags(ulong accountId, ulong callId, byte[] anyValue)
    {
        int opType = 0, flagType = 0, key = 0; long value = 0;
        try
        {
            var pr = new ProtoReader(anyValue);
            while (pr.ReadTag(out int f, out int wire))
            {
                if (f == 1 && wire == 0) opType = (int)pr.Varint();
                else if (f == 2 && wire == 0) flagType = (int)pr.Varint();
                else if (f == 3 && wire == 0) key = (int)(long)pr.Varint();
                else if (f == 4 && wire == 0) value = (long)pr.Varint();
                else pr.Skip(wire);
            }
        }
        catch (FormatException) { Log.Warn("kbe", $"<- OperateUserFlagsRequest callId={callId} malformed; ignored"); return; }

        string result = opType switch { 1 => "stored", 2 => "removed", _ => "ignored (unknown opType)" };
        if (opType is 1 or 2)
        {
            store.MutateIf(accountId, a =>
            {
                int i = a.UserFlags.FindIndex(x => x.FlagType == flagType && x.Key == key);
                if (opType == 2)
                {
                    if (i < 0) return false;
                    a.UserFlags.RemoveAt(i);
                    return true;
                }
                if (i >= 0)
                {
                    if (a.UserFlags[i].Value == value) return false;
                    a.UserFlags[i].Value = value;
                    return true;
                }
                if (a.UserFlags.Count >= MaxUserFlags) { result = $"not stored ({MaxUserFlags} flags)"; return false; }
                a.UserFlags.Add(new UserFlag { FlagType = flagType, Key = key, Value = value });
                return true;
            });
        }
        Log.Info("kbe", $"<- OperateUserFlagsRequest(op={opType}, flagType={flagType}, key={key}, value={value}) -> {result}, no reply (client callback is null)");
    }

    /// <summary>
    /// NewExtendUgcItemLimitRequest{type=1}: always answered fail-closed (code NotPermitted) inside a well-formed
    /// CommonResponse, so the spinner closes and the client's ugcItems map is left alone. Returns the Any value to
    /// send; the real extension needs AvatarData.ugcItems seeded first (later wave).
    /// </summary>
    public static byte[] ExtendUgcItemLimit(ulong callId, byte[] anyValue)
    {
        string type = "?";
        try
        {
            var pr = new ProtoReader(anyValue);
            int t = 0;
            while (pr.ReadTag(out int f, out int wire))
            {
                if (f == 1 && wire == 0) t = (int)pr.Varint();
                else pr.Skip(wire);
            }
            type = t.ToString();
        }
        catch (FormatException) { type = "malformed"; }
        Log.Info("kbe", $"<- NewExtendUgcItemLimitRequest(type={type}) callId={callId} -> Success transport, code=2 NotPermitted (fail closed)");
        return AvatarProfileCodec.ExtendUgcItemLimitNotPermitted();
    }
}
