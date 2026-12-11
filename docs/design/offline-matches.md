# Offline matches — feasibility & plan (research wf_c5969f65-89c, 2026-12-07)

Five-track disasm/decompile sweep over the client (18.6.0 arm64). All addresses are RVAs into
`libil2cpp.so` for this exact build; they are pointers for our own patcher/force-calls, not game code, and no
game file is copied into the repo. Source detail: the workflow journal + `w8k2pnvnh.output` (temp).

## The one fact that reshapes everything

The game uses **two** battle stacks, not one:

- **KBEngine** (the backend our embedded server impersonates) handles only **account / lobby / store /
  inventory** and **match *coordination*** (matchmaking request + end-of-match bookkeeping on the `Avatar`
  entity). The baked KBE entitydef has exactly 9 types, all lobby/meta (`Avatar`, `AvatarMgr`, `ConfigMgr`,
  `FakeKbeMgr`, `Guild`, `GuildMgr`, `MarketMgr`, `MatchMgr`, `ServiceHub`) — there is **no** KBE `Space` /
  `Monster` / `Player` cell entity, and `Client_onImportClientEntityDef` is empty (the def is fixed at compile
  time). So **emulating a KBE battle space is a dead end** — the client can't instantiate battle entities over
  KBE at all. (The `onEntityEnterWorld`/`onEntityEnterSpace`/`onUpdatePropertys` handlers exist as code but can
  only ever build those 9 lobby types.)
- **Photon PUN** (`PhotonNetwork`, `GameMatchMgr`, `Game.PL.NetworkLogic`) runs the actual real-time battle:
  players, bots, monsters, scoring, rounds. The in-match entity system is a **separate custom Protobuf system**
  in `Game.Entities` (`EntityType` is 54 values: Player=1, Prop=2, Monster=3, Door=4, …) driven over Photon
  `OnPhotonEventCall`, **not** KBEngine.

**Consequence:** a fully-offline playable match does **not** need a battle server at all, because Photon has an
**offline mode** and the bots are **client-side**.

## The game ships its own offline bot battle

- `PhotonNetwork.offlineMode = true` (setter @0x2EEF11C) makes the client its own permanent MasterClient:
  `CreateRoom`/`JoinRoom`, RPCs and `OnPhotonEventCall` all resolve **locally**, no server.
- `Game.PL.BattleBtnControl::MatchingAIBattle()` @0x35F71E0 is the stock entry: it sets `offlineMode=true`,
  builds the Photon version string (`UserDataController::GetStrGameVersionForPhoton`), then
  `CreateAIBattleRoom()` @0x35F7410 → `CreateRoomAddShadowFileFinshed` → `PhotonNetwork.CreateRoom` (local).
  It is reached today from `BattleBtnControl::OnBattleBtnClick()` @0x35F70D4 **only on the rookie-guide path**
  (`BackSwitchManager::get_mNeedApplyRookieGuideB()==true` && `NewUserDataPrefs::GetAvatarRecord()==0`), tail-
  branch `b MatchingAIBattle` @0x35f71d8. Non-rookie players fall through to online matchmaking.
- Bots are **ordinary `Game.PL.NetworkCharacter`** with `isAIplayer` (bool @+0x88) = true — not a separate
  type. `NetworkLogic::InitAllAIPlayer()` @0x330B204 staggers `AIPlayerNum` (int @NetworkLogic+0x28) spawns via
  `Invoke("InitAIPlayer", …)`; `InitAIPlayer()` @0x330B2E8 does `InstantiateSceneObject` + sets team + flips
  `isAIplayer` + attaches a client-side driver. Three drivers, all MonoBehaviours with their own
  `Update()`/NavMeshAgent: `AILogic` (classic deathmatch FSM — Idle/Search/Attack/Patrol/Death states, own
  targeting, pathing, `WeaponShoot::AIMachineGunFire` etc., random loadout/nickname), `SingleEnemyLogic` (PvE),
  `SurvivalDummyLogic`. **Nothing in the bot loop needs a server.** We do not have to write AI.

## The universal lever (ungated)

`Game.SceneState.GameStateManager::ChangeGameStateTo(GameStateType)` @0x3EA9AF4 (Singleton) is the single
funnel for every scene transition. Relevant `GameStateType` values: `GS_Mutiplay=5` (PvP battle scene),
`GS_SingleplayMode=6` (difficulty menu), `GS_Singleplay=7` (local PvE match), `GS_WeaponTest=18` (local
shooting range vs dummies), plus the UGC editors (`GS_MapEdit=11`, `GS_WeaponEdit=13`, …). Battle scenes load
**client-locally** via Addressables (`RioSceneManager::LoadScene(string)` @0x30E27FC →
`AddressableAdapter::LoadScene`); the only input is a scene-key string — no map-id/spaceData from a server.
In-match map/mode come from Photon **room custom properties** (`PhotonCustomExtensions::GetMode/GetMapName…`,
keys in `RoomPropertyType`), which in offline mode we set locally.

**Gating finding:** none of the offline/dev states are guarded by an `isDebugBuild`, channel/QA, or PlayerPrefs
flag. They are "gated" only by production UI never calling `ChangeGameStateTo` with their enum. So our
patcher/force-call can enter **any** of them unconditionally — there is no gate to defeat.

