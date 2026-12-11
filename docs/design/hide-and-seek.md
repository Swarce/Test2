# Hide and seek (GameMode 7) offline

Status: **W0, W1, W2 (basic), W3 and N2 (fair seekers against a disguised player, embNAV2) in the loader** (embROOM1 work in progress, 2026-12-11). Not in a delivered build
yet; everything below about device behaviour is expected; to be confirmed on a device. The research design is
`DESIGN_browser_hns_polish.md` Part C with the checker's K3/K4 and the user decisions of 2026-12-10 (outside the repo).
RVAs are libil2cpp.so 18.6.0 arm64; no game code is copied here.

## How the mode runs offline

The local game is the Photon master client offline, so the client itself runs the whole round
(`HideNSeekMode::Init` / `Check` / `Update`): the timers (WAITSTARTTIME 30, WAITSELECTTIME 45 hide phase,
ROUNDLEFTTIME 300 seek phase), the role draw at WAITSTARTTIME 0 (N = `NetworkCharacter.GetAllCharactersNum()`:
N <= 5 aborts, 6..11 gives 2 seekers, exactly 12 gives 3, more gives none), the left counts, the win check and the
result (`CompetitionResultRequest`, already answered by the server). **No server change.** Bots (AILogic) are counted
in N, so 11 bots + the player give the 3-seeker branch.

Phases (`HideNSeekGamePhase`): 0 waiting, 1 countdown, 2 hiding (after the draw), 3 seeking, 4 finished.

What breaks with bots: their role RPCs reach no PhotonPlayer, so bots keep team 1 (W1 hooks the RPC); the map-33 test
bed has no seeker, hider or wait birth blocks; the HUD's first label counts Photon players (1 offline).

Since W1 the W0 log row on `SendHideNSeekModeAllocRoleRPC` is gone: W1's H_ROLE owns that first word (below); its
`hns: role rpc` lines are now written by H_ROLE (`hns_note_role`).

## W0 (loader only; `hns_pure.h`, `hns.c`, `boot.c`)

