# Server browser (classic lobby room list) offline

Status: **in the loader** (embROOM1 work in progress, 2026-12-11). Not in a delivered build yet; everything below about
device behaviour is expected; to be confirmed on a device. Planned in the research design
(`DESIGN_browser_hns_polish.md` Part B with the checker's K2 corrections and the user decisions of 2026-12-10, outside
the repo). RVAs are libil2cpp.so 18.6.0 arm64; no game code is copied here. Loader only: **no server change**.

## What the player sees

In the classic lobby, "back to room list" (LobbyMatchWindow) opens `Game.View.LobbyRoomWindow`. Before, it was empty
and its Create and Join buttons were hidden: the window reads only Photon's lobby list (always empty offline) and shows
both buttons only while `PhotonNetwork.insideLobby`, which is never true offline. The create-room window
(`LobbyCreateRoomWindow`, the game's only map picker) can be opened only from that Create button, so it was
unreachable on a phone.

Now (expected; to be confirmed on a device):
- The list shows local bot rooms, one row per (mode, map) the offline match would really play: the mode icon, the map
  name and preview, "11/12", room names "1".."N". The tabs (All, Team, FFA, Ghost, Hide and Seek, Peace, Parkour,
  ArmRace; PartyWars shows under All), search by room or map name, the full-room filter and paging are the stock ones.
- The rooms the player played last (at most 8) are listed first.
- **Join** on a row shows the short matching screen and starts the bot match on that row's map and mode, exactly as the
  Match button does (user decision: matching screen).
- **Create** opens the create-room window. Its **Match** starts a bot match on the chosen map (the existing pending
  selection, if the session lock allows it); its **Create** now does the same as Match (no bot-less room, no "not
  connected" popup); its hide-and-seek **Match** goes through the same bot-match path.

## Rows (mapsel_pure.h, next to the picker)

`ms_browser_rows()` builds the rows from the same state the picker uses (nav-ready set, pools, session map, session
lock, `cnr_mapsel_multi`, `cnr_mapsel_force`) and the recent rooms. Rules:

1. **Modes** (user decision 2026-12-10): Team 2, FFA 3, ArmRace 14, Ghost 5, PartyWars 20, and also Hide and Seek 7,
   Peace 4 and Parkour 10, which start but whose bots may be idle (HnS before W1) or missing. Stronghold 1 stays out
   (bots have no objective; the picker plays it as a mode-2 room).
2. **The picker decides.** A row (mode, map) is listed only if `ms_pick` with pending = map returns that map
   deterministically (src pending, session, force, fallback or keep; never a random pool pick) and without the
   bot-less path. So Join plays exactly the row (the selftest checks this invariant for every row and several random
   values).
3. **Pool rule** (checker K2.4): a pool mode is listed only on a map of its own pool (∩ nav-ready); a mode without a
   pool map (FFA, ArmRace, the KEEP modes 7/4/10) only on the stock map 33, the map whose description offers them all.
   Expected picker sources: `pending` for pool rows, `fallback` for FFA/ArmRace on 33, `keep` for 7/4/10, `session`
   after the first match.
4. **Session lock.** Before the first match of an app session every rule-1..3 row is listed (14 rows with every map
   nav-ready: Team on 1, 3, 5, 28, 33, 55; FFA, ArmRace, Ghost on 33; PartyWars on 1 and 59 (15 is not session-safe);
   HnS, Peace, Parkour on 33). After it only modes whose pool holds the session map remain (session 28: Team only;
   session 33: Team, FFA, ArmRace, Ghost, HnS, Peace, Parkour; session 1: Team and PartyWars). With
   `cnr_mapsel_multi` the whole pools (15 rows, PartyWars on 15 included). Without the nav marker (stock): 8 rows,
   all on 33.
5. **Hide and seek W3** (map 32 via a mode-7 pool, user decision) needs no change here: the rows follow the pool and the
   picker's session rule automatically.

**Recent rooms** (user default: now, max 8). Persisted **by the loader**, in `files/cnr_recent_rooms` (text, one
`<mode> <map>` per line, newest first; written atomically through a temp file and rename). Why the loader and not the
server: the loader is where the facts are (the room mode is `LobbyManager::CreateRoom`'s w4, already hooked; the map is
the one `LoadNavMeshScenes` loads, already hooked), it reads them on the main thread with no IPC, and the file sits next
to the loader's other switches; the server never learns which map a bot match used, and a server round trip from a
trace handler would add a failure path for a cosmetic feature. Recording: `CreateRoom` keeps the mode, the next
`LoadNavMeshScenes` (within 2 min) records (mode, map) for browser modes only. The reader is lenient (bad lines,
unknown modes, maps outside 1..64, duplicates and a last line without its newline are skipped). Recent rooms are listed
first only if they are still rows under the rules above, never twice.

## Code words (MS_ROOM_WORD_PATCHES, gate thread, tick 0)

All clear at rest (disk word = memory word, read with dg6 and `chk/w.py`).

| rva | expect | new | effect |
|---|---|---|---|
| 0x44036F4 | `97ABB04A` (bl get_insideLobby) | `52800020` (mov w0,#1) | `LobbyRoomWindow::Update`: Create shown in any state |
| 0x4403724 | `97ABB03E` (bl get_insideLobby) | `52800020` | Join shown in any state |
| 0x4403740 | `97ABB037` (bl get_insideLobby) | `52800000` (mov w0,#0) | never the "_LobbyMatch → Disconnect + hide buttons" block (gameVersion carries `_LobbyMatch` after a bot match) |
| 0x440384C | `540000C1` (b.ne after `cmp w0,#2`) | `D503201F` (nop) | the list refreshes in every connection state (CreateRoomInRoomListForData keeps its 1 s rate limit); matters only before the first match (offline mode reports Connected) |
| 0x43F6E9C | `D102C3FF` (first word of `LobbyCreateRoomWindow::OnCreateRoomBtnClick`) | `1400059A` (b `PressMathingButton` 0x43F8504) | create-room Create = Match (same `this` type; the target's first word is the mapsel trace hook, which runs the displaced word) |
| 0x3FAB58C | `54000101` (b.ne after `cmp w20,#7` in `LobbyMatchCtrl::RandomMatchRoom`) | `14000008` (b 0x3FAB5AC) | create-room HnS Match goes to the `MatchingJoinRoom` tail (0x3FAB5C4) instead of the online-only `MatchingRandomRoom` |

The list source needs no code word (checker K2.1): `GetAllSortedRoomList` reads the window's dev flag `m_Test_A`
(+0x144) at 0x44044A0 (`ldrb w8,[x19,#0x144]`) and then lists `mRoomList.Values` (+0x148). The browser handler sets that
byte on the instance. Its only other use (Update: key 'a' → `RoomTest`, two test rooms) needs a keyboard.

The create-room Create redirect drops the UGC custom-map Create; offline that room would be bot-less anyway (UGC maps
have no nav assets).

## Handlers (browser.c, two TF_FUNC | TF_ROOM entry traces)

Both are functional (not behind `cnr_diag`), off with `files/cnr_no_rooms` together with the words, and run on the
Unity main thread. Managed calls go only through `il2cpp_runtime_invoke` (an exception comes back in `exc` and is
logged), after the il2cpp API resolved through a `dlopen(RTLD_NOLOAD)` handle on the loaded libil2cpp.so (the embDBG2
method, device-proven).

**Fill: `LobbyRoomWindow::OnEnable` 0x4402BA0** (`F81E0FFE`), on every OnEnable (checker K2.5: a window instance can
outlive a session-map change):
1. class check (`Game.View.LobbyRoomWindow` by the class's name and namespace), `mRoomList` set;
2. `m_Test_A` = 1; `mRoomList.Clear()`;
3. per row: `mTestRoomName` (+0x44) = i+1, then `CreateRoom_Test(11, 12, "", mode, "<map id>", 1)` 0x4406CB8, the
   developers' own factory: it builds the Photon Hashtable with the real lobby keys (`map`, `version` "v18.6.0", `mode`
   as decimal text, `password`, `LV` boxed, `preview`/`mapName` null), names the room by the counter and adds it to
   `mRoomList`. The window's dictionary keeps the rows alive (no GC handle);
4. the row's `RoomInfo*` is read from the dictionary's newest entry (`_entries` +0x18, 0x18-byte entries from +0x20,
   value at +0x10; `_count` +0x20) and kept only for comparison;
5. log `browser: rows=N session=M lock=on|off recent=R via=CreateRoom_Test [mode@map ...]`.

Fallback (checker K2.6): if `CreateRoom_Test` throws (its `ForcedCall_*` reflection could be stripped) or is missing,
the remaining rows are built directly: `RoomInfo(name, Hashtable)` with the same five properties, raw stores
`maxPlayersField` +0x20 = 12, `PlayerCount` +0x50 = 11, `openField`/`visibleField` +0x38/+0x39 = 1, then
`mRoomList.Add`. The log says `via=CreateRoom_Test+direct` or `via=direct`.

**Map name format (settled, checker K2.3):** `map` is the system map id (1-based) as decimal text. The row widget
(`LobbyRoomInfo::SetRoomInfoUI` 0x37A59D4) does `Int32.Parse(map)` → `MapInterface.GetSystemMapName(n)` and
`GetSystemMapInfoStruct(n)` (0x34AF200: `n >= 1`, list[n-1]) for the name and preview; search uses
`PhotonCustomExtensions.GetMapName` ("Lobby_Map_" + map, localised) or the room name; the dev's own `RoomTest` passes
"1". The room name is never overwritten (the dictionary key and the name stay equal; no managed write needs a barrier).

**Join: `LobbyRoomCtrl::JoinRoomAndStart` 0x3FADC80** (`D10143FF`; the Join button and the double tap). The stock
method would answer "not connected" or "no such room" (its own check reads `PhotonNetwork.GetRoomList()`). The handler
reads ctrl+0x18 `mSelectRoomInfo` → +0xC8 `_mRoomInfo` → +0x40 name; a name "1".."N" whose `RoomInfo*` matches the
current fill is ours (a widget left from an earlier fill, a foreign or no selection → the stock method runs). For ours
(checker K2.2, user decision "matching screen"):
1. the row's map becomes the pending selection (the same slot the create-room picker fills, 15 s);
2. the `LobbyMatchCtrl` singleton (read along `Singleton.get_Instance`'s path from the MethodInfo .got slot
   **0x73007C0**; one `get_Instance` invoke if still null) gets `mSearchGameModeTag` (+0x10) = the row's mode (for the
   KEEP modes too, which `ms_writes_tag` leaves alone), `IsClickQuickStart` (+0x34) = 1 and the static `IsMatch` = 1:
   the state `LobbyMatchCtrl::Enter` (0x3FAB2F4) and `MatchingGame` (0x43FEA80) leave before the Match button calls
   `MatchingJoinRoom`; with `IsMatch` = 1 the waiting window's 15 s timeout branch (Disconnect + popup) is not taken;
3. `LobbyRoomCtrl::Exit` (closes the list: event 1020), then `LobbyMatchCtrl::MatchingJoinRoom(mode, false)` through
   `il2cpp_runtime_invoke`; its entry hook (`ms_h_join`) picks the map with pending = row map, then the stock chain
   runs: the waiting window, the L2 AI branch, `MatchingAIBattle`, `CreateRoom`, the scene, 11 bots;
4. resume at `cnr_ret_stub`. If `MatchingJoinRoom` throws, the pending map is dropped and `LobbyRoomCtrl::Enter` reopens
   the list.
5. log `browser: join row=I mode=M map=P pick=X src=S` (the pick and source from the `mapsel:` line just before).

## Corrections to the design (found against the binary)

- **Singleton slot.** The checker named "the get_Instance MethodInfo .got slot used at 0x43FEA50 in MatchingGame". That
  call (slot 0x7341130) returns another singleton (a guard read as `ldrb [x0,#0x10]`). The LobbyMatchCtrl one is
  0x73007C0, loaded at 0x43FE9E8 (MatchingGame, the instance it then passes to MatchingJoinRoom) and at 0x315E588
  (OnConnectedToMaster, which reads its +0x10 as the room mode).
- **IsMatch / IsClickQuickStart.** K2.2 lists only the mode write. Without `LobbyMatchCtrl::Enter` (the room list was
  reached through `LobbyMatchCtrl::Exit`), `IsMatch` is 0 and the waiting window would take its 15 s Disconnect + popup
  branch on a slow start; the handler sets both fields as Enter and MatchingGame do (data writes), and does not call
  Enter itself (it would open the match window under the spinner and Disconnect).
- **RealseWidget** is at 0x44023E4 (the checker's 0x4402564 lies inside it). Not used: the handler calls
  `Dictionary.Clear`.
- **Room names** cannot be "Bots"/"Recent" without overwriting the name field; rows are named by the dev counter
  "1".."N" (the map name and mode icon come from the properties).

## Switches and logs

- `files/cnr_no_rooms` (read once at start): words and both hooks off; the list is stock (empty, Create hidden).
- `files/cnr_no_mapsel`: no rows (the picker would not follow them).
- With `files/cnr_diag`, two diagnostic traces for the device run: `LobbyRoomWindow::GetAllSortedRoomList` 0x4404208
  (the refresh) and `LobbyCreateRoomCtrl::Enter` 0x3FA9EC4 (Create opened the create-room window).
- Start: `browser: room list on: ...`, six `gate: LobbyRoomWindow::... / LobbyCreateRoomWindow::... / LobbyMatchCtrl::...`
  word lines, `trace: hooked LobbyRoomWindow::OnEnable` and `... JoinRoomAndStart`.

## Tests

- `mapsel_selftest` (build-boot.sh): the rows for stock, fresh, session 28/33/1/59, multi, force, not-nav-ready maps,
  recent first and filtered; the invariant "Join plays the row" for every row; recent-room push / parse / format; the
  row-name parser; the six words and both redirect encodings.
- `browser_hosttest` (build-boot.sh): browser.c and mapsel.c on fake il2cpp objects and a fake il2cpp API: the fill
  (flag, clear, names, players, the RoomInfo table), joins of a Team, an HnS (KEEP) and an FFA row through
  `ms_h_join`, recent rooms recorded and listed first, the session-lock rebuild and stale widgets, the direct-row
  fallback, and the guards (wrong class, no dictionary, no API, `cnr_no_mapsel`, no LobbyMatchCtrl, the get_Instance
  path, a throwing MatchingJoinRoom).
- `diag_selftest`: the TF_ROOM tag rule, counts (12 functional incl. 2 room + 43 diagnostic = 55) and the
  `cnr_no_rooms` switch agreeing with `ms_rooms_wanted`.
- `ServerBrowserLoaderTests` (C#): the word table, the browser modes, the hook rows and the gate-thread wiring as
  text; with `CNR_XAPK`, every patched or hooked word against the player's libil2cpp.so.

## Device checklist (embROOM1; expected; to be confirmed on a device)

1. Fresh app session → classic lobby → "back to room list": `browser: rows=14 session=0 ... via=CreateRoom_Test` (8
   without the nav marker), rows visible, Create and Join visible, no exception.
2. Tabs: Team shows only Team rows, All shows all; search "Ship" (or another map name) finds its rows; the full-room
   filter keeps them (11/12). With `cnr_diag`, `trace: LobbyRoomWindow::GetAllSortedRoomList` about once a second.
3. Join a Team row on map 3: `mapsel: mode=2 ... pick=3 src=pending`, `browser: join row=.. mode=2 map=3 pick=3
   src=pending`, the short matching screen, the battle, bots play; the room list is not over the battle.
4. After the result screen, back to the room list: only session-map rows (`browser: rows=1 session=3`); the last room
   is first after an app restart (`recent=1`, `cnr_recent_rooms` holds `2 3`).
5. Join the HnS row (session 33 or a fresh session): a mode-7 room on 33 (`src=keep`), the countdown, the round as in
   hide-and-seek W0. Peace / Parkour rows start a room of their mode (bots may be missing or idle).
6. Create → create-room window (`trace: LobbyCreateRoomCtrl::Enter` with `cnr_diag`). Pick another pool map, Match:
   `mapsel: create-room selection ... pending map N` then `src=pending` in a fresh session (`src=session` after a
   match, as documented). Press Create: same as Match, no "not connected" popup. HnS toggle → Match: a mode-7 bot room.
7. Region / server-line widgets: tapping them does nothing harmful.
8. If `CreateRoom_Test` throws on the device: `browser: CreateRoom_Test threw ... building the rest directly` and
   `via=direct` rows that look the same.

## Open

- Device answers for 1-8. The row look (map name and preview from the dev factory's properties) and the matching screen
  from the room list are reasoned from code.
- Level-locked tabs (`InitUnlockMode`) still hide some mode tabs for low-level saves; All lists every row.
- Buttons may flicker for one 0.1 s tick (`RefreshCreateAndJoinRoomBtnState`); cosmetic.
- The custom-mode and mutation room lists (`CustomModeRoomListWindow`, `MutationModeRoomListWindow`) stay empty: their
  modes are server-driven.
