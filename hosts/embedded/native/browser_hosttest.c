// Host test of the room-list handlers in browser.c (embROOM1): browser.c and mapsel.c are compiled unchanged on the build
// host against a fake libil2cpp image (the LobbyMatchCtrl klass and Singleton get_Instance .got slots), fake il2cpp
// objects (the window with its Dictionary<string, RoomInfo>, the ctrl with a selected LobbyRoomInfo, the LobbyMatchCtrl
// singleton with its AIMapId) and a fake il2cpp C API whose runtime_invoke emulates the managed methods the handlers call
// (Dictionary.Clear / Add, CreateRoom_Test, the direct-row constructors, LobbyRoomCtrl.Exit / Enter, get_Instance and
// MatchingJoinRoom, which runs mapsel.c's ms_h_join exactly as the hooked method's entry stub would). Reads and writes go
// through the same process_vm_readv/writev path as on the device. Run by build-boot.sh with a scratch dir; no NDK, no game.
#define _GNU_SOURCE
#include <dlfcn.h>
#include <errno.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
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
static void trace_class_name(uintptr_t obj, char *buf, size_t cap) {   // boot.c's, simplified (no safe reads needed here)
    const char *n = obj ? *(const char **)(*(uintptr_t *)obj + 0x10) : "?";
    snprintf(buf, cap, "%s", n ? n : "?");
}
#if !defined(__aarch64__)
char cnr_ret_stub[4];
#endif
#define MS_FILES "browser_hosttest_files/"   // relative to the scratch dir main() changes into
static int fake_resolve(void);
#define BR_RESOLVE_API fake_resolve
static int g_no_hns;   // boot.c's files/cnr_no_hns at the start (hide and seek off)
static int g_diag;     // boot.c's files/cnr_diag at the start
#include "mapsel.c"
#include "browser.c"

static int g_bad;
#define CHECK(cond, ...) do { if (!(cond)) { printf("FAIL %s:%d: ", __FILE__, __LINE__); printf(__VA_ARGS__); printf("\n"); g_bad = 1; } } while (0)
static void p64(void *at, uintptr_t v) { memcpy(at, &v, 8); }
static uintptr_t g64(const void *at) { uintptr_t v; memcpy(&v, at, 8); return v; }
static void i32(void *at, int32_t v) { memcpy(at, &v, 4); }
static int32_t g32(const void *at) { int32_t v; memcpy(&v, at, 4); return v; }

// ---- fake classes and objects ---------------------------------------------------------------------------------------
typedef struct { uint8_t b[0x200]; } klass_t;
static klass_t k_win, k_dict, k_ctrl, k_lmc, k_room, k_ht, k_int, k_str, k_exc, k_other, k_sel, k_list, k_crw;
static void klass_init(klass_t *k, const char *ns, const char *name) {
    memset(k, 0, sizeof *k);
    p64(k->b + 0x10, (uintptr_t)name); p64(k->b + 0x18, (uintptr_t)ns);
}
static uint8_t win[0x200], dict[0x40], entries[0x20 + 0x18 * 64], ctrl[0x40], sel[0x100], exc_obj[0x20];
static uint8_t names_list[0x20], order_dict[0x20], crw[0x240];   // the order caches (+0xF8 / +0x100), a LobbyCreateRoomWindow
static uintptr_t order_names[64], order_keys[64], order_vals[64];  // their contents (the fake keeps them in plain arrays)
static int n_order_names, n_order_dic, throw_order_add_at = -1;
static uint8_t lmc_inst[0x60], lmc_statics[0x20], aimap[0x30];
static uint8_t mi[0x40], gen[0x100], rgc[0x40], sg_klass[0x200], sg_statics[0x10];
static uintptr_t lmc_klass_var, mi_var;

