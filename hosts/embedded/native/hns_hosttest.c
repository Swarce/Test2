// Host test of the hide-and-seek W0 handlers in hns.c: hns.c is compiled unchanged on the build host against a fake libil2cpp
// image (the HideNSeekMode .got slot -> metadata variable -> klass -> static _curPhase, and the decoded first words of the
// three managed methods it calls) and fake il2cpp objects (a List<NetworkCharacter>, characters, a PhotonPlayer); the
// managed calls go to host fakes through HNS_FN_ADDR. The handlers are called the way cnr_trace_log calls them, and the
// stock setter is emulated (it stores the phase after the handler returns). Run by build-boot.sh; no NDK, no game.
#define _GNU_SOURCE
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/uio.h>
#include <time.h>
#include <unistd.h>

#define LOGI(...) (printf("  I " __VA_ARGS__), printf("\n"))
#define LOGW(...) (printf("  W " __VA_ARGS__), printf("\n"))
static uintptr_t g_il2cpp_base;
static int safe_read(uintptr_t addr, void *out, size_t len) {   // same as boot.c
    if (addr < 0x10000) return -1;
    struct iovec local = { out, len }, remote = { (void *)addr, len };
    return process_vm_readv(getpid(), &local, 1, &remote, 1, 0) == (ssize_t)len ? 0 : -1;
}
static int read_word(uintptr_t addr, uint32_t *out) { return safe_read(addr, out, 4); }

// fake managed methods, reached through HNS_FN_ADDR
static uint8_t list_obj[0x20], items[0x20 + 8 * 40], chars[40][0x100], player[0x20];
static int n_chars, calls;
static void *fake_getall(const void *mi) { (void)mi; calls++; return list_obj; }
static int32_t fake_getteam(void *nc, const void *mi) { (void)mi; calls++; return ((uint8_t *)nc)[0xC8]; }
static void *fake_getplayer(const void *mi) { (void)mi; calls++; return player; }
static uintptr_t fake_fn(uint64_t rva);
#define HNS_FN_ADDR(rva) fake_fn(rva)
// W1's controller and reset live in hns_bots.c (device only): the host counts the calls hns.c makes to them.
#define HNS_W1_EXTERNAL
static int ctl_ticks, ctl_last_phase = -1, w1_resets;
static void hns_ctl_tick(int phase) { ctl_ticks++; ctl_last_phase = phase; }
static void hns_w1_reset(void) { w1_resets++; }
static int w1_live_q, w1_live_v;   // hns.c asks at the edge into 2 whether W1's group runs (S4 review R8)
static int hns_w1_live(void) { w1_live_q++; return w1_live_v; }
#include "hns_pure.h"
#include "hns.c"
static uintptr_t fake_fn(uint64_t rva) {
    if (rva == HNS_RVA_GETALLCHARS) return (uintptr_t)fake_getall;
    if (rva == HNS_RVA_GETTEAM) return (uintptr_t)fake_getteam;
    if (rva == HNS_RVA_GETPLAYER) return (uintptr_t)fake_getplayer;
    return 0;
}

static int g_bad;
#define CHECK(cond, ...) do { if (!(cond)) { printf("FAIL %s:%d: ", __FILE__, __LINE__); printf(__VA_ARGS__); printf("\n"); g_bad = 1; } } while (0)

static uint8_t klass[0x100], statics[0x20], nc_klass[0x100], nc_statics[0x20], nc_dict[0x40];
static uintptr_t klass_var, nc_klass_var;
static void p64(void *at, uintptr_t v) { memcpy(at, &v, 8); }
static void i32(void *at, int32_t v) { memcpy(at, &v, 4); }
static void w32(uint64_t rva, uint32_t w) { memcpy((void *)(g_il2cpp_base + rva), &w, 4); }

