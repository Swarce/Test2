using Cnr.Services.Account;

namespace Cnr.Services.Kbe;

/// <summary>
/// Pure encoders for the Avatar profile traffic (name, signature, icon frame, chat bubble, records, custom actions,
/// slot messages, private-chat echo, weapon-slot unlock, UGC slot limits) and the AvatarData fragments that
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
    /// <summary>Property 14 secret: 16 lowercase hex characters.</summary>
    public const int SecretMaxBytes = 16;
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
                // A stable per-account token: DownloadUserFiles aborts on an empty secret (onl_ugc corr. 4). Ignored on GET.
                AvatarDef.Prop_secret => (Online.Common.AccountRng.Secret(a.AvatarId), SecretMaxBytes),
                _ => ("", 0),                                   // icon: always empty offline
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
    /// ModeAchievementData&gt;}, one entry per mode in ascending order, the entry value always present (see
    /// <see cref="ModeAchievementDataBytes"/>). Omitted entirely when there is no mode.
    /// </summary>
    public static void WriteAchievements(ProtoWriter w, IReadOnlyDictionary<uint, MatchTotals> byMode)
    {
        if (byMode.Count == 0) return;
        var ach = new ProtoWriter();
        foreach (var (mode, t) in byMode.OrderBy(kv => kv.Key))
        {
            var entry = new ProtoWriter();
            entry.VarintField(1, mode);
            entry.LenField(2, ModeAchievementDataBytes(t));
            ach.LenField(1, entry.ToArray());
        }
        w.LenField(FAchievements, ach.ToArray());
    }

    /// <summary>
    /// ModeAchievementData{totalNum=1, winNum=2, killedNum=3, goldLikeNum=4, deathNum=5, time=6 (seconds), mvpNum=7}, all
    /// uint32, zero fields omitted, ascending field order. One writer for both carriers, so the login AvatarData field 5
    /// entry value and the alias 42 onModeAchievementUpdate blob are byte-identical for the same totals. goldLikeNum is
    /// not derivable from what is stored (CompetitionResult has no godlike field) and stays 0.
    /// </summary>
    public static byte[] ModeAchievementDataBytes(MatchTotals t)
    {
        var v = new ProtoWriter();
        v.OptVarint(1, t.Total);
        v.OptVarint(2, t.Wins);
        v.OptVarint(3, t.Kills);
        v.OptVarint(5, t.Deaths);
        v.OptVarint(6, t.Time);
        v.OptVarint(7, t.Mvp);
        return v.ToArray();
    }

    /// <summary>
    /// onModeAchievementUpdate(INT32 mode, BLOB ModeAchievementData) arguments (alias 42, avatar_table.txt:147
    /// <c>42 163 onModeAchievementUpdate INT32,BLOB</c>). The client parses the blob and REPLACES
    /// avatarData.achievements.modeAchievements[mode] with it, so it carries the cumulative totals for that mode (research
    /// R-2).
    /// </summary>
    public static byte[] ModeAchievementUpdateArgs(uint mode, MatchTotals t)
    {
        var a = new KbeWriter();
        a.I32((int)mode);
        a.Blob(ModeAchievementDataBytes(t));
        return a.ToArray();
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

    /// <summary>NewExtendUgcItemLimitResponse.Code (from the client's descriptor): Success = 1, NotPermitted = 2.</summary>
    public const int UgcCodeSuccess = 1, UgcCodeNotPermitted = 2;

    /// <summary>AvatarData.ugcItems (field 8, map&lt;uint32 UserFileType, UgcItemData&gt;).</summary>
    private const int FUgcItems = 8;
    /// <summary>UgcItemData.limit (field 1, uint32).</summary>
    private const int FUgcLimit = 1;

    /// <summary>
    /// The UGC types seeded at every login and the only ones a limit extension is granted for: Weapon 1, Skin 2, Map 3,
    /// Armor 7, MapPrefab 9, Sticker 12 (the types with a gem unlock or gem expand path in the client). Left out: Suit 8
    /// (share score or VIP only), custom heads 5/6 (lead to UGC file storage), 4/10/11 (no UI). The client's ugcItems
    /// writer for a code=1 reply indexes the map and throws KeyNotFound for a missing key, so code=1 is only ever sent
    /// for a type in this set, which every login seeds.
    /// </summary>
    public static readonly uint[] UgcSeededTypes = [1, 2, 3, 7, 9, 12];

    /// <summary>Per seeded type: (Step, GemMax, ScoreMax), from the client's rodata tables indexed by type-1
    /// (UGCExpandNum, GemExpandMax, ScoreExpandMax). The unlock from 0 gives Step too (= the UnlockContent value 10 for
    /// weapon/skin/armor; 10 for map and 20 for map prefab inferred from ExpandNum).</summary>
    public static (uint step, uint gemMax, uint scoreMax)? UgcTable(uint type) => type switch
    {
        1 or 2 or 3 or 7 => (10, 100, 150),
        9 => (20, 200, 300),
        12 => (2, 20, 30),
        _ => null,
    };

    /// <summary>
    /// The limit a NewExtendUgcItemLimitRequest for <paramref name="type"/> moves a stored <paramref name="limit"/> to,
    /// or null for NotPermitted. Mirrors UGCExpandCtrl::OnUGCExpandBtnClick: 0 -> Step (unlock); below GemMax -> +Step
    /// (the "slots &gt;&gt; slots+ExpandNum" gem dialog); at GemMax below ScoreMax -> ScoreMax (the share-score dialog,
    /// unreachable offline); anything else is gated by the client behind VIP / MaxSlotTips, so it is refused.
    /// </summary>
    public static uint? NextUgcLimit(uint type, uint limit)
    {
        if (UgcTable(type) is not { } t) return null;
        if (limit < t.gemMax) return limit + t.step;              // limit 0 included: the unlock gives Step
        if (limit == t.gemMax && limit < t.scoreMax) return t.scoreMax;
        return null;
    }

    /// <summary>
    /// AvatarData.ugcItems (field 8): one entry {key = type, value = UgcItemData{limit}} per type in
    /// <see cref="UgcSeededTypes"/>, ascending, limit = the stored limit else 0. The value is ALWAYS written (`12 00`
    /// for limit 0): the client's code=1 writer null-checks the map value, so a present-but-null value would NRE. With
    /// limit 0 every client reader returns what it returns for a missing key (0 slots, locked), so the seed alone
    /// changes nothing visible. No nextId, no item oneof, no couponPrices.
    /// </summary>
    public static void WriteUgcItems(ProtoWriter w, IReadOnlyDictionary<uint, uint> limits) => WriteUgcItems(w, limits, null);

    /// <summary>
    /// AvatarData.ugcItems with the player's own UGC files (online wave, online-full.md §3.9; expected, to be confirmed on a
    /// device): the seeded types as above, plus every type that holds files; per type UgcItemData{1 limit, 2 nextId,
    /// &lt;oneof by type&gt;{1 properties: index -&gt; XxxProperty}} (<see cref="Online.Ugc.UgcCodec.UgcItemValue"/>). The client's
    /// login reader builds its custom-item caches from these maps, so created items survive a relogin or a reinstall.
    /// With no UGC state (or an untouched one) the bytes are exactly the seeded <c>{limit}</c> entries. The properties
    /// share a fixed byte budget (<see cref="Online.Ugc.UgcCodec.LoginPropertyBudget"/>, ascending type order): a type whose
    /// map does not fit any more goes out as {limit, nextId} only, so the login frame stays under the KBE limit.
    /// Returns those types (empty when everything fit).
    /// </summary>
    public static List<uint> WriteUgcItems(ProtoWriter w, IReadOnlyDictionary<uint, uint> limits, Online.Ugc.UgcIndexRef? ugc)
        => WriteUgcItems(w, limits, ugc, Online.Ugc.UgcCodec.LoginPropertyBudget);

    /// <summary>As above with an explicit properties budget (0 = no property map at all).</summary>
    public static List<uint> WriteUgcItems(ProtoWriter w, IReadOnlyDictionary<uint, uint> limits, Online.Ugc.UgcIndexRef? ugc, int budget)
    {
        var skipped = new List<uint>();
        foreach (var type in Online.Ugc.UgcCodec.EmittedTypes(UgcSeededTypes, ugc))
        {
            var entry = new ProtoWriter();
            entry.VarintField(1, type);               // map key
            int before = budget;
            var value = Online.Ugc.UgcCodec.UgcItemValue(type, limits.GetValueOrDefault(type), ugc, ref budget);
            // A written map always costs bytes (each entry carries its index), so an unchanged budget means left out.
            if (budget == before && ugc != null && Online.Ugc.UgcRules.OneofField(type) != null && ugc.Files.Any(f => f.Type == type))
                skipped.Add(type);
            entry.LenField(2, value);                 // map value (always present)
            w.LenField(FUgcItems, entry.ToArray());
        }
        return skipped;
    }

    /// <summary>NewExtendUgcItemLimitResponse{code = 1: Success, limit = 2: int32 new absolute limit}. The client
    /// stores the limit as is (ugcItems[type].limit = res.limit).</summary>
    public static byte[] ExtendUgcItemLimitSuccess(uint limit)
    {
        var w = new ProtoWriter();
        w.VarintField(1, UgcCodeSuccess);
        w.OptInt32(2, (int)limit);
        return w.ToArray();
    }

    /// <summary>
    /// NewExtendUgcItemLimitResponse{code=1: NotPermitted(2)} — the fail-closed answer. Sent inside a CommonResponse
    /// with ErrorCode=1 and a matching type_url, so the client's lambda unpacks it (anything else gives it a null
    /// response and an NRE), reports failure (a 'Request_Timeout' dialog), closes the spinner, and its ugcItems writer
    /// skips the update because code != 1.
    /// </summary>
    public static byte[] ExtendUgcItemLimitNotPermitted()
    {
        var w = new ProtoWriter();
        w.VarintField(1, UgcCodeNotPermitted);
        return w.ToArray();
    }
}
