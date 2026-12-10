namespace Cnr.Services.Kbe;

/// <summary>
/// Avatar entitydef facts recovered from the LIVE client at runtime (device extraction 2026-12-05, a rooted
/// S22 with frida-il2cpp-bridge reading KBEngine.EntityDef managed objects; see docs/research/04-kbengine.md).
/// These are the baked ids we could not read statically (the generating code is HTProtect-encrypted). The
/// client puts both properties and methods on the wire as a <b>uint8 alias id</b> (both alias flags are true),
/// and looks each id up in idpropertys/idmethods — an unknown id throws on the client, so only the ids below
/// are safe to send.
/// </summary>
public static class AvatarDef
{
    /// <summary>Avatar module id (key in idmoduledefs) — the uint8 onEntityEnterWorld carries.</summary>
    public const byte ModuleId = 1;

    public const bool UsePropertyAlias = true; // properties -> uint8 aliasID on the wire
    public const bool UseMethodAlias = true;   // client methods -> uint8 aliasID on the wire

    /// <summary>
    /// onConnectInitSuccessNew(avatarId: uint64, now: uint64, datas: blob, extra: blob) — the Avatar base
    /// method the server calls to finish login; its handler is what makes the game leave the login screen.
    /// The two blobs carry the avatar's initial state: <c>datas</c> is the AvatarData protobuf (AvatarDataBuilder),
    /// <c>extra</c> the LoginExtraData protobuf (LoginExtraDataBuilder). Alias id 23, methodUtype 146.
    /// </summary>
    public const byte Method_onConnectInitSuccessNew = 23;

    /// <summary>
    /// The base-and-client INT32 stat properties (properFlags 32), by their wire alias id. These are the values
    /// the lobby shows. iconFrameId (9) and iconId (10) are sent from the account at login (the defaults below are
    /// only the fallbacks). position/direction/spaceID are cell/own-client, not base, so the baseapp proxy does not
    /// send them. The four string properties are in <see cref="StringProps"/>.
    /// </summary>
    public static readonly (byte Alias, string Name, int Default)[] Int32Props =
    {
        // "Infinite" currency: a huge value that still fits int32 (max 2,147,483,647) so the client never sees
        // a negative. 2,000,000,000 reads as effectively unlimited in the HUD and survives a lot of spending.
        (3,  "coins", 2_000_000_000),
        (4,  "exp", 0),
        (5,  "gems", 2_000_000_000),
        (6,  "giftBoxes", 2_000_000_000),
        (7,  "guildCoin", 2_000_000_000),
        (9,  "iconFrameId", 0),
        (10, "iconId", 0),
        // Level 100 clears most level-gated store entries; subscription set to a high tier with a far-future
        // (still int32) expiry to light up VIP/subscription store sections. All synthetic and easily tuned.
        (12, "level", 100),
        (15, "subscriptionExpiryTime", 2_000_000_000), // ~2033-05 in unix seconds; int32-safe
        (16, "subscriptionLevel", 10),
    };

    /// <summary>The login value of an INT32 prop by name (e.g. "level", "exp"); 0 for an unknown name.</summary>
    public static int Int32Default(string name)
    {
        foreach (var (_, n, def) in Int32Props) if (n == name) return def;
        return 0;
    }

    // ---- Avatar property aliases (table "## properties" in kbe-extract/avatar_table.txt; line numbers cited) ----
    // All are properFlags 32 (BASE_AND_CLIENT). The four strings are KBEngine UNICODE on the wire (uint32 byte length +
    // UTF-8, no NUL; the client's readUnicode/readBlob), never the ASCII+NUL STRING encoding (KbeWriter.Str).
    public const byte Prop_icon = 8;          // avatar_table.txt:10  icon          System.String
    public const byte Prop_iconFrameId = 9;   // avatar_table.txt:11  iconFrameId   System.Int32
    public const byte Prop_iconId = 10;       // avatar_table.txt:12  iconId        System.Int32
    public const byte Prop_introduction = 11; // avatar_table.txt:13  introduction  System.String
    public const byte Prop_name = 13;         // avatar_table.txt:15  name          System.String
    public const byte Prop_secret = 14;       // avatar_table.txt:16  secret        System.String

