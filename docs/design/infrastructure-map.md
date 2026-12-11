# Backend infrastructure map — "fully initialize the infrastructure"

Goal (set 2026-12-07): a COMPLETE, categorized inventory of every online service / endpoint / external
dependency the client can reach, with our handling status for each, so the embedded server (and the native
loader's stubs) fully stand in for the dead backend — the client runs end-to-end offline with no hang and nothing
escaping to a real server. Filled by the 5-track decompile/endpoint sweep **wf_5417f09e-c58** (2026-12-07), cross-
referenced against `server/` and the device logs. RVAs/types are pointers for our own code; no game data is copied
into the repo. Status legend: **handled** (typed, real reply) · **fallback-empty** (shape-valid all-defaults proto)
· **dropped** (intentionally not served) · **missing** (client calls it, we don't answer) · **unknown**.

## The shape of the backend (six transports)

Everything starts from ONE bootstrap call, so redirecting it redirects the whole backend:

| # | Transport | What it is | Our status |
|---|-----------|------------|-----------|
| 1 | **Bootstrap** `POST /router/ServerCheck` | `AccountServiceKit.GetFrontServiceUrl` @0x3DA34C8 picks one of 3 compiled-in front URLs (`cnrfps.riovox.com:15030` CN · `proxy.riovox.com:15030` · `cnrfps-ga.jdgames.us:15030`) and POSTs `GetServerAddrRequest`; the `ServerGroup` reply maps EVERY backend host — 9 HTTP keys (FRONTEND, GATEWAY, UGC, PAY, MSG, PUSH, RESOURCE, S3, STORAGE) + 2 TCP (KBE, KBE_PROXY) — read back via `GetServerAddress(key)` @0x3DA37B4. | **handled** — the patcher rewrites all 3 literals → `127.0.0.1:15030`; `RouterService` returns all 11 keys locally + echoes the agreement version. The single critical gate: unanswered, `ResourceCheckWindow` @0x4502498 loops on the loading screen. |
| 2 | **HTTP `/api` V1** `POST /api/{service}/{Method}` | `APIRequest{token,Any}` → `APIResponse{errorCode,Any}` (Success=1, MethodNotFound=3, …). 15 live `[RiovoxService]` classes, **≈217 endpoints**. | **handled for every service the online wave covers** (account login, ugc, social, benefit, rank, battle-statistic, recall, bytes-storage, battle-pass, message, push; see below and [online-full.md](online-full.md)); the rest fallback-empty. |
| 3 | **NetworkV2 gateways** `POST {gateway}/{path}` | Raw protobuf + auth header, `*.WebResponse` types — **UGC (82)**, **MSG/mail**, **PAY/Voxpay**. Does NOT hit FrontendService; lands in `GameServer.Fallback()` → empty 200. | **fallback-empty** (empty-body-parses-as-defaults is *unverified*). |
| 4 | **KBEngine TCP** (loginapp/baseapp) | Control messages on fixed ids + the `Avatar` entity: ~85 client→server `reqXxx` (uint16 utype) and ~117 server→client `onXxx` (uint8 alias). Client ships a BAKED message map and throws `KeyNotFoundException` on any unknown alias/utype. | **critical path handled**; 55 of the 84 base utypes answered or deliberately dropped, 29 log-and-ignore (inert, safe). |
| 5 | **Photon PUN** (realtime match) | PUN classic; Photon Cloud app IDs hardcoded; 78 event codes, ~90 room-prop keys, ~190 player-prop keys; `ModClientIntent/ModServerNotify` is the only app-level RPC over Photon. | **dropped — fully satisfied by `offlineMode`** for bot matches (client is MasterClient, events loop locally). Zero server code needed. Real/LAN multiplayer = explicit non-goal (needs a Photon Server). |
| 6 | **Third-party SDKs** | ThinkingAnalytics, LevelPlay/ironSource + AdMob + Chartboost, crash reporting, GMS/Play Games/Cronet, Play Billing/IAP. | **accept-and-drop**; none known to block (ads device-confirmed erroring harmlessly). Visitor login avoids the GMS wall; KBE infinite-currency buys avoid Billing. |

Asset delivery is local: Addressables catalog uses local `AssetBundleProvider` ids, **no** remote catalog host — all 171
bundles (incl. the 53 `ff_late`) are in base.apk. The one exception is `ff_late` via Play Asset Delivery (native Play
Core `startDownload` → `-15 APP_NOT_OWNED` loop; the `Application.Quit` is stubbed in boot.c). A second boot fetch,
IFix `CodeUpdate` (`CodePatch/Android/v18.6.0/version.txt` + `.patch.bytes`), never reaches the server:
`CodeUpdate::DefineServerUri` hard-codes `https://` on the bare RESOURCE address, so the connection is refused on 443
and the game runs its shipped code (non-blocking on the device). `PatchService` (404 unless a file is dropped in) is
kept for a setup that does reach it.

## Transport 2 — HTTP `/api` V1: the 15 services (~217 endpoints)

Routing is pure path convention (no RPC blocks in the `.fds`): service = `ServiceName` attribute, method = the
request/response type prefix. A few C# names are remapped on the wire — `SendFriendReq→AddFriendReq`,
`SendGuildReq→AddGuildReq`, `GetGuildMemberInfos→GetGuildMembersInfo`, `GetRecommendFriendList→GetFriendRecommendList`,
`ReqCreateRiovoxAccount→ReqCreateAccount`, `ReqRebind*Account→ReqRebindAccount`, `CheckNameExist→IsAccountNameExist`,
`ReqAccountPrivacyDataUrl→ReqAccountData`. Two `[RiovoxService]` classes are client-only (zero remote senders):
`task` (local task cache; task data comes via KBE/config) and `resource` (AssetBundle manager; GET downloads).

| Service | # | Role | Status / note |
|---------|---|------|---------------|
| **account** | 17 | sign-in, create/bind/transfer, anti-addiction | `ReqLogin` **handled** (real account id + token — the ONE hard gate; client then logs into KBE with the token); `IsAccountNameExist` handled; 15 others fallback-empty (fine for guest flow) |
| **ugc** | 80 | workshop: user/share files, search, recommends, follows, creator/user ranks, suits, elections, battle-season map voting, rewards, complaints, content review | **handled (embONL1, expected; to be confirmed on a device)**: own files with content blobs on disk, a local gallery of the player's own shares, copies, room snapshots, suits, follows, rewards, own rank rows, custom icons (negative ids), the S3/STORAGE GET routes; elections / reviewer tools answer "not in an election" / "not a checker". Community content stays absent (no other players) |
| **social** | 35 | friends + **guild** (no separate guild service) | **handled (embONL1, expected; to be confirmed on a device)**: 16 roster bots as friends (auto-accepted), three NPC guilds, the own guild with bot applicants, member lists, requests, logs, join limits; profile answers cover bot ids and guild fields; impeachment answers NotSatisfied |
| **benefit** | 24 | activities / reward claims (weekly, offline, daily, redemption, event-team, anniversary) | **handled (embONL1, expected; to be confirmed on a device)**: weekly retain (polled at login), offline / time-range polls typed, redemption codes from the optional local table, video record; Anniversary26 teams Unavailable |
| **rank** | 12 | leaderboards | `GetRankList`/`GetSpecificContents`/`GetRankByIds`/`GetAvailableRank`/`GetRankRewards` **handled**: always `basic{Success, generatedTime=server start, expireTime 0}` (an empty answer is InvalidInvoke on the client), plus the player's one row per board from local data (board name → content type mapped); `GetBattleSeasonSoloRank` rank 0 |
| **battle-statistic** | 11 | match stats/history, survival reward | `GetAvatarsBattleLevel`/`GetAvatarsBattleSoloLevel`/`GetAvatarLastCompetitionList`/`GetAvatarLastBattleResultList`/`GetSurvivalInfo` **handled** from the local match history (`MatchHistory`, appended from `CompetitionResultRequest`, deduped, max 200); the rest fallback-empty |
| **recall** | 8 | returning-player rewards | **typed refusals (embONL1)**: recalling other players is dead offline |
| **bytes-storage** | 7 | UGC/cloud blob store (CreateContent/ModifyContent/CheckContent…) | **handled (embONL1, expected; to be confirmed on a device)**: palette and homeland layout stored as blobs, a success always carries its detail |
| **battle-pass** | 6 | pass progress/rewards | **handled (embONL1, expected; to be confirmed on a device)**: season state from the account, tier claims, golden unlock, level upgrade, extra gifts; SlotBox refused |
| **message** | 5 | **mail/inbox** (incl. TakeAllRewards) | **handled (embONL1, expected; to be confirmed on a device)**: a welcome mail claimed once (alias 1), take-all, clear, server mails for guild events |
| **dun-163** | 5 | NetEase Yidun anti-cheat (GetConfig at boot) | fallback-empty (verify no hard dependency) |
| **pay** | 3 | Voxpay IAP (GenerateOrder/UploadReceipt) | fallback-empty; **envelope mismatch suspected** (Voxpay `WebResponse` vs `APIResponse`); out of scope (no real payments) |
| **third-party** | 2 | SMS codes | fallback-empty |
| **push** | 1 | UploadDeviceToken | isSuccess=true (embONL1) |
| **destroy** | 1 | account deletion | fallback-empty |

Server reality (`server/Services/Frontend/FrontendService.cs`): typed handler → else response type from
the endpoint table (129 entries since embINF1, embedded in the server; `content/endpoints.json` files add or override,
see #7) → else name convention → all-defaults empty proto + one WARN per endpoint; unresolvable → MethodNotFound.
Because every request type ends in `Request`/`Req`, the convention covers any endpoint missing from the table, so almost nothing 404s and the client reaches the lobby on empties. **Effective
blocks-if-absent for the whole `/api` surface is "silent_ok" except `account/ReqLogin`.** The gaps are *dead
features*, not crashes.

## Transport 4 — KBEngine: what is handled vs inert

Control messages (all **handled**, device-confirmed emb5–emb14): `hello`(4/200), `login`(3), `loginBaseapp`(202),
`onClientActiveTick`(10/206) ↔ `onAppActiveTickCB`(47, bare), `importClientMessages/EntityDef`(5/207/208; client never
imports — baked map), `onRemoteMethodCall`(301/302 in, 506 out), `onUpdatePropertys`(511).

The login chain the client WAITS on — all **handled**: `onConnectInitSuccessNew` (alias 23 / utype 146: avatarId, now,
AvatarData blob, LoginExtraData blob — fires `onLoginSuccessfully`, leaves the login screen); heartbeat (47); guild-init
watchdog released by `onEnterGuildResult(-105)` (alias 29 / utype 135) ~1.5 s after login. Currency/stats are Avatar
INT32 **properties** (aliases 3–16) set to ~2e9 at login; the 4 string props (name 13, icon 8, introduction 11, secret
14) follow in the same 511 as KBEngine UNICODE (uint32 length + UTF-8), name = persisted nickname or "Player" +
(AvatarId % 100000). Avatar profile methods (rename 1, icon frame 2, chat bubble 3, signature 4, records 125, custom
action 54, slot messages 119, private-chat echo 8, weapon-slot unlock 46; quiet drops 5/53/65/77) are in
`AvatarProfileHandlers`; expected; to be confirmed on a device. Since embONL1, KBE 8 (chat) and 54 (custom action)
are answered by the online registry (see the embONL1 notes below and online-full.md). `AvatarData.achievements` (field 5) carries per-mode
totals at login: running per-mode counters raised with each recorded match (seeded once from the local match
history for an older save), so they are not limited to the 200 stored matches. `reqBuySystemWeapon` echoes and persists the level, and the login weapon
replay and `WeaponExtraData.level` carry it, so an upgrade is expected to stick (to be confirmed on a device). Auto-equip:
the stock client auto-equips a weapon when the level it stores, `Max(minLv, reply lv)`, equals its minimum
(`CommonCtrl::OnBuySystemWeaponResult` 0x3F2E11C). That covers a fresh buy in-session (lv 1, stock behaviour) and every
replayed weapon that was never upgraded (the old replay's lv 0 did it for all of them: the embEQ4 device log); an
upgraded weapon's replay no longer does. The patched game NOPs that call (boot.c `WORD_PATCHES`, 0x3F2E14C), so there
nothing auto-equips. `notifyCustomAction(1 WatchAdsForGem)` is a grant since embONL1 (ads now complete through the
coupon skip path; before, -1 because a 200 with no rewards would throw in `CommonCtrl::OnCustomActionResult`).

UGC slot limits (R-1) — **handled**: every login seeds `AvatarData.ugcItems` (field 8) for Weapon 1, Skin 2, Map 3,
Armor 7, MapPrefab 9 and Sticker 12 with the stored limit (0 = locked, which reads like a missing key, so the seed alone
changes nothing visible). `NewExtendUgcItemLimitRequest` then answers `code=1` with the new absolute limit (unlock 0 →
10, or 20 for MapPrefab and 2 for Sticker; expand +10/+20/+2 up to the gem maximum 100/200/20; at the gem maximum the
share-score step to 150/300/30, unreachable offline) and persists it before the reply. Other types (Suit 8, custom heads
5/6), limits the client gates behind VIP, and malformed requests get `code=2` NotPermitted, which the client shows as a
"Request_Timeout" popup. Always ErrorCode=1 with the exact type_url; alias 33 is never pushed; no gems are deducted (the
client deducts none either). Expected; to be confirmed on a device. After an unlock the UGC editor/upload path opens;
its `/api` replies (`ugc/AddUserFile` …) are answered by the UGC service since embONL1 (expected; to be confirmed on a device). Unlocking Map 3 or MapPrefab 9 also
changes the custom-map mode lock state (`CustomModeRoomListWindow::InitLockState`,
`MutiplayTeamInfoWindow::get_IsMapSlotLock`, `ChooseMapPrefabCtrl::Enter`): check those screens after an unlock
(expected; to be confirmed on a device).

User flags (R-5) — **handled**: `OperateUserFlagsRequest` is persisted (no reply) the way the client's
`SetUserFlagLocally` applies it: flagType 1/2 are the daily/weekly buckets (anything else permanent), a request in a new
UTC day / week (Monday 00:00 UTC) clears that bucket first, opType 1 upserts and 2 removes. The login sends them back as
`LoginExtraData.clientRecord` in alias 23's 4th blob (permanent flags always; a daily/weekly bucket only when it is the
current period); with no flags the blob stays empty as before. Alias 23's `now` and the bucket stamps come from the same
server clock (`AccountStore.Clock`), from which the client derives its own period stamps. Expected effect: flags the
client set (e.g. classic-match counter 10, huge-weapon check 28, UGC skin guide 27) stop being forgotten at relogin; to
be confirmed on a device. Accepted limitation: the client stamps with its own synced clock and the server with its wall
clock, so a write within a few seconds of 00:00 UTC (or Monday 00:00 UTC) can land in the other period, i.e. one
daily/weekly counter resets early or late.

Mode achievements (R-2) — **handled**: after a newly recorded `CompetitionResultRequest` (resends excluded), after its
`onCommonResponse`, the server pushes alias 42 `onModeAchievementUpdate(INT32 GameMode, BLOB ModeAchievementData)` with
that mode's cumulative totals (totalNum, winNum, killedNum, deathNum, time in seconds, mvpNum; goldLikeNum stays 0).
The totals are running per-mode counters kept beside the history and never trimmed, so they keep counting past the 200
stored matches and never go down; a save written before them is seeded once from its stored history at the next
recorded match. The client replaces its `modeAchievements[mode]` entry with it (no UI refresh of its own), so the
profile Record tab is expected to show the new numbers the next time it is opened, without a relogin; the blob is the
same bytes as the login `AvatarData.achievements` entry value. AllMode 0 gets no push. Expected; to be confirmed on a
device.

BattleSeason (R-6) — **handled**: alias 79 `onServerNotifyList` carrying only `RemoveConfig{"BattleSeason"}` is sent last
in the delayed login task (~1.5 s after login) and again after every newly recorded match. It turns the client's null
`HomePageIAPController.battleSeason` into an empty season (index 0): the profile then sends `GetAvatarsBattleLevel`,
`GetAvatarsBattleSoloLevel` and `GetAvatarLastBattleResultList` (seasonIndex 0), which the profile handlers already
answer, and `BattleCtrl::CheckBattleScore` stops raising its caught NullReferenceException on every return home. The
ranked-season UI stays closed (gated on index != 0). Since embONL1 a ServerSwitches config is sent too (online-full.md
§1.5), still without any battle-season fields. Device checks: the store item count must stay the same (with a
non-null season of index 0, the `ActivityConfigManager` `Season_` rule turns true for any flag whose season id parses as
0), and a benign Unity error line `SoloRankScore_0` may appear once a solo entry exists. Prerequisite, done in the same change: every
`PhotonBattleResult` record carries `scores` (field 4) with the player's team key 0 — a win `{0:1, 1:0}`, a loss
`{0:0, 1:1}` — because the battle-rank tab indexes `scores[record.team]` and throws KeyNotFoundException without it.
`BattleLevel` entries always carry their value (level/score 0 = the first segment). No real BattleSeason config is
ever sent. Expected; to be confirmed on a device (profile opened before the first match must
show `GetAvatarsBattleLevel(season=0)` in the server log).

Daily login rewards (R-4) — **handled, likely unreachable**: the persisted sign-in state (last claim's UTC midnight,
claims this month, UTC year and month) is normalized to the current UTC month (a new month resets it, as the client's
own `LocallyRefreshPlayerLogins` does) and sent as alias 87 `onSyncPlayerLogins` in the delayed login task, after the
guild release and the weapon replay. `reqReceivePlayerLoginsRewards` 117 claims day count+1 at most once per UTC day
and 30 times per month and answers alias 70 (200 + new state + a one-entry RewardList from the client's own 30-day
table, else -1 + the unchanged state; the client writes the four values on any result); state is persisted before the
reply. Only WeaponGradeStone (28) and WeaponGradeCore (32) rewards are persisted, because only those land in the
client's data; they come back at login as `AvatarPropsData.weaponGradeStones` (16) and `weaponGradeCores` (15). A
successful `reqUpgradeWeaponGrade` (98) on an owned system weapon deducts what the client deducts (grade 3: 1000
stones; 4: 1000 stones + 100 of core 4; 5: 2000 stones + 100 of core 5), so a relogin does not restore spent materials.
The panel only opens when `ServerSwitches.playerLoginsStartTime/EndTime` (an alias 79 config) cover now. Since embONL1
the login task sends a ServerSwitches config whose sign-in window covers now, so the panel is expected to become
reachable (no static caller of `PlayerLoginsCtrl::Enter` was seen, so the entry point is still unknown). Expected; to be
confirmed on a device.

Economy — **handled**: 9 `reqBuy*` utypes (33,36,37,38,39,44,71,88,124) → `result=200` + echoed id via the matching
`onBuy*Result` alias (11–19) → client grants locally (`reqBuyWeaponEffect` 71 now echoes the requested `num`, which the
client adds as the reward count; the summed count is stored and sent back as the `props.weaponEffects` value at login,
expected; to be confirmed on a device); equip/unequip via `reqCommonRequest`(126) → `onCommonResponse`(21) +
`onEquippedListChanged`(30); `PropsChanged`(46). Single mode: `reqLoadSingleGame`(80) → `onLoadSingleGameResult`(39).

Store CommonRequests (task 17, `StoreCommonHandlers`) — **handled**; expected; to be confirmed on a device. The store
families the KBE buy methods do not cover go through `reqCommonRequest`(126) and are answered on `onCommonResponse`(21)
with `CommonResponse{CallId, ErrorCode=1, Any{type.googleapis.com/riovox.protocol.kbe.client.<Name>Response, 08 01}}`
(code/isSuccess = 1 Success), after the state is persisted: `BuyCharacterItemRequest` (+owned),
`ModifyEquippedCharacterItemRequest` (equipped id), `ActiveFlyEffectRequest` (+owned), `EquipFlyEffectRequest` (equipped
id), `BuyMutationMonsterRequest` (+owned), `ModifyEquippedMutationMonsterRequest` (equipped list replaced; the store sends it
right after a monster buy behind a loading overlay that only its reply closes, and the warehouse sends it too),
`UnlockOrUpgradeSurvivalPropsRequest` (propsType 59 strategy tool: level + 1,
starting at 1, never down; 62 guard / 63 glider / 64 dive effect: +owned; any other propsType: answered, not stored) and
`UpdateCollectItemRequest` (answered, not stored: the client keeps the collect toggle itself). A malformed request body
gets no reply. The price is ignored. Login: `AvatarData.flyEffects` (21), `mutationMonsterItems` (23), `characterItems`
(24), `survivalModeProps` (26: strategyTools map ascending, guards 3, gliders 4, diveEffects 5) and
`EquippedData.flyEffectId` (7) / `mutationMonsterIds` (8, packed) / `characterItemId` (9), each written only when non-empty / non-zero, so an account
without these items logs in with byte-identical AvatarData. In-session ownership relies on the client's own
CommonResponse callbacks (verified for character items; inferred for fly effects (the b__137_11 request/response slot
mapping), monsters and survival props); the alias 1
`notifyReceiveReward` push that could force it is **not** sent (not verified). `reqBuySystemItemGroup` (39) now answers
alias 15 with one empty `SystemArmorExtraData` blob per armor id (the client indexes `blobs[i]` per armor; the old empty
BLOB_LIST threw for any bundle with an armor). The KBE buys (utype 36/37/38/39) now persist the grant **before**
sending their result, as the CommonRequest handlers do, so a relogin right after the reply already sees it. The client half (BUY shown for BP-only / limited items, the skin confirm
body) is the loader's; see [store-buy-all.md](store-buy-all.md).

Rest of the table (Wave 6) — **handled, table-driven** in `AvatarStoreHandlers` (one row per utype: request args, reply
alias and reply args, all copied from the extracted table and pinned by a test; one byte-exact reply test per row);
expected; to be confirmed on a device:
- *Echo (200 + the request args; the client edits its own cache):* 42 armor property exchange, 43 armor inlay, 66 aim
  rate, 67 reset custom-weapon attribute (echoes the request blob), 68 custom-weapon upgrade, 69 custom skin, 72 use weapon
  effect, 73 map-editor block, 74 system mould, 103/104 inlay card equip/unequip (the slot's card is stored so 104 returns
  it), 105 store weapon skin (+owned), 106 equip weapon skin (stored, not yet emitted at login), 107 weapon exchange
  (+owned), 98 weapon grade (grade + 1, stored, emitted as `WeaponExtraData.grade` at login; custom weapons and the top
  grade fail closed; for an owned weapon the upgrade cost the client deducts is mirrored on the stored stones/cores,
  R-4).
- *Fail closed (-1; the client's CommonCtrl handler calls `RequestServerResultCtrl::Exit` before any result test and
  the Avatar handler skips straight to fireOut, so the spinner closes and nothing changes):* 41 armor reforge save for a
  custom armor (an empty 200 would wipe its properties; system armors answer their attributes, Online/Equip/ArmorReforge.cs),
  70 custom armor activation (no ArmorProperty to give), 99/101/108 inlay
  debris and weapon-component exchanges (no counts server-side), and the event/promo rows 45, 89, 110, 111, 113, 114,
  116, 121, 122. Row 45 (LuckGift `reqNewSlots`): the spinner closes, but `CommonCtrl::OnSlotsResult` then dereferences
  the null RewardList the Avatar layer passes on any non-200, so a device log is expected to show one
  `Event::processOutEvents: event=onSlotsResult ... NullReferenceException` ERROR line per tap (caught; no crash).
  67's echo is bounded (a WeaponProperty over 4 KB fails closed), and no frame payload over 65534 bytes is ever sent (0xFFFF is the extended-length marker).
- *createGuild* (10) → `onCreateGuildResult(-103)` ("Guild_NameExist"); the only guild call reachable without a guild.

Since embONL1 several rows changed. The online registry answers before this table: 70 (custom armor activation with an
ArmorProperty), 99 / 101 (inlay debris exchange and card chest, with persisted counts), 66/67/68 (the custom-weapon
property is also mirrored into the UGC index) and the whole guild range 10-33 (createGuild with a real name creates a
guild; NPC names still -103); their rows here are reached only with custom registries in tests. The table itself now
persists 74 (the mould joins AvatarData 11), moves cards out of / back into the card bag on 103/104, and answers 108
from the stored components (-1 when short). Expected; to be confirmed on a device.

**Inert (log-and-ignore, socket stays up; a spinner, if any, times out after ~31 s):** the paragraph below is the
pre-embONL1 state. Correction (onl_kbe_misc): the "legacy equip calls 47-50 and reqCompetitionResult 51 (superseded)"
were wrong for three of them: 48 is the warehouse skin equip (reply alias 30), 50 the map-texture equip (alias 31) and 51
the custom-mode (GameMode 11) match result (alias 22); only 47/49 have no live caller. `reqCancelMatch` 95 does have a
reply (alias 20); only 96 has none. Since embONL1 48, 50, 51, 53, 80, 81, 82, 91, 95 and the guild range are answered
by the online registry (online-full.md §3.10). Before: the other 29 base utypes —
10 of the 11 DEAD ones with no live caller in the client (29, 40, 52, 90, 100, 102, 112, 115, 120, 123; the 11th, 44,
keeps its old harmless buy answer), the guild-only calls (15–31; unreachable while the server answers "no guild"), the legacy equip calls 47–50 and
`reqCompetitionResult` 51 (superseded by CommonRequests), single-mode progress 81/82, matchmaking (`reqMatch` 91,
`reqCancelMatch` 95, `notifyLeaveMatchBattle` 96). Device logs have shown `utype=5` (version
report), `utype=80`, and `UpdateCollectItemRequest`/`OperateUserFlagsRequest` CommonRequests as unhandled (utype 5 is now
a debug-level drop; UpdateCollectItem is now answered, see Store CommonRequests above; OperateUserFlags is persisted with no reply: a stock reply would only make the client re-apply the
flag it already applied, and it comes back at the next login in LoginExtraData.clientRecord).

**The constraint, corrected (2026-12-07):** alias/utype ids are HTProtect-encrypted in the static binary, so guessing one
is forbidden — an unknown alias makes the client throw `KeyNotFoundException` and break its receive loop (strictly worse
than silence). BUT the ids are NOT limited to the handled subset: the 2026-12-05 runtime extraction (task #13,
`scratchpad/frida/entitydef`) wrote the **complete** Avatar table — every client property and every
remote method with `id_the_server_sends`, utype, aliasID and argument `DATATYPE_*`s — to
`scratchpad/kbe-extract/cnr-entitydef.json` (copy under `dldump/cnr-output/`). Any new KBE handler = look its ids up
there (no new device run), then implement + byte-exact test. Only `KbeEntityDef.cs` had been transcribed from it so
far.

## Prioritized gap list (the server backlog)

Ordered by "blocks or breaks the core offline loop" first, then feature value. ✱ = also unblocks offline matches.

1. **✱ DONE (embMATCH1-5; bots spawn, play and the result screen shows: docs/STATUS.md, embMATCH4 and embMATCH5 device
   results).** Was: **Mode-select → match path attempts a LIVE Photon connect.** The matchmaking entries (`LobbyManager.CreateRoom`
   @0x315E608, `HugePlayerLobbyManager.StartMatch`, Custom/Mutation/Survival lobby managers) do not force
   `offlineMode` first, so against the dead backend they hang on `OnConnectedToMaster` (connect-timeout) — exactly the
   "nothing happens" seen on device. Fix = make those entry points go `offlineMode=true` + the AI-battle intent before
   Create/Join. The confirmed offline call sites to model: `LobbyManager.<ConnectOfflineAsync>` @0x3161cc0,
   `MatchingAIBattle` @0x35F7344, `MutiplayWindow` back-out. (Do NOT hijack `OnBattleBtnClick` — it owns the mode menu.)
2. **✱ Single/story mode via KBE — IMPLEMENTED (embINF1, to be confirmed on a device).** `reqLoadSingleGame` = base
   utype **80** (`uint8 useRecord, int32 level`) → `onLoadSingleGameResult` = alias **39** (`int32 success, uint8, int32`),
   both from the extraction JSON. The embEQ3 device log's `utype=80 (unhandled)` was this request being dropped.
   `KbeListener` now echoes `success=200`; the client then fires `eGameEvent_IntoSingleplay` → `GS_Singleplay`, a fully
   local PvE scene (zero Photon, zero native patching). Byte-exact test added. See docs/design/offline-matches.md.
3. **KBE MatchService callbacks unmodelled** (`onReqMatchResult`/`onMatchResult`/`onMatchBattleResult`/
   `notifyLeaveMatchBattle`). Needed if any match entry/exit WAITS on them (end-of-match result/rewards screen is the
   known risk). Ids must be recovered first.
4. **Lobby watchdog pushes we never send** (inferred #1 KBE risk; since embONL1 the login task sends the task notify, the
   battle-pass task collection and the ServerSwitches config, expected; to be confirmed on a device): `TaskService.OnTasksNotified` (×258),
   `UgcService.OnServerNotify` (×27), `BattlePassService.OnConfigChangeNotified` (×27) via 506. Only matters if a ~30 s
   "network error" reappears after guild-init (not currently reported). Payloads are game content → need a real-
   server capture to replay; cannot be reconstructed statically.
5. **ForceUpdate gate — verify.** `RouterService` sets the update flag (Bool field 5) = false and the lobby is reached
   on device, so it works today; confirm `ForceUpdateConfigManager` cannot flip to a hard update wall. Also confirm:
   GMS/Play-Games login stays optional (visitor path), AntiAddiction/real-name gate is channel-gated off, `dun-163`
   `GetConfig` empty is tolerated, rewarded-video reward is skipped not hung.
6. **DONE another way: the patcher turns PAD off in every base (`PadOff`) and libcnrboot keeps the
   `QueryAndroidPackState -> 0` mode-availability word (research/05; docs/STATUS.md, embONL1b device result: no PAD
   misses, the workshop opens).** Was: **`ff_late` (Play Asset Delivery)** — only asset not resolved offline; native, not servable. Real fix is build-time:
   repoint the 53 `ff_late` bundle ids in the Addressables catalog to in-APK, or a PAD local-testing pack. Gates the
   ff_late-locked content/modes.
7. **Endpoint table — DONE (embINF1).** Root cause of the 97-entry table: the `svcmap.txt` feeding the generator was
   STALE (an older `svcmap()` had written a garbage calls column on 116 lines, so `endpoints()` kept 23). Regenerated
   with the current generator (`out/game/{libil2cpp.so,global-metadata.dat}` symlinked to `rbuild/game`), and
   `endpoints()` gained a **schema-verified naming-convention fallback** for the ~120 generic
   `CallRemoteService<TReq,TRes>` overloads (signatures show only a `!!1>` placeholder). Result: **129 entries = 97
   typed (exact parity) + 34 convention**; of 130 unique V1 fallback-routable endpoints the only one absent is
   `account/ReqLogin`, which has a typed handler and never uses the table → every fallback-served endpoint is now
   explicit. The "~217" figure counted UGC's ~80 methods, which are NetworkV2 `Call` (bypass `FrontendService`; not
   this table — and `svcmap()` does not yet capture `V2.Call` sites, a documentation follow-up). Crucially the in-APK
   server had NO table at all on device (it loads `{DataDir}|{BaseDirectory}/content/endpoints.json`, neither exists
   there) and ran on pure convention: the table now ships as an `EmbeddedResource` in `Cnr.Services` (conditional on
   the generated file; `-p:CnrEndpointsJson=…`, a step of the embedded build in DEV-LOOP.md), loaded first by `GameServer` (files still
   add/override). Verified present in the NativeAOT image; device breadcrumb `endpoint table: 129 entries from
   embedded resource`. Tests: file-load + embedded-load (skips when not embedded).
8. **DONE in embONL1 (expected; to be confirmed on a device): Upload→readback round-trips** (`bytes-storage CreateContent/ModifyContent`, `ugc AddUserFile/AddOrUpdateShareFile/
   MakeSuit/CopyShareFile/UpdateSuitScreenShot`): need a real local content store (persist ids, echo on Get/Check/
   Download) or the map/skin editors cannot save-and-reload.
9. **Done as far as possible: the player's own creations are served offline (local gallery, embONL1); until the official
   servers close, the live read-only official workshop shows community content and copies used items locally
   (embLIVE1-3; docs/STATUS.md, embLIVE2 and embLIVE3 device results; design workshop-live.md). Before: UGC workshop (80 + 82 endpoints) blank** — decide: a local UGC store (serve the player's own creations offline)
   vs accept blank. Browsing community content needs real data we do not have (see UGC feasibility discussion:
   archive-while-up is the only project-aligned route to community content).
10. **DONE in embONL1 (expected; to be confirmed on a device): reward grants go through one reward engine and persist.
    Before: Reward grants answer empty** (mail `TakeAllRewards`, `benefit/Receive*`, battle-pass, survival reward, recall,
    `ugc/TakeReward`) → nothing granted. Acceptable for a blank save; fix per-feature if progression is wanted.
11. **Verify NetworkV2 empty-body parse** (UGC/MSG/PAY) and the **Voxpay envelope**; confirm `storage-proxy.riovox.com`
    (IFix fallback) and `mail.riovox.com` literals only fire via the redirected router keys (keep all 11 keys present).
12. **Per-screen `/api` content pass** on device (friends, guild, rank, battle-pass, benefit, mail, profile, stats):
    classify needs-real-data vs empty-OK vs must-error; promote the breakers to typed handlers.

13. **Avatar track follow-ups** (not in this build; R-1, R-2, R-4, R-5 and R-6 are done): goldLikeNum in the mode
    achievements (needs CompetitionResult field 9 kept and a rule for what counts; 0 today); the ServerSwitches config
    that would make the daily-login panel reachable (side effects on ~70 readers; no entry point seen on a device);
    opened box contents for the login reward box days;
    emit the equipped weapon skin per weapon at login (needs a generated skin -> weapon config table like
    `WeaponGrades.g.cs`); emit stored inlay cards and the card bag; real rewards for the fail-closed chest/event rows.

Non-goals recorded: real/LAN Photon multiplayer (needs a Photon Server, not an HTTP/KBE stand-in); real payments;
analytics/ads/crash (drop). Photon = satisfied by `offlineMode`; do not mistake it for a missing dependency.

## Status

Inventory complete (wf_5417f09e-c58). Critical path (router → `/api` login → KBE login/heartbeat/guild-init → store →
equip) is handled and device-confirmed; the whole `/api` surface is non-blocking on empties.

Progress (2026-12-07, embINF1): **#7 done** (129/130 fallback-served V1 endpoints explicit + schema-verified, table
embedded in the server — the on-device server previously had none); **#2 implemented** (single/story mode via one KBE
reply; to be confirmed on a device). **#1 built (embMATCH1, lever L2)**: `LobbyMatchCtrl::MatchingJoinRoom` is redirected to
the AI/offline branch for every lobby tab plus two `set_offlineMode` re-entry fixes; twice reviewed, to be confirmed on a
device (see offline-matches.md). The full Avatar alias table is in hand
(`kbe-extract/cnr-entitydef.json`), so #3 (match callbacks) and any other KBE handler need no new device run. #1 was
finished in embMATCH1-5 (device-confirmed).

Progress (2026-12-10, embONL1; two review rounds done, device-run in embONL1 / embONL1b): the online/avatar wave
([online-full.md](online-full.md)). Every CommonRequest kind with a constructor site (165) now has an owner: 111
feature handlers, 41 refusal-table entries, 13 explicit listener cases; a handler that fails still answers (empty
fallback) and never drops the connection. `/api` benefit, recall, battle-pass, social, message, push, ugc and
bytes-storage are typed; the KBE guild range, single mode, skin/texture equip, inlay/component exchanges and the
custom-mode result are answered. Login carries the new AvatarData / LoginExtraData fields and the alias 79 state
(ServerSwitches, feature notifies). Gap items #8 and #10 are done, #4 partly. The paths the embONL1 / embONL1b device
logs exercised are recorded in docs/STATUS.md; the rest is expected, to be confirmed on a device.

Open (2026-12-10): the verify set (#5, #11), the per-screen content pass (#12), the match callbacks (#3, only if a
screen turns out to wait on them), the lobby pushes that need a capture (#4) and the avatar follow-ups (#13); current
device state and open items: [STATUS.md](../STATUS.md#current-state).