static uint8_t heap[256][0x80];   // strings, RoomInfos, Hashtables, boxes
static int heap_n;
static uint8_t *alloc_obj(klass_t *k) { uint8_t *o = heap[heap_n++]; memset(o, 0, 0x80); p64(o, (uintptr_t)k); return o; }
static void *mk_string(const char *s) {
    uint8_t *o = alloc_obj(&k_str);
    int n = (int)strlen(s);
    i32(o + 0x10, n);
    for (int i = 0; i < n && i < 40; i++) { uint16_t c = (uint8_t)s[i]; memcpy(o + 0x14 + 2 * i, &c, 2); }
    return o;
}
static void str_of(uintptr_t s, char *out, int cap) {
    int n = g32((void *)(s + 0x10)), k = 0;
    for (int i = 0; i < n && k < cap - 1; i++) { uint16_t c; memcpy(&c, (void *)(s + 0x14 + 2 * i), 2); out[k++] = (char)c; }
    out[k] = 0;
}

// the dictionary: _entries +0x18, _count +0x20 (entries 0x18 bytes each from +0x20; key +0x8, value +0x10)
static int dict_count(void) { return g32(dict + 0x20); }
static uintptr_t dict_value(int i) { return g64(entries + 0x20 + 0x18 * i + 0x10); }
static void dict_add(void *key, void *val) {
    int c = dict_count();
    p64(entries + 0x20 + 0x18 * c + 0x8, (uintptr_t)key); p64(entries + 0x20 + 0x18 * c + 0x10, (uintptr_t)val);
    i32(dict + 0x20, c + 1);
}

