// Host test of the device handlers in mapsel.c (and mapsel_nav.c's nav swap on fake engine functions: a fake
// NavMeshManager whose surface vector has the real layout, a fake UnloadData that compacts it, a fake NavMeshData slot 2
// and a fake AddNavMeshDataInternal that appends a record with an increasing id) (navmesh loader step, design A9 "handler guards"): mapsel.c is compiled
// unchanged on the build host against a fake libil2cpp image (an anonymous mapping holding the .got slots, each pointing
// at a metadata variable that holds the klass / MethodInfo, as in the real library) and fake
// il2cpp objects, and its handlers are called the way cnr_trace_log calls them. Reads and writes go through the same
// process_vm_readv/writev path as on the device. Run by build-boot.sh; no NDK, no game.
#define _GNU_SOURCE
#include <dlfcn.h>
#include <errno.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <fcntl.h>
#include <sys/mman.h>
#include <sys/stat.h>
#include <sys/uio.h>
#include <unistd.h>

#define LOGI(...) (printf("  I " __VA_ARGS__), printf("\n"))
#define LOGW(...) (printf("  W " __VA_ARGS__), printf("\n"))
static uintptr_t g_il2cpp_base;
static int safe_read(uintptr_t addr, void *out, size_t len) {   // same as boot.c
    if (addr < 0x10000) return -1;
    struct iovec local = { out, len }, remote = { (void *)addr, len };
    return process_vm_readv(getpid(), &local, 1, &remote, 1, 0) == (ssize_t)len ? 0 : -1;
}
#if !defined(__aarch64__)
char cnr_ret_stub[4];   // the device build defines it in asm (a single `ret`)
#endif
static int g_no_hns;   // boot.c's files/cnr_no_hns at the start (hide and seek off)
static int g_diag;     // boot.c's files/cnr_diag at the start (the nav swap's dtNavMesh witness)
#define MS_FILES "mapsel_hosttest_files/"   // relative to the scratch dir main() changes into
#include "mapsel.c"

static int g_bad;
#define CHECK(cond, ...) do { if (!(cond)) { printf("FAIL %s:%d: ", __FILE__, __LINE__); printf(__VA_ARGS__); printf("\n"); g_bad = 1; } } while (0)

// fake il2cpp world
static uint8_t klass[0x200], statics[0x40], arr[0x30], inst[0x40], other_klass[0x200];
static uint8_t mi[0x40], gen[0x100], rgc[0x40], cr_klass[0x200], cr_statics[0x10], cr_inst[0x40];
static uintptr_t klass_var, mi_var;   // the il2cpp metadata variables the two .got slots point at
static void p64(void *at, const void *v) { uintptr_t x = (uintptr_t)v; memcpy(at, &x, 8); }
static void i32(void *at, int32_t v) { memcpy(at, &v, 4); }
static int32_t g32(const void *at) { int32_t v; memcpy(&v, at, 4); return v; }

static void reset(void) {
    memset(klass, 0, sizeof klass); memset(statics, 0, sizeof statics); memset(arr, 0, sizeof arr); memset(inst, 0, sizeof inst);
    p64((void *)(g_il2cpp_base + MS_LOBBYMATCHCTRL_KLASS_RVA), &klass_var);   // .got slot -> variable
    klass_var = (uintptr_t)klass;                                            // variable -> klass (resolved)
    i32(klass + 0xE0, 1);               // cctor done
    p64(klass + 0xB8, statics);         // static fields
    p64(statics + 8, arr);              // AIMapId
    i32(arr + 0x18, 2); i32(arr + 0x20, 33); i32(arr + 0x24, 1);   // the .cctor's {33, 1}
    p64(inst, klass);                   // LobbyMatchCtrl instance
    i32(inst + 0x10, 2);                // mSearchGameModeTag
    g_ms_ready = MS_STOCK_READY; g_ms_loadable = MS_STOCK_LOADABLE; g_ms_marker_state = 1;
    g_ms_session_map = 0; g_ms_botless = 0; g_ms_botless_next = 0; g_ms_off_seen = 0; g_ms_pending = 0; g_ms_pending_ms = 0;
}
static void join(int mode) { ms_h_join((uintptr_t)inst, (uintptr_t)(uint32_t)mode, 0, 0, 0); }
#define AIM(a, b) (g32(arr + 0x20) == (a) && g32(arr + 0x24) == (b))

