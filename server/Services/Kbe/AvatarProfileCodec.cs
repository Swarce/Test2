using Cnr.Services.Account;

namespace Cnr.Services.Kbe;

/// <summary>
/// Pure encoders for the Avatar profile traffic (name, signature, icon frame, chat bubble, records, custom actions,
/// slot messages, private-chat echo, weapon-slot unlock, UGC-limit fail-closed) and the AvatarData fragments that
/// carry that state back at login. Same style as <see cref="EquipCodec"/> / <see cref="ResultCodec"/>: no I/O, every
/// output pinned by a byte-exact test. Argument lists follow the client-method signatures in the runtime entitydef
/// (alias ids in <see cref="AvatarDef"/>); protobuf field numbers are from the client's AvatarData descriptor.
/// Every string argument is KBEngine UNICODE (uint32 byte length + UTF-8), never the ASCII+NUL STRING encoding.
/// </summary>
public static class AvatarProfileCodec
{
    /// <summary>Server-side clamps (UTF-8 bytes, cut on a code-point boundary). They keep every 511/506 far below
    /// the client's 5840-byte receive buffer; the client's own input fields are much shorter.</summary>
    public const int NameMaxBytes = 64;
    public const int IntroductionMaxBytes = 512;
    public const int MessageMaxBytes = 1024;

    // AvatarData field numbers (riovox.protocol.common.client.AvatarData).
    private const int FRecords = 4;           // map<uint32, uint32>
    private const int FAchievements = 5;      // AchievementData{modeAchievements=1 map<uint32, ModeAchievementData>}
    private const int FUserIconFrames = 16;   // repeated uint32 (packed)
    private const int FChatBubbles = 18;      // repeated uint32 (packed)

    /// <summary>
    /// The name shown for an account: the persisted nickname, or a synthetic default <c>"Player" + (AvatarId %
    /// 100000)</c>. The default is never derived from AccountName or DeviceId, which can be personal.
    /// </summary>
    public static string DisplayName(LocalAccount a) => a.Nickname.Length > 0 ? a.Nickname : DefaultName(a.AvatarId);

    public static string DefaultName(ulong avatarId) => "Player" + (avatarId % 100_000);

    // ---- properties (Client_onUpdatePropertys 511 values) ------------------------------------------------------

    public static byte[] Int32Prop(int v) { var w = new KbeWriter(); w.I32(v); return w.ToArray(); }

    /// <summary>The four UNICODE string props in wire order 13, 8, 11, 14 (name, icon, introduction, secret).</summary>
    public static List<(ushort, byte[])> StringProps(LocalAccount a)
    {
        var props = new List<(ushort, byte[])>(AvatarDef.StringProps.Length);
        foreach (var (alias, _) in AvatarDef.StringProps)
        {
            var (value, max) = alias switch
            {
                AvatarDef.Prop_name => (DisplayName(a), NameMaxBytes),
                AvatarDef.Prop_introduction => (a.Introduction, IntroductionMaxBytes),
                _ => ("", 0),                                   // icon, secret: always empty offline
            };
            props.Add((alias, KbeMsg.StringProp(value, max)));
        }
        return props;
    }

    /// <summary>
    /// The full login property set: every INT32 prop (iconFrameId and iconId from the account, the rest from
    /// <see cref="AvatarDef.Int32Props"/>), then the four string props. One 511 carries all of them.
    /// </summary>
    public static List<(ushort, byte[])> LoginProps(LocalAccount a)
    {
        var props = new List<(ushort, byte[])>(AvatarDef.Int32Props.Length + AvatarDef.StringProps.Length);
        foreach (var (alias, _, def) in AvatarDef.Int32Props)
        {
            int v = alias switch
            {
                AvatarDef.Prop_iconFrameId => a.IconFrameId,
                AvatarDef.Prop_iconId => a.IconId,
                _ => def,
            };
            props.Add((alias, Int32Prop(v)));
        }
        props.AddRange(StringProps(a));
        return props;
    }

    // ---- client-method argument lists (Client_onRemoteMethodCall 506) ------------------------------------------

