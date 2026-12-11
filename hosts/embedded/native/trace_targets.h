// The loader's entry-trace table and its diagnostics switch (polish tier 1, A13/A14; checker K1.1/K1.2/K7.1).
// Platform-free: boot.c includes it near the top, and diag_selftest.c (a host test run by build-boot.sh) includes it
// with dummy handlers to check the table's tags, the per-build counts and the install rules. No game code: only RVAs,
// expected instruction words and our own names.
//
// Switches (marker files in the app's files dir, read ONCE at the loader's start; the player cannot reach that dir, so
// the in-app status page writes or deletes them: server/Services/LoaderSwitches.cs):
//   cnr_diag          present = full diagnostics: the TF_DIAG entry traces, the per-hit lines of the TF_FUNC entries
//                     and the two Unity logger words (DIAG_WORD_PATCHES), which keep stock Debug.LogError lines and
//                     managed exception stacks in the log. Absent (the default for players) = a quiet log: only the
//                     TF_FUNC hooks are installed, each logs one line at install and nothing per hit.
//   cnr_wh_forcehook  present = re-install the embINV WarehouseWindow pair (forcehook on OnEnable + whunlisten on
//                     OnDisable). Off by default since polish tier 1 (A5): the stock lifecycle registers the listeners
//                     itself, and the pair made every inventory handler run twice. Dev fallback only (no page switch).
//   cnr_no_hns        present = hide and seek off (hns_pure.h): W0 (the TF_HNS entry below, the wait-label word, the
//                     spawn fallbacks for lists 4/5/6) and W1 (the Tier 3 group "hns": bot roles, disguise, death rule;
//                     also at run time, when the next phase tick removes every voxel of ours and gives frozen bots their
//                     agents back) are not installed, and W3's map-32 pool is off (mapsel.c, checked at every Match: mode 7
//                     plays the stock map 33). Absent (the default) = all of it on. Dev switch only (no page switch);
//                     nothing changes outside mode 7.
//   cnr_no_rooms      present = the room list (embROOM1, browser.c) off: the two TF_ROOM entries below and the room-list
//                     words of mapsel_pure.h (Create/Join shown, refresh, the create-room redirects) are not installed;
//                     the list is empty and Create hidden, as before. Absent (the default) = on. Dev switch only.
#ifndef CNR_TRACE_TARGETS_H
#define CNR_TRACE_TARGETS_H
#include <stdint.h>
#include "stub.h"   // cnr_word_patch_t

#define CNR_MARKER_DIAG         "cnr_diag"
#define CNR_MARKER_WH_FORCEHOOK "cnr_wh_forcehook"
#define CNR_MARKER_NO_HNS       "cnr_no_hns"
#define CNR_MARKER_NO_ROOMS     "cnr_no_rooms"

// Per-target flags. Every entry carries exactly one of TF_FUNC / TF_DIAG (diag_selftest.c checks it):
//  TF_FUNC   the hook does real work (a handler, or the TF_ARMER battle-start reset): installed always, silent per hit
//            unless cnr_diag is present;
//  TF_DIAG   a pure trace: installed only when cnr_diag is present.
//  TF_HNS    (with TF_FUNC only) part of the hide-and-seek group: not installed with files/cnr_no_hns. Its handlers log
//            their own rare `hns:` lines with or without cnr_diag (design C.3 step 3: functional, not behind the gate).
// Logging flags (embMATCH3), meaningful only under cnr_diag:
//  TF_ARMER  hitting this site (NetworkLogic::Start) arms the TF_ARM sites and resets their hit counters, so
//            each battle start gets a fresh TRACE_MAX budget for them; it also calls mapsel_battle_start() (clears
//            the bot-less flag), which is why NetworkLogic::Start is TF_FUNC;
//  TF_ARM    log only after the first NetworkLogic::Start (never disarmed; budget reset at each Start);
//  TF_EXC    x0 is an Il2CppException*: log its class name and message;
//  TF_STR0   x0 is an il2cpp object, usually a String: log the text (or the class name if not a String).
#define TF_ARMER 1u
#define TF_ARM   2u
#define TF_EXC   4u
#define TF_STR0  8u
#define TF_FUNC  16u
#define TF_DIAG  32u
#define TF_HNS   64u
//  TF_NOHITLOG  (with TF_FUNC only) no per-hit `trace:` lines even with cnr_diag: for a site hit every frame, whose
//               handler logs its own lines (set_CurPhase: Update calls it each frame, so the TRACE_MAX budget would be
//               spent on near-identical lines within a second of the countdown and never reset; S2 review N1).
#define TF_NOHITLOG 128u
//  TF_ROOM   (with TF_FUNC only) part of the room-list group (browser.c): not installed with files/cnr_no_rooms. Its
//            handlers are functional (they fill the list and start the bot match), so never behind cnr_diag.
#define TF_ROOM  256u