// ---- embNAV2: the nav swap on fake engine functions ---------------------------------------------------------------
static uint8_t f_mgr[0x200], f_vec[NAV_MAX_RECORDS * NAV_REC_STRIDE], f_dt[0x80], f_dtvec[NAV_MAX_RECORDS * NAV_DT_STRIDE];
static uint8_t f_vtbl[0x40], f_badvtbl[0x40], f_tiles[0x30 * 64];
#define NMAPS 6
static uint8_t f_nat[NMAPS][0x100], f_wrap[NMAPS][0x20];   // native NavMeshData objects and their managed wrappers
static int f_n, f_next_id, f_unload_works, f_slot2_works, f_unload_calls, f_slot2_calls, f_add_calls;
static int f_add_hides, f_add_corrupts;   // the add's surface is not in the re-read table / the table is unreadable after it
static int f_no_crumb;                    // engine calls made while files/cnr_nav_inflight was missing (must stay 0)
static void f_crumb(void) { if (access(MS_NAV_INFLIGHT, F_OK) != 0) f_no_crumb++; }
static void f_sync(void) {   // vector end and the dtNavMesh mirror follow the record count
    p64(f_mgr + NAV_MGR_BEGIN, f_vec); p64(f_mgr + NAV_MGR_END, f_vec + (size_t)f_n * NAV_REC_STRIDE);
    p64(f_mgr + NAV_MGR_DT, f_dt); p64(f_dt + NAV_DT_BEGIN, f_dtvec); p64(f_dt + NAV_DT_END, f_dtvec + (size_t)f_n * NAV_DT_STRIDE);
}
static int32_t f_id(int i) { return g32(f_vec + (size_t)i * NAV_REC_STRIDE); }
static uintptr_t f_data(int i) { uintptr_t d; memcpy(&d, f_vec + (size_t)i * NAV_REC_STRIDE + NAV_REC_DATA, 8); return d; }
static void f_del(int i) {
    memmove(f_vec + (size_t)i * NAV_REC_STRIDE, f_vec + (size_t)(i + 1) * NAV_REC_STRIDE, (size_t)(f_n - i - 1) * NAV_REC_STRIDE);
    f_n--; f_sync();
}
static void f_append(int32_t id, uintptr_t native, uint64_t tiles) {
    uint8_t *r = f_vec + (size_t)f_n * NAV_REC_STRIDE;
    memset(r, 0, NAV_REC_STRIDE);
    memcpy(r + NAV_REC_ID, &id, 4); memcpy(r + NAV_REC_DATA, &native, 8); memcpy(r + NAV_REC_TILES, &tiles, 8);
    f_n++; f_sync();
}
static void *f_getmgr(void) { return f_mgr; }
static void f_unload(void *mgr, int32_t id) {
    f_unload_calls++; f_crumb();
    if (mgr != f_mgr || !f_unload_works) return;
    for (int i = 0; i < f_n; i++) if (f_id(i) == id) { f_del(i); return; }   // a missing id is a no-op, as in the engine
}
static void f_cleanup(void *native) {
    f_slot2_calls++; f_crumb();
    if (!f_slot2_works) return;
    for (int i = f_n - 1; i >= 0; i--) if (f_data(i) == (uintptr_t)native) f_del(i);   // PurgeData: by data pointer
}
static int32_t f_addnav(void *data, const void *mi) {
    uintptr_t native = 0;
    f_add_calls++; f_crumb();
    CHECK(mi == 0, "AddNavMeshDataInternal called with a MethodInfo");
    memcpy(&native, (uint8_t *)data + NAV_WRAPPER_PTR, 8);
    f_next_id++;
    if (!f_add_hides) f_append(f_next_id, native, 10 + (uint64_t)f_next_id);
    if (f_add_corrupts) p64(f_mgr + NAV_MGR_END, f_vec + 5);
    return f_next_id;
}
static void nav_world(int state) {   // a fresh app session with the swap in `state`
    memset(f_mgr, 0, sizeof f_mgr); f_n = 0; f_sync();
    f_next_id = 0; f_unload_works = f_slot2_works = 1; f_unload_calls = f_slot2_calls = f_add_calls = 0; f_add_hides = f_add_corrupts = 0;
    for (int i = 0; i < NMAPS; i++) {
        memset(f_nat[i], 0, sizeof f_nat[i]); memset(f_wrap[i], 0, sizeof f_wrap[i]);
        p64(f_nat[i], f_vtbl);
        p64(f_nat[i] + NAV_DATA_TILES_BEGIN, f_tiles); p64(f_nat[i] + NAV_DATA_TILES_END, f_tiles + 0x30 * (size_t)(4 + i));
        p64(f_wrap[i] + NAV_WRAPPER_PTR, f_nat[i]);
    }
    g_nav_eng.getmgr = f_getmgr; g_nav_eng.unload = f_unload; g_nav_eng.cleanup = f_cleanup; g_nav_eng.addnav = f_addnav;
    g_nav_eng.vptr = (uintptr_t)f_vtbl;
    g_nav_nrec = 0; g_nav_slot2 = 0; g_nav_force_lock = 0; g_ms_botless_next = 0;
    g_nav_hook = g_nav_verified = state == NAV_READY;   // READY = libunity verified and the AddNavMeshData hook installed
    nav_set_state(state, "host test");
}
// One battle: LoadNavMeshScenes(map), then (unless it took the bot-less path) AddNavMeshData(wrapper), as the game does.
static uintptr_t battle(int map, int w) {
    mapsel_battle_start();
    if (ms_h_navload(0, (uintptr_t)map, 0, 0, 0)) return 1;   // bot-less: LoadNavMeshScenes skipped, no add
    uintptr_t r = ms_h_addnav(w < 0 ? 0 : (uintptr_t)f_wrap[w], 0, 0, 0, 0);
    CHECK(access(MS_NAV_INFLIGHT, F_OK) != 0, "map %d: the crash breadcrumb is still there after the handler returned", map);
    return r;
}
static int only(int32_t id, int w) { return f_n == 1 && f_id(0) == id && f_data(0) == (uintptr_t)f_nat[w] && g_nav_nrec == 1 && g_nav_rec[0].id == id; }
static void touch(const char *f) { int fd = open(f, O_WRONLY | O_CREAT, 0600); if (fd >= 0) close(fd); }
static int state_file_has(const char *what) {
    char b[256] = { 0 };
    int fd = open(MS_NAV_STATE_FILE, O_RDONLY);
    if (fd < 0) return 0;
    ssize_t n = read(fd, b, sizeof b - 1); close(fd);
    char pid[32]; snprintf(pid, sizeof pid, "pid %d\n", (int)getpid());
    return n > 0 && strstr(b, pid) == b && strstr(b, what) != 0;
}