    /// <summary>The four UNICODE string properties, in the order the login 511 appends them after the INT32 props.
    /// name is what the lobby label, chat, result screens and the Photon nickname read (GetNickName = Avatar.name);
    /// introduction is the signature; icon is sent empty; secret is a stable per-account 16-hex token
    /// (AccountRng.Secret): the Photon UGC-download path (DownloadUserFiles) aborts on an empty one.</summary>
    public static readonly (byte Alias, string Name)[] StringProps =
    {
        (Prop_name, "name"),
        (Prop_icon, "icon"),
        (Prop_introduction, "introduction"),
        (Prop_secret, "secret"),
    };

    // ---- Avatar client-method aliases used by the profile handlers (table "## client methods": alias utype name) ----
    /// <summary>onCustomActionResultNew(INT32, INT32 action, INT32 extra, BLOB RewardList) — avatar_table.txt:130 (25 168).</summary>
    public const byte Method_onCustomActionResultNew = 25;
    /// <summary>onModeAchievementUpdate(INT32 GameMode, BLOB ModeAchievementData) — avatar_table.txt:147 (42 163). Sent
    /// after every newly recorded CompetitionResultRequest (resends excluded), after its onCommonResponse, with the mode's
    /// cumulative totals (the running LocalAccount.ModeCounters, not limited to the last MatchHistory.Max matches); the
    /// client replaces its modeAchievements[mode] entry (research R-2).</summary>
    public const byte Method_onModeAchievementUpdate = 42;
    /// <summary>onModifyAvatarNickNameResult(INT32, UNICODE name, UINT8 useCard) — avatar_table.txt:148 (43 129).</summary>
    public const byte Method_onModifyAvatarNickNameResult = 43;
    /// <summary>onReqGetSlotBroadcastMessages(BLOB SlotBroadcastMessages) — avatar_table.txt:168 (63 218).</summary>
    public const byte Method_onReqGetSlotBroadcastMessages = 63;
    /// <summary>onReqModifyAvatarIconFrame(INT32, INT32 frameId) — avatar_table.txt:170 (65 130).</summary>
    public const byte Method_onReqModifyAvatarIconFrame = 65;
    /// <summary>onReqModifyChatBubble(INT32, INT32 bubbleId) — avatar_table.txt:171 (66 131).</summary>
    public const byte Method_onReqModifyChatBubble = 66;
    /// <summary>onReqReceivePlayerLoginsRewards(INT32, UINT32 x4, BLOB RewardList) — avatar_table.txt:175 (70 217). The
    /// reply to reqReceivePlayerLoginsRewards (117): 200 + the new state + the day's reward, else -1 + the unchanged state
    /// (the client writes the four uints on any result; research R-4, PlayerLogins).</summary>
    public const byte Method_onReqReceivePlayerLoginsRewards = 70;
    /// <summary>onSendMessageResult(INT32, INT32 type, UINT64 target, UNICODE msg, UINT64 msgId) — avatar_table.txt:183 (78 128).</summary>
    public const byte Method_onSendMessageResult = 78;
    /// <summary>onServerNotifyList(BLOB ServerNotifyList) — avatar_table.txt:184 (79 184). RemoveConfig{"BattleSeason"}
    /// (ServerNotifyCodec) at the end of the delayed login task and after every newly recorded CompetitionResultRequest
    /// (research R-6); the online wave adds the ServerSwitches push and the CommonNotify / props / task notifies
    /// (Online/Notify/ServerNotifyBuilder). Never a real BattleSeason config.</summary>
    public const byte Method_onServerNotifyList = 79;
    /// <summary>onSyncPlayerLogins(UINT32 lastReceivedDate, UINT32 count, UINT32 year, UINT32 month) —
    /// avatar_table.txt:192 (87 216). Sent once per login in the delayed task, after onEnterGuildResult and the weapon
    /// replay, with the persisted (normalized) daily-login state (research R-4, PlayerLogins).</summary>
    public const byte Method_onSyncPlayerLogins = 87;
    /// <summary>onUnlockWeaponSlotsResult(INT32, UINT32 newLimit) — avatar_table.txt:197 (92 159).</summary>
    public const byte Method_onUnlockWeaponSlotsResult = 92;
    /// <summary>onWeaponEquippedSlotLimitChanged(UINT32) — avatar_table.txt:203 (98 160). Not sent in this build.</summary>
    public const byte Method_onWeaponEquippedSlotLimitChanged = 98;

