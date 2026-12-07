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
| 2 | **HTTP `/api` V1** `POST /api/{service}/{Method}` | `APIRequest{token,Any}` → `APIResponse{errorCode,Any}` (Success=1, MethodNotFound=3, …). 15 live `[RiovoxService]` classes, **≈217 endpoints**. | **2 handled, rest fallback-empty** (see below). |
| 3 | **NetworkV2 gateways** `POST {gateway}/{path}` | Raw protobuf + auth header, `*.WebResponse` types — **UGC (82)**, **MSG/mail**, **PAY/Voxpay**. Does NOT hit FrontendService; lands in `GameServer.Fallback()` → empty 200. | **fallback-empty** (empty-body-parses-as-defaults is *unverified*). |
| 4 | **KBEngine TCP** (loginapp/baseapp) | Control messages on fixed ids + the `Avatar` entity: ~85 client→server `reqXxx` (uint16 utype) and ~117 server→client `onXxx` (uint8 alias). Client ships a BAKED message map and throws `KeyNotFoundException` on any unknown alias/utype. | **critical path handled**; ~75 reqXxx log-and-ignore (inert, safe). |
| 5 | **Photon PUN** (realtime match) | PUN classic; Photon Cloud app IDs hardcoded; 78 event codes, ~90 room-prop keys, ~190 player-prop keys; `ModClientIntent/ModServerNotify` is the only app-level RPC over Photon. | **dropped — fully satisfied by `offlineMode`** for bot matches (client is MasterClient, events loop locally). Zero server code needed. Real/LAN multiplayer = explicit non-goal (needs a Photon Server). |
| 6 | **Third-party SDKs** | ThinkingAnalytics, LevelPlay/ironSource + AdMob + Chartboost, crash reporting, GMS/Play Games/Cronet, Play Billing/IAP. | **accept-and-drop**; none known to block (ads device-confirmed erroring harmlessly). Visitor login avoids the GMS wall; KBE infinite-currency buys avoid Billing. |

Asset delivery is local: Addressables catalog uses local `AssetBundleProvider` ids, **no** remote catalog host — all 171
bundles (incl. the 53 `ff_late`) are in base.apk. The one exception is `ff_late` via Play Asset Delivery (native Play
Core `startDownload` → `-15 APP_NOT_OWNED` loop; the `Application.Quit` is stubbed in boot.c). A second boot fetch,
IFix `CodeUpdate` (`CodePatch/Android/v18.6.0/version.txt` + `.patch.bytes`), is served 404 by `PatchService` → game
runs shipped code (device-confirmed non-blocking).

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
| **ugc** | 80 | workshop: user/share files, search, recommends, follows, creator/user ranks, suits, elections, battle-season map voting, rewards, complaints, content review | **fallback-empty, 0 entries in endpoints.json** (survives on `*Request→*Response` convention only). BIGGEST surface; whole UGC ecosystem is dead offline |
| **social** | 35 | friends + **guild** (no separate guild service) | fallback-empty; `GetGuildRecommendList`/`GetFriendReqCount` device-confirmed 200 (background poll) |
| **benefit** | 24 | activities / reward claims (weekly, offline, daily, redemption, event-team, anniversary) | fallback-empty → nothing granted |
| **rank** | 12 | leaderboards | fallback-empty → empty boards |
| **battle-statistic** | 11 | match stats/history, survival reward | fallback-empty |
| **recall** | 8 | returning-player rewards | fallback-empty (not in endpoints.json) |
| **bytes-storage** | 7 | UGC/cloud blob store (CreateContent/ModifyContent/CheckContent…) | fallback-empty → **no content id → editor cannot save-and-reload** |
| **battle-pass** | 6 | pass progress/rewards | fallback-empty |
| **message** | 5 | **mail/inbox** (incl. TakeAllRewards) | fallback-empty (via NetworkV2 MSG) |
| **dun-163** | 5 | NetEase Yidun anti-cheat (GetConfig at boot) | fallback-empty (verify no hard dependency) |
| **pay** | 3 | Voxpay IAP (GenerateOrder/UploadReceipt) | fallback-empty; **envelope mismatch suspected** (Voxpay `WebResponse` vs `APIResponse`); out of scope (no real payments) |
| **third-party** | 2 | SMS codes | fallback-empty |
| **push** | 1 | UploadDeviceToken | fallback-empty |
| **destroy** | 1 | account deletion | fallback-empty |