static void test_nav_swap(void) {
    uintptr_t stub = (uintptr_t)cnr_ret_stub;
    printf("nav swap: resolution on the host (no libunity.so) -> off, old rule; retried once at the first battle\n");
    reset(); g_nav_state = NAV_UNKNOWN;
    mapsel_nav_install();
    CHECK(g_nav_state == NAV_OFF && g_nav_notfound && strstr(g_nav_why, "libunity.so not loaded"), "host: %s", g_nav_why);
    CHECK(state_file_has("state off\nwhy libunity.so not loaded"), "state file (off)");
    CHECK(ms_session_lock_now() == 1, "off: the session lock is on");
    g_ms_loadable = ~0ULL; g_ms_ready = ~0ULL;
    CHECK(ms_h_navload(0, 32, 0, 0, 0) == 0 && g_nav_retried == 1 && g_nav_state == NAV_OFF, "retried once at the first battle");
    CHECK(ms_h_addnav((uintptr_t)f_wrap[0], 0, 0, 0, 0) == 0, "off: stock add");

    printf("nav swap: 32 -> 3 -> 55 -> 32 -> 33 -> 32 -> 32 with a working UnloadData; no session lock, no bot-less HnS session\n");
    reset(); g_ms_ready = ~0ULL; g_ms_loadable = ~0ULL; nav_world(NAV_READY);
    CHECK(ms_session_lock_now() == 0, "ready: no session lock");
    join(7);
    CHECK(AIM(32, 32) && g_ms_botless_next == 0, "HnS on 32");
    CHECK(battle(32, 0) == stub && only(1, 0) && g_ms_session_map == 32 && f_add_calls == 1 && f_unload_calls == 0, "32 added as id 1");
    ms_set_pending(3); join(2);
    CHECK(AIM(3, 3) && g_ms_botless_next == 0, "Team on 3 after HnS: bots (no botless=hns-session)");
    CHECK(battle(3, 1) == stub && only(2, 1) && f_unload_calls == 1 && g_ms_session_map == 3 && g_ms_botless == 0, "32 removed, 3 added as id 2");
    CHECK(ms_h_initai(0, 0, 0, 0, 0) == 0, "bots created");
    CHECK(battle(55, 2) == stub && only(3, 2) && g_ms_session_map == 55, "55 replaces 3");
    join(4);
    CHECK(AIM(33, 33) && g_ms_botless_next == 0, "KEEP mode after 55: stock 33 with bots (no session map pinning)");
    CHECK(battle(32, 0) == stub && only(4, 0), "32 again: a new id, ids increase");
    CHECK(battle(33, 3) == stub && only(5, 3) && g_ms_session_map == 33, "stock 33");
    CHECK(battle(32, 0) == stub && only(6, 0), "back to 32");
    int adds = f_add_calls, unl = f_unload_calls;
    CHECK(battle(32, 0) == stub && only(6, 0) && f_add_calls == adds && f_unload_calls == unl, "direct repeat: KEEP, nothing added or removed");
    CHECK(g_nav_state == NAV_READY && state_file_has("state ready"), "still ready");

    printf("nav swap: the stock teardown already released the bundle (table empty): plain add, stale id noted\n");
    f_n = 0; f_sync();
    CHECK(battle(3, 1) == stub && only(7, 1), "stale id: add");

    printf("nav swap: null / dead data -> stock method (it throws as before), no state change\n");
    adds = f_add_calls;
    CHECK(battle(5, -1) == 0 && only(7, 1) && f_add_calls == adds, "null data");
    p64(f_wrap[4] + NAV_WRAPPER_PTR, 0);
    CHECK(battle(5, 4) == 0 && only(7, 1) && f_add_calls == adds && g_nav_state == NAV_READY, "dead wrapper (m_CachedPtr 0)");
    CHECK(ms_h_addnav(0x20, 0, 0, 0, 0) == 0 && g_nav_state == NAV_READY, "unreadable wrapper");

    printf("nav swap: UnloadData leaves the surface -> slot 2 removes it; slot 2 too -> bot-less, latched, lock back on the old map\n");
    f_unload_works = 0;
    int s2 = f_slot2_calls;
    CHECK(battle(28, 5) == stub && only(8, 5) && f_slot2_calls == s2 + 1, "slot-2 fallback");
    f_slot2_works = 0;
    adds = f_add_calls;
    CHECK(battle(55, 2) == stub && f_add_calls == adds && g_ms_botless == 1 && g_nav_state == NAV_FAILED, "failure: nothing added, bot-less");
    CHECK(f_n == 1 && f_id(0) == 8 && g_ms_session_map == 28 && g_nav_nrec == 1, "28 still loaded and pinned as the session map");
    CHECK(ms_h_initai(0, 0, 0, 0, 0) == stub, "InitAllAIPlayer skipped in the failed battle");
    CHECK(ms_session_lock_now() == 1 && state_file_has("state failed"), "lock back, state file says failed");
    join(5);
    CHECK(AIM(28, 28), "next pick locked on the map still loaded (28)");
    CHECK(battle(28, 5) == stub && f_add_calls == adds && f_n == 1 && g_ms_botless == 0, "after the failure: same map kept, bots");
    p64(f_wrap[5] + NAV_WRAPPER_PTR, f_nat[0]);   // the bundle was reloaded: same map, another object
    CHECK(battle(28, 5) == stub && f_add_calls == adds && f_n == 1 && g_ms_botless == 1,
          "after the failure: other data while a surface of ours is loaded -> nothing added, bot-less");
    CHECK(battle(55, 2) == stub && f_add_calls == adds && f_n == 1 && g_ms_botless == 1,
          "after the failure: another map without a new pick (AIMapId reused) -> nothing added, bot-less");
    f_n = 0; f_sync();   // our surface went away after all
    CHECK(battle(28, 5) == 0 && g_ms_botless == 0, "after the failure, nothing of ours left: the stock add (the lock keeps the map)");
    nav_world(NAV_READY);
    CHECK(battle(32, 0) == stub, "32");
    f_unload_works = f_slot2_works = 0;
    CHECK(battle(3, 1) == stub && g_nav_state == NAV_FAILED, "failure on 3");
    p64(f_mgr + NAV_MGR_END, f_vec + 5);   // the table turns unreadable
    adds = f_add_calls;
    CHECK(battle(32, 0) == stub && f_add_calls == adds && g_ms_botless == 1, "after the failure, table unreadable with ours recorded: nothing added");

    printf("nav swap: the add's surface missing from the re-read table / the table unreadable after the add\n");
    nav_world(NAV_READY);
    f_add_hides = 1;
    CHECK(battle(32, 0) == stub && f_n == 0 && g_nav_nrec == 1 && g_nav_rec[0].id == 1 && g_nav_state == NAV_READY,
          "id not in the table: recorded by the returned id anyway");
    f_add_hides = 0;
    CHECK(battle(3, 1) == stub && only(2, 1) && g_nav_state == NAV_READY, "next battle: the missing id is stale, plain add");
    f_add_corrupts = 1;
    CHECK(battle(55, 2) == stub && g_nav_state == NAV_FAILED && g_nav_nrec == 1 && g_nav_rec[0].id == 3 && g_ms_session_map == 55 &&
          g_ms_botless == 0 && ms_session_lock_now() == 1 && state_file_has("state failed"),
          "unreadable after the add: recorded, latched FAILED, 55 pinned, bots kept");
    f_add_corrupts = 0; f_sync();
    adds = f_add_calls;
    CHECK(battle(55, 2) == stub && f_add_calls == adds && only(3, 2) && g_ms_botless == 0, "then the same map: kept");
    CHECK(battle(3, 1) == stub && f_add_calls == adds && only(3, 2) && g_ms_botless == 1, "then another map: nothing added, bot-less");

    printf("nav swap: READY needs the AddNavMeshData hook (boot.c install result), in either order\n");
    reset(); g_ms_ready = ~0ULL; g_ms_loadable = ~0ULL;
    nav_world(NAV_UNKNOWN);
    nav_tlock(); nav_verified_locked("libunity test words ok"); nav_tunlock();
    CHECK(g_nav_state == NAV_UNKNOWN && ms_session_lock_now() == 1 && state_file_has("state unknown"), "verified, hook pending: lock on");
    CHECK(ms_h_addnav((uintptr_t)f_wrap[0], 0, 0, 0, 0) == 0 && f_add_calls == 0, "hook pending: stock add");
    mapsel_nav_hook_result(0, "install refused");
    CHECK(g_nav_state == NAV_OFF && strstr(g_nav_why, "AddNavMeshData hook not installed (install refused)") && ms_session_lock_now() == 1,
          "hook refused: off, lock on (%s)", g_nav_why);
    join(7); CHECK(battle(32, 0) == 0, "32 (stock add)"); join(2);
    CHECK(g_ms_botless_next == 1, "hook refused: the old rule (botless=hns-session after an HnS match)");
    nav_world(NAV_UNKNOWN);
    mapsel_nav_hook_result(1, "x");
    CHECK(g_nav_state == NAV_UNKNOWN && ms_session_lock_now() == 1, "hook in, libunity not verified yet: lock on");
    nav_tlock(); nav_verified_locked("libunity test words ok"); nav_tunlock();
    CHECK(g_nav_state == NAV_READY && ms_session_lock_now() == 0 && state_file_has("state ready\nwhy libunity test words ok"), "hook then verified: ready");
    nav_world(NAV_UNKNOWN);
    nav_tlock(); nav_verified_locked("libunity test words ok"); nav_tunlock();
    mapsel_nav_hook_result(1, "x");
    CHECK(g_nav_state == NAV_READY && ms_session_lock_now() == 0 && state_file_has("state ready\nwhy libunity test words ok"), "verified then hook: ready");
    nav_world(NAV_UNKNOWN);
    mapsel_nav_hook_result(0, "first word never matched");
    nav_tlock(); nav_verified_locked("libunity test words ok"); nav_tunlock();
    CHECK(g_nav_state == NAV_OFF && ms_session_lock_now() == 1, "hook never installed, then verified: off, lock on");

    printf("nav swap: HnS failure -> the HnS session rule is back (other modes bot-less, LoadNavMeshScenes skipped, no add)\n");
    reset(); g_ms_ready = ~0ULL; g_ms_loadable = ~0ULL; nav_world(NAV_READY);
    join(7); CHECK(battle(32, 0) == stub && only(1, 0), "32");
    f_unload_works = f_slot2_works = 0;
    CHECK(battle(3, 1) == stub && g_nav_state == NAV_FAILED && g_ms_session_map == 32 && f_n == 1, "failure on 3: 32 still loaded");
    join(2);
    CHECK(g_ms_botless_next == 1, "Team after the failure: bot-less (hns-session) again");
    adds = f_add_calls;
    CHECK(battle(33, 3) == 1 && f_add_calls == adds && g_nav_nrec == 1 && g_nav_rec[0].id == 1, "bot-less battle: no hook call, records unchanged");

    printf("nav swap: files/cnr_nav_slot2 -> UnloadData never called\n");
    reset(); g_ms_ready = ~0ULL; g_ms_loadable = ~0ULL;
    touch(MS_MARKER_NAV_SLOT2); mapsel_nav_install(); unlink(MS_MARKER_NAV_SLOT2);
    CHECK(g_nav_slot2 == 1, "slot2 marker read at the start");
    nav_world(NAV_READY); g_nav_slot2 = 1;
    CHECK(battle(32, 0) == stub && battle(3, 1) == stub && only(2, 1) && f_unload_calls == 0 && f_slot2_calls == 1, "slot 2 only");

    printf("nav swap: the slot-2 vptr check; incoming data that is not a NavMeshData; an unreadable table\n");
    nav_world(NAV_READY);
    CHECK(battle(32, 0) == stub, "32");
    f_unload_works = 0; p64(f_nat[0], f_badvtbl);
    s2 = f_slot2_calls;
    CHECK(battle(3, 1) == stub && f_slot2_calls == s2 && g_nav_state == NAV_FAILED && g_ms_botless == 1, "slot 2 refused on a wrong vptr -> failure");
    nav_world(NAV_READY);
    p64(f_nat[1], f_badvtbl);
    CHECK(battle(3, 1) == 0 && g_nav_state == NAV_FAILED && f_add_calls == 0, "first battle, not a NavMeshData: stock add, latched");
    nav_world(NAV_READY);
    CHECK(battle(32, 0) == stub, "32");
    p64(f_nat[1], f_badvtbl);
    CHECK(battle(3, 1) == stub && g_nav_state == NAV_FAILED && g_ms_botless == 1 && f_n == 1, "not a NavMeshData with ours loaded: failure path");
    nav_world(NAV_READY);
    p64(f_mgr + NAV_MGR_END, f_vec + 5);   // corrupt end
    CHECK(battle(32, 0) == 0 && g_nav_state == NAV_FAILED, "unreadable table, nothing of ours: stock add, latched");
    nav_world(NAV_READY);
    CHECK(battle(32, 0) == stub, "32");
    p64(f_mgr + NAV_MGR_END, f_vec + 5);
    CHECK(battle(3, 1) == stub && g_nav_state == NAV_FAILED && g_ms_botless == 1 && f_unload_calls == 0, "unreadable with ours loaded: failure, nothing touched");
    nav_world(NAV_READY);
    g_nav_eng.getmgr = 0;
    CHECK(battle(32, 0) == 0 && g_nav_state == NAV_FAILED, "no manager: stock add, latched");

    printf("nav swap: start markers cnr_nav_lock (forces the lock, beats cnr_mapsel_multi) and cnr_no_mapsel\n");
    reset(); g_ms_ready = ~0ULL; g_ms_loadable = ~0ULL;
    touch(MS_MARKER_NAV_LOCK); touch(MS_MARKER_MULTI); nav_world(NAV_UNKNOWN); mapsel_nav_install();
    CHECK(g_nav_state == NAV_OFF && g_nav_force_lock && strstr(g_nav_why, "cnr_nav_lock"), "nav_lock: %s", g_nav_why);
    CHECK(ms_session_lock_now() == 1 && ms_h_addnav((uintptr_t)f_wrap[0], 0, 0, 0, 0) == 0, "nav_lock: stock add, lock on");
    join(7); CHECK(ms_h_navload(0, 32, 0, 0, 0) == 0, "32"); join(2);
    CHECK(g_ms_botless_next == 1, "nav_lock: today's behaviour (botless=hns-session after an HnS match)");
    unlink(MS_MARKER_NAV_LOCK);
    nav_world(NAV_UNKNOWN); mapsel_nav_install();
    CHECK(ms_session_lock_now() == 0 && g_nav_state == NAV_OFF, "multi without the swap: no lock (overlap test marker)");
    unlink(MS_MARKER_MULTI);
    touch(MS_MARKER_OFF); nav_world(NAV_UNKNOWN); mapsel_nav_install(); unlink(MS_MARKER_OFF);
    CHECK(g_nav_state == NAV_OFF && strstr(g_nav_why, "cnr_no_mapsel"), "no_mapsel: %s", g_nav_why);
    static nav_table_t big;   // a garbage table: 7 records of the widest values the log line can print
    big.ok = 1; big.n = 7;
    for (int i = 0; i < 7; i++) { big.s[i].id = INT32_MIN; big.s[i].data = ~0ULL; big.s[i].tiles = ~0ULL; big.s[i].links = INT32_MIN; }
    nav_log_table("garbage", 0, &big, 0);   // stays inside its buffer (truncated line, no " ..." past the end)
    g_diag = 1; nav_world(NAV_READY);   // the cnr_diag witness only adds a dt= count to the lines
    CHECK(battle(32, 0) == stub && battle(3, 1) == stub && only(2, 1), "with cnr_diag");
    g_diag = 0;

    printf("nav swap: a removal fails before a Hide and Seek battle (Team on 3, then HnS on 32) -> a bot-less mode-7 battle\n");
    reset(); g_ms_ready = ~0ULL; g_ms_loadable = ~0ULL; nav_world(NAV_READY);
    ms_set_pending(3); join(2);
    CHECK(AIM(3, 3) && battle(3, 1) == stub && only(1, 1), "Team on 3 added as id 1");
    join(7);
    CHECK(AIM(32, 32) && g_ms_botless_next == 0, "HnS on 32 with the swap ready");
    f_unload_works = f_slot2_works = 0;   // both removal routes are no-ops
    adds = f_add_calls;
    CHECK(battle(32, 0) == stub && f_add_calls == adds && g_ms_botless == 1 && g_nav_state == NAV_FAILED, "HnS on 32: nothing added, bot-less");
    CHECK(ms_h_initai(0, 0, 0, 0, 0) == stub, "the HnS battle has no bots (InitAllAIPlayer skipped; hns_hosttest runs a zero-bot round)");
    CHECK(f_n == 1 && f_id(0) == 1 && g_ms_session_map == 3 && ms_session_lock_now() == 1, "3 still loaded, pinned, lock back");
    join(2);
    CHECK(AIM(3, 3) && g_ms_botless_next == 0, "next Team pick locked on 3, with bots");
    CHECK(battle(3, 1) == stub && f_add_calls == adds && only(1, 1) && g_ms_botless == 0, "3 kept (KEEP), bots");

    printf("nav swap: crash breadcrumb files/cnr_nav_inflight -> off at the next start, cnr_nav_lock written, and it stays off\n");
    nav_world(NAV_READY);
    CHECK(battle(32, 0) == stub && battle(3, 1) == stub && f_no_crumb == 0, "every engine call ran with the breadcrumb present");
    touch(MS_NAV_INFLIGHT);   // a run that stopped inside the engine calls
    nav_world(NAV_UNKNOWN); mapsel_nav_install();
    CHECK(g_nav_state == NAV_OFF && strstr(g_nav_why, "the previous run stopped inside a nav swap") && g_nav_force_lock == 1,
          "after a crash: %s", g_nav_why);
    CHECK(access(MS_NAV_INFLIGHT, F_OK) != 0 && access(MS_MARKER_NAV_LOCK, F_OK) == 0, "breadcrumb deleted, lock marker written");
    CHECK(ms_session_lock_now() == 1 && state_file_has("state off\nwhy the previous run stopped inside a nav swap"), "lock on, state file says why");
    {
        char b[256] = { 0 };
        int fd = open(MS_MARKER_NAV_LOCK, O_RDONLY);
        ssize_t n = fd >= 0 ? read(fd, b, sizeof b - 1) : -1;
        if (fd >= 0) close(fd);
        CHECK(n > 0 && strstr(b, "switched off by the loader") && strstr(b, "status page"), "lock marker text: %s", b);
    }
    nav_world(NAV_UNKNOWN); mapsel_nav_install();   // the next start: still off (the marker), until the status-page switch
    CHECK(g_nav_state == NAV_OFF && strstr(g_nav_why, "cnr_nav_lock at the start") && g_nav_force_lock == 1, "next start: %s", g_nav_why);
    unlink(MS_MARKER_NAV_LOCK);   // the status page's "switch the bot map swap back on"
    nav_world(NAV_UNKNOWN); mapsel_nav_install();
    CHECK(g_nav_force_lock == 0 && strstr(g_nav_why, "libunity.so not loaded"), "switched back on: the normal resolution (%s)", g_nav_why);
    CHECK(f_no_crumb == 0, "%d engine call(s) without the breadcrumb", f_no_crumb);
}

