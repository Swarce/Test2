// mapsel.c -- offline-match map selection (design docs/design/navmesh.md "Loader", docs/design/offline-matches.md
// "Map selection"). #included by boot.c after safe_read and before cnr_trace_log. The platform-free rules (pools,
// picker, guard, marker format, ZIP reader) are in mapsel_pure.h / mapsel_apk.h and are host-tested by
// mapsel_selftest.c.
//
// Six per-site handlers on entry-trace stubs (TRACE_TARGETS; each runs on every hit, before the TRACE_MAX budget):
//   H   LobbyMatchCtrl::MatchingJoinRoom 0x3FAB9D8 (clear): x0 = LobbyMatchCtrl, w1 = GameMode. For the modes that
//       play on the picked map (ms_writes_tag) writes the mode to mSearchGameModeTag (+0x10, which the AI branch of
//       OnConnectedToMaster passes to CreateRoom), picks a map for the mode and writes it to BOTH
//       LobbyMatchCtrl.AIMapId[0] and [1] (room map 0x315E45C and nav map 0x3309908 read the same record-10 split, so
//       equal slots keep them consistent).
//   P   LobbyCreateRoomWindow::PressMathingButton 0x43F8504 (clear): remembers the create-room map selection
//       (mCurCustomIndex + 1, read from memory), consumed by the next H within MS_PENDING_TTL_MS. With the room list on
//       it also leaves the Match button's LobbyMatchCtrl state (the create-room mode as the room mode, IsMatch,
//       IsClickQuickStart): ms_press_room_state.
//   G   NetworkLogic::LoadNavMeshScenes 0x330A77C (enc): a system map without nav assets takes the bot-less path (the
//       hook resumes at a `ret`), and so does
//   G2  NetworkLogic::InitAllAIPlayer 0x330B204 (enc) for the rest of that battle (NewRoundInitPlayer tail-calls it).
//   N   NavMesh::AddNavMeshData 0x6C68CEC (clear; embNAV2, mapsel_nav.c): the per-battle nav-mesh swap. Removes the
//       surface the previous battle added (NavMeshManager::UnloadData, verified on the engine's surface table; slot-2
//       fallback), then adds the new data; if a removal cannot be verified the battle is bot-less and the one-map-per-
//       session lock comes back for the rest of the run. While the swap is ready there is no session lock.
//   +   LobbyManager::CreateRoom 0x315E608: logs the room's mode argument (w4) next to the choice, and keeps it for the
//       recent-rooms list of the room list (browser.c): G records (mode, map) when the battle loads its nav map.
//
// Which maps are nav-ready is read from the installed base.apk: cnr-patch writes assets/cnr/nav_ready.txt with the
// nav bundle (format in mapsel_pure.h). Without a valid marker (APK patched with --no-nav, an older patch, or a
// catalog replaced afterwards) the picker keeps today's map 33 and the guard allows only the stock maps 1 and 33.
// With a valid marker the listed maps are loadable (guard, cnr_mapsel_force), but the picker uses them only if the
// marker says "pools 1" (cnr-patch's default; --no-nav-pools leaves it out and keeps every bot match on map 33).
//
// Device switches (files in the app's files dir, checked at each Match press):
//   cnr_no_mapsel        H, P (its room-list state aside) and the guard do nothing from then on (AIMapId is no longer written). AIMapId is a
//                        static that keeps the last pick, so full stock behaviour ({33, 1}) needs an app restart;
//   cnr_mapsel_multi     no session lock: a new map may be picked for every match (device test iii);
//   cnr_nav_lock         (read once at the start) no nav swap and the session lock on, whatever cnr_mapsel_multi says;
//   cnr_nav_slot2        (read once at the start) the swap uses only the NavMeshData slot-2 route (device test);
//   cnr_mapsel_force     text file with a map id: use it for every pool mode if its nav assets exist (device tests).
// Only N calls game code (engine functions and one managed icall wrapper, after its checks; see mapsel_nav.c); every
// other game read goes through safe_read and every write through safe_write32 / 8. Files written: the recent rooms
// (files/cnr_recent_rooms, format in mapsel_pure.h) and the swap state for the status page (files/cnr_nav_state).
#include <time.h>
#include "mapsel_apk.h"