    /// <summary>onModifyAvatarNickNameResult(INT32 result, UNICODE name, UINT8 useCard).</summary>
    public static byte[] RenameResult(int result, string name, byte useCard)
    {
        var w = new KbeWriter(); w.I32(result); w.Unicode(name); w.U8(useCard); return w.ToArray();
    }

    /// <summary>onReqModifyAvatarIconFrame(INT32 result, INT32 frameId).</summary>
    public static byte[] IconFrameResult(int result, int frameId)
    {
        var w = new KbeWriter(); w.I32(result); w.I32(frameId); return w.ToArray();
    }

    /// <summary>onReqModifyChatBubble(INT32 result, INT32 bubbleId).</summary>
    public static byte[] ChatBubbleResult(int result, int bubbleId)
    {
        var w = new KbeWriter(); w.I32(result); w.I32(bubbleId); return w.ToArray();
    }

    /// <summary>onUpdateAvatarRecordResult(INT32 result, UINT32 key, UINT32 value).</summary>
    public static byte[] RecordResult(int result, uint key, uint value)
    {
        var w = new KbeWriter(); w.I32(result); w.U32(key); w.U32(value); return w.ToArray();
    }

    /// <summary>onCustomActionResultNew(INT32 result, INT32 action, INT32 extra, BLOB RewardList). An empty blob
    /// makes the client skip the RewardList parse, so nothing is granted.</summary>
    public static byte[] CustomActionResult(int result, int action, int extra, byte[] rewardList)
    {
        var w = new KbeWriter(); w.I32(result); w.I32(action); w.I32(extra); w.Blob(rewardList); return w.ToArray();
    }

    /// <summary>onReqGetSlotBroadcastMessages(BLOB SlotBroadcastMessages). An empty blob is an empty message list.</summary>
    public static byte[] SlotBroadcastMessagesResult(byte[] messages)
    {
        var w = new KbeWriter(); w.Blob(messages); return w.ToArray();
    }

    /// <summary>onSendMessageResult(INT32 result, INT32 type, UINT64 target, UNICODE message, UINT64 msgId).</summary>
    public static byte[] SendMessageResult(int result, int type, ulong target, string message, ulong msgId)
    {
        var w = new KbeWriter(); w.I32(result); w.I32(type); w.U64(target); w.Unicode(message); w.U64(msgId); return w.ToArray();
    }

    /// <summary>onUnlockWeaponSlotsResult(INT32 result, UINT32 newLimit).</summary>
    public static byte[] UnlockWeaponSlotsResult(int result, uint newLimit)
    {
        var w = new KbeWriter(); w.I32(result); w.U32(newLimit); return w.ToArray();
    }

    // ---- notifyCustomAction -> records -------------------------------------------------------------------------

    /// <summary>
    /// The record the client writes in <c>Avatar::onCustomActionResultNew</c> (0x3D69E5C) on a 200 reply, so the
    /// server can persist the same value. Read from its two jump tables (action 0..4 at rodata 0x12AE17E, action
    /// 31..38 at 0x12AE183): action 0 sets records[3] = extra; 3 -> records[6]; 4 -> records[5]; 31 -> 0x13;
    /// 32 -> 0x1C; 33 -> 0x1D; 34 -> 0x1E; 35 -> 0x1F; 36 -> 0x21; 37 -> 0x22; 38 -> 0x23, each = 1. Action 1 only
    /// bumps a daily limit and action 2 does nothing (no record). Returns null when no record is written.
    /// </summary>
    public static (uint Key, uint Value)? CustomActionRecord(int action, int extra) => action switch
    {
        0 => (3u, unchecked((uint)extra)),
        3 => (6u, 1u),
        4 => (5u, 1u),
        31 => (0x13u, 1u),
        32 => (0x1Cu, 1u),
        33 => (0x1Du, 1u),
        34 => (0x1Eu, 1u),
        35 => (0x1Fu, 1u),
        36 => (0x21u, 1u),
        37 => (0x22u, 1u),
        38 => (0x23u, 1u),
        _ => null,
    };

    // ---- AvatarData fragments ------------------------------------------------------------------------------------