## Developer leftovers (answering "are there dev settings/menus?")

Yes — plenty of developer scaffolding survives in `Assembly-CSharp`, though there is **no** shipped GM console,
cheat-command system, or hidden long-press gesture. (The `Cheat/WallHack/Obscured` strings are Anti-Cheat
Toolkit example assets; `DebugAddGold` etc. belong to other bundled libs.) The real leftovers are IMGUI
`OnGUI()` debug MonoBehaviours and whole editor/test scene-states:

- `AIBattleTest::OnGUI()` @0x30298C4 — a `GUI.Button` wired straight to `LobbyManager::CreateRoom(...)`
  @0x315E608: a literal **one-click offline bot-match launcher**. Best reference for our entry.
- `SingleModeTest::OnGUI()` @0x302A9B4, `LoadMapTest::OnGUI()` @0x3932268 (+`LoadUserMap`),
  `GMTester::OnGUI()` @0x436A0D4 (GM/cheat tester), `NetworkSyncTest::OnGUI()` @0x4145A08, `ChangeAreaTest`,
  `JumpTestByRyan`, `WeaponPreviewForVideoTest`, `CheckAllWeapon`, `FishingTest`, `TestUniqueID`, `VCSuiteTest`,
  plus Photon overlays `PhotonStatsGui`/`PhotonLagSimulationGui`/`ShowNetworkStatus`.
- Hidden playable states: `GS_WeaponTest=18` (`WeaponTestWindow`/`WeaponTestCtrl` + destructible dummies),
  the UGC map/weapon/skin/armor editors.

These are compiled-in components with no gate; they surface only when a `GameObject` carries the component
(OnGUI harnesses) or when `ChangeGameStateTo` is invoked with the state (states). We can force either.

## Plan (phased)

- **P0 — validate the lever (cheap, pure-local, playable).** Force a local scene and confirm our equipped
  loadout works in-hand + movement/shooting. Candidate: `GS_WeaponTest` (=18) or `GS_Singleplay` (=7) via a
  forced `ChangeGameStateTo`. Proves the scene funnel, local Addressables load, and the combat loop with zero
  Photon/server plumbing. One managed force-call (same technique as the force-OnAddListener inventory fix) + a
  trigger.
- **P1 — offline bot battle (the real "vs bots").** Drive `MatchingAIBattle` (offlineMode + `CreateAIBattleRoom`)
  — either by force-calling it, by forcing `OnBattleBtnClick`'s rookie branch, or by replicating
  `AIBattleTest`'s `LobbyManager::CreateRoom` call with a bot-enabled `GameMode` and `AIPlayerNum>0`. Residual
  fake-server role shrinks to: satisfy/bypass the matchmaking handshake if the chosen UI routes through it, and
  answer the end-of-match `CompetitionResult`/`onMatchBattleResult` so the client doesn't hang on rewards.
- **P2 — polish.** Mode + map selection, round flow, rewards, clean return-to-lobby; expose more modes.

Open design question for P0/P1: the **trigger** (how/when we invoke the lever offline) — repurpose an existing
lobby button (e.g. force `OnBattleBtnClick`'s rookie-guide branch via a `get_mNeedApplyRookieGuideB`→true
stub), force-call from a hook, or attach one of the dev `OnGUI` harnesses.

## Chosen first build: surface a dev menu (user direction, 2026-12-07)

The user chose "debug menu first": surface one of the leftover `OnGUI` harnesses as an on-screen menu that
doubles as the match/bot launcher and a test bench.

- **Target harness:** `AIBattleTest` (global namespace, `Assembly-CSharp`). `OnGUI` @0x30298C4 is near
  dependency-free — `Screen` size, one `GUI.Button`, `NewUserDataPrefs::GetAvatarRecord`, `Random.Range`, then
  `LobbyManager::CreateRoom(...)` @0x315E608 (the one-click offline bot room). Safe to attach anywhere. (Later:
  add `GMTester` @0x436A0D4 and `LoadMapTest`/`SingleModeTest` for more buttons.)
- **Feasibility:** libil2cpp.so exports the full il2cpp C API (241 syms incl. `il2cpp_class_from_name`,
  `il2cpp_domain_get`/`_get_assemblies`, `il2cpp_assembly_get_image`, `il2cpp_class_get_method_from_name`,
  `il2cpp_class_get_type`, `il2cpp_type_get_object`, `il2cpp_object_new`, `il2cpp_runtime_invoke`). Resolve via
  `dlsym(RTLD_DEFAULT, …)`.
- **Mechanism (must run on the Unity main thread — our boot threads are background):** inline-hook
  `Game.View.HomeWindow::OnEnable()` @0x431AEC8 (fires when the lobby shows, post-init, fully interactive),
  reusing the force-OnAddListener trampoline infra. On first fire (global once-guard), run the injector:
  1. `domain = il2cpp_domain_get()`; iterate `il2cpp_domain_get_assemblies` → `il2cpp_assembly_get_image` →
     find image name `Assembly-CSharp` (and `UnityEngine.CoreModule` for GameObject/Object).
  2. `aib = il2cpp_class_from_name(csharp_img, "", "AIBattleTest")`.
  3. Create a persistent host: `GameObject` class → `il2cpp_object_new` + invoke `.ctor(string name)`
     ("CNRDebug") → `UnityEngine.Object::DontDestroyOnLoad(go)`.
  4. `type = il2cpp_type_get_object(il2cpp_class_get_type(aib))`;
     `m = il2cpp_class_get_method_from_name(GameObject_class, "AddComponent", 1)`;
     `il2cpp_runtime_invoke(m, go, {type}, &exc)`.
  5. Every `il2cpp_runtime_invoke` passes an exception out-param; bail + log on non-null, never propagate.
