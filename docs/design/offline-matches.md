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
stub), force-call from a hook, or attach one of the dev `OnGUI` harnesses. To be chosen at P0 build time.
