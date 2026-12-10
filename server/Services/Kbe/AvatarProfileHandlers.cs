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
/// private-chat echo, weapon-slot unlock, the daily login reward claim, quiet drops) and the two profile CommonRequests (OperateUserFlags,
/// NewExtendUgcItemLimit). Time comes from the store's <see cref="IClock"/>, the same clock alias 23's <c>now</c> uses. Same shape as KbeListener's CommonRequest handling: the arguments are parsed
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
        AvatarDef.Req.UpdateAvatarRecord or AvatarDef.Req.ReceivePlayerLoginsRewards;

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
                // In the server the online registry answers utype 8 first (Online/Social/ChatMethod: type 3 echo +
                // chat log + bot replies, type 4 guild chat notify); this case runs only with custom registries.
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
            case AvatarDef.Req.ReceivePlayerLoginsRewards:
            {
                // Daily login reward claim (no args; research R-4). Normalize to the current UTC month, then claim day
                // count+1 unless today is already claimed or the 30 days are used; persist BEFORE the reply. The reply
                // always carries the real state: the client writes the four values on any result.
                var now = store.Clock.Now;
                PlayerLogins.LoginReward? reward = null;
                LocalAccount? state = null;
                bool known = store.MutateIf(accountId, a =>
                {
                    bool changed = PlayerLogins.Normalize(a, now);
                    reward = PlayerLogins.TryClaim(a, now);
                    state = PlayerLogins.StateCopy(a);
                    return changed || reward != null;
                });
                if (state == null) { state = new LocalAccount(); PlayerLogins.Normalize(state, now); } // unknown account: refuse
                if (reward is { } rw)
                {
                    await Method(o, eid, AvatarDef.Method_onReqReceivePlayerLoginsRewards, PlayerLogins.ResultArgs(ok, state, PlayerLogins.RewardList(rw)));
                    Log.Info("kbe", $"<- reqReceivePlayerLoginsRewards() -> onReqReceivePlayerLoginsRewards(200, day {state.LoginsCount}: " +
                                    $"type={rw.Type} num={rw.Num} item={rw.ItemId} level={rw.Level}) state(date={state.LoginsLastReceivedDate}, " +
                                    $"count={state.LoginsCount}, {state.LoginsYear}-{state.LoginsMonth})");
                }
                else
                {
                    await Method(o, eid, AvatarDef.Method_onReqReceivePlayerLoginsRewards, PlayerLogins.ResultArgs(PlayerLogins.FailCode, state, []));
                    Log.Info("kbe", $"<- reqReceivePlayerLoginsRewards() -> onReqReceivePlayerLoginsRewards({PlayerLogins.FailCode}) " +
                                    (!known ? "unknown account" : state.LoginsCount >= PlayerLogins.MaxDays ? "all 30 days claimed this month" : "already claimed today") +
                                    $" state(date={state.LoginsLastReceivedDate}, count={state.LoginsCount}, {state.LoginsYear}-{state.LoginsMonth})");
                }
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
    /// OperateUserFlagsRequest{opType=1, flagType=2, key=3 int32, value=4 int64}: the client has already applied the flag
    /// (SetUserFlagLocally); persist the same state change so the next login hands it back in LoginExtraData.clientRecord
    /// (<see cref="LoginExtraDataBuilder"/>). Mirrors SetUserFlagLocally: flagType 1/2 are the daily/weekly buckets and
    /// anything else is permanent; for a daily/weekly request whose bucket stamp is not the current period (from the
    /// store's clock, the same clock as alias 23's <c>now</c>) the bucket is cleared and re-stamped first, whatever the
    /// opType; then opType 1 upserts, 2 removes, anything else changes nothing. Both act on every stored row of the same
    /// (bucket, key), so duplicates from a hand-edited save collapse into one. At the <see cref="MaxUserFlags"/> cap, rows
    /// of a daily/weekly bucket from an earlier period (never emitted at login) are dropped before a new row is refused.
    /// No reply: the stock reply would only make
    /// the client apply the same change again (NewUserDataPrefs handler b__137_95), so leaving it out changes nothing
    /// visible. A malformed body is logged and ignored.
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

        int ft = LoginExtraDataBuilder.NormalizeFlagType(flagType);
        ulong now = store.Clock.UnixSeconds();
        string result = opType switch { 1 => "stored", 2 => "removed", _ => "ignored (unknown opType)" };
        string rolled = "";
        store.MutateIf(accountId, a =>
        {
            bool changed = false;
            if (ft != LoginExtraDataBuilder.Permanent)
            {
                ulong period = LoginExtraDataBuilder.PeriodStart(ft, now);
                ulong stamp = ft == LoginExtraDataBuilder.Daily ? a.DailyFlagsStamp : a.WeeklyFlagsStamp;
                if (stamp != period)
                {
                    int dropped = a.UserFlags.RemoveAll(x => LoginExtraDataBuilder.NormalizeFlagType(x.FlagType) == ft);
                    if (ft == LoginExtraDataBuilder.Daily) a.DailyFlagsStamp = period; else a.WeeklyFlagsStamp = period;
                    rolled = $", new {(ft == LoginExtraDataBuilder.Daily ? "day" : "week")} {period} (dropped {dropped})";
                    changed = true;
                }
            }
            if (opType is not (1 or 2)) return changed;
            bool Same(UserFlag x) => LoginExtraDataBuilder.NormalizeFlagType(x.FlagType) == ft && x.Key == key;
            if (opType == 2)
            {
                // Every row of this (bucket, key): a hand-edited save can hold more than one.
                return a.UserFlags.RemoveAll(Same) > 0 || changed;
            }
            int i = a.UserFlags.FindIndex(Same);
            if (i >= 0)
            {
                var row = a.UserFlags[i];
                // Collapse duplicates of the same (bucket, key) into this row, so the login builder (which takes the
                // last row) cannot hand back a stale value from another one.
                int dups = a.UserFlags.RemoveAll(x => !ReferenceEquals(x, row) && Same(x));
                if (dups == 0 && row.Value == value && row.FlagType == ft) return changed;
                row.FlagType = ft;
                row.Value = value;
                return true;
            }
            // Rows of a daily/weekly bucket from an earlier period are never emitted at login (their stamp is not the
            // current period); drop them before the cap test so dead rows cannot crowd out a live flag. Emptying a stale
            // bucket and re-stamping it is invisible on the wire: an empty bucket is not written either way.
            if (a.UserFlags.Count >= MaxUserFlags)
                foreach (int b in new[] { LoginExtraDataBuilder.Daily, LoginExtraDataBuilder.Weekly })
                {
                    ulong period = LoginExtraDataBuilder.PeriodStart(b, now);
                    if ((b == LoginExtraDataBuilder.Daily ? a.DailyFlagsStamp : a.WeeklyFlagsStamp) == period) continue;
                    if (a.UserFlags.RemoveAll(x => LoginExtraDataBuilder.NormalizeFlagType(x.FlagType) == b) == 0) continue;
                    if (b == LoginExtraDataBuilder.Daily) a.DailyFlagsStamp = period; else a.WeeklyFlagsStamp = period;
                    changed = true;
                }
            if (a.UserFlags.Count >= MaxUserFlags) { result = $"not stored ({MaxUserFlags} flags)"; return changed; }
            a.UserFlags.Add(new UserFlag { FlagType = ft, Key = key, Value = value });
            return true;
        });
        Log.Info("kbe", $"<- OperateUserFlagsRequest(op={opType}, flagType={flagType}, key={key}, value={value}) -> {result}{rolled}, no reply");
    }

    /// <summary>
    /// NewExtendUgcItemLimitRequest{type=1 UserFileType, kind=2}: unlock or expand a UGC slot limit. For a type the
    /// login seeds (<see cref="AvatarProfileCodec.UgcSeededTypes"/>) the stored limit moves along
    /// <see cref="AvatarProfileCodec.NextUgcLimit"/>, is persisted BEFORE the reply goes out, and the reply is
    /// {code=1 Success, limit=new absolute limit}. Any other type, a limit the client gates behind VIP, type 0 or a
    /// malformed body gets {code=2 NotPermitted} with nothing stored. The caller always wraps the value in a
    /// CommonResponse with ErrorCode=1 and the exact type_url (anything else makes the client NRE). No gems are deducted:
    /// the client deducts none itself either (its MoneyFlow call is analytics only). Alias 33 is never pushed (the
    /// CommonResponse path already updates the client's ugcItems and runs the result callback).
    /// Expected behaviour; to be confirmed on a device.
    /// </summary>
    public byte[] ExtendUgcItemLimit(ulong accountId, ulong callId, byte[] anyValue)
    {
        uint type = 0;
        bool malformed = false;
        try
        {
            var pr = new ProtoReader(anyValue);
            while (pr.ReadTag(out int f, out int wire))
            {
                if (f == 1 && wire == 0) type = (uint)pr.Varint();
                else pr.Skip(wire);
            }
        }
        catch (FormatException) { malformed = true; }

        uint? granted = null;
        uint old = 0;
        if (!malformed && type != 0)
        {
            store.MutateIf(accountId, a =>
            {
                old = a.UgcLimits.GetValueOrDefault(type);
                granted = AvatarProfileCodec.NextUgcLimit(type, old);
                if (granted is not { } n) return false;
                a.UgcLimits[type] = n;
                return true;
            });
        }
        string shown = malformed ? "malformed" : type.ToString();
        if (granted is { } limit)
        {
            Log.Info("kbe", $"<- NewExtendUgcItemLimitRequest(type={shown}) callId={callId} -> code=1 Success limit {old}->{limit}");
            return AvatarProfileCodec.ExtendUgcItemLimitSuccess(limit);
        }
        Log.Info("kbe", $"<- NewExtendUgcItemLimitRequest(type={shown}) callId={callId} -> code=2 NotPermitted" +
                        (malformed || type == 0 ? " (malformed)" : $" (limit {old}, not extendable here)"));
        return AvatarProfileCodec.ExtendUgcItemLimitNotPermitted();
    }
}