// ---- the fake il2cpp API ----------------------------------------------------------------------------------------------
typedef struct { void *klass; char name[32]; int argc; } method_t;
static method_t methods[64];
static int n_methods, throw_create_at = -1, throw_join, no_create_test, calls_exit, calls_enter, calls_join, calls_getinst;
static int created_mode[64], created_map[64], created_players[64], created_max[64], n_created;
static void *fake_method(void *klass, const char *name, int argc) {
    if (no_create_test && strcmp(name, "CreateRoom_Test") == 0) return 0;
    for (int i = 0; i < n_methods; i++)
        if (methods[i].klass == klass && strcmp(methods[i].name, name) == 0 && methods[i].argc == argc) return &methods[i];
    method_t *m = &methods[n_methods++];
    m->klass = klass; snprintf(m->name, sizeof m->name, "%s", name); m->argc = argc;
    return m;
}
static void *fake_invoke(void *method, void *obj, void **args, void **exc) {
    *exc = 0;
    if ((uintptr_t)method == (uintptr_t)mi) { calls_getinst++; p64(sg_statics, (uintptr_t)lmc_inst); return lmc_inst; }
    method_t *m = method;
    const char *n = m->name;
    if (strcmp(n, "Clear") == 0) {
        if (obj == names_list) n_order_names = 0;
        else if (obj == order_dict) n_order_dic = 0;
        else if (obj == dict) i32(dict + 0x20, 0);
        else { printf("FAIL Clear on an unknown object\n"); g_bad = 1; }
        return 0;
    }
    if (strcmp(n, "Add") == 0 && obj == names_list) {
        if (m->argc != 1) { printf("FAIL List.Add argc %d\n", m->argc); g_bad = 1; }
        order_names[n_order_names++] = (uintptr_t)args[0];
        return 0;
    }
    if (strcmp(n, "Add") == 0 && obj == order_dict) {
        if (n_order_dic == throw_order_add_at) { *exc = exc_obj; return 0; }
        for (int i = 0; i < n_order_dic; i++) if (order_keys[i] == (uintptr_t)args[0]) { *exc = exc_obj; return 0; }   // duplicate key
        order_keys[n_order_dic] = (uintptr_t)args[0]; order_vals[n_order_dic++] = (uintptr_t)args[1];
        return 0;
    }
    if (strcmp(n, "CreateRoom_Test") == 0) {
        if (n_created == throw_create_at) { *exc = exc_obj; return 0; }
        char map[16], name[16];
        str_of((uintptr_t)args[4], map, sizeof map);
        created_players[n_created] = *(int32_t *)args[0]; created_max[n_created] = *(uint8_t *)args[1];
        created_mode[n_created] = *(int32_t *)args[3]; created_map[n_created] = atoi(map); n_created++;
        int32_t counter = g32(win + BR_WIN_TESTNAME);
        snprintf(name, sizeof name, "%d", counter);
        i32(win + BR_WIN_TESTNAME, counter + 1);
        uint8_t *room = alloc_obj(&k_room);
        void *ns = mk_string(name);
        p64(room + BR_RI_NAME, (uintptr_t)ns);
        dict_add(ns, room);
        return 0;
    }
    if (strcmp(n, ".ctor") == 0 && m->klass == &k_room) { p64((uint8_t *)obj + BR_RI_NAME, (uintptr_t)args[0]); return 0; }
    if (strcmp(n, ".ctor") == 0 || strcmp(n, "set_Item") == 0) return 0;
    if (strcmp(n, "Add") == 0 && obj == dict) { dict_add(args[0], args[1]); return 0; }
    if (strcmp(n, "Exit") == 0) { calls_exit++; return 0; }
    if (strcmp(n, "Enter") == 0) { calls_enter++; return 0; }
    if (strcmp(n, "MatchingJoinRoom") == 0) {
        calls_join++;
        if (throw_join) { *exc = exc_obj; return 0; }
        ms_h_join((uintptr_t)obj, (uintptr_t)(uint32_t)*(int32_t *)args[0], *(uint8_t *)args[1], 0, 0);   // the entry stub
        return 0;
    }
    printf("FAIL unexpected invoke %s\n", n); g_bad = 1;
    return 0;
}
static void *fake_string_new(const char *s) { return mk_string(s); }
static void *fake_object_new(void *k) { return alloc_obj(k); }
static void *fake_box(void *k, void *data) { uint8_t *o = alloc_obj(k); memcpy(o + 0x10, data, 4); return o; }
static int asm_dummy[2];
static void *fake_class_from_name(void *img, const char *ns, const char *name) {
    (void)img;
    if (!strcmp(name, "RoomInfo") && !*ns) return &k_room;
    if (!strcmp(name, "Hashtable") && !strcmp(ns, "ExitGames.Client.Photon")) return &k_ht;
    if (!strcmp(name, "Int32") && !strcmp(ns, "System")) return &k_int;
    return 0;
}
static void *fake_domain(void) { return asm_dummy; }
static void *fake_asms[1] = { asm_dummy };
static void **fake_assemblies(void *d, size_t *n) { (void)d; *n = 1; return fake_asms; }
static void *fake_image(void *a) { return a; }
static int resolve_ok = 1, resolves;
static int fake_resolve(void) {
    resolves++;
    if (!resolve_ok) return -1;
    g_br = (br_api_t){ fake_method, fake_invoke, fake_string_new, fake_object_new, fake_box, fake_class_from_name,
                       fake_domain, fake_assemblies, fake_image };
    return 0;
}