// Both RVAs are .got slots (R_AARCH64_RELATIVE): each holds the ADDRESS of an il2cpp metadata variable, and that
// variable holds the Il2CppClass* / MethodInfo* once resolved (an odd token before). The game reads them with two
// loads (MatchingJoinRoom 0x3FABFFC: ldr x20,[slot]; ldr x0,[x20]); so does ms_got_var.
#define MS_LOBBYMATCHCTRL_KLASS_RVA 0x72FA1F8ULL   // .got -> variable -> LobbyMatchCtrl klass (static AIMapId at static_fields+8)
#define MS_CREATEROOM_INST_MI_RVA   0x7300818ULL   // .got -> variable -> MethodInfo of the Singleton get_Instance PressMathingButton uses
#define MS_LOBBYMATCH_INST_MI_RVA   0x73007C0ULL   // .got -> variable -> MethodInfo of Singleton<LobbyMatchCtrl>.get_Instance
                                                   // (MatchingGame 0x43FE9E8 and OnConnectedToMaster 0x315E588 load it)
#ifndef MS_FILES
#define MS_FILES "/data/data/" MS_PKG "/files/"   // the host tests point it at a scratch dir
#endif
#define MS_MARKER_OFF   MS_FILES "cnr_no_mapsel"
#define MS_MARKER_MULTI MS_FILES "cnr_mapsel_multi"
#define MS_FORCE_FILE   MS_FILES "cnr_mapsel_force"
#define MS_RECENT_FILE  MS_FILES "cnr_recent_rooms"
#define MS_MARKER_NO_HNS MS_FILES "cnr_no_hns"   // = trace_targets.h CNR_MARKER_NO_HNS (boot.c's g_no_hns: present at the start)

static uint64_t g_ms_ready = MS_STOCK_READY;          // pickable maps
static uint64_t g_ms_loadable = MS_STOCK_LOADABLE;    // maps whose nav assets exist (guard)
static int g_ms_marker_state;                         // 0 not read, 1 read (valid or not), 2 base.apk not found yet
static int g_ms_session_map;                          // last map LoadNavMeshScenes loaded in this app session
static int g_ms_botless;                              // this battle runs without nav/bots (guard fired)
static int g_ms_botless_next;                         // H: the next LoadNavMeshScenes must take the bot-less path
static int g_ms_off_seen;                             // cnr_no_mapsel already logged
static int g_ms_pending;                              // create-room selection
static int64_t g_ms_pending_ms;
static uint32_t g_ms_rng;
static int g_ms_last_pick, g_ms_last_src = -1;        // the last H pick (the room list's join line reads it)
static int g_ms_room_mode = -1;                       // mode of the last LobbyManager::CreateRoom (recent rooms)
static int64_t g_ms_room_ms;
static ms_recent_t g_ms_recent;                       // recent rooms, newest first (main thread only)
static int g_ms_recent_loaded;
static int g_ms_rooms_on;                             // the room list is on (boot.c: no files/cnr_no_rooms); P's room state

extern char cnr_ret_stub[];
#if defined(__aarch64__)
__asm__(".text\n.balign 4\n.globl cnr_ret_stub\n.hidden cnr_ret_stub\n.type cnr_ret_stub,%function\n"
        "cnr_ret_stub:\n    ret\n.size cnr_ret_stub, .-cnr_ret_stub\n");
#endif

#include "mapsel_nav.c"   // the per-battle nav-mesh swap (AddNavMeshData handler, libunity resolution, session lock)