// Optional per-site handler (navmesh loader step, mapsel.c): called on EVERY hit, before the TRACE_MAX budget and the
// TF_ARM check, with the hooked method's x0..x4. It returns 0 to resume the method, or another address to resume at
// instead (cnr_ret_stub: return to the caller without running the method; x30 is intact at the entry).
typedef uintptr_t (*cnr_trace_handler_t)(uintptr_t a0, uintptr_t a1, uintptr_t a2, uintptr_t a3, uintptr_t a4);
typedef struct { const char *name; uint64_t rva; uint32_t expect; uint32_t flags; cnr_trace_handler_t handler; } cnr_trace_target_t;
// Defined in mapsel.c / mapsel_nav.c (ms_h_*), boot.c (gs_h_*), hns.c (hns_h_phase) and browser.c (br_h_*); dummies in diag_selftest.c.
static uintptr_t ms_h_join(uintptr_t, uintptr_t, uintptr_t, uintptr_t, uintptr_t);
static uintptr_t ms_h_press(uintptr_t, uintptr_t, uintptr_t, uintptr_t, uintptr_t);
static uintptr_t ms_h_navload(uintptr_t, uintptr_t, uintptr_t, uintptr_t, uintptr_t);
static uintptr_t ms_h_initai(uintptr_t, uintptr_t, uintptr_t, uintptr_t, uintptr_t);
static uintptr_t ms_h_createroom(uintptr_t, uintptr_t, uintptr_t, uintptr_t, uintptr_t);
static uintptr_t ms_h_addnav(uintptr_t, uintptr_t, uintptr_t, uintptr_t, uintptr_t);       // mapsel_nav.c
static uintptr_t gs_h_state(uintptr_t, uintptr_t, uintptr_t, uintptr_t, uintptr_t);
static uintptr_t gs_h_pause(uintptr_t, uintptr_t, uintptr_t, uintptr_t, uintptr_t);
static uintptr_t hns_h_phase(uintptr_t, uintptr_t, uintptr_t, uintptr_t, uintptr_t);   // hns.c
static uintptr_t br_h_fill(uintptr_t, uintptr_t, uintptr_t, uintptr_t, uintptr_t);     // browser.c
static uintptr_t br_h_join(uintptr_t, uintptr_t, uintptr_t, uintptr_t, uintptr_t);     // browser.c