static void world(void) {
    klass_init(&k_win, "Game.View", "LobbyRoomWindow"); klass_init(&k_dict, "System.Collections.Generic", "Dictionary`2");
    klass_init(&k_ctrl, "Game.Ctrl", "LobbyRoomCtrl"); klass_init(&k_lmc, "Game.Ctrl", "LobbyMatchCtrl");
    klass_init(&k_room, "", "RoomInfo"); klass_init(&k_ht, "ExitGames.Client.Photon", "Hashtable");
    klass_init(&k_int, "System", "Int32"); klass_init(&k_str, "System", "String");
    klass_init(&k_exc, "System.Reflection", "TargetInvocationException"); klass_init(&k_other, "Game.View", "LobbyMatchWindow");
    klass_init(&k_sel, "Game.PL", "LobbyRoomInfo"); klass_init(&k_list, "System.Collections.Generic", "List`1");
    klass_init(&k_crw, "Game.View", "LobbyCreateRoomWindow");
    memset(win, 0, sizeof win); memset(dict, 0, sizeof dict); memset(entries, 0, sizeof entries);
    p64(win, (uintptr_t)&k_win); p64(win + BR_WIN_ROOMLIST, (uintptr_t)dict); i32(win + BR_WIN_TESTNAME, 77);
    p64(dict, (uintptr_t)&k_dict); p64(dict + 0x18, (uintptr_t)entries);
    // the order caches the window's constructor creates; a stale order left from an earlier session
    memset(names_list, 0, sizeof names_list); memset(order_dict, 0, sizeof order_dict);
    p64(names_list, (uintptr_t)&k_list); p64(order_dict, (uintptr_t)&k_dict);
    p64(win + BR_WIN_NAMES, (uintptr_t)names_list); p64(win + BR_WIN_NAMEDIC, (uintptr_t)order_dict);
    n_order_names = n_order_dic = 1; order_names[0] = order_keys[0] = 0x1234; order_vals[0] = 0x5678; throw_order_add_at = -1;
    // the create-room window: mGameModeTag +0x218
    memset(crw, 0, sizeof crw); p64(crw, (uintptr_t)&k_crw);
    memset(ctrl, 0, sizeof ctrl); p64(ctrl, (uintptr_t)&k_ctrl);
    memset(sel, 0, sizeof sel); p64(sel, (uintptr_t)&k_sel);
    p64(exc_obj, (uintptr_t)&k_exc);
    // LobbyMatchCtrl: klass via its .got slot (mapsel), AIMapId {33, 1}, the singleton via get_Instance's MethodInfo slot
    memset(lmc_inst, 0, sizeof lmc_inst); memset(lmc_statics, 0, sizeof lmc_statics); memset(aimap, 0, sizeof aimap);
    p64((void *)(g_il2cpp_base + MS_LOBBYMATCHCTRL_KLASS_RVA), (uintptr_t)&lmc_klass_var); lmc_klass_var = (uintptr_t)&k_lmc;
    i32(k_lmc.b + 0xE0, 1); p64(k_lmc.b + 0xB8, (uintptr_t)lmc_statics); p64(lmc_statics + 8, (uintptr_t)aimap);
    i32(aimap + 0x18, 2); i32(aimap + 0x20, 33); i32(aimap + 0x24, 1);
    p64(lmc_inst, (uintptr_t)&k_lmc); i32(lmc_inst + 0x10, 2);
    p64((void *)(g_il2cpp_base + MS_LOBBYMATCH_INST_MI_RVA), (uintptr_t)&mi_var); mi_var = (uintptr_t)mi;
    p64(mi + 0x20, (uintptr_t)gen); p64(gen + 0xC0, (uintptr_t)rgc); p64(rgc + 0x10, (uintptr_t)sg_klass);
    sg_klass[0x135] = 1; i32(sg_klass + 0xE0, 1); p64(sg_klass + 0xB8, (uintptr_t)sg_statics); p64(sg_statics, (uintptr_t)lmc_inst);
    // mapsel state: every map nav-ready, fresh session
    g_ms_ready = ~0ULL; g_ms_loadable = ~0ULL; g_ms_marker_state = 1; g_ms_session_map = 0; g_ms_pending = 0;
    g_ms_botless = 0; g_ms_botless_next = 0;
    heap_n = 0; n_created = 0; throw_create_at = -1; throw_join = 0; no_create_test = 0;
    calls_exit = calls_enter = calls_join = calls_getinst = 0;
}
static uintptr_t fill(void) { return br_h_fill((uintptr_t)win, 0, 0, 0, 0); }
static void select_row(int i) { p64(ctrl + BR_CTRL_SEL, (uintptr_t)sel); p64(sel + BR_SEL_ROOM, dict_value(i)); }
static uintptr_t join(void) { return br_h_join((uintptr_t)ctrl, 0, 0, 0, 0); }
static int row_name(int i) { char b[16]; str_of(g64((void *)(dict_value(i) + BR_RI_NAME)), b, sizeof b); return atoi(b); }