static int64_t ms_now_ms(void) {
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return (int64_t)ts.tv_sec * 1000 + ts.tv_nsec / 1000000;
}
static uint32_t ms_rand(void) {   // xorshift32 seeded from the clock on first use
    uint32_t x = __atomic_load_n(&g_ms_rng, __ATOMIC_RELAXED);
    if (!x) { struct timespec ts; clock_gettime(CLOCK_MONOTONIC, &ts); x = (uint32_t)ts.tv_nsec ^ (uint32_t)ts.tv_sec * 2654435761u; if (!x) x = 1; }
    x ^= x << 13; x ^= x >> 17; x ^= x << 5;
    __atomic_store_n(&g_ms_rng, x, __ATOMIC_RELAXED);
    return x;
}
static int safe_write32(uintptr_t addr, int32_t v) {
    if (addr < 0x10000) return -1;
    struct iovec local = { &v, 4 }, remote = { (void *)addr, 4 };
    return process_vm_writev(getpid(), &local, 1, &remote, 1, 0) == 4 ? 0 : -1;
}
static int safe_write8(uintptr_t addr, uint8_t v) {
    if (addr < 0x10000) return -1;
    struct iovec local = { &v, 1 }, remote = { (void *)addr, 1 };
    return process_vm_writev(getpid(), &local, 1, &remote, 1, 0) == 1 ? 0 : -1;
}
static int safe_ptr(uintptr_t addr, uintptr_t *out) { *out = 0; return safe_read(addr, out, 8) || *out < 0x10000 ? -1 : 0; }
// 1 when the object's class is <ns>.<name> (Il2CppClass: name +0x10, namespaze +0x18).
static int ms_class_is(uintptr_t obj, const char *ns, const char *name) {
    uintptr_t k = 0, np = 0, nsp = 0;
    char a[40], b[24];
    if (safe_ptr(obj, &k) || safe_ptr(k + 0x10, &np) || safe_ptr(k + 0x18, &nsp)) return 0;
    if (safe_read(np, a, sizeof a) || safe_read(nsp, b, sizeof b)) return 0;
    a[sizeof a - 1] = 0; b[sizeof b - 1] = 0;
    return strcmp(a, name) == 0 && strcmp(b, ns) == 0;
}

// base.apk of this install: the mapping the framework keeps open (this package's folder only: WebView and other
// packages' base.apk files are mapped too), else next to our own library.
static int ms_find_base_apk(char *out, size_t cap) {
    FILE *f = fopen("/proc/self/maps", "re");
    if (f) {
        char line[512];
        while (fgets(line, sizeof line, f)) {
            char *p = ms_maps_line_base_apk(line);
            size_t n = p ? strlen(p) : 0;
            if (p && n < cap) { memcpy(out, p, n + 1); fclose(f); return 0; }
        }
        fclose(f);
    }
    Dl_info di;
    if (!dladdr((void *)ms_find_base_apk, &di) || !di.dli_fname) return -1;
    char dir[512];
    snprintf(dir, sizeof dir, "%s", di.dli_fname);
    char *cut = strstr(dir, ".apk!/");
    if (cut) { *cut = 0; cut = strrchr(dir, '/'); }      // .../split_config.arm64_v8a.apk!/lib/... -> its folder
    else cut = strstr(dir, "/lib/");                      // .../lib/arm64/libcnrboot.so (extracted libs)
    if (!cut) return -1;
    *cut = 0;
    if ((size_t)snprintf(out, cap, "%s/base.apk", dir) >= cap) return -1;
    return access(out, R_OK) == 0 ? 0 : -1;
}