    // ---- Client-method aliases of the online wave (table "## client methods": alias utype name args; line numbers cited) ----
    /// <summary>notifyReceiveReward(BLOB RewardList) — avatar_table.txt:106 (1 183). The client applies the list itself
    /// (TryAddRewardsToUserData); used only for grants that have no reply of their own (mail claims, emote packs).</summary>
    public const byte Method_notifyReceiveReward = 1;
    /// <summary>onAddGuildFundsResult(INT32, INT32, INT32) — avatar_table.txt:111 (6 142).</summary>
    public const byte Method_onAddGuildFundsResult = 6;
    /// <summary>onAppointGuildAvatarResult(INT32) — avatar_table.txt:112 (7 139).</summary>
    public const byte Method_onAppointGuildAvatarResult = 7;
    /// <summary>onCancelMatchResult(INT32) — avatar_table.txt:125 (20 191).</summary>
    public const byte Method_onCancelMatchResult = 20;
    /// <summary>onCompetitionResult(INT32, INT32, INT32, INT32, UINT8) — avatar_table.txt:127 (22 164).</summary>
    public const byte Method_onCompetitionResult = 22;
    /// <summary>onCreateGuildResult(INT32) — avatar_table.txt:129 (24 134).</summary>
    public const byte Method_onCreateGuildResult = 24;
    /// <summary>onDailyContent(BLOB DailyContent{1 createTime, 3 adsReward, 4 dailyLimit map&lt;u32,i32&gt;}) —
    /// avatar_table.txt:131 (26 157). -> NewUserDataPrefs::SetDailyLimit; without it AddDailyLimitNum is a no-op.</summary>
    public const byte Method_onDailyContent = 26;
    /// <summary>onDisbandGuildResult(INT32, UINT8) — avatar_table.txt:132 (27 140).</summary>
    public const byte Method_onDisbandGuildResult = 27;
    /// <summary>onEquippedTexturePkgResult(INT32, UINT32) — avatar_table.txt:136 (31 162).</summary>
    public const byte Method_onEquippedTexturePkgResult = 31;
    /// <summary>onGuildAvatarList(GUILD_AVATAR_INFOS_LIST) — avatar_table.txt:140 (35 136).</summary>
    public const byte Method_onGuildAvatarList = 35;
    /// <summary>onGuildSignInResult(INT32) — avatar_table.txt:142 (37 144).</summary>
    public const byte Method_onGuildSignInResult = 37;
    /// <summary>onKickGuildResult(INT32, UINT64) — avatar_table.txt:143 (38 138).</summary>
    public const byte Method_onKickGuildResult = 38;
    /// <summary>onPropsChanged(INT32 propsType, INT32 newAbsolute) — avatar_table.txt:151 (46 182). Same id as
    /// <see cref="Res.PropsChanged"/>; the only in-session refresh of debris types 17..19.</summary>
    public const byte Method_onPropsChanged = 46;
    /// <summary>onQuitGuildResult(INT32, INT32) — avatar_table.txt:152 (47 137).</summary>
    public const byte Method_onQuitGuildResult = 47;
    /// <summary>onReqExchangeWeaponInlayDebrisForCards(INT32, UINT32, UINT32) — avatar_table.txt:167 (62 193).</summary>
    public const byte Method_onReqExchangeWeaponInlayDebrisForCards = 62;
    /// <summary>onReqSlotWeaponInlayCardOrDebris(INT32, INT32, UINT32, UINT8, BLOB RewardList) — avatar_table.txt:179 (74 195).</summary>
    public const byte Method_onReqSlotWeaponInlayCardOrDebris = 74;
    /// <summary>onSyncNewbieGiftPacks(BLOB NewbieGiftPacks{4 version, 5 hasReceived map&lt;u32,bool&gt;}) —
    /// avatar_table.txt:191 (86 213).</summary>
    public const byte Method_onSyncNewbieGiftPacks = 86;
    /// <summary>onUpgradeGuildResult(INT32, INT32) — avatar_table.txt:201 (96 141).</summary>
    public const byte Method_onUpgradeGuildResult = 96;
    /// <summary>onWeaponTryCardExpired(UINT32 weaponId, UINT32 level, FLOAT discount) — avatar_table.txt:204 (99 166).</summary>
    public const byte Method_onWeaponTryCardExpired = 99;

    /// <summary>
    /// Every buy-result handler in the client branches on <c>result == 200</c> (confirmed by disassembling the
    /// decrypted libil2cpp.so: each onBuy*Result begins with <c>cmp wN, #0xc8</c>). 200 is the KBEngine success
    /// code; on it the client adds the purchased id to its local owned-collection, so an offline buy is a 200 reply
    /// echoing the id(s). The client reloads its inventory at every login, so the server persists each buy in
    /// AccountStore before the reply and hands it back in the login AvatarData. See docs/research/04-kbengine.md.
    /// </summary>
    public const int SuccessCode = 200;