// The entry-trace hooks (stub layout: boot.c, "entry-trace hooks"). Each first word is a position-independent frame
// push; the expect word doubles as the decode guard and the build guard.
static const cnr_trace_target_t TRACE_TARGETS[] = {
    { "LobbyMatchWindow::MatchingGame",               0x43FE914ULL, 0xF81D0FFEu, TF_DIAG, 0 },
    { "LobbyMatchCtrl::MatchingJoinRoom",             0x3FAB9D8ULL, 0xF81C0FFEu, TF_FUNC, ms_h_join },
    // navmesh loader step: the create-room map selection for the next MatchingJoinRoom (mapsel.c, clear site)
    { "LobbyCreateRoomWindow::PressMathingButton",    0x43F8504ULL, 0xA9BE57FEu, TF_FUNC, ms_h_press },
    { "BattleBtnControl::MatchingAIBattle",           0x35F71E0ULL, 0xA9BE57FEu, TF_DIAG, 0 },
    { "PhotonNetwork::set_offlineMode",               0x2EEF11CULL, 0xA9BE57FEu, TF_DIAG, 0 },
    { "PhotonNetwork::Disconnect",                    0x2EEBCB8ULL, 0xF81E0FFEu, TF_DIAG, 0 },
    { "PhotonNetwork::LeaveRoom",                     0x2EF3C8CULL, 0xD10103FFu, TF_DIAG, 0 },
    { "LobbyManager::OnConnectedToMaster",            0x315E234ULL, 0xD10243FFu, TF_DIAG, 0 },
    { "LobbyManager::CreateRoom",                     0x315E608ULL, 0xD10503FFu, TF_FUNC, ms_h_createroom },
    { "LobbyManager::CreateRoomAddShadowFileFinshed", 0x3160364ULL, 0xD101C3FFu, TF_DIAG, 0 },
    { "PhotonNetwork::CreateRoom(s,opt,lobby)",       0x2EF2B34ULL, 0xA9BD5FFEu, TF_DIAG, 0 },
    { "PhotonNetwork::CreateRoom(s,opt,lobby,exp)",   0x2EF2894ULL, 0xF81C0FFEu, TF_DIAG, 0 },
    { "PhotonNetwork::EnterOfflineRoom",              0x2EF2BA4ULL, 0xF81C0FFEu, TF_DIAG, 0 },
    { "LobbyManager::OnJoinedRoom",                   0x315CD74ULL, 0xF81B0FFEu, TF_DIAG, 0 },
    { "MapInterface::CheckSystemMapMD5",              0x34AFA7CULL, 0xF81B0FFEu, TF_DIAG, 0 },
    { "LobbyWaitingCtrl::Enter",                      0x3FAEA54ULL, 0xF81E0FFEu, TF_DIAG, 0 },
    { "LobbyWaitingCtrl::Exit",                       0x3FAEDE0ULL, 0xF81E0FFEu, TF_DIAG, 0 },
    { "GameStateManager::ChangeGameStateTo",          0x3EA9AF4ULL, 0xF81C0FFEu, TF_FUNC, gs_h_state },
    { "clientapp::OnApplicationPause",                0x3022E78ULL, 0xA9BE57FEu, TF_FUNC, gs_h_pause },
    { "NetworkLogic::Start",                          0x33096E0ULL, 0xA9BD5FFEu, TF_FUNC | TF_ARMER, 0 },
    { "PhotonNetwork::ConnectUsingSettings(String)",  0x2EF0DECULL, 0xD10143FFu, TF_DIAG, 0 },
    { "PhotonCustomExtensions::ConnectUsingSettings", 0x3E985DCULL, 0xD10303FFu, TF_DIAG, 0 },
    { "LobbyManager::OnDisconnectedFromPhoton",       0x3161254ULL, 0xF81E0FFEu, TF_DIAG, 0 },
    { "LobbyManager::ReMatch",                        0x315FA98ULL, 0xF81E0FFEu, TF_DIAG, 0 },
    { "MutiplayCheatProtectCtrl::Enter (stubbed)",    0x3FB5E90ULL, 0x52800000u, TF_DIAG, 0 },
    { "LoadScenes::MutiplayCheatProtectEnter (stubbed)", 0x37A3254ULL, 0x52800000u, TF_DIAG, 0 },
    // embMATCH3: the battle-scene spawn chain inside NetworkLogic::Start, in call order. The last one that fires
    // before the managed exception names the failing step (il2cpp shares one throw call per function, so the
    // helper lr alone only names the function). All but SetMode (which runs before Start, in ChangeScenseTo*) are
    // TF_ARM: several are shared with the lobby (GetCurEquippedSkin, set_team, AddOrUpdateCustomFlag), so they
    // stay silent until a battle starts and get a fresh budget at every NetworkLogic::Start (reviews A+B).
    { "NetworkSceneInfo::SetMode",                    0x333F830ULL, 0xF81E0FFEu, TF_DIAG, 0 },
    { "NetworkLogic::InitPlayer",                     0x3309AE4ULL, 0xD102C3FFu, TF_DIAG | TF_ARM, 0 },
    { "SkinConfigManager::GetCurEquippedSkin",        0x30E6A0CULL, 0xF81E0FFEu, TF_DIAG | TF_ARM, 0 },
    { "GameRPCManager::ModeTeamAllocate",             0x350EB0CULL, 0xD100C3FFu, TF_DIAG | TF_ARM, 0 },
    { "PhotonNetwork::Instantiate",                   0x2EF52E8ULL, 0xD10283FFu, TF_DIAG | TF_ARM | TF_STR0, 0 },
    { "NetworkLogic::AddLocalPlayerComponent",        0x330C7F4ULL, 0xFC170FEEu, TF_DIAG | TF_ARM, 0 },
    { "PlayerLogic::set_team",                        0x326BC8CULL, 0xF81E0FFEu, TF_DIAG | TF_ARM, 0 },
    { "NetworkLogic::OnChangedWeapon",                0x330A644ULL, 0xA9BE57FEu, TF_DIAG | TF_ARM, 0 },
    { "NetworkLogic::LoadNavMeshScenes",              0x330A77CULL, 0xD102C3FFu, TF_FUNC | TF_ARM, ms_h_navload },
    // embNAV2: the per-battle nav-mesh swap (mapsel_nav.c). Functional, so outside the cnr_diag gate; TF_ARM only limits
    // the per-hit trace lines under cnr_diag (cnr_trace_log calls the handler on every hit, before the arm check).
    { "NavMesh::AddNavMeshData",                      0x6C68CECULL, 0xA9BE57FEu, TF_FUNC | TF_ARM, ms_h_addnav },
    { "NetworkLogic::InitAllAIPlayer",                0x330B204ULL, 0xFC1D0FE8u, TF_FUNC | TF_ARM, ms_h_initai },
    { "NetworkLogic::InitAIPlayer",                   0x330B2E8ULL, 0xD10203FFu, TF_DIAG | TF_ARM, 0 },
    { "PhotonNetwork::InstantiateSceneObject",        0x2EF58B8ULL, 0xD10303FFu, TF_DIAG | TF_ARM | TF_STR0, 0 },
    { "CommonCtrl::ReqUpdateAvatarRecord",            0x3F427ACULL, 0xF81D0FFEu, TF_DIAG | TF_ARM, 0 },
    { "CommonCtrl::AddOrUpdateCustomFlag",            0x3F3C2B4ULL, 0xA9BE57FEu, TF_DIAG | TF_ARM, 0 },
    { "NetworkLogic::DelayMutiplayPlayerJoined",      0x330AED8ULL, 0xF81E0FFEu, TF_DIAG | TF_ARM, 0 },
    { "NetworkLogic.<DelayMutiplayPlayerJoined>::MoveNext", 0x3338AF8ULL, 0xF81E0FFEu, TF_DIAG | TF_ARM, 0 },
    // Generic sinks, armed by NetworkLogic::Start. For the three il2cpp throw helpers lr-4 is the managed
    // faulting call site. The NRE/IOOR helpers take no arguments (x0 is junk). For vm::Exception::Raise the lr
    // points inside the helper that called it, not at managed code; it also misses rethrows.
    { "il2cpp raise NullReferenceException",          0x2BC1CECULL, 0xF81F0FFEu, TF_DIAG | TF_ARM, 0 },
    { "il2cpp raise IndexOutOfRangeException",        0x2BC1CF4ULL, 0xF81F0FFEu, TF_DIAG | TF_ARM, 0 },
    { "il2cpp_codegen_raise_exception",               0x2BC1BB8ULL, 0xF81F0FFEu, TF_DIAG | TF_ARM | TF_EXC, 0 },
    { "il2cpp vm::Exception::Raise",                  0x2C3E0A0ULL, 0xA9BF4FFEu, TF_DIAG | TF_ARM | TF_EXC, 0 },
    { "Debug::LogError(Object)",                      0x6C983B8ULL, 0xA9BE57FEu, TF_DIAG | TF_ARM | TF_STR0, 0 },
    { "ObsoleteResources::LoadAsset",                 0x48DB7F4ULL, 0xF81D0FFEu, TF_DIAG | TF_ARM | TF_STR0, 0 },
    // Hide-and-seek W0 (hns.c; design C.3 step 3, checker K3.4/K3.6). HTProtect-encrypted at rest; the expect word is the
    // decoded one (dg6 + chk/w.py) and a position-independent frame push.
    //  - HideNSeekMode::set_CurPhase(HideNSeekGamePhase) (static, w0 = new phase; called every frame by Update with an
    //    unchanged value, so the handler's no-change path is one atomic exchange): one line per real phase change with the
    //    character list (N, seekers, hiders, the human's team, bots whose id equals the local actor id), the draw summary
    //    at the edge into phase 2 and the round end at the edge into phase 4. Since W1 it also drives the bots' hide and
    //    seek controller (hns_bots.c) every frame.
    // W0 also had a log-only row on NetworkLogic::SendHideNSeekModeAllocRoleRPC 0x331FB3C. W1 replaced it with H_ROLE, a
    // Tier 3 hook of group "hns" (ai_hooks.c) on the same first word (it needs lr and sp: checker K3.1). A row here would
    // turn D10103FF into `b stub`, so H_ROLE's expect word would never match: diag_selftest refuses that RVA in this table.
    { "HideNSeekMode::set_CurPhase",                  0x33528CCULL, 0xA9BE57FEu, TF_FUNC | TF_HNS | TF_NOHITLOG, hns_h_phase },
    // Room list (embROOM1, browser.c; design Part B with the checker's K2 corrections). Both sites are clear at rest (disk
    // word = memory word, dg6 + chk/w.py) and both first words are position-independent frame pushes.
    //  - LobbyRoomWindow::OnEnable (x0 = the window): sets the window's m_Test_A, clears mRoomList and fills it with one
    //    CreateRoom_Test row per ms_browser_rows() entry (managed calls through il2cpp_runtime_invoke); returns 0, so the
    //    stock OnEnable then runs.
    //  - LobbyRoomCtrl::JoinRoomAndStart (x0 = the ctrl; also the double-tap path): for one of our rows sets the pending
    //    map, writes the mode, calls LobbyRoomCtrl::Exit and LobbyMatchCtrl::MatchingJoinRoom (the Match button's own
    //    chain: picker, waiting window, AI branch) and resumes at cnr_ret_stub; any other selection runs the stock method.
    { "LobbyRoomWindow::OnEnable",                    0x4402BA0ULL, 0xF81E0FFEu, TF_FUNC | TF_ROOM, br_h_fill },
    { "LobbyRoomCtrl::JoinRoomAndStart",              0x3FADC80ULL, 0xD10143FFu, TF_FUNC | TF_ROOM, br_h_join },
    // embROOM1 device run (cnr_diag only): does the list refresh (rate 1 s) and does Create open the create-room window.
    { "LobbyRoomWindow::GetAllSortedRoomList",        0x4404208ULL, 0xD103C3FFu, TF_DIAG, 0 },
    { "LobbyCreateRoomCtrl::Enter",                   0x3FA9EC4ULL, 0xD10203FFu, TF_DIAG, 0 },
};
#define N_TRACE_TARGETS ((int)(sizeof(TRACE_TARGETS) / sizeof(TRACE_TARGETS[0])))