- **Safety / review focus:** the calling thread is already an attached managed thread (it is running
  `HomeWindow::OnEnable`), so no `thread_attach`. Risks to verify before ship: exact method signatures
  (`GameObject.ctor(string)`, `DontDestroyOnLoad`, non-generic `AddComponent(Type)`), the once-guard, null
  image/class handling, exception swallowing, and HTProtect-CRC on the new hook (prior hooks survive). Two-
  reviewer pass (correctness/il2cpp-API + behaviour/threading/risk) before the APK is cut; device log confirms.
- **P1 use:** `AIBattleTest`'s button already calls `LobbyManager::CreateRoom` with a `GameMode` — once the menu
  is up and launches an offline room, wire bot count (`NetworkLogic.AIPlayerNum>0`) and consume the end-of-match
  `onMatchBattleResult`/`CompetitionResult` so the client doesn't hang on rewards.

## Device result (embDBG2) + launch trace → the real lever

embDBG2 device log: the IMGUI button **attaches and renders** (`dbgmenu: attached AIBattleTest`), but a tap does
nothing — no Photon/room activity at all. Cause: `AIBattleTest::OnGUI` @0x30298C4 calls `LobbyManager::CreateRoom`
**raw**, with no `offlineMode` and no connected master, so PUN's CreateRoom silently fails offline. It is a dev
harness that assumed a live dev server; it is NOT a complete offline launcher. So the IMGUI-dev-button route is a
dead end for *launching* (it did prove the injection mechanism works).

Full control-flow trace of the real offline AI-battle sequence (subagent a491709cf10bcb8db; every RVA disasm-
verified, cross-checked against my own earlier OnBattleBtnClick disasm):
- `BattleBtnControl::OnBattleBtnClick` @0x35F70D4 tail-branches `b MatchingAIBattle` @0x35f71d8 — but only on the
  rookie path (`get_mNeedApplyRookieGuideB()==true` AND `GetAvatarRecord(10)==0`).
- `BattleBtnControl::MatchingAIBattle` @0x35F71E0 is **self-contained**: it writes the AI-battle INTENT into the
  **static** NetworkSceneInfo flags (`mIsAIBattle`@+0xC=1, `mIsRookieAIBattle`@+0xE=1, `mIsFirstThreeAIBattle`
  @+0xF=1), sets the Photon nickname + AppVersion, then tail-calls `PhotonNetwork::set_offlineMode(true)` @0x2EEF11C.
- Offline mode makes PUN fire `OnConnectedToMaster` locally. `LobbyManager::OnConnectedToMaster` @0x315E234 reads
  the static `mIsAIBattle` (@0x315e3d0 `ldrb [x8,#0xc]`): if 0 → `ReMatch` (online); if 1 → the AI branch →
  `CreateRoom` @0x315E608 (GameMode=0xC, map/section from `MapInterface::GetSystemMapInfoListStruct` +
  `GetSection`) → `CreateRoomAddShadowFileFinshed` → `PhotonNetwork.CreateRoom` (local) → `OnJoinedRoom` → scene.
- Bots: `NetworkLogic.AIPlayerNum` (@+0x28) is a **constant 11** set once in `NetworkLogic::.ctor` @0x33209d0
  (`mov w8,#0xb; str w8,[this,#0x28]`); `InitAllAIPlayer` @0x330B204 spawns that many `AILogic` bots on the normal
  scene path. Independent of rookie status. (`BattleBtnControl::CreateAIBattleRoom` @0x35F7410 has 0 callers — not
  on the live path.)