    /// <summary>
    /// Guild init. A few frames after login-complete the lobby registers a GuildInitStateChanged callback and
    /// then <b>waits</b> for it before it finishes loading; the real server pushes
    /// <c>Avatar.onEnterGuildResult(result, GUILD_INFOS, lastLeftTime)</c> once (~1 s in) to release it. The
    /// client's handler (disassembled from the decrypted libil2cpp.so: <c>SocialService::OnEnterGuildResult</c>
    /// does <c>cmp result,#0xc8; b.ne</c>) treats any <c>result != 200</c> as "not in a guild": it clears the
    /// guild data <b>without reading GUILD_INFOS</b> and sets <c>CurGuildInitState = Inited(2)</c>, firing the
    /// callback. The real server sends <b>-105</b> (its "no guild" code — seen in the GOOD trace as
    /// <c>OnEnterGuildResult(-105)</c>), so we mirror it. Alias id 29, methodUtype 135. The trailing uint64 is
    /// passed to <c>NewUserDataPrefs::SetLastLeftGuildTime</c>; 0 (never left a guild) is correct for a fresh
    /// offline avatar. See docs/research/04-kbengine.md.
    /// </summary>
    public const byte Method_onEnterGuildResult = 29;

    /// <summary>onCommonResponse(blob) — the ack for the generic reqCommonRequest channel (every CommonRequest kind),
    /// correlated by the CommonRequest.CallId echoed in the CommonResponse. Alias 21 (methodUtype 227), from the
    /// recovered Avatar idmethods table (same source as the ids above).</summary>
    public const byte Method_onCommonResponse = 21;

    /// <summary>onEquippedListChanged(int32 itemType, blob data) — pushes a loadout change in-session. itemType is
    /// a PropsType (Weapon=4); data is a bare EquippedList that replaces the equipped list for that type. Alias 30.</summary>
    public const byte Method_onEquippedListChanged = 30;

    // Recovered from the runtime EntityDef extraction (scratchpad kbe-extract/cnr-entitydef.json, 2026-12-05):
    // these are the client's BAKED uint8 aliases (id_the_server_sends). Sending an alias the client does not know
    // makes it throw KeyNotFoundException and break its receive loop, so only extracted ids are ever used.
    /// <summary>onLoadSingleGameResult(int32 success, uint8 useRecord, int32 difficulty) — utype 179. Reply to
    /// reqLoadSingleGame; success==200 makes SingleplayModeWindow set the jump map and fire eGameEvent_IntoSingleplay,
    /// i.e. load the fully LOCAL single/story PvE scene (GS_Singleplay). The cleanest offline-match path: no Photon.</summary>
    public const byte Method_onLoadSingleGameResult = 39;
    /// <summary>onReqMatchResult(int32 success, uint64 nextMatchTime) — utype 188. Ack of reqMatch (closes the
    /// requesting spinner; BattleMatchingCtrl shows "matching" on success). Answered by the online handler
    /// Online/Single/ReqMatchMethod (see docs/design/offline-matches.md for why a plain success would start a LIVE
    /// Photon connect).</summary>
    public const byte Method_onReqMatchResult = 64;
    /// <summary>onMatchResult(int32 success, int32 region, uint64 gameId) — utype 189. success==200 => client joins
    /// the Photon room `gameId`. See onReqMatchResult.</summary>
    public const byte Method_onMatchResult = 41;
    /// <summary>onMatchBattleResult(int32, uint64, int32, int32, uint32, int32, uint8) — utype 190. END-of-match
    /// rewards (coins/exp/rank/score/doubleReward...), not a start signal.</summary>
    public const byte Method_onMatchBattleResult = 40;
    // Single-mode callbacks (ids from the extraction), sent by Online/Single (SingleModeActionMethod,
    // SingleModeCashGiftboxMethod):
    /// <summary>onSingleModeActionResult(int32, int32, int32) — utype for notifySingleModeAction(81).</summary>
    public const byte Method_onSingleModeActionResult = 80;
    /// <summary>onSingleModeCashGiftboxResult(int32) — reply to reqSingleModeCashGiftbox(82).</summary>
    public const byte Method_onSingleModeCashGiftboxResult = 81;
    /// <summary>notifyAvatarRecord(uint32 key, uint32 value) — server pushes a record counter (e.g. key 10 = AI
    /// matches played, read by GetAvatarRecord(10) in the AI-battle gating). avatar_table.txt:105 (0 204). Never sent
    /// for key 10 (see <see cref="PinnedRecordKey"/>).</summary>
    public const byte Method_notifyAvatarRecord = 0;
    /// <summary>onUpdateAvatarRecordResult(int32, uint32 key, uint32 value) — avatar_table.txt:198 (93 226).</summary>
    public const byte Method_onUpdateAvatarRecordResult = 93;