static void add_char(int ai, int32_t pid, int team) {
    uint8_t *c = chars[n_chars];
    memset(c, 0, 0x100);
    c[HNS_NC_ISAI] = (uint8_t)ai; i32(c + HNS_NC_PID, pid); c[0xC8] = (uint8_t)team;
    p64(items + 0x20 + 8 * n_chars, (uintptr_t)c);
    n_chars++;
    i32(list_obj + HNS_LIST_SIZE, n_chars);
}
static void world(int local_id) {
    memset(list_obj, 0, sizeof list_obj); memset(items, 0, sizeof items); n_chars = 0;
    p64(list_obj + HNS_LIST_ITEMS, (uintptr_t)items);
    i32(player + HNS_PP_ID, local_id);
    p64((void *)(g_il2cpp_base + HNS_RVA_GOT_MODE), (uintptr_t)&klass_var);
    klass_var = (uintptr_t)klass;
    i32(klass + 0xE0, 1);
    p64(klass + 0xB8, (uintptr_t)statics);
    i32(statics, 0);
    p64((void *)(g_il2cpp_base + HNS_RVA_GOT_NC), (uintptr_t)&nc_klass_var);
    nc_klass_var = (uintptr_t)nc_klass;
    i32(nc_klass + 0xE0, 1);
    p64(nc_klass + 0xB8, (uintptr_t)nc_statics);
    p64(nc_statics + HNS_NC_ST_DICT, (uintptr_t)nc_dict);
    w32(HNS_RVA_GETALLCHARS, HNS_W_GETALLCHARS); w32(HNS_RVA_GETTEAM, HNS_W_GETTEAM); w32(HNS_RVA_GETPLAYER, HNS_W_GETPLAYER);
}
// What Update / Check do: call the setter (our handler runs first), then the stock body stores the phase if it changed.
static void set_phase(int p) {
    hns_h_phase((uintptr_t)(uint32_t)p, 0, 0, 0, 0);
    i32(statics, p);
}
// What W1's H_ROLE does first for every draw call (the role line and counters); the bot's team itself is W1's job.
static void role(void *target, int hider) { hns_note_role((uintptr_t)target, hider, hns_local_id()); }