**Chosen lever (embDBG3): one-word patch** — overwrite `OnBattleBtnClick` entry @0x35F70D4 with `b MatchingAIBattle`
= **0x14000043** (Δ 0x10C). The incoming `this` (x0, a BattleBtnControl) passes straight through, exactly as the
game's own rookie tail-branch does; x30 (caller return) is untouched. Every Battle-button press then runs the full
known-good offline AI-battle: intent flags + offlineMode → OnConnectedToMaster AI branch → local room → scene → 11
AILogic bots. No rookie status, no server, no remote Photon needed (the fake KBE lobby only has to get the client
to the Battle button, which it already does). WORD_PATCHES entry; `expect` = OnBattleBtnClick's first raw word (to
be read at build time). Non-rookie-safe per the trace. Fallback (no binary patch): il2cpp set static
`mIsAIBattle=true` + call `set_offlineMode(true)`. Trade-off: this repurposes the Battle button for offline bot
matches (the online matchmaking path it replaced does not work offline anyway); a menu can offer both later.
Residual to confirm on device: end-of-match flow (consume `onMatchBattleResult`/`CompetitionResult{isAIBattle}` so
the client doesn't hang on rewards) — a P2 follow-up if the match runs but the result screen stalls.

### embDBG3 device result → the one-word lever is WRONG (reverted in embDBG4)

The GATE_PATCH applied cleanly on device (`gate: ...OnBattleBtnClick -> MatchingAIBattle b=14000043`), but:
1. **It did nothing** — pressing Battle produced ZERO Photon/offlineMode/OnConnectedToMaster/CreateRoom activity.
   So forcing `MatchingAIBattle` out of its rookie-guide context is **inert**: the launch is NOT just the static
   intent + offlineMode the static trace found — it depends on **runtime state** the rookie flow establishes
   first (the LobbyManager must already be the active Photon callback target / in a connect state for
   `set_offlineMode` to synthesize `OnConnectedToMaster` into the AI-room branch). The static control-flow trace
   missed this because it cannot see runtime callback registration / manager state.
2. **It broke mode selection** — `OnBattleBtnClick`'s normal (non-rookie) job is to open the game-mode menu
   (`ShowModeSelectPanel` on the fall-through at 0x35f7174). Overwriting its entry removed that, so the Battle
   button stopped opening the mode menu. Regression on a working feature.

Lesson: the offline-match launch is a **stateful Photon-callback sequence**, not a single call. The correct
approaches (to investigate before the next attempt): (a) let the player go through the normal mode-select flow and
intercept the point where a mode would do online matchmaking (`reqMatch`) — set `offlineMode=true` + the
`mIsAIBattle` intent there, so the client's own room-create path runs locally; or (b) replicate the FULL runtime
sequence via the il2cpp injector (Option C): set the LobbyManager into the right state + the static intent + call
`set_offlineMode`. Both need the runtime launch sequence mapped first (which manager, which callbacks, in which
order) — do NOT force `MatchingAIBattle` cold again, and do NOT hijack `OnBattleBtnClick` (it owns the mode menu).

**The il2cpp runtime-injection capability is validated and worth keeping in mind here**: embDBG2 proved we can
attach a MonoBehaviour / run managed calls on the Unity main thread via the il2cpp C API (dlopen-handle +
runtime_invoke). That is the tool for approach (b). Its implementation is in git history (commits 115eebc /
6e8b2c6); it was removed from the shipped loader (embDBG4) only because the AIBattleTest menu it drove was a dead
end for launching. embDBG4 reverts both the dbgmenu and the OnBattleBtnClick patch — loader byte-identical to the
known-good embEQ4 (inventory fix + slot fix), mode menu intact.

## P1b implemented: single/story mode via KBE (one server reply, no native patching)

The backend inventory (wf_5417f09e-c58) flagged single mode as a likely MISSING KBE path. The runtime EntityDef
extraction output from 2026-12-05 is in scratchpad (`kbe-extract/cnr-entitydef.json`, the full Avatar table with
`id_the_server_sends`), so the ids are known without a new device run:

| method | direction | id | args |
|---|---|---|---|
| `reqLoadSingleGame` | client→server | base utype **80** | `uint8 useRecord, int32 level` |
| `onLoadSingleGameResult` | server→client | alias **39** (utype 179) | `int32 success, uint8 useRecord, int32 difficulty` |
| `reqMatch` | client→server | utype 91 | `int32 region, uint32 mode, int32, unicode version` |
| `reqCancelMatch` / `notifyLeaveMatchBattle` | client→server | utype 95 / 96 | none (no reply callbacks) |
| `onReqMatchResult` | server→client | alias 64 (utype 188) | `int32 success, uint64 nextMatchTime` |
| `onMatchResult` | server→client | alias 41 (utype 189) | `int32 success, int32 region, uint64 gameId` |
| `onMatchBattleResult` | server→client | alias 40 (utype 190) | 7 args (end-of-match rewards) |

This also explains a line in the embEQ3 device log — `Base::onRemoteMethodCall utype=80 (unhandled) len=11
hex=0100000050000001000000` — that WAS `reqLoadSingleGame(useRecord=1, level=0)`: the player had entered single
mode and we silently dropped it, so the local PvE scene never loaded. `KbeListener` now answers it with
`onLoadSingleGameResult(200, useRecord, level)` (echo); on 200 `SingleplayModeWindow::OnLoadSingleGameResult`
@0x450EED4 sets the jump map and fires `eGameEvent_IntoSingleplay` → `GS_Singleplay`, a fully local scene with
client-side `SingleEnemyLogic` PvE. Byte-exact unit test added. This is the cleanest offline-match win: zero
Photon, zero native change. Expected: picking a difficulty in Single mode loads the match — to be confirmed on a device.

`reqMatch` is deliberately still NOT answered with success: on `onMatchResult(200)` the client runs
`JoinMathBattle → GameMatchMgr::MatchBattle → a LIVE Photon connect`, which hangs offline. The match ids are
recorded so the bot-match (P1a) lever can use them once the runtime connect chokepoint is mapped.

## P1a: the runtime connect chokepoint (trace af8a9081426516c66, all words read from the decrypted dump)

**Why embDBG3 was inert — the real mechanics.** `PhotonNetwork::set_offlineMode(true)` @0x2EEF11C is a **silent no-op
when offlineMode is already true**, and otherwise fires `OnConnectedToMaster` synchronously via `SendMonoMessage`,
which reaches only *active* MonoBehaviours. On the HOME screen no `LobbyManager` is active, so a cold
`MatchingAIBattle` had no listener (plus `LobbyMatchCtrl.mSearchGameModeTag` defaults to 0 and
`HomeWindow::InitWidget` @0x431a7d0 resets `mIsAIBattle` to 0). Separately, `PhotonNetwork::ConnectUsingSettings(String)`
@0x2EF0DEC **undoes a pre-set offline mode** (`if isOfflineMode → set_offlineMode(false)` and goes live) — UNLESS
`PhotonServerSettings.HostType == 3 (OfflineMode)`, in which case it calls `set_offlineMode(true)` itself and returns.
Corrections to earlier notes: `LobbyManager::OnConnectedToMaster`'s `mov w1,#0xc` is maxPlayers=12, not GameMode (mode
comes from `LobbyMatchCtrl.mSearchGameModeTag` @+0x10; map from `LobbyMatchCtrl.AIMapId`={0x21,1}); in offline mode
`JoinRoom`/`JoinOrCreateRoom` both CREATE the local room (`EnterOfflineRoom` @0x2EF2BA4) — no create-vs-join problem.
**The single bot gate** is static `NetworkSceneInfo.mIsAIBattle==1` at battle-scene start (`NetworkLogic::Start`
@0x3309888 and `NewRoundInitPlayer` @0x3314b58 read it → `InitAllAIPlayer`). Writers: `MatchingAIBattle`,
`LobbyMatchCtrl::MatchingJoinRoom`, `FriendRoomJoinMgr`, `AIBattleTest`; resetters: `HomeWindow::InitWidget`,
`LobbyRoomWindow::OnEnable`, `MutationModeRoomListWindow::OnEnable`.