static void mapsel_load_marker(void) {
    char apk[512];
    if (ms_find_base_apk(apk, sizeof apk) != 0) {
        if (g_ms_marker_state == 0) LOGW("mapsel: base.apk not found yet; stock map selection {33} until it is");
        __atomic_store_n(&g_ms_marker_state, 2, __ATOMIC_RELEASE);
        return;
    }
    ms_marker_t m;
    int detail = 0, rc = ms_apk_read_marker(apk, &m, &detail);
    if (rc == MS_APK_OK) {
        __atomic_store_n(&g_ms_ready, m.pools ? m.maps : MS_STOCK_READY, __ATOMIC_RELAXED);
        __atomic_store_n(&g_ms_loadable, m.maps | MS_STOCK_LOADABLE, __ATOMIC_RELAXED);
        char s[256];
        LOGI("mapsel: nav marker ok in %s: %d maps nav-ready %s; pools %s; bundle %s (%llu B); catalog crc %08x", apk,
             ms_popcount(m.maps), ms_mask_str("", m.maps, s, sizeof s),
             m.pools ? "on" : "off (stock map 33; cnr_mapsel_force can load the others)", m.bundle,
             (unsigned long long)m.bundle_size, m.catalog_crc);
    } else {
        LOGW("mapsel: %s: %s%s%s -> stock map selection {33}", apk, MS_APK_WHY[rc], rc == MS_APK_MISMATCH ? ": " : "",
             rc == MS_APK_MISMATCH ? MS_MK_WHY[detail] : "");
    }
    __atomic_store_n(&g_ms_marker_state, 1, __ATOMIC_RELEASE);
}

static int ms_read_force(void) {
    int fd = open(MS_FORCE_FILE, O_RDONLY | O_CLOEXEC);
    if (fd < 0) return 0;
    char b[8] = { 0 };
    ssize_t n = read(fd, b, sizeof b - 1);
    close(fd);
    int v = 0;
    for (ssize_t i = 0; i < n && b[i] >= '0' && b[i] <= '9'; i++) v = v * 10 + (b[i] - '0');
    return v >= 1 && v <= MS_MAX_MAP ? v : 0;
}

// The metadata variable a .got slot points at (Il2CppClass* or MethodInfo*), or 0 while unresolved.
static uintptr_t ms_got_var(uint64_t rva) {
    uintptr_t slotp = 0, v = 0;
    if (safe_ptr(g_il2cpp_base + rva, &slotp) || safe_read(slotp, &v, 8) || !ms_resolved_ptr(v)) return 0;
    return v;
}
// LobbyMatchCtrl klass, if its metadata variable is resolved and the class initialised.
static uintptr_t ms_lobbymatchctrl_klass(void) {
    uintptr_t k = ms_got_var(MS_LOBBYMATCHCTRL_KLASS_RVA); uint32_t cctor = 0;
    if (!k || safe_read(k + 0xE0, &cctor, 4) || !cctor) return 0;
    return k;
}

// The create-room / room-list selection for the next H (valid MS_PENDING_TTL_MS).
static void ms_set_pending(int map) {
    g_ms_pending_ms = ms_now_ms();
    __atomic_store_n(&g_ms_pending, map, __ATOMIC_RELEASE);
}
// The instance a Singleton<T>.get_Instance MethodInfo (.got slot) would return, read from memory along get_Instance's own
// path (0x50487C0: mi+0x20 declaring class -> +0xC0 rgctx -> [2] -> class with the instance at statics+0), or 0 while
// any step is unresolved, uninitialised or null. No managed call.
static uintptr_t ms_singleton(uint64_t mi_got_rva) {
    uintptr_t mi = 0, g = 0, rg = 0, k = 0, st = 0, inst = 0;
    uint8_t flags = 0; uint32_t cctor = 0;
    if (!(mi = ms_got_var(mi_got_rva)) || safe_ptr(mi + 0x20, &g) || safe_ptr(g + 0xC0, &rg) || safe_ptr(rg + 0x10, &k) ||
        safe_read(k + 0x135, &flags, 1) || !(flags & 1) || safe_read(k + 0xE0, &cctor, 4) || !cctor ||
        safe_ptr(k + 0xB8, &st) || safe_ptr(st, &inst))
        return 0;
    return inst;
}

