# Backend infrastructure map — "fully initialize the infrastructure"

Goal (set 2026-12-07): a COMPLETE, categorized inventory of every online service / endpoint / external
dependency the client can reach, with our handling status for each, so the embedded server (and the native
loader's stubs) fully stand in for the dead/real backend — the client runs end-to-end offline with no hang and
nothing escaping to a real or dead server. This drives the server from "enough to reach the lobby + store +
inventory + equip" to "answers everything the client asks."

This is a living document. It is filled by a decompile/endpoint sweep (below), not written from memory. RVAs and
method/endpoint names are pointers for our own code; no game file, schema, or data is copied into the repo.

## Transports / categories to enumerate

1. **Bootstrap & config** — the first-contact chain before login: the router/config fetch, gateway URL, version/
   hash check, cleartext-HTTP setting (research 02). Must resolve to our local server. Status: handled (router
   literal rewritten / redirected to 127.0.0.1; see patcher + docs/research/02).
2. **HTTP `/api` (RioVox protocol over HTTP)** — request/response protobufs under `Riovox.Protocol.*.client`.
   Namespaces to enumerate exhaustively (social, guild, shop/mall, mail, activity, task/quest, sign-in, friend,
   rank/leaderboard, chat, announcement, …). Device-observed working today via the generic `/api` fallback:
   `social/GetGuildRecommendList`, `social/GetFriendReqCount` (both → 200). Status: generic fallback answers
   shape-valid empties; NEED the full list + which require real content vs an empty-OK reply vs must-fail-gracefully.
3. **KBEngine (loginapp/baseapp)** — the TCP entity protocol. Login handshake, the Avatar entity method alias map,
   client ticks, `reqCommonRequest`, buy/equip/match coordination. Status: handled subset (login, onConnectInit,
   buys, equip via CommonRequest, ticks, guild-init push, reqMatch is the offline-match hook). NEED: the complete
   Avatar method table (every alias) and which the client calls at each stage, so none is dropped silently.
4. **Photon PUN (realtime match)** — region/master/room. Offline mode (the offline-match work) sidesteps the real
   servers entirely. Status: bypassed via `PhotonNetwork.offlineMode`. Document what a LAN/host path would need if
   we ever want multi-device (roadmap).
5. **Third-party SDKs — neutralize/drop (policy: no tracking, no ads, no real payments).** Seen in device logs:
   ThinkingAnalytics (analytics), LevelPlay/ironSource + Chartboost (ads — already erroring harmlessly), crash
   reporting, Google Play Games / GMS / Cronet, Google Play Billing (IAP). Status: mostly drop/accept-and-ignore;
   NEED to confirm none BLOCKS startup or a flow while waiting on a response, and stub any that do.
6. **Asset CDN / Addressables / ff_late** — bundle + late-file delivery. Battle maps load locally via
   Addressables (offline-match research). Status: local assets present on the player's copy; document any runtime
   fetch that must be served or short-circuited.

## Per-entry schema (what the sweep records for each)

`{ transport, service, endpoint/method (+alias/utype/RVA), caller (client code), when called (boot/lobby/match/…),
client expectation (needs real data | empty-OK | must-error), our status (handled | fallback-empty | dropped |
missing), blocks-if-absent? (hang/crash/popup | silent), priority }`.

## Method (how we build it — no live servers touched)

- Reuse `tools/research` (b01): the endpoint-map generator over the client (`build/research/endpoints.json`) +
  the protobuf descriptors (`out/protos/all.fds`). Extend it to emit the full `/api` service list and the KBE
  Avatar alias table.
- Decompile sweep over `Riovox.Protocol.*` request/response types and their client-side senders (who calls each,
  at what stage), plus the KBE entitydef and the SDK namespaces for the drop-list.
- Cross-reference against the live server's current handlers + the `/api` fallback to produce the GAP LIST:
  what's missing, what's a bare empty that should carry real content, and what must fail a specific way.
- Prioritize by "blocks a flow if absent" first, then by feature.

Deliverable: this doc filled as the master map + a prioritized gap list that becomes the server's build backlog.

## Status

Planned (next milestone). Groundwork exists (router/gateway handled; `/api` fallback; KBE lobby/store/inventory/
equip handled; offline-match launch in progress). The sweep itself is not yet run.