Server reality (`server/Services/Frontend/FrontendService.cs`): typed handler → else response type from
`content/endpoints.json` (97 entries, 11 services) → else name convention → all-defaults empty proto + one-time WARN;
unresolvable → MethodNotFound. Because every request type ends in `Request`/`Req`, the convention covers the 120
endpoints missing from the table, so almost nothing 404s and the client reaches the lobby on empties. **Effective
blocks-if-absent for the whole `/api` surface is "silent_ok" except `account/ReqLogin`.** The gaps are *dead
features*, not crashes.

## Transport 4 — KBEngine: what is handled vs inert

Control messages (all **handled**, device-confirmed emb5–emb14): `hello`(4/200), `login`(3), `loginBaseapp`(202),
`onClientActiveTick`(10/206) ↔ `onAppActiveTickCB`(47, bare), `importClientMessages/EntityDef`(5/207/208; client never
imports — baked map), `onRemoteMethodCall`(301/302 in, 506 out), `onUpdatePropertys`(511).

The login chain the client WAITS on — all **handled**: `onConnectInitSuccessNew` (alias 23 / utype 146: avatarId, now,
AvatarData blob, LoginExtraData blob — fires `onLoginSuccessfully`, leaves the login screen); heartbeat (47); guild-init
watchdog released by `onEnterGuildResult(-105)` (alias 29 / utype 135) ~1.5 s after login. Currency/stats are Avatar
INT32 **properties** (aliases 3–16) set to ~2e9 at login; 4 STRING props (8/11/13/14) deliberately not sent pending
STRING-vs-UNICODE confirmation.

Economy — **handled**: 9 `reqBuy*` utypes (33,36,37,38,39,44,71,88,124) → `result=200` + echoed id via the matching
`onBuy*Result` alias (11–19) → client grants locally; equip/unequip via `reqCommonRequest`(126) → `onCommonResponse`(21)
+ `onEquippedListChanged`(30); `AddProps`(77); `PropsChanged`(46).

**Inert (log-and-ignore, socket stays up, per-call callback times out):** the other ~75 `reqXxx` — guild ops, avatar
customization, weapon/armor progression/forge, events/rewards, chat `sendMessage`, matchmaking (`reqMatch`/
`reqCancelMatch` → `onReqMatchResult`/`onMatchResult`/`onMatchBattleResult`/`notifyLeaveMatchBattle`), and
**single-mode (`reqLoadSingleGame` → `onLoadSingleGameResult`)**. Device logs have shown `utype=5` (version report),
`utype=80`, and `UpdateCollectItemRequest`/`OperateUserFlagsRequest` CommonRequests as unhandled.