int main(int argc, char **argv) {
    void *img = mmap(0, 0x7400000, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_NORESERVE, -1, 0);
    if (img == MAP_FAILED) { printf("mmap failed\n"); return 1; }
    if (argc < 2 || chdir(argv[1]) != 0) { printf("usage: mapsel_hosttest <scratch dir>\n"); return 1; }
    mkdir("mapsel_hosttest_files", 0700);
    unlink(MS_MARKER_OFF); unlink(MS_MARKER_MULTI); unlink(MS_MARKER_NAV_LOCK); unlink(MS_MARKER_NAV_SLOT2); unlink(MS_NAV_INFLIGHT);
    g_il2cpp_base = (uintptr_t)img;

    printf("stock (no marker): every pool mode -> 33 in both slots; the room mode is written to +0x10\n");
    reset(); join(2);
    CHECK(AIM(33, 33) && g32(inst + 0x10) == 2, "mode 2: {%d,%d}", g32(arr + 0x20), g32(arr + 0x24));
    reset(); join(3);
    CHECK(AIM(33, 33) && g32(inst + 0x10) == 3, "create-room mode 3 must make a mode-3 room on 33");
    reset(); join(20);
    CHECK(AIM(33, 33) && g32(inst + 0x10) == 20, "mode 20 stock");
    reset(); join(4);
    CHECK(AIM(33, 1) && g32(inst + 0x10) == 2, "KEEP mode: AIMapId already stock, untouched; tag not written");
    reset(); join(1);
    CHECK(AIM(33, 33) && g32(inst + 0x10) == 2, "Stronghold: map 33, but no mode-1 room on a map without capture points");
    reset(); join(10);
    CHECK(g32(inst + 0x10) == 2, "mode 10 tag not written");

    printf("guards: nothing is written on a wrong class, an uninitialised class, an unresolved slot or a short array\n");
    reset(); p64(inst, other_klass); join(2);
    CHECK(AIM(33, 1) && g32(inst + 0x10) == 2, "wrong klass");
    reset(); i32(klass + 0xE0, 0); join(2);
    CHECK(AIM(33, 1) && g32(inst + 0x10) == 2, "cctor not done");
    reset(); klass_var = 0x20013C8FULL; join(2);                    // variable still an odd metadata token
    CHECK(AIM(33, 1) && g32(inst + 0x10) == 2, "unresolved metadata variable");
    reset(); klass_var = (uintptr_t)klass | 4; join(2);
    CHECK(AIM(33, 1), "misaligned variable");
    reset(); p64((void *)(g_il2cpp_base + MS_LOBBYMATCHCTRL_KLASS_RVA), (void *)0); join(2);
    CHECK(AIM(33, 1), "null .got slot");
    reset(); p64((void *)(g_il2cpp_base + MS_LOBBYMATCHCTRL_KLASS_RVA), klass); join(2);   // the old one-load model
    CHECK(AIM(33, 1), "slot read as the klass itself must not match");
    reset(); i32(arr + 0x18, 1); join(2);
    CHECK(AIM(33, 1), "len < 2");
    reset(); p64(statics + 8, (void *)0); join(2);
    CHECK(g32(arr + 0x20) == 33, "null array");
    reset(); join(64);
    CHECK(AIM(33, 1) && g32(inst + 0x10) == 2, "mode out of range");
    reset(); ms_h_join(0x20, 2, 0, 0, 0);   // unreadable x0
    CHECK(AIM(33, 1), "bad x0");

    printf("marker without pools: maps loadable, picker stays on 33\n");
    reset(); g_ms_loadable = ~0ULL;
    for (int i = 0; i < 20; i++) { join(2); CHECK(AIM(33, 33), "pools off: KC on 33"); }

    printf("all maps nav-ready (marker with pools): pool picks; the pending create-room selection; session lock\n");
    reset(); g_ms_ready = ~0ULL; g_ms_loadable = ~0ULL;
    uint64_t seen = 0;
    for (int i = 0; i < 200; i++) { join(2); CHECK(g32(arr + 0x20) == g32(arr + 0x24), "slots differ"); seen |= MS_BIT(g32(arr + 0x20)); }
    CHECK(seen == (ms_mode(2)->pool & MS_POOL_SESSION_SAFE), "KC picks %llx", (unsigned long long)seen);
    join(5);
    CHECK(AIM(33, 33), "Ghost -> 33");
    // create-room: PressMathingButton remembers mCurCustomIndex + 1, the next Match uses it once
    p64((void *)(g_il2cpp_base + MS_CREATEROOM_INST_MI_RVA), &mi_var);   // .got slot -> variable -> MethodInfo
    mi_var = 0x20021A13ULL;                                               // unresolved token first
    i32(cr_inst + 0x28, 27);
    ms_h_press(0, 0, 0, 0, 0);
    CHECK(g_ms_pending == 0, "unresolved MethodInfo variable: no pending");
    mi_var = (uintptr_t)mi;
    p64(mi + 0x20, gen); p64(gen + 0xC0, rgc); p64(rgc + 0x10, cr_klass);
    cr_klass[0x135] = 1; i32(cr_klass + 0xE0, 1); p64(cr_klass + 0xB8, cr_statics); p64(cr_statics, cr_inst);
    i32(cr_inst + 0x28, 27);
    ms_h_press(0, 0, 0, 0, 0);
    CHECK(g_ms_pending == 28, "pending %d", g_ms_pending);
    join(2);
    CHECK(AIM(28, 28) && g_ms_pending == 0, "pending used once");
    i32(cr_inst + 0x28, 1);             // map 2: disconnected, not in the KC pool
    ms_h_press(0, 0, 0, 0, 0); join(2);
    CHECK(g32(arr + 0x20) != 2 && g_ms_pending == 0, "pending outside the pool ignored and consumed");
    cr_klass[0x135] = 0; ms_h_press(0, 0, 0, 0, 0);
    CHECK(g_ms_pending == 0, "class not initialised: no pending");
    cr_klass[0x135] = 1; i32(cr_inst + 0x28, 27); ms_h_press(0, 0, 0, 0, 0);
    g_ms_pending_ms -= MS_PENDING_TTL_MS + 1; join(2);
    CHECK(g_ms_pending == 0, "stale pending consumed");
    // LoadNavMeshScenes records the session map; later matches keep it (NavMeshData is never removed)
    CHECK(ms_h_navload(0, 55, 0, 0, 0) == 0 && g_ms_session_map == 55, "navload 55");
    join(5);
    CHECK(AIM(55, 55), "session map kept for another mode");
    join(4);
    CHECK(AIM(55, 55) && g32(inst + 0x10) == 5, "KEEP mode after session: session map, tag untouched");
    join(3);
    CHECK(AIM(55, 55) && g_ms_botless_next == 0, "FFA on session-safe 55: bots");
    CHECK(ms_h_navload(0, 55, 0, 0, 0) == 0 && g_ms_botless == 0, "55 loads with bots");

    printf("session map not safe for the mode (forced 9 earlier): bot-less battle, no second navmesh\n");
    reset(); g_ms_ready = ~0ULL; g_ms_loadable = ~0ULL; g_ms_session_map = 9;
    join(2);
    CHECK(AIM(9, 9) && g_ms_botless_next == 1, "KC on unsafe session map 9 -> bot-less flag");
    CHECK(ms_h_navload(0, 9, 0, 0, 0) == (uintptr_t)cnr_ret_stub && g_ms_botless == 1 && g_ms_botless_next == 0, "bot-less path taken once");
    CHECK(ms_h_initai(0, 0, 0, 0, 0) == (uintptr_t)cnr_ret_stub, "no bots");
    mapsel_battle_start();
    join(4);                                   // a later KEEP match clears the request
    CHECK(g_ms_botless_next == 0 && ms_h_navload(0, 9, 0, 0, 0) == 0, "KEEP match: navmesh loads");
    reset(); klass_var = 1; g_ms_botless_next = 1; join(2);   // a skipped Match also clears a stale request
    CHECK(g_ms_botless_next == 0, "stale bot-less request cleared");
    for (int i = 0; i < 50; i++) { reset(); g_ms_ready = ~0ULL; g_ms_loadable = ~0ULL; join(3); CHECK(AIM(33, 33), "FFA: empty pool -> 33"); }

    printf("hide and seek W3: an HnS session map 32 -> later modes on 33 without bots; cnr_no_hns -> HnS on 33\n");
    reset(); g_ms_ready = ~0ULL; g_ms_loadable = ~0ULL;
    join(7);
    CHECK(AIM(32, 32) && g32(inst + 0x10) == 7 && g_ms_botless_next == 0, "HnS first: 32");
    CHECK(ms_h_navload(0, 32, 0, 0, 0) == 0 && g_ms_session_map == 32, "navload 32");
    join(2);
    CHECK(AIM(33, 33) && g_ms_botless_next == 1, "Team after an HnS session: 33 (team births), bot-less");
    CHECK(ms_h_navload(0, 33, 0, 0, 0) == (uintptr_t)cnr_ret_stub && g_ms_session_map == 32, "no second nav mesh, session stays 32");
    mapsel_battle_start();
    join(4);
    CHECK(AIM(33, 33) && g_ms_botless_next == 1, "KEEP mode after an HnS session: 33, bot-less");
    join(7);
    CHECK(AIM(32, 32) && g_ms_botless_next == 0, "HnS again: 32 with bots");
    reset(); g_ms_ready = ~0ULL; g_ms_loadable = ~0ULL; g_no_hns = 1;
    join(7);
    CHECK(AIM(33, 33) && g_ms_botless_next == 0, "cnr_no_hns: HnS on the stock map 33 (no pool, no own session class)");
    g_no_hns = 0;

    printf("guard: a system map without nav assets -> bot-less battle; a new battle clears it\n");
    reset();
    CHECK(ms_h_navload(0, 3, 0, 0, 0) == (uintptr_t)cnr_ret_stub && g_ms_botless == 1, "map 3 without marker must be bot-less");
    CHECK(ms_h_initai(0, 0, 0, 0, 0) == (uintptr_t)cnr_ret_stub, "InitAllAIPlayer skipped in a bot-less battle");
    CHECK(g_ms_session_map == 0, "a skipped map is not the session map");
    mapsel_battle_start();
    CHECK(ms_h_initai(0, 0, 0, 0, 0) == 0, "new battle: InitAllAIPlayer runs");
    CHECK(ms_h_navload(0, 33, 0, 0, 0) == 0 && ms_h_navload(0, 1, 0, 0, 0) == 0 && g_ms_botless == 0, "stock maps load");
    CHECK(ms_h_navload(0, 1001, 0, 0, 0) == 0, "non-system id untouched");
    g_ms_loadable = MS_BIT(3) | MS_STOCK_LOADABLE;
    CHECK(ms_h_navload(0, 3, 0, 0, 0) == 0, "map 3 with marker loads");

    printf("marker lookup on the host: no base.apk -> stock selection, retried at the next Match\n");
    reset(); g_ms_marker_state = 0; join(2);
    CHECK(g_ms_marker_state == 2 && AIM(33, 33), "no base.apk");
    CHECK(ms_h_createroom(0, 12, 0, 0, 3) == 0, "CreateRoom handler only logs");
    (void)safe_write8;   // used by browser.c (browser_hosttest)
    test_nav_swap();
    munmap(img, 0x7400000);
    if (g_bad) { printf("mapsel host test FAILED\n"); return 1; }
    printf("mapsel host test passed (H, P, G, G2 handlers on fake il2cpp objects; N on fake engine functions)\n");
    return 0;
}
