// Host test of the device handlers in mapsel.c (navmesh loader step, design A9 "handler guards"): mapsel.c is compiled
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
#include <sys/mman.h>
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

int main(void) {
    void *img = mmap(0, 0x7400000, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_NORESERVE, -1, 0);
    if (img == MAP_FAILED) { printf("mmap failed\n"); return 1; }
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
    munmap(img, 0x7400000);
    if (g_bad) { printf("mapsel host test FAILED\n"); return 1; }
    printf("mapsel host test passed (H, P, G, G2 handlers on fake il2cpp objects)\n");
    return 0;
}