// The counts THIS build expects: change them together with the table (a row added without its tag or its count fails
// diag_selftest). embPOL1: 8 functional + 41 diagnostic = 49 (the device log of embLIVE3 shows `trace: hooked` x49).
// HnS W0: +2 functional, both TF_HNS (set_CurPhase, as the checker planned, and SendHideNSeekModeAllocRoleRPC, added
// to confirm that the draw ran and which roles reached a PhotonPlayer; the seeker count itself follows from N).
// embROOM1: +2 functional, both TF_ROOM (LobbyRoomWindow::OnEnable, LobbyRoomCtrl::JoinRoomAndStart), +2 diagnostic
// (GetAllSortedRoomList, LobbyCreateRoomCtrl::Enter): 12 + 43 = 55.
// HnS W1: -1 functional (the SendHideNSeekModeAllocRoleRPC row became the Tier 3 hook H_ROLE): 11 + 43 = 54.
// embNAV2: the NavMesh::AddNavMeshData row became functional (the nav swap): 12 + 42 = 54.
#define CNR_TRACE_FUNC_EXPECTED 12
#define CNR_TRACE_HNS_EXPECTED  1
#define CNR_TRACE_ROOM_EXPECTED 2
#define CNR_TRACE_DIAG_EXPECTED 42

// The two Unity logger words (embMATCH3), applied by the gate thread like EARLY_WORD_PATCHES but only when cnr_diag is
// present. Both are clear at rest (disk word = memory word, dg6/w.py), so they land at tick 0, well before
// GameUILogic::Start turns the logger off (~3 s after boot, ILogger slot 2 @0x355D7DC, the only disable site).
//  - Logger::set_logEnabled 0x6CC9708 'and w8,w1,#1' -> 'mov w8,#1': every write stores true, and Unity's
//    uncaught-exception path logs 'E Unity: <Exception>: <msg>' with the managed stack.
//  - Logger::set_filterLogType 0x6CC971C 'str w1,[x0,#0x1c]' -> 'str wzr,[x0,#0x1c]': any later setter call
//    (BuglyManager::SetupUnityLoggerFilter would set Exception=4, which hides PUN's LogError lines) stores Error(0)
//    instead, so Error and Exception still pass. Not 'ret' (review B of embMATCH3): with the filter left at Log,
//    Bugly's OnLogMessageReceived re-logs every message through Debug.Log.
// Without them (players, the default) the stock logger goes quiet after boot: stock LogError noise and managed
// exception stacks no longer reach the log. Bug reports therefore need "switch diagnostics on, restart, repeat".
static const cnr_word_patch_t DIAG_WORD_PATCHES[] = {
    { "Logger::set_logEnabled: always true (keep managed exception stacks in the log)",
      0x6CC9708ULL, 0x12000028u, 0x52800028u },
    { "Logger::set_filterLogType: store Error (keep LogError + exceptions visible)",
      0x6CC971CULL, 0xB9001C01u, 0xB9001C1Fu },
};
#define N_DIAG_WORD_PATCHES ((int)(sizeof(DIAG_WORD_PATCHES) / sizeof(DIAG_WORD_PATCHES[0])))