    /// <summary>AvatarData.records (field 4, map&lt;uint32,uint32&gt;): one entry per key in ascending order, key and
    /// value always written. The pinned key 10 is never emitted, whatever the store holds.</summary>
    public static void WriteRecords(ProtoWriter w, IReadOnlyDictionary<uint, uint> records)
    {
        foreach (var key in records.Keys.Where(k => k != AvatarDef.PinnedRecordKey).Order())
        {
            var entry = new ProtoWriter();
            entry.VarintField(1, key);
            entry.VarintField(2, records[key]);
            w.LenField(FRecords, entry.ToArray());
        }
    }

    /// <summary>
    /// AvatarData.achievements (field 5): AchievementData{modeAchievements=1 map&lt;uint32 GameMode,
    /// ModeAchievementData{totalNum=1, winNum=2, killedNum=3, goldLikeNum=4, deathNum=5, time=6, mvpNum=7}&gt;}, one
    /// entry per mode in ascending order, the entry value always present. goldLikeNum is not derivable from a
    /// CompetitionResult and stays 0. Omitted entirely when there is no mode.
    /// </summary>
    public static void WriteAchievements(ProtoWriter w, IReadOnlyDictionary<uint, MatchTotals> byMode)
    {
        if (byMode.Count == 0) return;
        var ach = new ProtoWriter();
        foreach (var (mode, t) in byMode.OrderBy(kv => kv.Key))
        {
            var v = new ProtoWriter();
            v.OptVarint(1, t.Total);
            v.OptVarint(2, t.Wins);
            v.OptVarint(3, t.Kills);
            v.OptVarint(5, t.Deaths);
            v.OptVarint(6, t.Time);
            v.OptVarint(7, t.Mvp);
            var entry = new ProtoWriter();
            entry.VarintField(1, mode);
            entry.LenField(2, v.ToArray());
            ach.LenField(1, entry.ToArray());
        }
        w.LenField(FAchievements, ach.ToArray());
    }

    /// <summary>
    /// AvatarData.userIconFrames (field 16, packed uint32): every frame the player equipped plus the current one.
    /// The client's GetIconFrameId zeroes Avatar.iconFrameId when the frame is not in this list (and not VIP), so
    /// the current frame must always be in it. Omitted when empty.
    /// </summary>
    public static void WriteUserIconFrames(ProtoWriter w, LocalAccount a) => w.PackedUInt32(FUserIconFrames, WithCurrent(a.UserIconFrames, a.IconFrameId));

    /// <summary>AvatarData.chatBubbles (field 18, packed uint32): the bubbles the player equipped plus the current
    /// one. Omitted when empty.</summary>
    public static void WriteChatBubbles(ProtoWriter w, LocalAccount a) => w.PackedUInt32(FChatBubbles, WithCurrent(a.ChatBubbles, a.ChatBubbleId));

    private static List<uint> WithCurrent(List<uint> ids, int current)
    {
        var l = new List<uint>(ids.Count + 1);
        foreach (var id in ids) if (id != 0 && !l.Contains(id)) l.Add(id);
        if (current > 0 && !l.Contains((uint)current)) l.Add((uint)current);
        return l;
    }

    // ---- CommonRequest: NewExtendUgcItemLimitRequest -----------------------------------------------------------

    public const string ExtendUgcItemLimitResponseType = EquipCodec.TypeUrlPrefix + "NewExtendUgcItemLimitResponse";

    /// <summary>
    /// NewExtendUgcItemLimitResponse{code=1: NotPermitted(2)} — the fail-closed answer. Sent inside a CommonResponse
    /// with ErrorCode=1 and a matching type_url, so the client's lambda unpacks it (anything else gives it a null
    /// response and an NRE), reports failure, closes the spinner, and its ugcItems writer skips the update because
    /// code != 1 (a code=1 answer before ugcItems is seeded would throw KeyNotFound in the client).
    /// </summary>
    public static byte[] ExtendUgcItemLimitNotPermitted()
    {
        var w = new ProtoWriter();
        w.VarintField(1, 2); // code = NotPermitted
        return w.ToArray();
    }
}