// Recent rooms (format and rules in mapsel_pure.h): read once, on first use; written atomically (temp file + rename).
static void ms_recent_load(void) {
    if (g_ms_recent_loaded) return;
    g_ms_recent_loaded = 1;
    char buf[512];
    int fd = open(MS_RECENT_FILE, O_RDONLY | O_CLOEXEC), n = 0;
    if (fd >= 0) { ssize_t r = read(fd, buf, sizeof buf); n = r > 0 ? (int)r : 0; close(fd); }
    ms_recent_parse(buf, n, &g_ms_recent);
}
static void ms_recent_save(void) {
    char buf[256];
    int n = ms_recent_format(&g_ms_recent, buf, sizeof buf);
    if (n < 0) return;
    int fd = open(MS_RECENT_FILE ".tmp", O_WRONLY | O_CREAT | O_TRUNC | O_CLOEXEC, 0600);
    if (fd < 0) { LOGW("mapsel: recent rooms not saved (open errno=%d)", errno); return; }
    int ok = write(fd, buf, (size_t)n) == n;
    ok = close(fd) == 0 && ok;
    if (!ok || rename(MS_RECENT_FILE ".tmp", MS_RECENT_FILE) != 0) { LOGW("mapsel: recent rooms not saved (errno=%d)", errno); unlink(MS_RECENT_FILE ".tmp"); }
}
// G calls this with the map it loads: the mode of the CreateRoom just before (at most 2 min old) and that map become the
// newest recent room.
static void ms_recent_battle(int map) {
    int mode = __atomic_exchange_n(&g_ms_room_mode, -1, __ATOMIC_RELAXED);
    if (mode < 0 || ms_now_ms() - g_ms_room_ms > 120000 || !ms_browser_mode(mode) || map < 1 || map > MS_MAX_MAP) return;
    ms_recent_load();
    ms_recent_push(&g_ms_recent, mode, map);
    ms_recent_save();
}

// files/cnr_no_hns (hide and seek off; boot.c read it at the start, and it is checked again here so a marker made later
// also counts): mode 7 then has no map pool of its own and plays the stock map 33 (S4 review R4).
static int ms_no_hns(void) { return g_no_hns || access(MS_MARKER_NO_HNS, F_OK) == 0; }