| piece | site | expect -> new | effect |
|---|---|---|---|
| wait label | `MutiplayHideNSeekWindow::RefreshWaitStartLabel` 0x44C7D34 (clear) | `5400030D` (b.le 0x44C7D94) -> `14000018` (b 0x44C7D94) | the countdown label shows from 30 instead of "waiting for players 1/10" (user decision, checker K3.3) |
| spawn list 4 | `SpawnPositionManager::OnlinePlayerSpawn` case 0x32FCCE0 (enc) | `F9403E61` (ldr x1,[x19,#0x78] seeker_Spawn) -> b slot | null or empty -> all_Spawn |
| spawn list 5 | case 0x32FCCEC (enc) | `F9404261` (+0x80 hider_Spawn) -> b slot | same |
| spawn list 6 | case 0x32FCCF8 (enc) | `F9404661` (+0x88 wait_Spawn) -> b slot | same |
| phase log | `HideNSeekMode::set_CurPhase` 0x33528CC (enc), entry trace | first word `A9BE57FE` | `hns: phase ...` lines, log only |
| role log | `NetworkLogic::SendHideNSeekModeAllocRoleRPC` 0x331FB3C (enc), entry trace | first word `D10103FF` | `hns: role rpc ...` lines, log only |

All words were read with dg6 from the decrypted memory dump (and from the disk image for the clear site) before use;
the encrypted sites' expect words are the decoded words, and the gate thread waits until they read back decoded.

**Spawn fallbacks.** `Player_HideNSeek::GetSpawnPoint` maps team 0/1 to list 6 (wait), team 4 to list 4 (seeker) and
team 5 to list 5 (hider). On map 33 all three are empty, so the player started at the cached (0,3,0) corner and a
human seeker was moved back there by `RandomPosition` about 1-2 s into the hide phase. Each case gets the trampoline
list 2 already uses (embMATCH5; `stub.h` `cnr_encode_spawn_fallback`, now shared): a null or empty list falls back to
all_Spawn (list 3 = cop + robber + solo + seeker + hider births, never wait), a filled list keeps the stock path, so
real HnS maps with their own births are unchanged. Bots do not use these lists (AILogic::GetSpawnPosition, patched in
embMATCH5, sends every non-cop/robber team to all_Spawn).

**Log lines** (functional: not behind `cnr_diag`, a few per match; `TF_FUNC | TF_HNS` rows of `trace_targets.h`).
Both handlers return 0, so the hooked methods run unchanged.
- `set_CurPhase` is static (w0 = new phase) and `Update` calls it every frame with the current phase; the handler's
  no-change path is one atomic exchange. On a real change (the static `_curPhase`, klass via .got 0x73057B8, statics
  +0xB8, +0x0, differs) it reads the character list with three managed calls on the main thread, each only after its
  first word reads the decoded value: `NetworkCharacter::GetAllCharacters` 0x32B4664, `NetworkCharacter::GetTeam`
  0x32A8024 per character, `PhotonNetwork::get_player` 0x2EEEAEC (ID at +0x10). It logs:
  - `hns: phase A->B (name) after T ms: chars=N bots=.. humans=.. seek=S hide=H noteam=.. local=ID human=in-list|MISSING team=..`;
  - at the edges into 2 and 4: `hns: chars pid:team<a|H> ...` (every bot's playerId +0xCC next to the local actor id;
    `!` marks a bot with the local id);
  - at the edge into 2: `hns: draw: N=.. -> the stock draw picks k seeker(s); role rpcs=.. (seeker .., hider ..; to
    nobody .., to the local player ..); human ... team ..`;
  - at the edge into 4: `hns: round end: <our reading of the counts>; seek phase lasted T ms`.
- `SendHideNSeekModeAllocRoleRPC(PhotonPlayer target, bool roleIsHider)` is static: `hns: role rpc #k -> none|player
  id=.. as seeker|hider` (at most 16 per match). This row was added to the design's single `set_CurPhase` hook. The
  seeker count itself follows from N (the `hns: draw:` line prints it); the RPC lines confirm that the draw actually ran
  and which roles reached a PhotonPlayer. W1 replaces it with the H_ROLE stub at the same first word (which needs the
  caller's lr and sp; checker K3.1) and must delete this `TRACE_TARGETS` row in the same change: the row turns `D10103FF`
  into `b stub`, so H_ROLE's expect word would never match, and diag_selftest's duplicate-RVA check covers only the
  trace table.
- The battle start (`NetworkLogic::Start`) resets the phase and RPC bookkeeping.
- With `files/cnr_diag` the `set_CurPhase` row logs no per-hit `trace:` lines (`TF_NOHITLOG`): Update hits it every
  frame, so the 40-line budget would be gone within a second of the countdown; the handler's `hns:` lines stand in.
- The draw table and the round-end reading assume `HideNSeekMode.isTest` (+0x11) is false, as in normal play (with it
  the stock code aborts only at N <= 1 and leaves phase 0 at N >= 2 instead of 10: Check 0x3353484, Update 0x33544A4).
  The static hook has no `this`; only the log wording would differ.
- **Managed exceptions.** These are the first trace handlers that call managed code. `GetAllCharacters` is called only
  once `NetworkCharacter.networkCharacters` (klass via .got 0x72F9A58, statics +0xB8, +0x8) reads non-null, which is its
  only throw path (0x32B4704 `cbz x0` -> NRE); `get_player` has none; `GetTeam` on a bot is the byte read at +0xC8
  (`NetworkCharacter::get_team` 0x32A1E5C) and can throw only on the human's path (PhotonNetwork.player or its
  PlayerLogic null; `Check` reads the same list in the same frame). As a backstop the loader's `cnr_trace_common`
  trampoline carries CFI (FDE checked with `llvm-dwarfdump --eh-frame`), so a C++ (il2cpp) exception thrown in a handler
  unwinds through it into the hooked method's caller, as if the hooked method had thrown at its entry: Unity logs it
  from `Update` as it would a stock one, that frame's phase store is skipped and the next frame retries. Without the CFI
  the unwinder would stop at the trampoline and call std::terminate (abort). Expected; to be confirmed on a device.

**Switch.** `files/cnr_no_hns` (read once at the loader's start) turns all of W0 off: the label word, the three spawn
fallbacks and the two log hooks. Dev switch only; W0 changes nothing outside mode 7.

**Tests.** `hns_selftest.c` (the label word against the branch encoder, the three trampolines and their list fields,
the summary with the human present or missing, the draw table, the round-end reading, the RPC counters, the
character line), `hns_hosttest.c` (hns.c's handlers on fake il2cpp objects: one edge per real change, no managed call
on the no-change path, the battle-start reset, the id collision, an undecoded method, a null character dictionary),
`diag_selftest.c` (the two rows, `TF_HNS` never behind `cnr_diag`, `TF_NOHITLOG`, the counts with and without
`cnr_no_hns`, and `hns_w0_wanted` (the gate thread's switch for the label word and the spawn fallbacks) agreeing with
the hooks' switch), `boot_selftest.c` (the shared
encoder reproduces the list-2 trampoline; the new slots fit the slab window). All run by `build-boot.sh`.

### What the next device log should show (W0; expected, to be confirmed on a device)

1. At start: `switches: ... hide-and-seek W0 on`, `hns: W0 on: ...`, `gate: MutiplayHideNSeekWindow::RefreshWaitStartLabel
   ...`, `spawnfb: OnlinePlayerSpawn(4|5|6) empty seeker_Spawn|hider_Spawn|wait_Spawn -> all_Spawn`, and
   `trace: hooked HideNSeekMode::set_CurPhase` / `NetworkLogic::SendHideNSeekModeAllocRoleRPC`.
2. Hide and Seek tab -> mode 7 on map 33: the HUD counts down from 30 (no "1/10"); the player starts at a birth point,
   not the corner; `hns: phase 0->1 (countdown) ... chars=12`.
3. Waiting past 30 s: 12 `hns: role rpc` lines (expected 3 seekers, 9 hiders; 11 to nobody, 1 to the player),
   `hns: phase 1->2 ... human=in-list team=4|5`, the `hns: chars` line and `hns: draw: N=12 -> ... 3 seeker(s)`.
   A human seeker is moved to a birth point, not the corner.
4. About 45 s later `hns: phase 2->3` and at once `hns: phase 3->4` with `hns: round end: no hider left: seekers win`
   (player seeker) or `no seeker left: hiders win` (player hider); then the result screen and rewards.

These answer the W1 questions: is the human in the character list (`human=in-list` vs `MISSING` with a `!` bot, which
would need W1's human fallback), whether the draw ran and which roles reached a player (`role rpc` lines), and whether the round ends at the
seek phase (`phase 3->4` right after `2->3`).

## Corrections to the design found against the binary

- The design's C.2 W_LABEL option (a) (`bl GetAllCharactersNum` at 0x44C7D74) would read "12/10"; W0 uses the
  checker's option (b) at 0x44C7D34, per the user decision. Verified: 0x44C7D30 `cmp w20,#0x13`, 0x44C7D34 `b.le
  0x44C7D94`, and 0x44C7D94 starts the `InGame_WaittingStart` countdown block.
- `set_CurPhase` is called every frame by `Update` (four call sites: one in `Check`, three in `Update`, xref), not only
  on changes; the handler filters on its own last value and the static.
- `SendHideNSeekModeAllocRoleRPC` is static `(PhotonPlayer, bool)`: x0 is the target (not `this`), so a log-only entry
  trace can read target and role; the W1 role hook still needs lr and sp (K3.1).

## W1: bot roles, disguise, death rule, cleanup (loader: `hns_pure.h`, `hns_bots.c`, `ai_hooks.c` group `hns`)

Design Part C W1 with the checker's K3.1/K3.2/K3.5 and the user decision of 2026-12-10 (the stock random draw stays: the
player is a seeker about one time in four). No server change. Every RVA and expect word was read with dg6 from the
decrypted dump (and from the disk image for the clear helpers); the encrypted sites carry their decoded words.

### Hooks (Tier 3 group `hns`, installed after core, b2 and b3; off with `files/cnr_no_hns`)

| id | site | expect | job |
|---|---|---|---|
| H_ROLE | `NetworkLogic::SendHideNSeekModeAllocRoleRPC` 0x331FB3C (enc) | `D10103FF` | slot shape 1: `mov x4, sp` then the usual no-link `ldr x16 ; br x16` (K3.1). C gets (target, hider, mi, x3, entry sp) and lr = the draw's return address. lr must be one of the four draw calls (0x335366C / 0x3353C40 hider, 0x3353CC4 / 0x3353DDC seeker, and agree with w1); the NetworkCharacter is `*(sp+0x30)` (the caller's foreach slot, `str x8,[sp,#0x30]` before each call). A bot gets `NetworkCharacter::set_team(4/5)` 0x32A1E6C, a table entry and (hider) a disguise block id; the stock RPC is skipped (it reached nobody). The human runs stock. A bot whose id equals the local actor id (K3.6: the human then is not in the list and Find() returned the local player) gets the role and the stock RPC runs too, which gives the human the same role. |
| H_GST / H_GPOS / H_GID / H_GHT | `NetworkCharacter::GetHideNSeek{State,BlockPosition,BlockID,HideTime}` 0x32AABEC / 0x32AACC0 / 0x32AADAC / 0x32AAE80 (enc) | `F81E0FFE` x4 | the bots' disguise interface: NetPlayerController::UpdateNetPlayerModeInfo (mode-7 branch 0x32BEB2C) reads state then block id every frame; `set__hiderItemId` creates the HiderItem only with team 5; `SwitchToHideState(1)` reads the position byte[3]. Characters without an entry (the human, every non-HnS match) answer stock. |
| H_HBX | `HitBox_Player::TakeDamage` 0x320D840 (enc) | `D106C3FF` | the T4a safety net: runs stock, then, for a tracked bot, the missing `AILogic::OnDamaged` (see T4 below). |

Inside the existing Tier 3 hooks: H_EXEC (`AttackState::Execute`) is skipped for a hider (hiders never shoot; a hider that
the stock OnDamaged retargeted just stands) and for a seeker frozen in the hide phase; H_CHK (`CheckEnemy`) answers for
tracked mode-7 bots (`hns_chk`); H_DMG calls `hns_pre_dmg` first. Group sentinels pin every called method and field:
set_team and its `ldrb [x20,#0xc8]`, HiderBecomeBlock/Player, CanHide, get_NewMapEngineOffsetX0Z, GetHideNSeekBlockId,
the SpawnPositionManager .got load in GetSpawnPosition (0x322DFC0 `F9455D08`), the hitbox's NetworkCharacter field
(0x320D910 `F9402295`), AILogic.mNavMeshAgent (0x3230DD8 `F9401E60`), GetTeam, PhotonNetwork.get_player, and the clear
Behaviour.set_enabled 0x6CD758C, Transform.set_position 0x6CE6AE0, il2cpp_array_new / gchandle_new / get_corlib /
class_from_name (0x2BF4474 / 0x2BF4C2C / 0x2BF4454 / 0x2BF44C4).

### The controller (`hns_ctl_tick`, from hns.c's `set_CurPhase` handler)

`HideNSeekMode::Update` calls `set_CurPhase` every frame on the master client (offline: the local game), so the W0
handler drives W1 once per frame. It idles (one table-count test) in every match without a draw. Managed calls happen
only on transitions (a hide, an unhide, a death, a seeker placed), at most one hide or seeker placement per frame.

- **Staged transitions** (`hns_pure.h`, design C.2): the team is set at the role; the block id is visible one frame
  later; a hide places the voxel (`HiderBecomeBlock(id, cell)`, x1 = x | y<<32, x2 = z) after writing the cell into the
  bot's byte[3] (allocated at the role with `il2cpp_array_new(System.Byte, 3)` and a strong GC handle), and the state
  turns 1 the next frame. An unhide or a death sets the state 0 at once and removes the voxel (`HiderBecomePlayer`,
  which removes only cells registered by a hider); a death stages team 4 for the next frame.
- **Hiding (W1 rule):** hiders hide where they stand 10 s into the hide phase (35 s left), retrying every second until
  the seek phase. The cell is the human's rule from `HideNSeekModeHidingCtrl::HideNSeekCheckCanHide` (0x355A6F0..0x355A980,
  read with dg6): each axis `Math.Round(pos - NewMapEngineOffsetX0Z)`, the subtraction in single precision and then
  widened (0x355A720 `fsub s13,s12,s13`, 0x355A730 `fcvt d12,s13`), ties to even, then `CanHide(ref cell)`;
  if that refuses, the four neighbours and the cell above are tried; cells outside 0..255 are skipped (the byte[3]).
  A hidden bot's NavMeshAgent is disabled (K3.5): `AILogic::SetDestination` tests `agent.enabled` first (0x32302B8), so
  the stock state machine's moves become no-ops.
- **Seekers at the draw (K3.2):** in the hide phase each bot seeker is placed once and frozen: agent off, transform moved
  (as `AILogic::Respawn` does: transform, then agent on). Where: a seeker birth (`SpawnPositionManager.mInstance` via
  .got 0x7304AB8, `seeker_Spawn` +0x78) when the map has them (map 32), else the nav point farthest from the hiders
  (map 33). At the seek phase the agents go back on.
- **Hiders at the draw (S4 review R2):** the bots spawn on all_Spawn, which on 32 holds the 12 seeker births next to the
  14 hider births, so about half of the bot hiders would start, and hide, right by the bot seekers placed there. In the
  hide phase each bot hider standing within 6 m (x/z) of a seeker birth is moved once (agent off, transform, agent on)
  to a hider birth (`hider_Spawn` +0x80) that is itself 6 m clear of every seeker birth, taken in turn
  (`hns_pick_hider_birth`); `hns: hider bot=.. stood by seeker birth .. -> moved to hider birth ..`. Maps without
  hider births (33) move nothing. Births are read once per match (`hns: births on this map: N seeker, M hider`).
- **Targeting (H_CHK):** hiders never acquire. Seekers, in the seek phase only, acquire the nearest hider that is not
  hidden (bot hiders by our state; the human hider by the N2 rule since embNAV2, see
  [N2](#n2-fair-bot-seekers-against-a-disguised-player-embnav2)) within 25 m, inside the view cone
  (CheckEnemy's angle, full cone) and with a clear eye line (`Physics.Linecast`, ~enemyLayer as the stock code), then
  `SetTarget` and true, so the stock state machine enters AttackState. The stock enemy list stays empty in mode 7
  (`AILogic::RandomPlayer` uses the cop list for teams 4/5).
- **Detection (minimal, ahead of W2):** every 0.5 s per seeker, a hidden bot hider within 5 m with a clear line to a
  point 0.6 m in front of its cell is found with chance 0.15 + 0.35 (1 - d/5); at most 4 Linecasts per frame (targeting
  and detection together). A found hider is flushed out (unhidden, agent back on) and becomes a normal target; it may
  re-hide 8 s later when no seeker is within 6 m. The budget is `hns_lc_take` in `hns_pure.h` (host-tested).
- **Death rule** (mirrors `ProcessRespawnModeEvent` 0x327EC40): a hider whose status is dead (+0x98 == 3) or whose HP is
  0 is unhidden at once, its hide time frozen, and the next frame it gets team 4; the stock respawn brings it back as a
  seeker (`AILogic::GetSpawnPosition` sends teams other than 2/3 to all_Spawn). HIDERLEFTNUM drops, so seekers can win.
  `hns_pre_dmg` turns a hidden hider's agent back on before a lethal hit, so the stock death path's
  `NavMeshAgent.ResetPath` (0x3230DE4) runs on an active agent.
- **Hide time** (prop "u", the score's hide bonus and the result panel): seconds as a hider in the seek phase, frozen at
  the death.
- **Cleanup:** at the edge into phase 4 every voxel of ours is removed (each exactly once, `hns_cleanup_list`), hide
  times stop and frozen agents go back on; teams stay as they are for the result screen. With the kill switch or
  `cnr_no_hns` appearing at run time, the next tick runs one restore pass (`hns_off_restore_due`): every voxel out and
  every agent we disabled back on, also when no hider has hidden yet (S4 review BIN-1/R3: before, seekers frozen at the
  draw stayed frozen for the round); `hns: W1 off at run time: N cell(s) removed, M frozen agent(s) given back`. Without
  the group the edge into phase 2 says `hns: W1 group hns not installed or switched off: no bot roles and no role
  lines ...` (the role lines come from H_ROLE; S4 review R8). A character that disappears takes its voxel
  with it. At the next battle start the table is reset (the old scene's voxels went with the scene) and the GC handles
  are freed.

### Risk T4 (does a shot at a bot's disguise damage it?), made safe either way

Read with dg6: `NetPlayerController::CreateHiderBlock` adds a hitbox component to the HiderItem (non-trigger collider);
`HitBox_Player::TakeDamage` calls only `NetworkCharacter::OnDamaged` (hit effects and a damage RPC to the owner, which a
bot does not have), while a bot's own `HitBox_AIPlayer::TakeDamage` (0x320D508) calls `NetworkCharacter::OnDamaged` and
then `AILogic::OnDamaged`. So without help a shot at a bot's disguise would most likely not damage it (T4a). H_HBX runs
the stock method and then the missing `AILogic::OnDamaged` (through its hooked entry, so H_DMG and the death rule see
it) on a copy of the 0x60-byte DamageEventArgs. `HitBox_AIPlayer` overrides TakeDamage, so if the disguise already
carries the AI hitbox this hook never sees the hit and nothing is doubled. Log lines that answer T4 on the device:
- `hns: T4a disguise hit: bot pid=.. hidden|disguised, moving dmg=.. hp a->b (HitBox_Player -> forwarded ...)` (first 8
  per match): the disguise carries the remote-player hitbox and the forward made the damage count;
- `hns: T4 hidden bot pid=.. hit through its own hitbox (the body is still exposed)` (first 4): the bot's body hitbox
  is still hit while hidden;
- the round-end summary `hns: W1 round end: ... T4a forwarded=N T4 body hits while hidden=M ...`.
T4b (does a bot seeker's shot damage the hidden human?) does not arise in W1: bots never target a hidden human (they
only acquire hiders that are not hidden); it comes with W2's detection of the human.

### Corrections to the design found against the binary

- `HitBox_AIPlayer::TakeDamage` calls `NetworkCharacter::OnDamaged` and `AILogic::OnDamaged` (the design's H_HBX
  "forward to AILogic.OnDamaged" is right, but the stock HitBox_Player path should still run first for the hit effects);
  H_HBX is installed in W1 already, not only after a failed device test, because the safe version is cheap.
- A bot's NavMeshAgent can be frozen without `Warp`: the stock code itself disables it on death (0x3230DF8) and moves the
  transform with the agent off on respawn (0x322CAC4 .. 0x322CB34); W1 does the same.
- `set_CurPhase(2)` and the draw can come in either order; the controller starts the hide clock at the first tick that
  sees phase 2 with roles handed out.
- `NetworkCharacter.isLocked` (+0xE8) is set by the bot view while a bot is hidden (SwitchToHideState); W1 does not use it.

### Open points for the device (W1)

- A bot hider that died and respawned as a seeker may still carry its HiderItem block: `set__hiderItemId` never
  destroys it and nothing on the bot view's team change was found that does. Cosmetic; look for it on the device.
- `HiderBecomeBlock` goes through `GameRPCManager::NetworkAddBlock` (RPC "MsgAddBlock", target All): offline it is
  expected to run locally, as for the human.

### What the next device log should show (W1; expected, to be confirmed on a device)

1. At start: `t3: group hns installed (6 hooks, 18 sentinels)` and six `t3: hooked ...` lines for the hns sites (7 hooks
   since W2, below).
2. Hide and Seek: at the draw 12 `hns: role rpc` lines and 11 `hns: role nc=.. pid=.. ai=1 seeker|hider block=..`
   lines (expected 3 seekers in all, the human included), the HUD head icons show 3 seekers / 9 hiders;
   `hns: N disguise block id(s) on this map`.
3. Hide phase: bot hiders look like blocks; `hns: seeker bot=.. placed at .. (seeker birth | nav point far from the
   hiders) and frozen for the hide phase` for each bot seeker, which then stand still; about 10 s in, `hns: hide bot=..
   id=.. cell=x,y,z ok=1` for each bot hider and a block appears where it stood.
4. Seek phase: bot seekers move and shoot visible hiders; `hns: detect seeker=.. hider=.. d=..` and `hns: unhide bot=..
   why=found`; as a seeker, shooting a hidden or moving bot block damages it (`hns: T4a ...`) and kills it; `hns: unhide
   bot=.. why=death`, `hns: bot=.. is a seeker now`; HIDERLEFTNUM drops; seekers win when every hider is out, hiders on
   time.
5. Round end: `hns: unhide cell=.. why=cleanup (round end)` for each remaining block, `hns: W1 round end: ...`, no block
   left in the map; after quitting mid-round, `hns: W1 table reset at the battle start ...` at the next match.

## W2: hider and seeker behaviour, basic (loader: `hns_pure.h` "W2", `hns_bots.c`, `ai_hooks.c`)

Design Part C W2 (C.2 "Behaviour", C.3 step 9; research hide_and_seek.md 6.2 / 6.3), a basic but complete version on
top of W1. No server change. The decision rules are platform-free in `hns_pure.h` and host-tested by `hns_selftest.c`;
`hns_bots.c` is the device glue, driven by the same per-frame controller tick as W1.

### How a bot is steered (checked with dg6)

The stock state machine already walks a bot to a point it asks for: `SearchState::Execute` calls
`AILogic::FindClosetTarget(addtive)` (0x4140C9C) and `PatrolState::Execute` calls `AILogic::FindFarTarget(addtive)`
(0x4141418), each then `SetDestination` (0x4140D3C / 0x41414B4) and `SetSpeed`, every 1-3 s / 3-5 s, and with chance
2/10 per tick they hand over to another state (`Random(0,10) > 7` -> ChangeState). Only SearchState (0x4140E4C) and
WarnningState (0x4141224) call `CheckEnemy` (xref); SearchState then enters `AttackState` (new object, delay 0.2,
`ChangeState`, 0x4140E54..0x4140E9C). **PatrolState never looks** (its Execute ends after SetAngleSpeed, 0x4141584), so a
bot in PatrolState is blind for its whole stay (the research note's "detection every 0.5 s" assumed every state looks).
W2 therefore needs one new hook, one look for patrolling seekers, and no new state:
- **H_FAR** `AILogic::FindFarTarget` 0x322EA68 (encrypted; decoded first word `D102C3FF` `sub sp,sp,#0xb0`, the same
  shape as FindClosetTarget, PC-independent), group `hns`: a tracked mode-7 bot with a goal answers its goal, anything
  else runs stock.
- **H_CLOSE** (core, FindClosetTarget 0x322E5A8) asks `hns_goal_of` first, with the same answer.
- The controller also calls `SetDestination` + `SetSpeed` itself when a goal changes and every 2 s while the bot walks
  (at most 3 per frame), followed by `SetAngleSpeed(200)`, the turning speed stock PatrolState and SearchState set
  (0x4141570 / 0x4140DEC; not Tier 3's `pk_go`, whose 0 relies on RotateToTarget, which only IdleState and AttackState
  call: with 0 a walking bot would keep its old facing and a seeker's look cone would point the wrong way; review S5-1), because a hider that the stock OnDamaged switched to AttackState never runs SearchState again
  (H_EXEC skips AttackState for hiders), and `AILogic::SetDestination` is a no-op while the agent is off (0x32302B8), so
  hidden and frozen bots stay put.
- **PatrolState look:** every 0.25 s a seeker in PatrolState runs the mode-7 acquisition (`hns_chk` with SearchState's
  cone angle) and, on a hit, enters AttackState exactly as SearchState does: the AttackState klass from the slot
  SearchState loads (0x7304AE0 via 0x4140E58, name checked), the codegen object_new thunk 0x2BC1CDC, SearchState's delay
  at +0x18,
  `AILogic::ChangeState` 0x322CB68 (encrypted, decoded `F81E0FFE`). Four new group sentinels pin these (22 in all).
  The angle and the delay are decoded from SearchState's live words (`hns_movw8_f32`: 0x4140E3C, and 0x4140E64/68), so
  they follow the loader's Tier 1/2 rows when applied (70 degrees, delay 0.6125) and are the stock 50 / 0.2 otherwise
  (review S5-2).
- A seeker in AttackState is left to the stock AttackState (and Tier 3's peek machine); its goal is not answered while
  it fights and for 8 s after (`HNS_CHASE_S`), so Tier 3's last-seen search runs then.
- `trace_targets.h` lists 0x322EA68 as a first word no trace row may take (diag_selftest).

### Hiders

- **Spot** (hide phase, 1 s in, after W1 placed the seekers and moved hiders off seeker births): candidates are the nav
  points (`NetworkLogic.navPoints`, generated on the nav mesh, so reachable on the walkable part) plus, on real maps, the
  hider births (list 5), read once per match (`hns: W2 points on this map: N nav point(s) + M hider birth(s)`).
  `hns_spot_score`: rejected within 8 m of any seeker (bots and the human seeker), within 6 m of another hider's spot or
  farther than 45 m (these two are relaxed when nothing else is left); score = distance to the nearest seeker (capped at
  30 m) + 10 if covered + 4 for a hider birth - 0.15 per metre of walk. The best four are tested for cover with one
  Linecast each (eye line from the spot to the nearest seeker, `~enemyLayer` as the stock code), out of the shared 4 per
  frame budget, and the best score with cover wins (`hns: spot bot=.. -> x,y,z (nav point|hider birth, d m away, nearest
  seeker s m, cover yes|no|not tested; k of n candidates)`).
- **Walk and hide:** the bot walks there (speed 5); arrival is 1.5 m in x/z on the same floor. On arrival it hides with
  W1's cell rule (ties-to-even cell, CanHide, the four neighbours and the cell above). A walk that gains less than 1 m in
  4 s is stuck: the spot is remembered as bad and the bot picks again (at most 3 spots, at any time before the 30 s
  deadline: `hns_hider_hide_due` counts a pick still due as a pending goal, review S5-R1), else it hides where it stands; a
  spot whose hide is refused three times is dropped the same way. At the latest 30 s into the 45 s hide phase it hides
  where it stands; with no spot at all W1's rule applies (10 s in, where it stands). `hns: hide bot=.. ... ok=1 at=spot|
  where it stands|flee point`.
- **Seek phase:** a hidden hider stays still (agent off). It **flees** (`hns: flee bot=.. why=damaged|found|nervous`) when
  it is damaged and survives (`hns_pre_dmg`), when a seeker finds it (W1 detection; it used to stand still after the
  flush-out), or, once per episode with chance 0.4, when a seeker stays within 3 m for 1.5 s (checked every 0.25 s):
  unhide, agent on, a flee point >= 5 m away from it and >= 8 m from every seeker (same scoring, no cover test), speed
  6.5, then W1's re-hide rule (8 s after the unhide, no seeker within 6 m) once it arrived. A hider that never hid (all
  refused) keeps trying on arrival or where it stands.

### Seekers

- **Sweep** (seek phase): at the edge into phase 3 the points (nav points + hider births) are split into one balanced
  angular sector per bot seeker alive then (`hns_sectors`: sorted by angle around the centroid, cut into runs that
  differ by at most one point; `hns: sweep: k bot seeker(s), n point(s), k sector(s) of a/b/c...`). Each seeker walks
  (speed 4.5) to the nearest unvisited point of its sector, looks around 1.5 s there, and starts the sector over when it
  is done; a stuck walk marks the point visited (the stuck window starts afresh when the seeker comes back from a
  fight, review S5-3). Hiders that die and come back as seekers take the sectors in turn.
- **Engage:** acquisition stays W1's H_CHK (a visible hider in the view cone with a clear line, 25 m) and the stock
  AttackState shoots. A hider found by detection now runs (above) and the seeker walks to where it was, so H_CHK picks it
  up as soon as it is in view.
- **The hidden human (risk T4b):** (superseded by [N2](#n2-fair-bot-seekers-against-a-disguised-player-embnav2): the
  device showed the human acquired outside this rule while disguised; the text below is the W2 version) detection now also covers the human while a hider and hidden (`GetHideNSeekState`
  = 1 through the stock getter), with the same chance and line rule. The finding seeker then targets the human (H_CHK
  answers true for that seeker while the episode runs, so SearchState switches to AttackState), and the controller reads
  the human's HP (`NetworkCharacter::GetHP` 0x32A735C) for 6 s: `hns: T4b: the hidden human took damage ...` or `hns:
  T4b: no damage to the hidden human in 6 s ...; left alone for 15 s`. The stock AttackState leaves a target behind an
  obstacle to SearchState with some chance (CheckObstacleWithTarget at 0x4141038), so after a "no damage" verdict the
  seeker drops back to the sweep by itself. What the shots do is a device answer (expected: the human's own voxel blocks
  the eye line, so probably "no damage"); the flush-out fallback for the human (`set_hideNSeekState(0)` 0x327ED40 +
  `HiderBecomePlayer`) is not built until a log shows which verdict it is.
- **Round end summary:** `hns: W2 round end: spots=.. arrived=.. stuck=.. hid at spot=.. where it stood=.. flights
  damaged=.. found=.. nervous=.. sweep points=.. goal answers=.. SetDestination=.. patrol acquisitions=.. human
  detections=.. T4b hit=.. no-damage=..` next to W1's line.

Not in W2 (basic): the pet-weapon hint (512) for seekers, hider wandering in phases 0/1 (the stock state machine
wanders anyway), facing a wall during the frozen hide phase, the disguise picked from the neighbouring blocks, bot
profiles scaling the detection chance, the human flush-out fallback for T4b, and the design's C.3 step 10 (on map 33,
which has no cage, warp a human seeker away from the hiders' goals and freeze it in the hide phase). Step 10 is left out
because map 32 (with its seeker cage) is now the default HnS map, and moving the human player needs a teleport path
(its CharacterController and the Photon position sync) that nothing in the loader has tried yet. HnS still plays on 33
after a team-session start, with `cnr_no_hns`, or when 32 is not nav-ready; there a human seeker can watch the bot
hiders walk to their spots (review S5-R2).

### No-team passivity (polish item A12), looked at with W2 (design section 0, shared piece 4)

- What W2 confirms: `AILogic::RandomPlayer` 0x322EF24 fills the enemy list (+0x30) with
  `GetCurrentTurnTeamPlayers(myTeam == cop ? robber : cop)`, so in every no-team mode (3 FFA, 14 ArmRace, 4/10, 7 HnS,
  8, 13) that list is empty and the stock `CheckEnemy` never acquires; SearchState's `CheckEnemy(50)` is the only way into
  AttackState. Mode 7 no longer depends on it: H_CHK answers every tracked mode-7 bot itself (W1 targeting, W2's T4b
  case), and the W2 goals replace the stock wandering.
- What an FFA fix would take (not built here; it changes modes that are passive today and wants its own device test):
  H_CHK for a bot whose enemy list is empty, in modes 3 and 14 only (where `NetworkLogic::CheckIfInOneTeam` 0x330E0C0
  says "never the same team", so damage counts; modes 4 and 10 are "always the same team" and must stay passive), runs
  the same nearest-in-cone-with-line-of-sight loop as `hns_chk` over a character list cached once a second
  (`NetworkCharacter::GetAllCharacters`, as hns.c reads it), and the battle's mode, which the loader would have to keep
  from `LobbyManager::CreateRoom` (mapsel's `ms_h_createroom` sees it, but its value is consumed by the recent rooms).
  Team modes stay untouched because their enemy list is never empty.
- Found on the way, for every mode: stock PatrolState never calls CheckEnemy, so team-mode bots are blind while
  patrolling too (stock behaviour since the start; Tier 3 did not change it). W2's look is limited to tracked mode-7
  seekers; extending it to team modes would change their difficulty and is left for a bot-tuning pass.

### Tests (W2)

`hns_selftest.c`: spot scoring and ranking (seeker distance, spread and reach strict then relaxed, cover, births, flee
minimum, top-4 order), walking (arrival on the same floor, stuck rule, hide on arrival / W1 rule / 30 s deadline, spot
due window and the 3-spot cap), the nervous roll (once per episode, reset), sectors (every point once, balanced,
contiguous in angle, 1..8, clamps), the sweep order (nearest unvisited, start over, lone-sector fallback), the T4b
verdicts, the H_FAR site and the PatrolState look's constants (stock 50 degrees / delay 0.2f at +0x18, the live-word
decoder on the stock and retuned words, the 200 turning speed), and the controller's hide test (`hns_hider_hide_due`:
a walk stuck after the 10 s mark re-picks while a pick is left). `diag_selftest.c`: 0x322EA68 is forbidden to trace rows. `boot_selftest.c`: the H_FAR slot
in the slab window (73 hooks in 2 pages). `HideAndSeekLoaderTests` (C#): the hook row, the H_CLOSE / H_FAR and
PatrolState wiring, and (real game) that 0x322EA68 is encrypted on disk and the clear words of the PatrolState look
(0x4140E58, 0x4140E74, 0x2BC1CDC) match.

### What the next device log should show (W2; expected, to be confirmed on a device)

1. At start: `t3: group hns installed (7 hooks, 22 sentinels)` and `t3: hooked AILogic::FindFarTarget`.
2. Hide phase: `hns: W2 points on this map: ..`, then for each bot hider `hns: spot bot=.. -> ..` (spread out, away from
   the seekers; `cover yes` for some), the bots walk there (not to random points) and `hns: hide bot=.. ok=1 at=spot` for
   most; a few `stuck walking` / `at=where it stands` lines are acceptable. Bot seekers stay frozen as in W1.
3. Seek phase: `hns: sweep: 2|3 bot seeker(s), ..`; bot seekers walk through different parts of the map (not all to the
   same place) and pause at points; `hns: detect seeker=.. hider=..` is followed by `hns: flee bot=.. why=found` and a
   chase; shooting a bot block that survives gives `why=damaged`; standing next to a hidden bot for a while sometimes
   gives `why=nervous`; fled bots re-hide (`at=flee point`); `patrol acquisitions=` in the round-end line counts seekers
   that saw a hider while the stock machine had them patrolling (`t3: learned klass PatrolState` once).
4. As a hider, hidden near a bot seeker: possibly `hns: detect seeker=.. human ..` and one T4b verdict line (the answer
   decides the human flush-out fallback).
5. Round end: `hns: W2 round end: ...` with spots and arrivals close to the number of bot hiders, frame time unchanged
   (at most 4 Linecasts and 3 SetDestination calls per frame from W2).

## N2: fair bot seekers against a disguised player (embNAV2)

Loader only (`hns_pure.h` "N2", `hns_bots.c`, two calls in `ai_hooks.c`); functional, outside the cnr_diag gate; team
modes are untouched (everything runs for tracked mode-7 bots only). Expected; to be confirmed on a device.

### What the device showed and which path it was

embROOM1 (log 11_12-00-59, STATUS #embroom1-device): the player hid as a block and a bot seeker shot them after every
bot hider was dead, while the round end said `human detections=0 T4b hit=0 no-damage=0`. Reading the code with the
counters of that window (seek phase, about 1598..1701 s of wall clock):
- `patrol acquisitions=0` (the W2 PatrolState look never fired), the Tier 3 `dmg=0/43` OnDamaged calls did not move
  between 1531 and 1701 s (the human never hit a bot, so no stock OnDamaged retarget), `heard=0/0` (no hearing reaction;
  the enemy list Tier 3's hearing uses is empty in mode 7), and H_FAR / H_CLOSE only answer walk goals, never a target;
- `exec` (AttackState::Execute) stood at 5256 from 1531 to 1668 s and rose to 6617 by 1701 s, `shot` 100 -> 141, and
  `t3: learned klass Game.PL.PlayerStateManager` at 1670.9 s, which Tier 3 learns only when a bot's AttackState target is
  the human (B5 reload check);
- so a seeker entered AttackState through SearchState / WarnningState -> `CheckEnemy` -> H_CHK -> `hns_chk`, whose human
  branch took the human hider as a normal target whenever the stock `GetHideNSeekState` read 0. That branch counted only
  into W1's `acquired` (514 in that round, bots included). The only path that counted the human (detection, `human
  detections` and the T4b verdict) required state 1, so both counters stayed 0.
- Why the getter read 0 is not settled; two candidates fit the counters equally well (review N2-R1):
  (a) the player was disguised as a block (block id set, the HiderItem shape) but not snapped into the grid, so state 0;
  (b) the stock getters read 0 for the local human: `GetHideNSeekState` 0x32AABEC loads `photonPlayer`
  (`ldr x19,[x19,#0xf0]` at 0x32AAC64), returns 0 when it is null (`cbz x19` at 0x32AAC68) and otherwise reads the
  player's custom property `s`; no device log has ever printed the human's state or block id, and the W2 state-1 path
  that used the same getter never fired on a device. Standing still and grounded fills the stock hide bar and snaps
  the player to state 1 (research §1.4), and a snapped player whose getter worked would have been skipped and never
  acquired, so (a) needs the player to have kept moving or stayed ungrounded. Under (b) N2 classifies the human as
  undisguised and bots target them normally: N2 would change nothing. The next log decides (the raw-value line below;
  expected; to be confirmed on a device).

### The rule now

A human hider's disguise comes from the stock getters (`hns_disguise_level`): state 1 = hidden in the grid, a block id
= disguised, neither = no disguise (then a normal target, as before). A disguised or hidden human is acquired by a bot
seeker only
- **close:** by the same detection bot hiders get (`hns_detect`: within `HNS_DETECT_M` = 5 m, a clear eye line to a
  point 0.6 m in front of it, chance 0.15 + 0.35 (1 - d/5) per 0.5 s check; the device's bot detections were at
  d = 0.7..4.0 m). Before N2 this ran for state 1 only; it now runs for any disguise;
- **moved / shot:** in view (25 m, the cone, a clear line: the normal acquisition) when it moved more than
  `HNS_HMOVE_M` = 1 m (3D, from where it last stood; a grid snap moves it at most 0.87 m; a jump of 15 m or more between
  two 0.1 s samples is a teleport and re-anchors without a tell) or fired a gun (the H_SHOT hooks: the local player's
  WeaponShoot, `isAIPlayer` 0, knife swings and grenade throws excluded as in Tier 3's hearing) within `HNS_HTELL_S` = 3 s.
  Samples start at the edge into the seek phase (moves of the hide phase are no tell). The shot tell only matters if a
  hider can fire, which is not expected with the stock hider weapons (`SwitchHider` turns weapons off, research §1.4;
  embROOM1's hider never fired): it is kept for completeness, the moved tell is the live one;
- **found:** for `HNS_HFOUND_S` = 10 s after a detection, refreshed by every in-view acquisition while found and every
  seeker hit on the disguised human (*superseded by N3: an in-view pick on sight alone no longer refreshes it, see
  below*): then any seeker that sees it may acquire it (the in-view rule: 25 m, cone, clear
  line). The finding seeker also engages at once (the old T4b episode branch: it targets the human while the 6 s episode
  runs). For a hidden (state 1) human the other seekers' in-view line ends 0.6 m in front of its cell, as detection's
  does, because a line to the human's own position would end inside its block (review N2-R3); whether the stock
  AttackState's own obstacle checks then keep a hidden human targeted is expected; to be confirmed on a device.
- **Tier 3's own switches:** the B5 re-pick (in ENGAGE) and the B3 hearing / damage reaction (in Search) can also call
  `SetTarget`. Both read the stock enemy list, which `AILogic::RandomPlayer` fills with team 2 or 3 players
  (0x322EFD4 `cmp w8,#2` / `cinc`), so it stays empty in mode 7 and neither path is expected to see the human; as a guard
  (reviews N2-R1 / N2-R2) both ask `hns_t3_gate`: a disguised, unfound human without a tell is skipped; a re-pick needs
  a tell within 25 m (it has its own clear line, no cone), hearing acts on the tell alone; a switch that takes is counted
  like `hns_chk`'s (`hns_t3_took`: a tell is a human detection with its reason, a found one stays found) and shows in
  the N2 line as `by Tier 3 re-pick N, hearing M`.

A seeker already in AttackState keeps its target (the stock AttackState drops it only when it loses it); that is normal
combat after a fair acquisition (*superseded by N3 for a disguised human whose found window lapsed without a tell: its
seekers let go*). The bots' own disguise (moving bot hiders are still normal targets) is unchanged.

### Counting and logging

- Every human detection (`g_hns_st_hdet`, the round-end `human detections=`, now split `(close a moved b shot c)`) logs
  one line: `hns: human detection seeker=N reason=close|moved|shot d=X.X (disguised|hidden, hp=H): a normal target for 10 s`
  (first 40 per match). A detection while found cannot happen (found ones are acquired as `found`), so the line count stays small.
- T4b: the controller samples the human's HP every 0.1 s in the seek phase; a drop while it was a hider is one damage
  event (`hns_hit_class`). A disguised or hidden human's drop with a bot seeker targeting it (`AILogic.mTarget`, the
  nearest if several), or else with a T4b episode running (its seeker may drop the target in the frame of its last
  bullet; review N2-R2), counts as `T4b hit` and logs `hns: T4b: bot seeker N damaged the human hider: hp a->b,
  disguised|hidden, d=X.X m, found (close|moved|shot) | NOT found (stock target kept)[ (episode seeker, no longer
  targeting it)]` (first 24 per match). A seeker hit on an undisguised human hider is a normal target's hit, counted apart
  (`undisguised hits=`, line `hns: bot seeker N hit the human hider without a disguise (a normal target, not T4b)`), so
  `T4b hit` means a disguised player only (review N2-R3). Without a seeker, `hns: human hider lost hp a->b (...) with no
  bot seeker targeting it (not counted as T4b)`. The episode's verdict reads the same 0.1 s samples (its start HP too),
  so a `HIT` verdict always comes with a counted hit; the 6 s episode still counts `no-damage` when nothing hit (then no
  close-range detection for 15 s; moves and shots still count).
- The human hider's raw disguise values, one line on each change in the seek phase (and once at its start; first 16 per
  match): `hns: human hider state=S block=B (undisguised|disguised|hidden)` (functional, outside the cnr_diag gate;
  review N2-R1).
- New round-end line: `hns: N2 round end: human acquisitions undisguised=.. found=.. moved=.. shot=.. (by Tier 3 re-pick
  .., hearing ..); undisguised hits=..; other damage to the human hider=..`.

### Tests (N2)

`hns_selftest.c` `n2_fair_human`: disguise levels and names, the constants (5 m close range = the bots' detection range,
1 m, 3 s, 10 s, 0.1 s; a grid snap is not a move), motion samples (anchor, drift below 1 m, a move, a teleport, a
non-finite sample, a vertical move), the tells (3 s, shot preferred, clock going back), the acquisition table (not a
hider, undisguised, disguised / hidden and still = never: the embROOM1 case, moved, shot, found, window end), the
close-detection gate (any disguise, not undisguised, episode, cooldown, already found), the detection chance at 0.7 / 4 /
5 m, the T4b damage events, and (review fixes) `hns_hit_class` (disguised / hidden hits with a targeter or the running
episode's seeker are T4b, undisguised ones apart, the rest other damage) and the verdict reading the watcher's sample.
`HideAndSeekLoaderTests.N2_bot_seekers_acquire_...`: the constants, `hns_chk`'s human
branch through `hns_human_acq`, the detection calls and log text, the T4b hit line and counter, the seek-phase HP
watcher, both shot hooks calling `hns_note_shot`, the hit classes and their counters, the sampled verdict, the raw-value
line, the front-point line for a hidden human, `hns_t3_gate` / `hns_t3_took` in the B5 re-pick and the hearing reaction,
and no `g_diag` in hns_bots.c. No new hook or patched word.

### What the next device log should show (N2; expected, to be confirmed on a device)

1. As a hider disguised as a block and standing still, bot seekers walk past beyond 5 m without shooting; within 5 m:
   `hns: human detection seeker=.. reason=close d=<5.0 (disguised|hidden, ...)` before any shot.
2. Walking (or shooting) while disguised in a seeker's view: `reason=moved` (or `shot`) with d up to 25 m.
3. Each hit from a bot seeker: `hns: T4b: bot seeker N damaged the human hider: hp a->b, ..., found (...)`. A line
   saying `NOT found (stock target kept)` while disguised would mean another acquisition path still exists (a result to
   analyse).
4. Round end: `human detections=N (close a moved b shot c) T4b hit=M` with M > 0 if a bot shot the disguised player, and
   the `hns: N2 round end: ...` line; `acquired=` of W1 still counts bot and human acquisitions together.
5. Which embROOM1 explanation holds: while disguised, `hns: human hider state=S block=B` should show a block id (and
   state 1 once snapped). If it shows `state=0 block=0 (undisguised)` while the player is visibly a block, the getters
   read 0 for the local human (candidate b): then bot hits log `without a disguise` and count in `undisguised hits=`,
   and N2 needs another source for the human's disguise.

## N3: a found disguised player is lost again without a new tell or hit (embNAV3)

Loader only (`hns_pure.h` "N3", `hns_bots.c`). Supersedes two N2 statements: "found is refreshed by every in-view
acquisition while found" and "a seeker already in AttackState keeps its target".

### What the device showed (embNAV2, log 11_12-03-50)

The human hider was first picked fairly: two human detection lines, `seeker=11 reason=moved d=24.2` and `seeker=9 reason=moved d=22.8`, T4b hits
after them. But the 10 s found window never lapsed: `hns_chk` (the `else if (hacq == HNS_HACQ_FOUND) hns_human_found(...)`
branch) and `hns_t3_took` refreshed it on every in-view pick while found, and a seeker that keeps the still block in its
cone picks it about every frame (AttackState -> `CheckObstacleWithTarget` -> WarnningState -> CheckEnemy -> `hns_chk` ->
AttackState again), so the round end read `N2 round end: ... found=5200`. The player then sat hidden (`state=1`) for
about 100 s after the detection, and the last hits still read `found (moved)` with no new detection line.

### The rule now

- **What starts or extends found:** a close-range detection, an in-view pick on a tell (moved / shot: a human
  detection), a FOUND pick while a tell is current (`hns_pick_extends_found`: the player moved or fired within 3 s; this
  extends the window without a detection line, counted as `extended on a tell`), and a T4b hit (`hns_hit_extends_found`:
  a seeker hitting the disguised / hidden human keeps it found). A FOUND pick on sight alone still acquires while the
  window runs, but no longer extends it. `hns_human_t` keeps `found_t0` (when the current window started) and `lost`.
- **The lapse:** `hns_human_lapse` (every seek-phase controller tick, disguise level from the 0.1 s watcher sample). When
  the window has run out and the human is disguised or hidden with no current tell it is lost again (`LOST`, once per
  window, one log line). With a current tell, undisguised, or not a hider it waits (`WAIT`): a seeker in view picks the
  tell again, an undisguised human is a normal target. Found again (a detection, a tell pick, a hit) clears `lost`.
- **Undisguised closes a run-out window (review N3-R1 / N3-R3):** `hns_human_unfind`, before the lapse in the same tick.
  When the window has run out, or the player is lost, while the player is sampled undisguised (a hider without a
  disguise), the window and `lost` are cleared: a later disguise then starts like a never-found player (N2's rule: out
  of reach on sight, an attacker keeps its target until a tell or a T4b hit starts a new window), never as an instant
  lapse with a let-go and a misleading duration. A window still running is kept, so a quick re-disguise stays found and
  lapses at its end. "Not a hider" (level -1) leaves it alone. Counted `windows closed undisguised`.
- **The let-go:** `hns_human_letgo` (lost, disguised or hidden, not found, no tell) and per bot `hns_seeker_letgo` (a
  seeker, never a hider, whose `AILogic.mTarget` is the human). While it holds, every such seeker lets go
  (`hns_let_go`), at the lapse tick and later (a target set by any path outside the N2 gates); a seeker whose let-go was
  refused tries again 1 s later. Undisguised human, bot hiders and team modes: unchanged.
- **A seeker the player hurt keeps its retaliation (review N3-R2):** stock `AILogic::OnDamaged` makes the attacker the
  target of a hurt bot whose `mTarget` is null (0x3230D24 `Random.Range(0,10)`, `<= 7`, 0x3230D50 `op_Equality(mTarget
  [+0x48], null)`, 0x3230D60 `SetTarget(attacker)`; no state change), and a knife swing or grenade of the player is no
  tell (`hns_note_shot`). Without an exception the let-go would clear that retaliation on the next tick. `hns_pre_dmg`
  (H_DMG, before stock) records the time when the attacker is the player (`DamageEventArgs.Id` +0x04, the playerId key of
  `NetworkCharacter.Get` 0x32B22FC / the static `networkCharacters` dictionary; the human's `playerId` +0xCC) and the hurt
  bot is a seeker in the seek phase; `hns_seeker_letgo` then skips that seeker for `HNS_HURT_KEEP_S` (10 s). If its attack
  lands, the T4b hit finds the player again (normal combat); otherwise it lets go after the 10 s. Counted `held by a
  seeker it hurt` (once per seeker per lapse). Whether hiders can knife or throw grenades in mode 7 is not known.

### How a seeker lets go (checked with dg6)

- `AILogic::SetTarget` (0x322F480) without an IFix patch is `str x1,[x0,#0x48]` and the write barrier (0x322F4C8 ->
  0x2BC19F4): a null target is stored like any other.
- `AttackState::Execute` (0x4140ECC) leaves only when `GetTargetState() == 3` (0x4140F20). `GetTargetState` (0x322F4E4)
  returns 1 when `op_Inequality(mTarget, null)` is false (0x322F56C -> 0x322F590), so an AttackState with a null target
  would go on to `RotateToTarget` / `PickAndRoll` / `CheckObstacleWithTarget` with it. Hence AttackState is left first,
  the way its own dead-target branch does it (0x4140F28..0x4140F74): `SetAttackState(false)` (0x4140F34 bl 0x322F784;
  it skips itself while reloading), a fresh SearchState from the klass slot 0x7304A68 (0x4140F3C `ldr x8,[x8,#0xa68]`;
  the slot is SearchState, typedef 384, verified through the metadata type table; the loader also checks the klass name
  at run time) with delay 2.0 at +0x18 (0x4140F48 `mov w8,#0x40000000`, 0x4140F54 `str w8,[x0,#0x18]`), then
  `AILogic::ChangeState` (0x4140F74 -> 0x322CB68: stores +0x40 and clears the new state's +0x10; no enter / exit calls).
  The loader reads back `mAIState` and never nulls the target if ChangeState did not take.
- Then `SetTarget(null)`, read back. SearchState and WarnningState read the target only behind
  `op_Inequality(mTarget, null)` (`FindClosetTarget` 0x322E9D8 falls back to the bot's own transform; `AILogic::Warnning`
  0x323063C skips), which is the state every bot is in at match start before its first acquisition. The Tier 3 hooks
  check the target with `t3_is` / `t3_alive` (`pk_pre`: "stock handles dead/null target"; `h_closest` falls through to
  stock). Every path back into AttackState sets a non-null target first (`hns_chk` / the PatrolState look / stock
  OnDamaged).
- The seeker's `chase_until` is cleared, so the W2 sweep answers `FindClosetTarget` again at once (no last-seen chase to
  the hidden player).
- If the SearchState slot does not resolve, or an IFix patch refuses ChangeState / SetTarget, the seeker keeps the
  target (counted `kept`, one warning line for the slot); then N3 is step 1 only for it.

### Counting and logging (functional, outside cnr_diag)

- One line per lapse (first 16 per match): `hns: human hider lost: found lapsed Y.Y s after the last detection, tell or
  hit (found for X.X s; seekers that let go: N)`, with `; kept it, no safe switch: K)` appended when some seeker could
  not let go. Y is the time since the window's last extension (10.0 s, more when a current tell made the lapse wait); X is
  the window's whole length, from its start (the first detection / tell / hit after the last lapse) to its end (review
  N3-R2 nit: the old text gave only X and read as the time without a tell).
- The N2 round-end line now reads `hns: N2 round end: human acquisitions undisguised=.. found picks=.. (extended on a
  tell ..) moved=.. shot=.. (by Tier 3 re-pick .., hearing ..); undisguised hits=..; other damage to the human hider=..;
  N3 found lapses=.. let-gos=.. (kept K, held by a seeker it hurt H; windows closed undisguised U)`. `found picks`
  counts FOUND acquisitions (not refreshes). `kept` and `held` count seekers once per lapse, not retries (review N3-R3
  nit).

### Tests (N3)

`hns_selftest.c` `n3_found_lapse`: what extends the window (tell picks, a FOUND pick with a current tell, T4b hits; not a
FOUND pick on sight alone, NORMAL, other damage); a close detection followed by a FOUND pick every frame for 15 s lapses
10 s after the detection (about 600 picks, the device's case); lost: no in-view acquisition, the let-go for disguised /
hidden, reported once; never for an undisguised human or a hider, only for a seeker targeting the human; a tell while
lost blocks the let-go and its pick finds the human again; hits extend the window; a lapse with a current tell or while
undisguised waits; a never-found human never lapses; the lost line's two times (10 s after the last hit, found for 26 s);
review fixes: found, undisguised past the window, re-disguised later = no lapse, no let-go, out of reach on sight (as a
never-found player); a quick re-disguise inside the window lapses at its end; lost then undisguised clears `lost`; a
seeker hurt by the player within 10 s does not let go, after 10 s it does. `HideAndSeekLoaderTests.N3_...`: the old refresh branches are gone,
the helpers, the controller call, the let-go order (state read back before `SetTarget(null)`), the slot / delay
constants, the log texts and counters, the review fixes (`hns_human_unfind` call, the attacker id check, the hurt
exception, kept counted per seeker), no `g_diag`; the CNR_XAPK words test checks the five dead-target-branch words
(0x4140F34, 0x4140F3C, 0x4140F48, 0x4140F54, 0x4140F74) on the player's copy. No new hook or patched word.

### What the next device log should show (N3; expected, to be confirmed on a device)

1. A hidden / still disguised player that was found (`human detection ... reason=..`): about 10 s after the last
   detection, tell or T4b hit, `hns: human hider lost: found lapsed 10.0 s after the last detection, tell or hit (found
   for X.X s; seekers that let go: N)` with N >= 1 when a seeker was on them, and no further `T4b: ... found (...)` hit lines until a new
   `human detection` line (or a new move / shot) appears.
2. Hits that keep coming while a seeker shoots the block still read `found (...)`; once they stop for 10 s the lost line
   follows.
3. Round end: `found picks=` far below N2's 5200 for a comparable round, `N3 found lapses=L let-gos=G (kept 0, held by
   a seeker it hurt H; windows closed undisguised U)` with
   L >= 1 in a round where the player was found and then sat still; `kept` > 0 or the `SearchState klass slot did not
   resolve` warning would mean the let-go was refused (a result to analyse).
4. No crash or stuck seeker after a let-go: the seeker resumes its sweep (`sweep points=` keeps growing).

## W3: the real hide-and-seek map 32 (loader: `mapsel_pure.h`)

User decision of 2026-12-10: real HnS maps now (overriding the checker's "dev only until the nav mesh of 32 is better",
K6/K7.8), map 32 first, with the accepted caveat that a team match later in the same run needs an app restart.

- **Pool:** `{ 7, MS_POOL, MS_POOL_HNS = {32}, "hns", 0 }`. Of the maps whose description offers mode 7 (17, 32, 35, 60)
  only 32 meets the HnS pool rule: every hider and seeker birth on the mesh and on one island (the wait room excluded,
  since all_Spawn never uses it), kept area >= 350 m2. `NavGenRealGameTests.Loader_pools_match_the_game` checks it on the
  player's copy and that exactly the pool passes the rule (17 splits its hiders over 2 islands, 35 over 3, 60 over 10).
  The mode tag (+0x10) is now written for mode 7 too (it already is 7).
- **Session rule (only while the session lock is on: since embNAV2 the lock is off while the loader's
  [nav-mesh swap](navmesh.md#nav-mesh-swap-embnav2) is ready, and every mode should keep its bots after an HnS match
  (expected; to be confirmed on a device); the rule
  below applies with the swap off (`cnr_nav_lock`, another libunity) or after a failed removal):** mode 7 may start a
  session on an HnS map although it is not session-safe (`ms_session_own`: its own session class). Once the session map is 32, HnS keeps it and every other mode is bot-less (`botless=hns-session ...
  restart the game for a match with bots` in the mapsel line), because the old nav mesh is never removed. That
  bot-less match plays on the stock map 33 (S4 review R1; KEEP modes too): 32 has no cop / robber / solo births, so a
  team or FFA human would have no spawn point on it, and a bot-less pick loads no nav mesh, so 33 costs nothing. The
  room list then shows only the HnS row. A session that started on a team map plays HnS
  on that map (with the W0 spawn fallbacks). One more bot-less case since embNAV2: when the swap's removal does not
  verify right before an HnS battle (e.g. Team on 3, then HnS on 32), that HnS battle adds no nav and has no bots (only
  the human; the stock draw hands out no roles with 5 or fewer characters, so the round may end at the draw; W1's
  controller idles with an empty table), and the session stays on 3 (host-tested in mapsel_hosttest and hns_hosttest;
  expected; to be confirmed on a device). Without the nav bundle (32 not nav-ready) HnS keeps map 33, as before.
  `files/cnr_no_hns` (hide and seek off) turns the pool and the session class off as well (S4 review R4; `ms_in_t.no_hns`,
  checked at every Match): HnS then plays the stock map 33 (`hns=off` in the mapsel line).
- **Room list:** the HnS row is on 32 before the first match; after a session that started on 33 it stays listed on 33
  (`ms_stock_row`); after an HnS session it is the only row.
- **Status page:** the caveat is on `/cnr/status` ("Hide and Seek ... Restart the game before a team match") unless the
  loader reports the nav swap as active in this run (`files/cnr_nav_state`, embNAV2): then the page says "Bot map swap:
  active" instead; otherwise it shows the swap state (off / failed / not reported) under the caveat. Below it the "Bot
  map swap switch" turns the swap off or back on from the next start (`cnr_nav_lock`); the loader switches it off
  itself after a run that stopped inside a swap ([navmesh.md](navmesh.md#nav-mesh-swap-embnav2), crash breadcrumb).
- **Nav coverage of 32 (checker K4):** the mesh keeps 644 of 4108 m2 (16 %), 17 nav points, 3 with cover. Every hider
  and seeker birth is on the kept island, so bot hiders and seekers start and stay there; a human who hides on the
  other 84 % can only be found from line-of-sight positions on the mesh. Cheap mitigations in W1: bot targeting and
  detection need only a line of sight, not a path; a bot seeker whose agent is back on but not on the mesh (a seeker
  birth or respawn point off the kept part) is moved to the nearest nav point (`hns: seeker bot=.. off the nav mesh ->
  moved .. m to the nearest nav point (K4, move k of at most 3)`, checked every 2 s per seeker; at most 3 moves per
  seeker and 8 such lines per match, S4 review R5). Not done (research): regenerating 32 with
  the dropped components explained (step, slope, radius, jump gaps) and off-mesh links; adding 0x800A (wait) to the
  generator's anchors.
- **Research: unloading the old nav mesh** (would remove the one-map-per-session rule for every mode, the room list
  included). In this build's managed API `NavMesh::AddNavMeshData` 0x6C68CEC (and `AddNavMeshDataInternal` 0x6C68DC4,
  `NavMeshDataInstance::set_id` 0x6C68C80) are present but `RemoveNavMeshData` is stripped. The checker's candidate was
  to resolve the engine icall `UnityEngine.AI.NavMesh::RemoveNavMeshDataInternal(System.Int32)` with
  `il2cpp_resolve_icall`. **Checked against the player's libunity.so (embROOM1, through CNR_XAPK, config split
  `lib/arm64-v8a/libunity.so`): that icall is not registered in this build.** Its name string is absent; the only
  `UnityEngine.AI.NavMesh::` icall string is `AddNavMeshDataInternal`, next to the eight `UnityEngine.AI.NavMeshData::`
  ones (`Internal_Create`, the position / rotation / bounds / build-settings accessors, `get_hasHeightMeshData`), so
  engine-code stripping removed the remove path together with its managed caller, and `il2cpp_resolve_icall` would
  return null. The candidate is refuted. Remaining ideas, none checked yet: call the engine's native remove function
  directly (it has no symbol; it would have to be found by code shape in libunity, as fragile as it is for any engine
  internal), or `Object.Destroy` on the old `NavMeshData` (expected to drop its instances in the engine; to be checked
  first in libunity, then on a device). Until one of them is shown to work the one-map-per-session rule stays.
  **Update (embNAV2, 2026-12-11):** the engine's own native removal was found by code shape and pinned by the build-id
  and words: `NavMeshManager::UnloadData` (libunity 0x80504C) on the surface id we record at add time, with the
  NavMeshData slot-2 cleanup (PurgeData by data pointer) as fallback, verified on the engine's surface table before the
  next add. `Object.Destroy` on the cached Addressables asset was refuted (it leaves a dead cached wrapper that the next
  load of the same map gets back). Built as the [nav-mesh swap](navmesh.md#nav-mesh-swap-embnav2): the one-map-per-
  session rule now applies only when the swap is off or a removal fails. Expected; to be confirmed on a device.
- **Respawns:** bots that die as hiders respawn at all_Spawn (the embMATCH5 GetSpawnPosition words send teams other than
  2/3 there), which on 32 is the seeker and hider births on the one island; the design's "team 4 -> list 4" respawn
  trampoline is not built (not needed for 32).

### What the next device log should show (W3; expected, to be confirmed on a device)

Fresh run, Hide and Seek tab (or the HnS room-list row on 32): `mapsel: mode=7 pool=hns{32} pick=32 src=pool|pending
... session=0`, `LoadNavMeshScenes map=32`, no NavMesh errors, bot seekers placed at seeker births (`(seeker birth)`),
the round as in W1, with `hns: hider bot=.. stood by seeker birth .. -> moved to hider birth ..` for the bot hiders that
spawned by a seeker birth (no bot hider should hide within 6 m of a seeker at the start of the seek phase). Then a Team
match in the same run: since embNAV2 (swap ready) `mapsel: mode=2 ... lock=off (nav swap)`, the Team map's surface
replacing 32's (`nav: unload ... id1(map 32)=gone`, `nav: added map=..`) and bots. With `cnr_nav_lock` (or the swap off
or failed): `mapsel: mode=2 ... pick=33 src=session ... botless=hns-session ...`, the Team match on map 33 with the human
at a team spawn and no bots, as the status page says; after a restart Team plays with bots again.

## Entry points from the room list (embROOM1)

The room list lists a Hide and Seek row (user decision: rows also for modes whose bots do not play yet) on map 33 (or
the session map rules of [server-browser.md](server-browser.md)); Join writes mode 7 to `mSearchGameModeTag` and runs
`MatchingJoinRoom(7)`, so the round is the W0 round above. The create-room window's hide-and-seek Match now goes
through `MatchingJoinRoom` as well (0x3FAB58C `b.ne` -> `b`, the bot path), instead of the online-only
`MatchingRandomRoom`. Neither that path nor `MatchingJoinRoom` writes the room mode (`mSearchGameModeTag`, 2 while the
room list is open), so with the room list on mapsel's `PressMathingButton` hook writes the create-room mode (7) there,
with `IsMatch` = `IsClickQuickStart` = 1 (review fix S3-R1; before it the create-room HnS Match built a Team room).
Since W3 the row is on map 32 (the mode-7 pool) and follows the picker's session rule (see W3 above).
Expected; to be confirmed on a device.