**The hard constraint:** alias/utype ids are HTProtect-encrypted and known ONLY for the handled subset (recovered by the
2026-12-05 runtime frida-il2cpp extraction, task #13). A client→server utype is *observable* (we log it when the client
sends it), but a server→client **reply alias must be recovered first** — guessing one makes the client throw
`KeyNotFoundException` and break its receive loop (strictly worse than silence). Any new KBE handler = recover its ids
first (extend the runtime extraction, or capture the real server's bytes).

## Prioritized gap list (the server backlog)

Ordered by "blocks or breaks the core offline loop" first, then feature value. ✱ = also unblocks offline matches.

1. **✱ Mode-select → match path attempts a LIVE Photon connect.** The matchmaking entries (`LobbyManager.CreateRoom`
   @0x315E608, `HugePlayerLobbyManager.StartMatch`, Custom/Mutation/Survival lobby managers) do not force
   `offlineMode` first, so against the dead backend they hang on `OnConnectedToMaster` (connect-timeout) — exactly the
   "nothing happens" seen on device. Fix = make those entry points go `offlineMode=true` + the AI-battle intent before
   Create/Join. The confirmed offline call sites to model: `LobbyManager.<ConnectOfflineAsync>` @0x3161cc0,
   `MatchingAIBattle` @0x35F7344, `MutiplayWindow` back-out. (Do NOT hijack `OnBattleBtnClick` — it owns the mode menu.)
2. **✱ Single/story mode via KBE (`reqLoadSingleGame`→`onLoadSingleGameResult`).** A ONE-reply, server-controlled
   path into a fully local PvE scene (`GS_Singleplay=7`, zero Photon). Likely MISSING and blocking that loop. Needs the
   `onLoadSingleGameResult` reply alias recovered (the request utype we'll see in the log the moment it fires). Cleanest
   offline-match win available — no native patching.
3. **KBE MatchService callbacks unmodelled** (`onReqMatchResult`/`onMatchResult`/`onMatchBattleResult`/
   `notifyLeaveMatchBattle`). Needed if any match entry/exit WAITS on them (end-of-match result/rewards screen is the
   known risk). Ids must be recovered first.
4. **Lobby watchdog pushes we never send** (inferred #1 KBE risk): `TaskService.OnTasksNotified` (×258),
   `UgcService.OnServerNotify` (×27), `BattlePassService.OnConfigChangeNotified` (×27) via 506. Only matters if a ~30 s
   "network error" reappears after guild-init (not currently reported). Payloads are game content → need a real-
   server capture to replay; cannot be reconstructed statically.
5. **ForceUpdate gate — verify.** `RouterService` sets the update flag (Bool field 5) = false and the lobby is reached
   on device, so it works today; confirm `ForceUpdateConfigManager` cannot flip to a hard update wall. Also confirm:
   GMS/Play-Games login stays optional (visitor path), AntiAddiction/real-name gate is channel-gated off, `dun-163`
   `GetConfig` empty is tolerated, rewarded-video reward is skipped not hung.
6. **`ff_late` (Play Asset Delivery)** — only asset not resolved offline; native, not servable. Real fix is build-time:
   repoint the 53 `ff_late` bundle ids in the Addressables catalog to in-APK, or a PAD local-testing pack. Gates the
   ff_late-locked content/modes.
7. **Regenerate `endpoints.json` to all ~217 endpoints** (today 97/217; ugc/recall/push/pay/dun-163 absent and surviving
   on naming luck). Cheap robustness: one oddly-named request type can currently 500 the client.
8. **Upload→readback round-trips** (`bytes-storage CreateContent/ModifyContent`, `ugc AddUserFile/AddOrUpdateShareFile/
   MakeSuit/CopyShareFile/UpdateSuitScreenShot`): need a real local content store (persist ids, echo on Get/Check/
   Download) or the map/skin editors cannot save-and-reload.
9. **UGC workshop (80 + 82 endpoints) blank** — decide: a local UGC store (serve the player's own creations offline)
   vs accept blank. Browsing community content needs real data we do not have (see UGC feasibility discussion:
   archive-while-up is the only project-aligned route to community content).
10. **Reward grants answer empty** (mail `TakeAllRewards`, `benefit/Receive*`, battle-pass, survival reward, recall,
    `ugc/TakeReward`) → nothing granted. Acceptable for a blank save; fix per-feature if progression is wanted.
11. **Verify NetworkV2 empty-body parse** (UGC/MSG/PAY) and the **Voxpay envelope**; confirm `storage-proxy.riovox.com`
    (IFix fallback) and `mail.riovox.com` literals only fire via the redirected router keys (keep all 11 keys present).
12. **Per-screen `/api` content pass** on device (friends, guild, rank, battle-pass, benefit, mail, profile, stats):
    classify needs-real-data vs empty-OK vs must-error; promote the breakers to typed handlers.

Non-goals recorded: real/LAN Photon multiplayer (needs a Photon Server, not an HTTP/KBE stand-in); real payments;
analytics/ads/crash (drop). Photon = satisfied by `offlineMode`; do not mistake it for a missing dependency.

## Status

Inventory complete (wf_5417f09e-c58). Critical path (router → `/api` login → KBE login/heartbeat/guild-init → store →
equip) is handled and device-confirmed; the whole `/api` surface is non-blocking on empties. Next: items 1–2 (they are
also the offline-match route), then 7 (cheap), then the verify set (5), then content/feature work (8–12).