// H: MatchingJoinRoom(LobbyMatchCtrl* x0, GameMode w1, bool w2, MethodInfo* x3).
static uintptr_t ms_h_join(uintptr_t a0, uintptr_t a1, uintptr_t a2, uintptr_t a3, uintptr_t a4) {
    (void)a2; (void)a3; (void)a4;
    g_ms_last_pick = 0; g_ms_last_src = -1;
    if (access(MS_MARKER_OFF, F_OK) == 0) {
        __atomic_store_n(&g_ms_botless_next, 0, __ATOMIC_RELAXED);
        if (!__atomic_exchange_n(&g_ms_off_seen, 1, __ATOMIC_RELAXED))
            LOGW("mapsel: off by marker %s; AIMapId and mode no longer written (AIMapId keeps its last value until the app restarts)", MS_MARKER_OFF);
        return 0;
    }
    __atomic_store_n(&g_ms_off_seen, 0, __ATOMIC_RELAXED);
    __atomic_store_n(&g_ms_botless_next, 0, __ATOMIC_RELAXED);   // set again below only by a pick that needs it
    if (__atomic_load_n(&g_ms_marker_state, __ATOMIC_ACQUIRE) != 1) mapsel_load_marker();   // boot read missed base.apk
    int mode = (int)(uint32_t)a1;
    uintptr_t k = ms_lobbymatchctrl_klass(), ok = 0;
    if (!k) { LOGW("mapsel: mode=%d skipped: LobbyMatchCtrl class not resolved or not initialised", mode); return 0; }
    if (safe_read(a0, &ok, 8) || ok != k) { LOGW("mapsel: mode=%d skipped: x0 %p is not a LobbyMatchCtrl", mode, (void *)a0); return 0; }
    if (mode < 0 || mode > 63) { LOGW("mapsel: mode=%d out of range; skipped", mode); return 0; }
    int32_t tag_was = -1;
    safe_read(a0 + 0x10, &tag_was, 4);
    if (ms_writes_tag(mode) && tag_was != mode && safe_write32(a0 + 0x10, mode) != 0) LOGW("mapsel: mode=%d: mSearchGameModeTag write failed", mode);

    int64_t now = ms_now_ms();
    int pending = __atomic_exchange_n(&g_ms_pending, 0, __ATOMIC_ACQ_REL);   // consumed by this Match, used or not
    if (!ms_pending_valid(pending, g_ms_pending_ms, now)) pending = 0;
    ms_in_t in = {
        .mode = mode, .ready = __atomic_load_n(&g_ms_ready, __ATOMIC_RELAXED),
        .loadable = __atomic_load_n(&g_ms_loadable, __ATOMIC_RELAXED), .pending = pending,
        .session_map = __atomic_load_n(&g_ms_session_map, __ATOMIC_RELAXED),
        .session_lock = ms_session_lock_now(), .force = ms_read_force(), .rnd = ms_rand(),
        .no_hns = ms_no_hns(),
    };
    ms_out_t o = ms_pick(&in);
    g_ms_last_pick = o.map; g_ms_last_src = o.src;
    __atomic_store_n(&g_ms_botless_next, o.botless, __ATOMIC_RELAXED);   // every Match decides afresh
    const ms_mode_t *md = ms_mode(mode);
    char ps[200];
    ms_mask_str(md ? md->name : "none", md && md->policy == MS_POOL ? ms_mode_pool(&in, md) & in.ready : 0, ps, sizeof ps);
    uintptr_t st = 0, arr = 0; uint32_t len = 0;
    if (safe_ptr(k + 0xB8, &st) || safe_ptr(st + 8, &arr) || safe_read(arr + 0x18, &len, 4) || len < 2) {
        __atomic_store_n(&g_ms_botless_next, 0, __ATOMIC_RELAXED);
        LOGW("mapsel: mode=%d pick=%d NOT written: AIMapId not readable (len %u)", mode, o.map, len);
        return 0;
    }
    int32_t was0 = -1, was1 = -1;
    safe_read(arr + 0x20, &was0, 4); safe_read(arr + 0x24, &was1, 4);
    if (o.src == MS_SRC_KEEP && was0 == o.map) {   // KEEP: slot 0 (the one read offline) already right: untouched
        LOGI("mapsel: mode=%d pool=- pick=%d src=keep tag_was=%d aimap={%d,%d} unchanged (no pool for this mode)%s", mode, o.map,
             tag_was, was0, was1, o.botless ? " botless=hns-session (an HnS map is the session map: restart the game for a match with bots)" : "");
        return 0;
    }
    if (safe_write32(arr + 0x20, o.map) || safe_write32(arr + 0x24, o.map)) {
        __atomic_store_n(&g_ms_botless_next, 0, __ATOMIC_RELAXED);
        LOGW("mapsel: mode=%d pick=%d NOT written: AIMapId write failed", mode, o.map);
        return 0;
    }
    LOGI("mapsel: mode=%d pool=%s pick=%d src=%s tag_was=%d cand=%d aimap_was={%d,%d} session=%d pending=%d force=%d%s%s%s%s",
         mode, md ? ps : "-", o.map, MS_SRC_NAME[o.src], tag_was, o.candidates, was0, was1, in.session_map, pending, in.force,
         in.session_lock ? "" : nav_state() == NAV_READY ? " lock=off (nav swap)" : " lock=off", o.warn_noobj ? " warn=no-objective-ai" : "", in.no_hns && mode == 7 ? " hns=off" : "",
         !o.botless ? "" : ms_has(MS_POOL_HNS, in.session_map) ? " botless=hns-session (an HnS map is the session map: restart the game "
         "for a match with bots)" : " botless=session-map-unsafe-for-mode");
    return 0;
}

