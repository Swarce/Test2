# Hide and seek (GameMode 7) offline

Status: **W0 in the loader** (embROOM1 work in progress, 2026-12-11). Not in a delivered build yet; everything below
about device behaviour is expected; to be confirmed on a device. Later waves (W1 bot roles, W2 behaviour, W3 real HnS
maps) are planned in the research design (`DESIGN_browser_hns_polish.md` Part C with the checker's K3/K4 and the user
decisions of 2026-12-10, outside the repo). RVAs are libil2cpp.so 18.6.0 arm64; no game code is copied here.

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

## Entry points from the room list (embROOM1)

The room list lists a Hide and Seek row (user decision: rows also for modes whose bots do not play yet) on map 33 (or
the session map rules of [server-browser.md](server-browser.md)); Join writes mode 7 to `mSearchGameModeTag` and runs
`MatchingJoinRoom(7)`, so the round is the W0 round above. The create-room window's hide-and-seek Match now goes
through `MatchingJoinRoom` as well (0x3FAB58C `b.ne` -> `b`, the bot path), instead of the online-only
`MatchingRandomRoom`. Neither that path nor `MatchingJoinRoom` writes the room mode (`mSearchGameModeTag`, 2 while the
room list is open), so with the room list on mapsel's `PressMathingButton` hook writes the create-room mode (7) there,
with `IsMatch` = `IsClickQuickStart` = 1 (review fix S3-R1; before it the create-room HnS Match built a Team room).
When W3 adds the mode-7 pool (map 32), the row follows the pool and the picker's session rule
without a room-list change. Expected; to be confirmed on a device.