int main(int argc, char **argv) {
    if (argc < 2 || chdir(argv[1]) != 0) { printf("usage: browser_hosttest <scratch dir>\n"); return 1; }
    mkdir("browser_hosttest_files", 0700);
    unlink(MS_RECENT_FILE);
    void *img = mmap(0, 0x7400000, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_NORESERVE, -1, 0);
    if (img == MAP_FAILED) { printf("mmap failed\n"); return 1; }
    g_il2cpp_base = (uintptr_t)img;

    printf("fill: m_Test_A set, the dictionary rebuilt with one CreateRoom_Test row per ms_browser_rows entry\n");
    world();
    dict_add(mk_string("old"), alloc_obj(&k_room));   // a stale row from before: cleared
    CHECK(fill() == 0, "OnEnable always resumes the stock body");
    CHECK(win[BR_WIN_TEST_A] == 1, "m_Test_A not set");
    CHECK(dict_count() == 14 && n_created == 14 && g_br_n == 14, "fresh session: %d rows (%d created)", dict_count(), n_created);
    for (int i = 0; i < dict_count(); i++) {
        CHECK(row_name(i) == i + 1, "row %d named %d", i, row_name(i));
        CHECK(created_players[i] == 11 && created_max[i] == 12, "row %d players %d/%d", i, created_players[i], created_max[i]);
        CHECK(created_mode[i] == g_br_rows[i].mode && created_map[i] == g_br_rows[i].map && g_br_room[i] == dict_value(i),
              "row %d table", i);
    }
    CHECK(created_mode[0] == 2 && created_map[0] == 1, "first row Team@1 (%d@%d)", created_mode[0], created_map[0]);
    printf("fill: the window's order caches rebuilt in row order (the stock shuffle is skipped, no stale names)\n");
    CHECK(n_order_names == 14 && n_order_dic == 14, "order caches: %d names, %d entries", n_order_names, n_order_dic);
    for (int i = 0; i < n_order_names && i < 14; i++)
        CHECK(order_names[i] == g64((void *)(dict_value(i) + BR_RI_NAME)) && order_keys[i] == order_names[i] &&
              order_vals[i] == dict_value(i), "order %d", i);

    printf("join: pending = row map, tag = row mode, IsMatch/IsClickQuickStart set, Exit, MatchingJoinRoom -> ms_h_join picks it\n");
    int team3 = ms_rows_find(g_br_rows, g_br_n, 2, 3);
    select_row(team3);
    CHECK(join() == (uintptr_t)cnr_ret_stub, "our row: the stock method is skipped");
    CHECK(calls_exit == 1 && calls_join == 1 && calls_enter == 0, "exit %d join %d", calls_exit, calls_join);
    CHECK(g32(aimap + 0x20) == 3 && g32(aimap + 0x24) == 3 && g_ms_last_src == MS_SRC_PENDING && g_ms_pending == 0,
          "Team@3: aimap {%d,%d} src %d", g32(aimap + 0x20), g32(aimap + 0x24), g_ms_last_src);
    CHECK(g32(lmc_inst + 0x10) == 2 && lmc_inst[BR_LMC_QUICK] == 1 && lmc_statics[0] == 1, "tag / quick start / IsMatch");

    printf("join a KEEP-mode row (Peace): the room mode is written although ms_writes_tag(4) is false\n");
    world(); fill();
    select_row(ms_rows_find(g_br_rows, g_br_n, 4, 33));
    CHECK(join() == (uintptr_t)cnr_ret_stub && g32(lmc_inst + 0x10) == 4 && g32(aimap + 0x20) == 33 && g_ms_last_src == MS_SRC_KEEP,
          "Peace row: tag %d aimap %d src %d", g32(lmc_inst + 0x10), g32(aimap + 0x20), g_ms_last_src);
    printf("join the hide-and-seek row: its real map 32 (W3 pool), mode 7\n");
    world(); fill();
    select_row(ms_rows_find(g_br_rows, g_br_n, 7, 32));
    CHECK(join() == (uintptr_t)cnr_ret_stub && g32(lmc_inst + 0x10) == 7 && g32(aimap + 0x20) == 32 && g_ms_last_src == MS_SRC_PENDING,
          "HnS row: tag %d aimap %d src %d", g32(lmc_inst + 0x10), g32(aimap + 0x20), g_ms_last_src);
    world(); fill();
    select_row(ms_rows_find(g_br_rows, g_br_n, 3, 33));
    join();
    CHECK(g32(lmc_inst + 0x10) == 3 && g32(aimap + 0x20) == 33 && g_ms_last_src == MS_SRC_FALLBACK, "FFA row on 33 (fallback)");

    printf("recent rooms: CreateRoom + LoadNavMeshScenes record (mode, map); the next fill lists it first\n");
    world();
    ms_h_createroom(0, 12, 0, 0, 20);
    ms_h_navload(0, 59, 0, 0, 0);
    CHECK(g_ms_recent.n >= 1 && g_ms_recent.r[0].mode == 20 && g_ms_recent.r[0].map == 59, "recorded");
    FILE *f = fopen(MS_RECENT_FILE, "r");
    char line[32] = { 0 };
    CHECK(f && fgets(line, sizeof line, f) && strcmp(line, "20 59\n") == 0, "file: %s", line);
    if (f) fclose(f);
    g_ms_session_map = 0;   // as in a new app session (the recent list is kept on disk)
    fill();
    CHECK(g_br_rows[0].mode == 20 && g_br_rows[0].map == 59 && g_br_rows[0].recent && created_mode[0] == 20 && created_map[0] == 59,
          "recent row first");
    CHECK(n_order_names == g_br_n && order_vals[0] == dict_value(0) && order_vals[0] == g_br_room[0], "recent row first in the display order");
    ms_h_navload(0, 33, 0, 0, 0);   // without a CreateRoom before it nothing is recorded
    CHECK(g_ms_recent.r[0].mode == 20 && g_ms_recent.n == 1, "navload alone records nothing");

    printf("after the first match (session lock): only session-map rows; a stale widget does not join\n");
    world(); fill();
    int old_n = g_br_n;
    uintptr_t old_room = dict_value(ms_rows_find(g_br_rows, g_br_n, 2, 55));
    g_ms_session_map = 28;
    fill();
    CHECK(old_n == 14 && g_br_n == 1 && g_br_rows[0].mode == 2 && g_br_rows[0].map == 28, "session 28: %d rows", g_br_n);
    CHECK(n_order_names == 1 && n_order_dic == 1 && order_vals[0] == dict_value(0), "order caches: only the current row");
    // embNAV2: with the nav swap ready there is no session lock, so after an HnS match on 32 every row is offered again
    g_nav_state = NAV_READY; g_ms_session_map = 32;
    fill();
    // (15: without the lock the first-map rule is gone too, so PartyWars on 15 is offered, as with cnr_mapsel_multi)
    CHECK(g_br_n == 15 && ms_rows_find(g_br_rows, g_br_n, 2, 3) >= 0 && ms_rows_find(g_br_rows, g_br_n, 20, 15) >= 0,
          "nav swap ready, session 32: %d rows (all)", g_br_n);
    g_nav_state = NAV_FAILED;
    fill();
    CHECK(g_br_n == 1 && g_br_rows[0].mode == 7 && g_br_rows[0].map == 32, "swap failed: the HnS session rule again (%d rows)", g_br_n);
    g_nav_state = NAV_UNKNOWN; g_ms_session_map = 28;
    fill();
    p64(ctrl + BR_CTRL_SEL, (uintptr_t)sel); p64(sel + BR_SEL_ROOM, old_room);   // the widget still shows the old Team@55 ("6")
    CHECK(join() == 0 && calls_join == 0, "a name beyond the current rows runs the stock method");
    select_row(0);
    p64(sel + BR_SEL_ROOM, (uintptr_t)alloc_obj(&k_room));
    p64((uint8_t *)g64(sel + BR_SEL_ROOM) + BR_RI_NAME, (uintptr_t)mk_string("1"));   // same name, another object
    CHECK(join() == 0 && calls_join == 0, "same name, different RoomInfo: stock");
    select_row(0);
    CHECK(join() == (uintptr_t)cnr_ret_stub && g32(aimap + 0x20) == 28 && g_ms_last_src == MS_SRC_SESSION, "session row joins");

    printf("CreateRoom_Test throws (stripped reflection): the rest of the rows are built directly\n");
    world(); throw_create_at = 3;
    fill();
    CHECK(g_br_n == 14 && dict_count() == 14 && n_created == 3, "direct fallback: %d rows (%d by CreateRoom_Test)", g_br_n, n_created);
    for (int i = 0; i < dict_count(); i++) CHECK(row_name(i) == i + 1 && g_br_room[i] == dict_value(i), "row %d name %d", i, row_name(i));
    uint8_t *d5 = (uint8_t *)dict_value(5);
    CHECK(d5[BR_RI_MAXPLAYERS] == 12 && g32(d5 + BR_RI_COUNT) == 11 && d5[BR_RI_OPEN] == 1 && d5[BR_RI_OPEN + 1] == 1, "direct row fields");
    select_row(5);
    CHECK(join() == (uintptr_t)cnr_ret_stub && calls_join == 1, "a direct row joins");
    world(); no_create_test = 1;
    fill();
    CHECK(g_br_n == 14 && n_created == 0, "no CreateRoom_Test method: all direct (%d)", g_br_n);

    printf("order cache failure: both caches cleared again (stock shuffle), the rows stay\n");
    world(); throw_order_add_at = 4;
    fill();
    CHECK(g_br_n == 14 && dict_count() == 14 && n_order_names == 0 && n_order_dic == 0, "undo: %d names %d entries",
          n_order_names, n_order_dic);
    world(); p64(win + BR_WIN_NAMES, 0);
    fill();
    CHECK(g_br_n == 14 && n_order_dic == 1, "no name list: caches untouched, rows kept");

    printf("create-room Match (room list on): the create-room mode becomes the room mode, IsMatch / IsClickQuickStart set\n");
    world(); fill();
    int32_t modes[] = { 7, 4, 10, 2 };
    for (int t = 0; t < 4; t++) {
        world(); g_ms_rooms_on = 1;
        lmc_statics[0] = 0; lmc_inst[BR_LMC_QUICK] = 0; i32(lmc_inst + 0x10, 2);   // after OnDisable (tag 2) and Exit
        i32(crw + MS_CRW_MODE, modes[t]);
        CHECK(ms_h_press((uintptr_t)crw, 0, 0, 0, 0) == 0, "P resumes the stock body");
        // RandomMatchRoom -> MatchingJoinRoom(mode, flag) (HnS through the 0x3FAB58C redirect): the entry stub runs H
        ms_h_join((uintptr_t)lmc_inst, (uintptr_t)modes[t], modes[t] == 7 ? 0 : 1, 0, 0);
        CHECK(g32(lmc_inst + 0x10) == modes[t] && lmc_statics[0] == 1 && lmc_inst[BR_LMC_QUICK] == 1,
              "create-room mode %d: tag %d IsMatch %d quick %d (OnConnectedToMaster reads the tag as CreateRoom's mode)",
              modes[t], g32(lmc_inst + 0x10), lmc_statics[0], lmc_inst[BR_LMC_QUICK]);
    }
    world(); g_ms_rooms_on = 0; i32(crw + MS_CRW_MODE, 7);
    ms_h_press((uintptr_t)crw, 0, 0, 0, 0);
    CHECK(g32(lmc_inst + 0x10) == 2 && lmc_statics[0] == 0, "room list off (cnr_no_rooms): create-room state untouched");
    world(); g_ms_rooms_on = 1; i32(crw + MS_CRW_MODE, 7); p64(crw, (uintptr_t)&k_other);
    ms_h_press((uintptr_t)crw, 0, 0, 0, 0);
    CHECK(g32(lmc_inst + 0x10) == 2 && lmc_statics[0] == 0, "x0 not a LobbyCreateRoomWindow: nothing written");
    world(); g_ms_rooms_on = 1; i32(crw + MS_CRW_MODE, 7); p64(sg_statics, 0);
    ms_h_press((uintptr_t)crw, 0, 0, 0, 0);
    CHECK(g32(lmc_inst + 0x10) == 2 && lmc_statics[0] == 0, "no LobbyMatchCtrl singleton: nothing written");
    world(); g_ms_rooms_on = 1; i32(crw + MS_CRW_MODE, 7);
    mkdir("browser_hosttest_files", 0700);
    FILE *off2 = fopen(MS_MARKER_OFF, "w"); if (off2) fclose(off2);
    ms_h_press((uintptr_t)crw, 0, 0, 0, 0);
    CHECK(g32(lmc_inst + 0x10) == 7 && lmc_statics[0] == 1, "cnr_no_mapsel does not switch the room state off");
    unlink(MS_MARKER_OFF);
    g_ms_rooms_on = 0;

    printf("guards: wrong class, no dictionary, API missing, cnr_no_mapsel; join without a selection or LobbyMatchCtrl\n");
    world(); p64(win, (uintptr_t)&k_other);
    CHECK(fill() == 0 && win[BR_WIN_TEST_A] == 0 && dict_count() == 0, "wrong class untouched");
    world(); p64(win + BR_WIN_ROOMLIST, 0);
    CHECK(fill() == 0 && win[BR_WIN_TEST_A] == 0, "no dictionary");
    world(); fill();
    CHECK(join() == 0 && calls_join == 0, "nothing selected: stock");
    p64(ctrl + BR_CTRL_SEL, (uintptr_t)sel); p64(sel + BR_SEL_ROOM, 0);
    CHECK(join() == 0, "selection without a RoomInfo: stock");
    select_row(0); lmc_klass_var = 0x20013C8FULL;   // LobbyMatchCtrl class unresolved
    CHECK(join() == 0 && calls_exit == 0 && g_ms_pending == 0, "no LobbyMatchCtrl: stock, nothing written");
    world(); fill(); p64(sg_statics, 0);             // the singleton not created yet: get_Instance creates it
    select_row(0);
    CHECK(join() == (uintptr_t)cnr_ret_stub && calls_getinst == 1 && calls_join == 1, "get_Instance path");
    world(); fill(); throw_join = 1;
    select_row(0);
    CHECK(join() == (uintptr_t)cnr_ret_stub && calls_enter == 1 && g_ms_pending == 0, "MatchingJoinRoom threw: back to the list");
    world(); mkdir("browser_hosttest_files", 0700);
    FILE *off = fopen(MS_MARKER_OFF, "w"); if (off) fclose(off);
    fill();
    CHECK(g_br_n == 0 && dict_count() == 0, "cnr_no_mapsel: no rows");
    unlink(MS_MARKER_OFF);
    world(); g_br_api_state = 0; resolve_ok = 0;
    CHECK(fill() == 0 && g_br_n == 0 && win[BR_WIN_TEST_A] == 0, "API missing: stock list");
    fill();
    CHECK(resolves >= 1 && g_br_api_state == -1, "resolve tried once and remembered");
    resolve_ok = 1; g_br_api_state = 0;

    (void)ms_h_initai; (void)mapsel_battle_start; (void)ms_h_addnav; (void)mapsel_nav_install;   // mapsel_hosttest covers them
    unlink(MS_RECENT_FILE); unlink(MS_RECENT_FILE ".tmp"); rmdir("browser_hosttest_files");
    munmap(img, 0x7400000);
    if (g_bad) { printf("browser host test FAILED\n"); return 1; }
    printf("browser host test passed (fill, display order, join, create-room room state, recent rooms, direct rows, guards on fake il2cpp objects)\n");
    return 0;
}