// P, room list on (embROOM1 review fix): the create-room path (its Match button, and Create redirected to it) reaches
// MatchingJoinRoom through RandomMatchRoom (0x43F8628; HnS through the 0x3FAB58C redirect) and neither stores
// LobbyMatchCtrl.mSearchGameModeTag (+0x10), the mode OnConnectedToMaster passes to CreateRoom (0x315E5A0). The room list
// is opened after LobbyMatchWindow::OnDisable set it to 2 (0x43FEDA4) and LobbyMatchCtrl::Exit cleared the static
// IsMatch and IsClickQuickStart (+0x34; 0x3FAB3E4/E8). ms_h_join writes the tag only for ms_writes_tag modes, so Hide and
// Seek, Peace and Parkour would build a Team room, and IsMatch = 0 arms the waiting window's 15 s Disconnect + popup
// branch (LobbyWaitingWindow::Update 0x4408220 -> 0x4408370 -> 0x44083F0). Leave the state the Match button leaves:
// tag = the create-room mode (window mGameModeTag +0x218, the value PressMathingButton passes on), IsClickQuickStart = 1,
// IsMatch = 1, as browser.c's join does. The singleton exists here (the room list's Exit ran on it).
#define MS_CRW_MODE 0x218   // LobbyCreateRoomWindow.mGameModeTag
static void ms_press_room_state(uintptr_t win) {
    int32_t mode = -1, was = -1;
    uintptr_t k = ms_lobbymatchctrl_klass(), inst = ms_singleton(MS_LOBBYMATCH_INST_MI_RVA), ok = 0, st = 0;
    if (!ms_class_is(win, "Game.View", "LobbyCreateRoomWindow") || safe_read(win + MS_CRW_MODE, &mode, 4) || mode < 0 || mode > 63) {
        LOGW("mapsel: create-room Match: x0 %p is not a LobbyCreateRoomWindow with a mode (%d); room mode not written", (void *)win, mode);
        return;
    }
    if (!k || !inst || safe_read(inst, &ok, 8) || ok != k || safe_ptr(k + 0xB8, &st)) {
        LOGW("mapsel: create-room Match mode=%d: LobbyMatchCtrl not available (klass %p inst %p); room mode not written", mode,
             (void *)k, (void *)inst);
        return;
    }
    safe_read(inst + 0x10, &was, 4);
    if (safe_write32(inst + 0x10, mode) || safe_write8(inst + 0x34, 1) || safe_write8(st, 1)) {
        LOGW("mapsel: create-room Match mode=%d: LobbyMatchCtrl writes failed", mode);
        return;
    }
    LOGI("mapsel: create-room Match mode=%d: mSearchGameModeTag %d -> %d, IsMatch = IsClickQuickStart = 1", mode, was, mode);
}

// P: PressMathingButton(LobbyCreateRoomWindow* x0). index = Singleton<...>.Instance.mCurCustomIndex, read from memory
// along get_Instance's own path (mm_maps correction 9).
static uintptr_t ms_h_press(uintptr_t a0, uintptr_t a1, uintptr_t a2, uintptr_t a3, uintptr_t a4) {
    (void)a1; (void)a2; (void)a3; (void)a4;
    if (__atomic_load_n(&g_ms_rooms_on, __ATOMIC_RELAXED)) ms_press_room_state(a0);   // room list switch, not cnr_no_mapsel
    if (access(MS_MARKER_OFF, F_OK) == 0) return 0;
    uintptr_t inst = ms_singleton(MS_CREATEROOM_INST_MI_RVA);
    int32_t index = -1;
    if (!inst || safe_read(inst + 0x28, &index, 4)) {
        LOGW("mapsel: create-room selection not readable; the next Match uses the pool");
        return 0;
    }
    int map = index + 1;
    if (map < 1 || map > MS_MAX_MAP) { LOGI("mapsel: create-room selection index=%d is not a system map; ignored", index); return 0; }
    ms_set_pending(map);
    LOGI("mapsel: create-room selection index=%d -> pending map %d", index, map);
    return 0;
}