**The shipped bot match's real entry** is `LobbyMatchCtrl::MatchingJoinRoom(GameMode,bool)` @0x3FAB9D8 (classic-lobby
"Match" button via `LobbyMatchWindow::MatchingGame` @0x43FE914, also `RandomMatchRoom`, Chaos/Entertainment match
buttons): for `KillingCompetition(2)` it gates on rookie state/level/record, sets the three AI flags, enters
`LobbyWaitingCtrl`, then tail-calls `LobbyManager::ConnectOfflineAsync` @0x3161188 (b @0x3fabe70). ConnectOfflineAsync
itself is FRAGILE offline (it `Disconnect()`s and awaits `OnDisconnectedFromPhoton`: NRE if already offline, hangs if the
peer is already Disconnected) — but `MatchingAIBattle` @0x35F71E0 reaches the same end state (flags + gameVersion +
`set_offlineMode(true)`) from any peer state, and never dereferences `this`. After that: `LobbyManager::
OnConnectedToMaster` AI branch → `CreateRoom(12,"",name,mSearchGameModeTag,AIMapId[..],…)` → for a system map
`CreateRoomAddShadowFileFinshed` runs synchronously → `PhotonNetwork.CreateRoom` → local room → `OnJoinedRoom`
@0x315CD74 → scene → 11 AILogic bots. No server dependency.

**Lever L2 (first attempt, embMATCH1) — classic lobby, 3 word patches, no server change, no hook:**
| RVA | runtime word | new | effect |
|---|---|---|---|
| 0x3fabe70 | `17c6d4c6` (`b ConnectOfflineAsync`) | `17d92cdc` (`b MatchingAIBattle` 0x35f71e0) | robust offline entry from the real context |
| 0x3fabb60 | `540018a1` (`b.ne` on gamemode==2) | `d503201f` NOP | AI path for every classic-lobby mode, not only KillingCompetition |
| 0x3fabb6c | `360001c0` (`tbz` rookie-finished) | `1400000e` (`b 0x3fabba4`) | always set `mIsAIBattle` (+rookie flags) regardless of level/record |
Required state: offlineMode false beforehand (true in a fresh session), `LobbyManager.mInstance` active (it is, in the
classic lobby), `MapEditModel.isChangingToMultiplayerBuild==false`. Side effects: rookie flags set (rookie tips/report;
clearable via hook later); map is `AIMapId[record<3?0:1]` not the selected map. Covers `LobbyMatchWindow`/
`RandomMatchRoom` callers (the classic lobby), NOT the ranked `BattleWindow`. Preserves the mode-select menu untouched.