    /// <summary>
    /// Record key 10 (the AI-matches counter) is pinned at 0 on the client: GetAIDamageFactor scales bot damage
    /// 0.15..0.55 for records 1..5 and the value also switches the AI navmesh/map variant. So the server never
    /// persists it, never emits it in AvatarData.records, never pushes notifyAvatarRecord for it, and does not answer
    /// reqUpdateAvatarRecord(10, v) (orchestrator decision D1).
    /// </summary>
    public const uint PinnedRecordKey = 10;

    /// <summary>The real server's "avatar is not in any guild" result code for onEnterGuildResult.</summary>
    public const int GuildNotInAnyResult = -105;

    /// <summary>
    /// Avatar <b>base</b> method utypes the client sends in Base::onRemoteMethodCall(301). Base methods carry
    /// no alias (all aliasID = -1), so the wire method id is the full uint16 utype. Values recovered from the
    /// live entitydef (idbase_methods).
    /// </summary>
    public static class Req
    {
        public const ushort BuyGuildItem       = 33;  // (uint32 id)
        public const ushort BuySystemWeapon    = 36;  // (uint32 weaponId, int32, uint8, uint8)
        public const ushort BuySystemSkin      = 37;  // (uint32 skinId)
        public const ushort BuySystemArmor     = 38;  // (uint32 armorId)
        public const ushort BuySystemItemGroup = 39;  // (uint32[] a, uint32[] b, uint32[] c, uint32[] d)
        public const ushort BuyTexturePkg      = 44;  // (uint32 id)
        public const ushort BuyWeaponEffect    = 71;  // (uint32 id, int32)
        public const ushort AddProps           = 77;  // (int32, int32, int32, int32) — admin/debug add, no live caller (avatar_table.txt:67); dropped
        public const ushort BuyLimitedPurchase = 88;  // (uint32 id)
        public const ushort BuySpecialStoreItem = 124; // (uint32 id, uint8)
        public const ushort ReqCommonRequest   = 126; // (blob CommonRequest) — generic CommonRequest channel (every kind)
        // Recovered from the runtime EntityDef extraction (kbe-extract/cnr-entitydef.json): base-method utypes.
        public const ushort ReqLoadSingleGame  = 80;  // (uint8 useRecord, int32 difficulty) — single/story mode entry; HANDLED
        public const ushort ReqMatch           = 91;  // (int32 region, uint32 mode, int32, unicode version) — online matchmaking
        public const ushort ReqCancelMatch     = 95;  // () — reply alias 20 onCancelMatchResult (onl_kbe_misc)
        public const ushort NotifyLeaveMatchBattle = 96; // () — no reply callback
        public const ushort NotifySingleModeAction = 81; // (int32, int32) — single-mode progress ping; reply alias 80
                                                         // (Online/Single/SingleModeActionMethod)
        public const ushort ReqSingleModeCashGiftbox = 82; // () — single-mode reward box; reply alias 81
                                                           // (Online/Single/SingleModeCashGiftboxMethod)

        // Avatar profile base methods (table "## base methods": utype name args; line numbers cited).
        public const ushort ModifyAvatarNickName = 1;   // avatar_table.txt:20  (UNICODE name, UINT8 useCard)  -> alias 43
        public const ushort ModifyAvatarIconFrame = 2;  // avatar_table.txt:21  (INT32 frameId)                -> alias 65
        public const ushort ModifyChatBubble = 3;       // avatar_table.txt:22  (INT32 bubbleId)               -> alias 66
        public const ushort ModifyIntroduction = 4;     // avatar_table.txt:23  (UNICODE text)                 -> no method; prop 11
        public const ushort UpdateAvatarStateNew = 5;   // avatar_table.txt:24  (BLOB Common.Client.AvatarState) fire-and-forget
        public const ushort SendMessage = 8;            // avatar_table.txt:25  (INT32 type, UINT64 target, UNICODE msg) -> alias 78
        public const ushort UnlockWeaponSlots = 46;     // avatar_table.txt:48  ()                             -> alias 92
        public const ushort NotifyPropsExpired = 53;    // avatar_table.txt:55  (INT32, UINT32)                fire-and-forget
        public const ushort NotifyCustomAction = 54;    // avatar_table.txt:56  (INT32, UNICODE, INT32, INT32, INT32) -> alias 25
        public const ushort ExtendUgcItemLimit = 65;    // avatar_table.txt:57  (INT32) no live caller (replaced by a CommonRequest)
        public const ushort ReceivePlayerLoginsRewards = 117; // avatar_table.txt:95 ()                       -> alias 70 (R-4)
        public const ushort GetSlotBroadcastMessages = 119;   // avatar_table.txt:96 ()                        -> alias 63
        public const ushort UpdateAvatarRecord = 125;   // avatar_table.txt:102 (UINT32 key, UINT32 value)     -> alias 93