// G: LoadNavMeshScenes(NetworkLogic* x0, int map w1).
static uintptr_t ms_h_navload(uintptr_t a0, uintptr_t a1, uintptr_t a2, uintptr_t a3, uintptr_t a4) {
    (void)a0; (void)a2; (void)a3; (void)a4;
    int map = (int)(uint32_t)a1;
    g_nav_cur_map = map;     // for the AddNavMeshData handler (mapsel_nav.c), which runs inside this method
    nav_retry_install();     // once per run, if libunity.so was not loaded at the start
    if (access(MS_MARKER_OFF, F_OK) == 0) return 0;
    uint64_t loadable = __atomic_load_n(&g_ms_loadable, __ATOMIC_RELAXED);
    ms_recent_battle(map);   // the room list's recent rooms: this battle's mode and map
    if (__atomic_exchange_n(&g_ms_botless_next, 0, __ATOMIC_RELAXED)) {
        __atomic_store_n(&g_ms_botless, 1, __ATOMIC_RELAXED);
        LOGW("mapsel: LoadNavMeshScenes map=%d -> bot-less battle: this session's map is not safe for the mode and a second "
             "navmesh is not loaded (cnr_mapsel_multi allows one)", map);
        return (uintptr_t)cnr_ret_stub;
    }
    if (ms_guard_allows(map, loadable)) {
        __atomic_store_n(&g_ms_botless, 0, __ATOMIC_RELAXED);
        if (map >= 1 && map <= MS_MAX_MAP) {
            int prev = __atomic_exchange_n(&g_ms_session_map, map, __ATOMIC_RELAXED);
            int swap = nav_state() == NAV_READY;
            LOGI("mapsel: LoadNavMeshScenes map=%d nav=yes session_prev=%d%s", map, prev,
                 swap ? " (nav swap: AddNavMeshData removes the previous map's surface first)"
                 : prev && prev != map ? " (second nav map this session: meshes may overlap)" : "");
        } else {
            LOGI("mapsel: LoadNavMeshScenes map=%d not a system map; stock path", map);
        }
        return 0;
    }
    __atomic_store_n(&g_ms_botless, 1, __ATOMIC_RELAXED);
    LOGW("mapsel: LoadNavMeshScenes map=%d nav=no -> bot-less battle (LoadNavMeshScenes and InitAllAIPlayer skipped)", map);
    return (uintptr_t)cnr_ret_stub;
}

// G2: InitAllAIPlayer(NetworkLogic* x0): skipped for the rest of a bot-less battle.
static uintptr_t ms_h_initai(uintptr_t a0, uintptr_t a1, uintptr_t a2, uintptr_t a3, uintptr_t a4) {
    (void)a0; (void)a1; (void)a2; (void)a3; (void)a4;
    if (!__atomic_load_n(&g_ms_botless, __ATOMIC_RELAXED)) return 0;
    LOGI("mapsel: InitAllAIPlayer skipped (bot-less battle)");
    return (uintptr_t)cnr_ret_stub;
}

// LobbyManager::CreateRoom(this, w1, x2, x3, w4 = mode, ...): the mode the room is created with.
static uintptr_t ms_h_createroom(uintptr_t a0, uintptr_t a1, uintptr_t a2, uintptr_t a3, uintptr_t a4) {
    (void)a0; (void)a2; (void)a3;
    LOGI("mapsel: CreateRoom w1=%d mode(w4)=%d", (int)(uint32_t)a1, (int)(uint32_t)a4);
    g_ms_room_ms = ms_now_ms();
    __atomic_store_n(&g_ms_room_mode, (int)(uint32_t)a4, __ATOMIC_RELAXED);
    return 0;
}

// A new battle (NetworkLogic::Start): the bot-less flag belongs to the previous one.
static void mapsel_battle_start(void) { __atomic_store_n(&g_ms_botless, 0, __ATOMIC_RELAXED); }