**Review A — correctness/encoding/control-flow (wf_6f0e02c9-3ea): ship_with_fixes.** All three words re-verified against the
decrypted dump; the redirected tail-call is sound (frame fully torn down at 0x3FABE70, x0=LobbyManager.mInstance,
MatchingAIBattle uses x0 only as the IFix-wrapper arg, pops its own frame and tail-branches to set_offlineMode(true), so
the return lands in MatchingJoinRoom's caller with the stack balanced); the NOP'd gate falls into a block that never
re-reads w19; the forced `b 0x3fabba4` lands exactly on the all-three-flags block, which recomputes what it needs. Writes
are aligned atomic stores of concurrent-modification-safe instructions. Corrections applied: the three sites are
**cleartext at rest** (applied at tick 0, like the NetSecProtect entries; MatchingAIBattle's own entry IS encrypted at
rest but only executes after decode); the same tail-call also serves the Chaos/Entertainment lobby Match buttons and
`LobbyManager::ReMatch/OnPhoton*Failed`, which therefore become offline bot matches in their own mode tag.
Caveats to confirm on device: (1) **re-entry** — `set_offlineMode(true)` is a no-op while offlineMode is still true from a
previous bot match; it is reset by `MutiplayWindow BackBtnClick` (`set_offlineMode(false)`) and `PhotonNetwork::
Disconnect()`; if a match is left by a route that leaves it true, the next Match is inert (stuck spinner) — fix would be a
call-trampoline doing `Disconnect()` then `MatchingAIBattle` (stock ConnectOfflineAsync disconnected first); (2) a
genuinely connected peer makes `set_offlineMode` refuse ("Can't start OFFLINE mode while connected!") — offline the peer
is normally in initial-connect/hung state, so not expected. Device breadcrumbs — boot: three `gate: LobbyMatchCtrl::
MatchingJoinRoom: …` lines at 0 ms; Match (success): LobbyManager AI-branch CreateRoom (mode = selected tab, map
AIMapId 0x21|1), OnJoinedRoom, battle scene, no CNR server traffic, 11 bots; failure signatures: the LogError above
(peer connected), no Photon/CreateRoom lines after a Match following an earlier bot battle (offlineMode still true),
NRE/IndexOutOfRange in `LobbyManager::OnConnectedToMaster` (AIMapId/map list missing), early return
(isChangingToMultiplayerBuild).

**Review B (behaviour/risk) — verdict: ship_with_fixes.** No crash paths found: every failure mode degrades to the
15 s LobbyWaitingWindow timeout and its popup. One [broken] finding: with the ConnectOfflineAsync tail-call redirected,
nothing calls `PhotonNetwork.Disconnect()` any more, and the result-window exit leaves `offlineMode == true`; a SECOND
Match press in the same session would then hit `set_offlineMode`'s value==isOfflineMode early return and be a silent
no-op (15 s spinner, popup). Fix adopted — two more EARLY_WORD_PATCHES in `PhotonNetwork::set_offlineMode` @0x2EEF11C
(both sites HTProtect-encrypted at rest; the gate thread polls the expect word, decoded by the first tick in practice):

| rva | expect | word | effect |
|---|---|---|---|
| 0x2EEF1A4 | 54000081 (b.ne) | D503201F (nop) | **WRONG, see embMATCH1 device result below**: the b.ne is the branch PAST the early return, so the NOP made set_offlineMode always return |
| 0x2EEF1C8 | 360001C0 (tbz) | 1400000E (b) | skip the "Can't start OFFLINE mode while connected!" refusal → a connected peer is disconnected via the PeerState path instead |

Review B's other notes, accepted as-is: Chaos/Entertainment lobby Match buttons also become offline bot matches; map is
`AIMapId[record<3?0:1]`, not the selected map; non-deathmatch tabs with AILogic bots are unverified gameplay; rookie
flags are forced for everyone (analytics/record-reset only). The ranked BattleWindow path (L1) and the mode-select menu
are untouched. **embMATCH1** (loader-only on the embINF1 server) carries all five patches; status and breadcrumbs in
`docs/STATUS.md`. To be confirmed on a device; test a SECOND match in the same session.

**embMATCH1 device result (2026-12-07): failed — and the cause was our own patch.** The player went Home "Battle
Now" → mode select → Classic card → classic lobby → Match. That is exactly the L2 path: the device log shows a
ThinkingAnalytics `match_process` event (step "匹配", ping 0) 0.7 s after the tap. Only `LobbyMatchWindow::MatchingGame`
emits it, after `MatchingJoinRoom` returns, and only for mode 2. The game then sat on the searching spinner forever,
with zero server traffic. No reqMatch is expected on this path, since classic matching is Photon-only.

Root cause, found by the skeptic stage of diagnosis workflow wf_255b3e17-259 and re-verified: in
`set_offlineMode` the code is `cmp w8,w21 ; b.ne 0x2EEF1B4 ; ldp ; ldp ; ret`. The early return is the fall-through,
so NOPing the b.ne made the return unconditional. Every `set_offlineMode` call in the game became a no-op,
`OnConnectedToMaster` was never sent, and nothing was created. Reviews A and B both read the branch backwards.

Why the spinner never ended: `LobbyWaitingWindow::Update` @0x44080C0 takes its 15 s Disconnect + popup + Exit branch
only when `LobbyMatchCtrl.IsMatch==0`. `LobbyMatchCtrl::Enter` sets it to 1 (@0x3FAB2F4), so in the classic lobby
it only shows a Cancel button after 15 s. Review B's "15 s timeout and popup" was wrong for this lobby. Managed logging
is off after boot in every log, so the absence of LogError lines never proved anything.

**embMATCH2 changes (loader only):**

| rva | expect | word | effect |
|---|---|---|---|
| 0x2EEF1A0 | 6B15011F (cmp w8,w21) | 2B15011F (cmn w8,w21) | operands are 0/1, so the stock b.ne skips the early return unless value=false and offline is already off; value=true is re-entrant |
| 0x34AFF6C | 2A1F03E0 (mov w0,wzr) | 52800020 (mov w0,#1) | `CheckSystemMapMD5` reports success after its own `CopySystemMapDatas` repair; all 29 callers send false into the cheat-protect window we stub to ret, which would be another silent hang |

The 0x2EEF1A4 NOP is removed. The 0x2EEF1C8 refusal skip and the three `MatchingJoinRoom` patches stay; they were
correct and were reached. Leaving a room offline clears `offlineModeRoom` (`LeaveRoom` @0x2EF3D54), so a second match
should not hit the offline `CreateRoom` guard. The fallback, if it does, is 0x2EF2958 `b4000768` → `1400003b`.

A third patch closes a race found in review B: `PhotonCustomExtensions.<ConnectUsingSettings>d__46` (32 callers, all
live-connect attempts) can reach `PhotonNetwork.ConnectUsingSettings(String)`, which calls `set_offlineMode(false)`
@0x2EF119C and would tear down the offline room. 0x3E98F4C `370001E0` (tbnz) → `1400000F` (b 0x3E98F88) makes the
async method always take its own empty-token skip, so no live Photon connect is ever attempted.

**Entry-trace hooks.** Because nothing in this chain logs, the loader now hooks the entry of 24 methods on it: Match
button, `MatchingJoinRoom`, `MatchingAIBattle`, `set_offlineMode`, `Disconnect`, `LeaveRoom`, `LobbyManager`
OnConnectedToMaster / CreateRoom / CreateRoomAddShadowFileFinshed / OnJoinedRoom, both Photon `CreateRoom` overloads,
`EnterOfflineRoom`, `CheckSystemMapMD5`, `LobbyWaitingCtrl` Enter / Exit, `ChangeGameStateTo`, `NetworkLogic::Start`,
both `ConnectUsingSettings` paths, `LobbyManager` OnDisconnectedFromPhoton / ReMatch, and the two stubbed
cheat-protect entries. Each logs `trace: <name> #n x0..x3 lr=rva:… tid=…` for its first 20 hits; `lr` is the caller's
return address as an RVA, so an unexpected caller (for example of `set_offlineMode(false)`) is identifiable. Each site gets
one word, `b stub`; the stub uses only x16/x17 and jumps to a shared routine that saves all argument, temporary and
FP argument registers, logs and resumes. The next device log shows exactly where the chain stops.

**embMATCH2 device result and the battle-scene abort.** The whole chain now runs (device traces, two matches), and
the battle scene loads, but NetworkLogic::Start (0x33096E0) stops with a managed exception. Start runs InitPlayer
(0x3309858: skin, weapons, team via ModeTeamAllocate, PhotonNetwork.Instantiate, AddLocalPlayerComponent →
PlayerLogic.set_team), then OnChangedWeapon, then the mIsAIBattle branch (LoadNavMeshScenes → InitAllAIPlayer, 11
Invoke'd bots; nav map AIMapId[record>2] = 33 or 1, assets in the local guide bundle), then ReqUpdateAvatarRecord
(0x33099E0), AddOrUpdateCustomFlag (0x3309A58, always sends OperateUserFlagsRequest for classic modes), then
StartCoroutine(DelayMutiplayPlayerJoined) → event 937. Neither server marker arrived, so the abort is before
0x33099E0; with no player and no bots, most likely inside InitPlayer or AddLocalPlayerComponent. Story mode runs
GS_Singleplay and never calls InitPlayer, so it proves nothing here. Note also that the 0x3FABB6C patch sets
mIsRookieAIBattle (+0xE) and +0xF, so the match runs as a rookie AI battle; that may bring guide behaviour once Start
completes. embMATCH3 keeps the managed logger on and traces the chain to name the throwing step. Later gates to
check once Start completes: HUD and joystick via event 937, a valid spawn point, bot NavMesh matching the room map,
match end and result submission.

**Lever L1 (ranked Battle flow, later):** the live connect is `GameMatchMgr.<InternalMatchBattle>b__0` @0x314E0C4, which
stores `PhotonServerSettings.HostType=2` (@0x314e1a4 `52800048` `mov w8,#2`) then `ConnectUsingSettings`. Patch to `mov
w8,#3` (`52800068`) → the same flow enters offline mode itself → `GameMatchMgr::OnConnectedToMaster` @0x3144818 (needs
`isMatching==1`, `matchMode==9`, both set by `InternalMatchBattle`) → `JoinOrCreateRoom(gameId)` with proper room props →
`OnJoinedRoom` → scene. Also NOP the 20 s `GameMatchTimeout` `Invoke` @0x314e2dc (`94ee3b08`) — the synchronous chain
can run `OnJoinedRoom`'s `CancelInvoke` BEFORE the Invoke is scheduled, and the timeout would `PhotonDisconnect` the
offline room. Server must answer `reqMatch` with `onReqMatchResult(200,0)` + `onMatchResult(200, region, gameId)` where
`AccountServiceKit.GetPhotonServerAddress(region)` @0x3DA38E8 is non-null (populated from our router's service group —
verify a Photon address is present per region, else the lambda fails fast with callback(0xffff)). Bots need
`mIsAIBattle=1` set by our il2cpp hook after the room exists and before scene start (nothing in the ranked path sets it).
Unverified: whether `MatchBattleMode` (season ranked rules) plays sensibly with only AILogic bots — the shipped bot match
is KillingCompetition via `LobbyManager` (L2's path). Not recommended: pre-setting offlineMode (undone by
ConnectUsingSettings), NOP of `cbz` @0x315e3d4 alone (no bots), relying on ConnectOfflineAsync, or touching
`OnBattleBtnClick`. Tools added by the trace: `dis/dg5.py` (no-stop disasm), `dis/scan_static.py` (static-field
reader/writer scan).

## In-match spawn and the end-of-match screen (embMATCH5)

**Spawn points.** SpawnPositionManager builds per-type lists from the map's birth blocks: cop (0x8001) → list 0,
robber (0x8002) → list 1, solo (0x8003) → list 2 NoTeam_Spawn, and all_Spawn (list 3) = cop + robber + solo +
seeker + hider. OnlinePlayerSpawn(idx) picks a random free point of the list (DetectGround: raycast to the floor,
OverlapSphere 0.45 and a tag check) and, for an empty list, returns its cached default (0,3,0). No-team modes put
everyone on team 1, which asks for list 2; the two maps with bot navigation data (33 and 1) have no solo blocks.
Bots (AILogic::GetSpawnPosition) now take list 3 for any non-cop/robber team; the player's list-2 lookup falls
back to list 3 only when list 2 is null or empty (trampoline on the list-2 case), so other maps are unaffected.
Hide and seek W0 adds the same trampoline to the seeker / hider / wait cases (lists 4/5/6), which
`Player_HideNSeek::GetSpawnPoint` uses ([hide-and-seek.md](hide-and-seek.md)).

**Result screen.** MutiplayResultWindow::Update resends `CompetitionResultRequest` every 5 s (12 tries) until
OnCompetitionResult runs (it sets isShow and ignores later answers). The response handler needs errorCode Success
(1) and dereferences Rewards; rating (GameRatingTag) and doubleRewardCardState are read, extraResult is optional.
After it, ShowRewardResult may ask for battle-pass exp (TryReceiveBattlePassExtraRewardsRequest, modes 9/17/18/20)
behind a modal spinner; the weapon-relation request only logs. The server answers all three. Modes 9 and 19 use a
different result path (GetBattleSoloResultRequest / GetBattleResultRequest), not handled yet.

## Map selection and generated navigation (navmesh loader step)

Until now every offline bot match used map 33: `LobbyMatchCtrl.AIMapId` is `{33, 1}` and slot 0 is always read
offline, once for the room (0x315E45C) and once for the navmesh (0x3309908). Only maps 1 and 33 ship navigation
assets. The patcher now generates them for every system map (design: [navmesh.md](navmesh.md)), and libcnrboot
(`hosts/embedded/native/mapsel.c`) chooses the map:

- **MatchingJoinRoom** 0x3FAB9D8 handler (every hit): for modes 2, 3, 5, 14 and 20 writes the mode to
  `mSearchGameModeTag` (+0x10), so a create-room "Match" with mode 3 (5, 14, 20) now makes a room of that mode instead
  of mode 2; Stronghold (1) and the modes without a pool (4, 10, ...) keep the mode-2 room, since map 33 lacks their
  features. Picks a map from the mode's pool and writes it to **both** AIMapId slots, so room and navmesh always
  agree. Modes without a pool get the session map (or 33), never an older pick of another mode.
- **PressMathingButton** 0x43F8504: the create-room map selection is used by the next Match if it is in the pool.
- **LoadNavMeshScenes** 0x330A77C / **InitAllAIPlayer** 0x330B204 guard: a system map without nav assets is played
  without bots instead of throwing in `NetworkLogic::Start`.
- **Which maps are nav-ready** comes from `assets/cnr/nav_ready.txt`, written by cnr-patch with the nav bundle and
  checked against the installed `base.apk` (bundle size, catalog CRC). A player without the generated bundle keeps
  today's behaviour (map 33 for every mode).
- **Random pools are on by default** (recorded in the marker as `pools 1`, as delivered since embNAV1);
  `cnr-patch --no-nav-pools` keeps map 33 for every mode; the generated maps can be forced for tests (`cnr_mapsel_force`).
- One AI map per app session (the game never removes a navmesh), chosen from maps where every spawn list lies on one
  navmesh island, so bots reach each other in every later mode; FFA/ArmRace stay on 33 (every map offering them has
  split spawns). Breadcrumb `mapsel: mode=%d pool=%s pick=%d src=...`. Switches: `files/cnr_no_mapsel` (full effect
  after an app restart: AIMapId keeps the last pick), `cnr_mapsel_multi`, `cnr_mapsel_force`.

All of it is expected; to be confirmed on a device (test order in [navmesh.md](navmesh.md)). Not yet covered:
bot-less Peace/Parkour on their own maps, and mode-specific objectives (Stronghold falls back to map 33 with a
warning).

**Room list (embROOM1).** The classic lobby's room list (`LobbyRoomWindow`) is filled with local bot rooms, one per
(mode, map) the picker above would really play (`ms_browser_rows` in mapsel_pure.h, recent rooms first); Join sets the
row's map as the pending selection and runs `MatchingJoinRoom` (the Match button's chain), Create opens the create-room
window, whose Create now equals Match and whose hide-and-seek Match goes through `MatchingJoinRoom` (the A4b
redirects). Details, words and the device checklist: [server-browser.md](server-browser.md). Expected; to be confirmed
on a device.