// First words owned by a Tier 3 hook (ai_hooks.c): a trace row on one of them would replace the word the Tier 3 group
// expects. W1's H_ROLE (hns_pure.h HNS_ROLE_RVA) and H_HBX, W2's H_FAR (HNS_RVA_FARTARGET), and the four getters.
static const uint64_t CNR_TRACE_FORBIDDEN_RVAS[] = { 0x331FB3CULL, 0x320D840ULL, 0x322EA68ULL,
                                                     0x32AABECULL, 0x32AACC0ULL, 0x32AADACULL, 0x32AAE80ULL };
#define N_CNR_TRACE_FORBIDDEN ((int)(sizeof(CNR_TRACE_FORBIDDEN_RVAS) / sizeof(CNR_TRACE_FORBIDDEN_RVAS[0])))
// 1 when the entry carries exactly one of TF_FUNC / TF_DIAG and TF_FUNC matches what it does (a handler or TF_ARMER).
// TF_HNS goes only with a handler-carrying TF_FUNC entry (a hide-and-seek hook is never a diagnostic trace).
static inline int cnr_trace_tag_ok(const cnr_trace_target_t *t) {
    int f = (t->flags & TF_FUNC) != 0, d = (t->flags & TF_DIAG) != 0;
    if (f == d) return 0;
    if ((t->flags & TF_HNS) && (!f || !t->handler)) return 0;
    if ((t->flags & TF_ROOM) && (!f || !t->handler)) return 0;
    if ((t->flags & TF_ROOM) && (t->flags & TF_HNS)) return 0;
    if ((t->flags & TF_NOHITLOG) && (!f || !t->handler)) return 0;
    int works = t->handler != 0 || (t->flags & TF_ARMER) != 0;
    return f == works;
}
// Install this entry? Functional ones always (TF_HNS ones unless files/cnr_no_hns, TF_ROOM ones unless files/cnr_no_rooms);
// diagnostic ones only with cnr_diag. An untagged entry never.
static inline int cnr_trace_wanted(uint32_t flags, int diag, int no_hns, int no_rooms) {
    if ((flags & TF_HNS) && no_hns) return 0;
    if ((flags & TF_ROOM) && no_rooms) return 0;
    return (flags & TF_FUNC) != 0 || ((flags & TF_DIAG) != 0 && diag);
}
// Log per-hit lines for this entry? Only with cnr_diag (a functional hook logs once, at install, otherwise), and never for
// a TF_NOHITLOG entry (its handler's own lines stand in).
static inline int cnr_trace_logs_hits(uint32_t flags, int diag) {
    return diag && (flags & (TF_FUNC | TF_DIAG)) != 0 && !(flags & TF_NOHITLOG);
}
// The WarehouseWindow pair is one unit: whunlisten only with the marker; the forcehook only with the marker AND an
// installed whunlisten (a forcehook without its unlisten leaves a second listener copy on the destroyed window: the
// embMATCH8 NRE). A whunlisten without the forcehook is harmless (it acts only on the instance the forcehook recorded).
static inline int cnr_wh_unlisten_wanted(int marker) { return marker != 0; }
static inline int cnr_wh_forcehook_wanted(int marker, int unlisten_installed) { return marker && unlisten_installed; }
#endif