int main(void) {
    void *img = mmap(0, 0x7400000, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_NORESERVE, -1, 0);
    if (img == MAP_FAILED) { printf("mmap failed\n"); return 1; }
    g_il2cpp_base = (uintptr_t)img;

    // a W0 round on map 33: 11 bots + the human (actor id 1), the human drawn as seeker; bot roles go nowhere
    world(1);
    for (int i = 0; i < 11; i++) add_char(1, 1001 + i, 1);
    add_char(0, 1, 1);
    int r0 = w1_resets;
    hns_battle_start();
    CHECK(w1_resets == r0 + 1, "the battle start does not reset W1's table");
    int e0 = g_hns_edges;
    calls = 0;
    int t0 = ctl_ticks;
    for (int f = 0; f < 5; f++) set_phase(0);   // Update at phase 0: the static already holds 0 -> nothing
    CHECK(g_hns_edges == e0 && calls == 0, "phase 0 repeated: %d edges, %d managed calls", g_hns_edges - e0, calls);
    CHECK(ctl_ticks == t0 + 5 && ctl_last_phase == 0, "W1's controller is not ticked on every set_CurPhase (%d)", ctl_ticks - t0);
    for (int f = 0; f < 3; f++) set_phase(1);
    CHECK(g_hns_edges == e0 + 1 && g_hns_last.n == 12 && g_hns_last.bots == 11 && g_hns_last.human_present &&
          g_hns_last.human_team == 1, "0->1: edges %d n %d", g_hns_edges - e0, g_hns_last.n);
    int c1 = calls;
    set_phase(1);
    CHECK(calls == c1, "same phase again made %d managed calls", calls - c1);
    // the draw: 3 role RPCs for seekers (2 bots -> nobody, the human), 9 hiders (bots -> nobody)
    role(0, 0); role(0, 0); role(player, 0);
    for (int i = 0; i < 9; i++) role(0, 1);
    chars[11][0xC8] = 4;   // the human's team after HideNSeekModeAllocRole
    CHECK(g_hns_rpc.n == 12 && g_hns_rpc.seek == 3 && g_hns_rpc.hide == 9 && g_hns_rpc.to_none == 11 && g_hns_rpc.to_local == 1,
          "rpc counters n=%d seek=%d hide=%d none=%d local=%d", g_hns_rpc.n, g_hns_rpc.seek, g_hns_rpc.hide, g_hns_rpc.to_none,
          g_hns_rpc.to_local);
    int q0 = w1_live_q;
    for (int f = 0; f < 3; f++) set_phase(2);
    CHECK(g_hns_edges == e0 + 2 && g_hns_last.seek == 1 && g_hns_last.hide == 0 && g_hns_last.human_team == 4, "1->2");
    CHECK(w1_live_q == q0 + 1, "the edge into 2 asks once whether W1 runs (the 'no role lines' line): %d", w1_live_q - q0);
    set_phase(3); set_phase(3);
    CHECK(g_hns_edges == e0 + 3 && g_hns_seek_ms != 0, "2->3");
    CHECK(w1_live_q == q0 + 1, "only the edge into 2 asks");
    set_phase(4); set_phase(4);
    CHECK(g_hns_edges == e0 + 4 && g_hns_last.seek == 1 && g_hns_last.hide == 0, "3->4");
    CHECK(strstr(hns_end_reading(&g_hns_last, 1), "seekers win") != 0, "reading");

    // next match without a battle start reset would miss 0->1 if the last match quit at phase 1: the reset prevents that
    hns_battle_start();
    CHECK(g_hns_rpc.n == 0 && g_hns_seek_ms == 0, "battle start did not reset the match state");
    i32(statics, 0);
    int e1 = g_hns_edges;
    set_phase(1);
    CHECK(g_hns_edges == e1 + 1, "first change of a new match not logged");
    // a quit at phase 1 and a new match whose first set is 1 again: logged because the static is back at 0
    hns_battle_start(); i32(statics, 0);
    set_phase(1);
    CHECK(g_hns_edges == e1 + 2, "phase 1 after a match that quit at phase 1 not logged");

    // K3.6: a bot's viewID equals the local actor id; the dictionary keeps the bot, the human is missing (11 characters)
    world(1);
    for (int i = 0; i < 11; i++) add_char(1, i == 3 ? 1 : 1001 + i, 1);
    hns_battle_start();
    set_phase(1);
    CHECK(g_hns_last.n == 11 && !g_hns_last.human_present && g_hns_last.collide == 1, "collision case: n=%d present=%d collide=%d",
          g_hns_last.n, g_hns_last.human_present, g_hns_last.collide);

    // a managed method not decoded yet (or another build): no managed call, the edge is still logged, n = -1
    world(1);
    add_char(0, 1, 1);
    w32(HNS_RVA_GETTEAM, 0x7F998879u);   // the encrypted disk word
    hns_battle_start();
    calls = 0;
    int e2 = g_hns_edges;
    set_phase(1);
    CHECK(g_hns_edges == e2 + 1 && g_hns_last.n == -1 && calls == 1 /* only get_player */, "undecoded GetTeam: %d calls n=%d",
          calls, g_hns_last.n);
    // NetworkCharacter.networkCharacters still null (GetAllCharacters would throw a NullReferenceException): not called
    world(1);
    add_char(0, 1, 1);
    p64(nc_statics + HNS_NC_ST_DICT, 0);
    hns_battle_start();
    calls = 0;
    int e3 = g_hns_edges;
    set_phase(1);
    CHECK(g_hns_edges == e3 + 1 && g_hns_last.n == -1 && calls == 1 /* only get_player */, "null dictionary: %d calls n=%d",
          calls, g_hns_last.n);
    // the class not initialised yet: the static reads -1, which counts as a change (logged, nothing read wrongly)
    world(1);
    add_char(0, 1, 5);
    i32(klass + 0xE0, 0);
    hns_battle_start();
    set_phase(2);
    CHECK(g_hns_last.n == 1 && g_hns_last.hide == 1, "class not initialised");

    // embNAV2 F2: a bot-less HnS round (a nav removal that did not verify before a mode-7 battle: InitAllAIPlayer skipped),
    // only the human in the list. The edges are logged and read nothing wrongly; the stock draw hands out no roles with 5 or
    // fewer characters, so the round ends at the draw. (On the device W1's controller idles: g_hns_tab.n == 0.)
    world(1);
    add_char(0, 1, 1);
    hns_battle_start();
    int e4 = g_hns_edges, t4 = ctl_ticks;
    set_phase(0); set_phase(1);
    CHECK(g_hns_edges == e4 + 1 && g_hns_last.n == 1 && g_hns_last.bots == 0 && g_hns_last.humans == 1 && g_hns_last.human_present,
          "zero bots 0->1: n=%d bots=%d", g_hns_last.n, g_hns_last.bots);
    CHECK(hns_draw_seekers(g_hns_last.n) == 0, "one character: the stock draw picks no seeker");
    set_phase(2);
    CHECK(g_hns_edges == e4 + 2 && g_hns_rpc.n == 0 && g_hns_last.seek == 0 && g_hns_last.hide == 0, "zero bots 1->2: no roles");
    set_phase(4);
    CHECK(g_hns_edges == e4 + 3 && strstr(hns_end_reading(&g_hns_last, g_hns_seek_ms != 0), "aborted at the draw") != 0,
          "zero bots: the round ends at the draw (%s)", hns_end_reading(&g_hns_last, g_hns_seek_ms != 0));
    CHECK(ctl_ticks == t4 + 4 && ctl_last_phase == 4, "W1's controller still ticked on every set_CurPhase (it idles on the device)");

    if (g_bad) { printf("hns host test FAILED\n"); return 1; }
    printf("hns host test passed (phase edges, no-change fast path, W1 tick and reset, draw counters, battle reset, id collision, undecoded calls, zero-bot round)\n");
    return 0;
}