        // Online wave base methods (table "## base methods"; line numbers cited).
        public const ushort CreateGuild = 10;           // avatar_table.txt:26  (UNICODE name, UNICODE declaration) -> alias 29, 35, 24
        public const ushort QuitGuild = 15;             // avatar_table.txt:27  ()                             -> alias 47
        public const ushort KickGuild = 17;             // avatar_table.txt:28  (UINT64 avatarId)              -> alias 38
        public const ushort AppointGuildAvatar = 19;    // avatar_table.txt:29  (UINT64 avatarId, INT32 type)  -> alias 7
        public const ushort DisbandGuild = 21;          // avatar_table.txt:30  (UINT8 flag)                   -> alias 27, 47
        public const ushort UpdateGuildDeclaration = 23; // avatar_table.txt:31 (UNICODE)                      -> no reply
        public const ushort UpdateGuildBulletin = 24;   // avatar_table.txt:32  (UNICODE)                      -> no reply
        public const ushort UpgradeGuild = 25;          // avatar_table.txt:33  ()                             -> alias 96
        public const ushort AddGuildFunds = 27;         // avatar_table.txt:34  (INT32 coins, INT32 gems)      -> alias 6
        public const ushort GuildDonate = 29;           // avatar_table.txt:35  (INT32, INT32)                 -> alias 36
        public const ushort GuildSignIn = 31;           // avatar_table.txt:36  ()                             -> alias 37
        public const ushort EquippedSkin = 48;          // avatar_table.txt:50  (UINT32 skinId, UINT8 isSystem) -> alias 30
        public const ushort EquippedTexturePkg = 50;    // avatar_table.txt:52  (UINT32 id)                    -> alias 31
        public const ushort CompetitionResult = 51;     // avatar_table.txt:53  (BLOB)                         -> alias 22
        public const ushort ActiveCustomArmorNew = 70;  // avatar_table.txt:62  (UINT32 id, INT32 type)        -> alias 2
        public const ushort ActiveSystemMould = 74;     // avatar_table.txt:66  (UINT32 mouldId)               -> alias 5
        public const ushort ExchangeWeaponInlayDebrisForCards = 99; // avatar_table.txt:78 ()                 -> alias 62
        public const ushort SlotWeaponInlayCardOrDebris = 101;      // avatar_table.txt:80 (INT32, UINT32, UINT8) -> alias 74
        public const ushort ExchangeSystemWeaponComponent = 108;    // avatar_table.txt:87 (UINT32, INT32, UINT32, UINT32) -> alias 61
    }

    /// <summary>
    /// The matching server-&gt;client result methods, by their <b>client-method alias id</b> (idmethods), sent
    /// back through onRemoteMethodCall(506). Recovered from the live entitydef.
    /// </summary>
    public static class Res
    {
        public const byte BuyGuildItemResult       = 11; // (int32 result, uint32 id, blob)
        public const byte BuyLimitedPurchase       = 12; // (int32 result, uint32 id, blob)
        public const byte BuySpecialStoreItemResult = 13; // (int32 result, uint32 id, uint8 flag)
        public const byte BuySystemArmorResult     = 14; // (int32 result, uint32 id, blob)
        public const byte BuySystemItemGroupResult = 15; // (int32 result, uint32[]x4, blobList)
        public const byte BuySystemSkinResult      = 16; // (int32 result, uint32 id)
        public const byte BuySystemWeaponResult    = 17; // (int32 result, uint32 id, int32)
        public const byte BuyTexturePkgResult      = 18; // (int32 result, uint32 id)
        public const byte BuyWeaponEffectResult    = 19; // (int32 result, uint32 id, int32)
        public const byte PropsChanged             = 46; // (int32 key, int32 value)
    }
}
