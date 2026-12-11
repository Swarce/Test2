// browser.c -- the classic lobby's room list filled with local bot rooms (embROOM1; design docs/design/server-browser.md,
// research design Part B with the checker's K2 corrections and the user decisions of 2026-12-10). #included by boot.c
// after mapsel.c; compiled unchanged by the host test browser_hosttest.c against fake il2cpp objects and a fake il2cpp API.
// The rules (which rows, recent rooms, the name parser, the code words) are in mapsel_pure.h, next to ms_pick, and are
// host-tested by mapsel_selftest.c against the same session-lock rules.
//
// Two handlers on TF_FUNC | TF_ROOM entry-trace stubs (trace_targets.h); functional, so not behind cnr_diag; off with
// files/cnr_no_rooms (together with the room-list words). Both run on the Unity main thread.
//   br_h_fill  LobbyRoomWindow::OnEnable 0x4402BA0 (x0 = the window), before the stock body, on EVERY OnEnable:
//                - sets the window's own dev flag m_Test_A (+0x144): GetAllSortedRoomList (0x44044A0) then lists
//                  mRoomList.Values (+0x148) instead of PhotonNetwork.GetRoomList(), which is always empty offline;
//                - clears mRoomList (Dictionary.Clear) and adds one row per ms_browser_rows() entry with the game's own dev
//                  factory CreateRoom_Test(11, 12, "", mode, "<map id>", 1) 0x4406CB8, so the rows carry the lobby
//                  properties a real room has (map, version, mode as text, password, LV) and the stock tabs, search,
//                  full-room filter and paging work on them. The row name is CreateRoom_Test's counter mTestRoomName
//                  (+0x44), set to i+1 before row i, so rows are named "1".."N" (the name field is never overwritten:
//                  checker K2.3). If CreateRoom_Test throws (stripped reflection: ForcedCall_*), the remaining rows are
//                  built directly: RoomInfo(name, Hashtable) + raw stores (maxPlayers, PlayerCount, open, visible) +
//                  Dictionary.Add (checker K2.6);
//                - records each row's RoomInfo* (read from the dictionary's entries, never dereferenced later) so the join
//                  handler can tell a current row from a stale widget;
//                - rebuilds the window's order caches (mLastAllRoomNameList +0xF8, mLastAllRoomInfoDic +0x100) in row
//                  order, so the stock list shows the rows in that order (recent rooms first) instead of shuffling them,
//                  and no row of an earlier fill lingers (br_order_cache).
//              The window's dictionary keeps the rows alive (no GC handle). Logs `browser: rows=N session=M ...`.
//   br_h_join  LobbyRoomCtrl::JoinRoomAndStart 0x3FADC80 (x0 = the ctrl; the Join button and the double tap). Selection:
//              ctrl+0x18 LobbyRoomInfo -> +0xC8 RoomInfo -> +0x40 name. One of our rows (its name "<i+1>" and, if
//              recorded, the same RoomInfo*): checker K2.2 —
//                1. the row's map becomes the pending selection (ms_set_pending, like the create-room picker);
//                2. LobbyMatchCtrl singleton (Singleton get_Instance .got 0x73007C0, read along get_Instance's path; one
//                   invoke of get_Instance if still null): mSearchGameModeTag (+0x10) = the row's mode, IsClickQuickStart
//                   (+0x34) = 1 and the static IsMatch = 1, as LobbyMatchCtrl::Enter (0x3FAB2F4) and MatchingGame
//                   (0x43FEA80) leave them before the Match button calls MatchingJoinRoom;
//                3. LobbyRoomCtrl::Exit (closes the room list), then LobbyMatchCtrl::MatchingJoinRoom(mode, false) through
//                   il2cpp_runtime_invoke: the Match button's own chain (ms_h_join picks the map with pending = row map,
//                   the short matching screen, the L2 AI branch, CreateRoom, the scene, the bots);
//                4. resumes at cnr_ret_stub (the stock method would answer "not connected" / "no such room").
//              Any other selection (none, a stale widget, a foreign room) runs the stock method unchanged.
// Managed calls: only through il2cpp_runtime_invoke (exceptions come back in `exc`, never unwind through this code), and
// only after the il2cpp API resolved through a dlopen handle on the loaded libil2cpp.so (RTLD_DEFAULT does not see its
// exports on Android: embDBG2, device-proven). Every game read goes through safe_read. Expected; to be confirmed on a
// device.

#define BR_WIN_TEST_A     0x144   // LobbyRoomWindow.m_Test_A (bool)
#define BR_WIN_ROOMLIST   0x148   // LobbyRoomWindow.mRoomList (Dictionary<string, RoomInfo>)
#define BR_WIN_NAMES      0xF8    // LobbyRoomWindow.mLastAllRoomNameList (List<string>: the display order)
#define BR_WIN_NAMEDIC    0x100   // LobbyRoomWindow.mLastAllRoomInfoDic (Dictionary<string, RoomInfo>)
#define BR_WIN_TESTNAME   0x44    // LobbyRoomWindow.mTestRoomName (int; CreateRoom_Test's name counter)
#define BR_CTRL_SEL       0x18    // LobbyRoomCtrl.mSelectRoomInfo (LobbyRoomInfo)
#define BR_SEL_ROOM       0xC8    // LobbyRoomInfo._mRoomInfo (RoomInfo)
#define BR_RI_MAXPLAYERS  0x20    // RoomInfo.maxPlayersField (byte)
#define BR_RI_OPEN        0x38    // RoomInfo.openField / visibleField (+0x39)
#define BR_RI_NAME        0x40    // RoomInfo.nameField (string)
#define BR_RI_COUNT       0x50    // RoomInfo.<PlayerCount>k__BackingField
#define BR_DICT_ENTRIES   0x18    // Dictionary<,>._entries (Entry[]: 0x18 bytes each from +0x20; value at +0x10)
#define BR_DICT_COUNT     0x20    // Dictionary<,>._count (Clear sets it to 0; Add appends at entries[_count])
#define BR_LMC_TAG        0x10    // LobbyMatchCtrl.mSearchGameModeTag
#define BR_LMC_QUICK      0x34    // LobbyMatchCtrl.IsClickQuickStart
#define BR_PLAYERS        11      // 11 bots; one free slot keeps the row visible under the full-room filter
#define BR_MAX_PLAYERS    12
#define BR_LV             1       // the dev factory's own value (RoomTest 0x4403878)
#define BR_VERSION        "v18.6.0"   // CreateRoom_Test's version literal, for the direct rows

// The il2cpp C API the handlers use (resolved once on the device; the host test fills it with fakes).
typedef struct {
    void *(*method_from_name)(void *klass, const char *name, int argc);
    void *(*invoke)(void *method, void *obj, void **params, void **exc);
    void *(*string_new)(const char *s);
    void *(*object_new)(void *klass);
    void *(*value_box)(void *klass, void *data);
    void *(*class_from_name)(void *image, const char *ns, const char *name);
    void *(*domain_get)(void);
    void **(*domain_get_assemblies)(void *domain, size_t *n);
    void *(*assembly_get_image)(void *assembly);
} br_api_t;
static br_api_t g_br;
static int g_br_api_state;                 // 0 not tried, 1 ok, -1 failed (logged once)

static ms_row_t g_br_rows[MS_BROWSER_MAX_ROWS];
static uintptr_t g_br_room[MS_BROWSER_MAX_ROWS];   // each row's RoomInfo* at fill time (read only during that fill)
static int g_br_n;                          // rows of the last fill
static int g_br_fills;                      // fills since the start (host test reads it)
static int g_br_joins;                      // joins started (host test reads it)

#ifndef BR_RESOLVE_API
static int br_resolve_api(void) {
    void *h = 0;
    if (g_il2cpp_path[0]) h = dlopen(g_il2cpp_path, RTLD_NOW | RTLD_NOLOAD);
    if (!h) h = dlopen("libil2cpp.so", RTLD_NOW | RTLD_NOLOAD);
    if (!h && g_il2cpp_path[0]) h = dlopen(g_il2cpp_path, RTLD_NOW);   // embDBG2's last tier: a refcount bump on the
    if (!h) h = dlopen("libil2cpp.so", RTLD_NOW);                       // library that is already loaded
    if (!h) { LOGW("browser: libil2cpp.so handle not found: %s", dlerror()); return -1; }
    g_br.method_from_name = (void *(*)(void *, const char *, int))dlsym(h, "il2cpp_class_get_method_from_name");
    g_br.invoke = (void *(*)(void *, void *, void **, void **))dlsym(h, "il2cpp_runtime_invoke");
    g_br.string_new = (void *(*)(const char *))dlsym(h, "il2cpp_string_new");
    g_br.object_new = (void *(*)(void *))dlsym(h, "il2cpp_object_new");
    g_br.value_box = (void *(*)(void *, void *))dlsym(h, "il2cpp_value_box");
    g_br.class_from_name = (void *(*)(void *, const char *, const char *))dlsym(h, "il2cpp_class_from_name");
    g_br.domain_get = (void *(*)(void))dlsym(h, "il2cpp_domain_get");
    g_br.domain_get_assemblies = (void **(*)(void *, size_t *))dlsym(h, "il2cpp_domain_get_assemblies");
    g_br.assembly_get_image = (void *(*)(void *))dlsym(h, "il2cpp_assembly_get_image");
    return g_br.method_from_name && g_br.invoke && g_br.string_new ? 0 : -1;   // the rest only for the direct rows
}
#define BR_RESOLVE_API br_resolve_api
#endif

static int br_api(void) {
    if (g_br_api_state == 0) {
        g_br_api_state = BR_RESOLVE_API() == 0 ? 1 : -1;
        if (g_br_api_state < 0) LOGW("browser: il2cpp API not resolved; the room list stays stock (empty)");
    }
    return g_br_api_state > 0;
}

static void *br_method(uintptr_t obj, const char *name, int argc) {
    uintptr_t k = 0;
    if (safe_ptr(obj, &k)) return 0;
    return g_br.method_from_name((void *)k, name, argc);
}
// One managed call; 0 on success, -1 if the method is missing or threw (logged with `what`).
static int br_call(uintptr_t obj, const char *name, int argc, void **args, const char *what) {
    void *m = br_method(obj, name, argc), *exc = 0;
    if (!m) { LOGW("browser: %s: method %s/%d not found", what, name, argc); return -1; }
    g_br.invoke(m, (void *)obj, args, &exc);
    if (exc) {
        char cls[64];
        trace_class_name((uintptr_t)exc, cls, sizeof cls);
        LOGW("browser: %s: %s threw %s", what, name, cls);
        return -1;
    }
    return 0;
}

// The newest entry's value of a Dictionary<string, RoomInfo> right after an Add (entries fill in order after Clear).
static uintptr_t br_dict_last(uintptr_t dict) {
    uintptr_t entries = 0, v = 0; int32_t count = 0;
    if (safe_read(dict + BR_DICT_COUNT, &count, 4) || count < 1 || count > 4096 || safe_ptr(dict + BR_DICT_ENTRIES, &entries) ||
        safe_ptr(entries + 0x20 + (uintptr_t)(count - 1) * 0x18 + 0x10, &v))
        return 0;
    return v;
}

// A class by namespace and name, from any loaded assembly (direct rows only).
static void *br_find_class(const char *ns, const char *name) {
    if (!g_br.domain_get || !g_br.domain_get_assemblies || !g_br.assembly_get_image || !g_br.class_from_name) return 0;
    size_t n = 0;
    void *d = g_br.domain_get(), **as = d ? g_br.domain_get_assemblies(d, &n) : 0;
    for (size_t i = 0; as && i < n; i++) {
        void *img = g_br.assembly_get_image(as[i]);
        void *k = img ? g_br.class_from_name(img, ns, name) : 0;
        if (k) return k;
    }
    return 0;
}

// Row i built without CreateRoom_Test (checker K2.6 fallback): the same lobby properties, name "<i+1>". 0 on success.
static int br_direct_row(uintptr_t win, uintptr_t dict, int i, const ms_row_t *r) {
    static void *k_room, *k_ht, *k_int;
    if (!k_room) k_room = br_find_class("", "RoomInfo");
    if (!k_ht) k_ht = br_find_class("ExitGames.Client.Photon", "Hashtable");
    if (!k_int) k_int = br_find_class("System", "Int32");
    if (!k_room || !k_ht || !k_int || !g_br.object_new || !g_br.value_box) {
        LOGW("browser: direct rows unavailable (RoomInfo %p Hashtable %p Int32 %p)", k_room, k_ht, k_int);
        return -1;
    }
    char num[12], map[12], mode[12];
    snprintf(num, sizeof num, "%d", i + 1); snprintf(map, sizeof map, "%d", r->map); snprintf(mode, sizeof mode, "%d", r->mode);
    int32_t lv = BR_LV;
    uintptr_t ht = (uintptr_t)g_br.object_new(k_ht), room = (uintptr_t)g_br.object_new(k_room);
    void *name = g_br.string_new(num);
    if (!ht || !room || !name || br_call(ht, ".ctor", 0, 0, "direct row Hashtable")) return -1;
    const char *keys[] = { "map", "version", "mode", "password" };
    const char *vals[] = { map, BR_VERSION, mode, "" };
    for (int k = 0; k < 4; k++) {
        void *args[2] = { g_br.string_new(keys[k]), g_br.string_new(vals[k]) };
        if (br_call(ht, "set_Item", 2, args, "direct row property")) return -1;
    }
    void *lv_args[2] = { g_br.string_new("LV"), g_br.value_box(k_int, &lv) };
    if (br_call(ht, "set_Item", 2, lv_args, "direct row LV")) return -1;
    void *ctor_args[2] = { name, (void *)ht };
    if (br_call(room, ".ctor", 2, ctor_args, "direct row RoomInfo")) return -1;
    if (safe_write8(room + BR_RI_MAXPLAYERS, BR_MAX_PLAYERS) || safe_write32(room + BR_RI_COUNT, BR_PLAYERS) ||
        safe_write8(room + BR_RI_OPEN, 1) || safe_write8(room + BR_RI_OPEN + 1, 1))
        return -1;
    void *add_args[2] = { name, (void *)room };
    if (br_call(dict, "Add", 2, add_args, "direct row Add")) return -1;
    safe_write32(win + BR_WIN_TESTNAME, i + 2);   // keep CreateRoom_Test's counter in step
    return 0;
}

// The window's display order (review fix S3-R2). GetAllSortedRoomList (0x4404208) lists the rooms in the order of
// mLastAllRoomNameList (+0xF8, rooms from mLastAllRoomInfoDic +0x100; output loop 0x44047BC). When that list is empty it
// is filled by RoomConfigManager::RandomSortList (0x4404504 -> 0x30E5C98: each name inserted at Random.Next(Count+1)), a
// random permutation; later refreshes keep each known name's place and append new ones, and the loop that drops names no
// longer listed (0x44045F0..0x440465C) skips the entry after each removal, so rows of an earlier fill linger. Both caches
// exist from the window's constructor (0x4400934 / 0x440095C). Rebuilt here in row order (recent rooms first): Clear both,
// then List.Add(name) and Dictionary.Add(name, room) per row through invoke (the managed methods keep the GC barriers).
// With a non-empty name list the shuffle is skipped and the order stays ours. On a failure both are cleared again (the
// stock shuffle then orders the rows, as before). 0 on success.
static int br_order_cache(uintptr_t win, int n) {
    uintptr_t names = 0, dic = 0;
    if (safe_ptr(win + BR_WIN_NAMES, &names) || safe_ptr(win + BR_WIN_NAMEDIC, &dic)) {
        LOGW("browser: order caches not set (names %p dic %p); stock row order", (void *)names, (void *)dic);
        return -1;
    }
    if (br_call(names, "Clear", 0, 0, "order: names Clear") || br_call(dic, "Clear", 0, 0, "order: dic Clear")) return -1;
    for (int i = 0; i < n; i++) {
        uintptr_t name = 0;
        if (!g_br_room[i] || safe_ptr(g_br_room[i] + BR_RI_NAME, &name)) { LOGW("browser: order: row %d has no RoomInfo name", i); goto undo; }
        void *a1[1] = { (void *)name }, *a2[2] = { (void *)name, (void *)g_br_room[i] };
        if (br_call(names, "Add", 1, a1, "order: names Add") || br_call(dic, "Add", 2, a2, "order: dic Add")) goto undo;
    }
    return 0;
undo:
    br_call(names, "Clear", 0, 0, "order: names Clear (undo)");
    br_call(dic, "Clear", 0, 0, "order: dic Clear (undo)");
    return -1;
}

// The picker's view of this moment (ms_h_join builds the same, with the mode and the pending map of the Match).
static ms_in_t br_pick_state(void) {
    if (__atomic_load_n(&g_ms_marker_state, __ATOMIC_ACQUIRE) != 1) mapsel_load_marker();
    ms_in_t in = {
        .ready = __atomic_load_n(&g_ms_ready, __ATOMIC_RELAXED), .loadable = __atomic_load_n(&g_ms_loadable, __ATOMIC_RELAXED),
        .session_map = __atomic_load_n(&g_ms_session_map, __ATOMIC_RELAXED), .session_lock = access(MS_MARKER_MULTI, F_OK) != 0,
        .force = ms_read_force(), .no_hns = ms_no_hns(),
    };
    return in;
}

static uintptr_t br_h_fill(uintptr_t a0, uintptr_t a1, uintptr_t a2, uintptr_t a3, uintptr_t a4) {
    (void)a1; (void)a2; (void)a3; (void)a4;
    uintptr_t win = a0, dict = 0;
    if (!ms_class_is(win, "Game.View", "LobbyRoomWindow")) { LOGW("browser: OnEnable x0 %p is not a LobbyRoomWindow", (void *)win); return 0; }
    if (safe_ptr(win + BR_WIN_ROOMLIST, &dict)) { LOGW("browser: mRoomList not set; stock list"); return 0; }
    if (!br_api()) return 0;
    g_br_n = 0;   // the old rows are gone from here on: no join may match them
    if (access(MS_MARKER_OFF, F_OK) == 0) { LOGW("browser: map selection off (cnr_no_mapsel): no rows"); return 0; }
    ms_in_t st = br_pick_state();
    ms_recent_load();
    ms_row_t rows[MS_BROWSER_MAX_ROWS];
    int n = ms_browser_rows(&st, &g_ms_recent, rows, MS_BROWSER_MAX_ROWS);
    if (safe_write8(win + BR_WIN_TEST_A, 1)) { LOGW("browser: m_Test_A write failed; stock list"); return 0; }
    if (br_call(dict, "Clear", 0, 0, "clear")) return 0;
    void *m_test = br_method(win, "CreateRoom_Test", 6);
    int added = 0, direct = 0, recent = 0;
    for (int i = 0; i < n; i++) {
        int ok = -1;
        if (m_test && !direct) {
            int32_t players = BR_PLAYERS, mode = rows[i].mode, lv = BR_LV; uint8_t maxp = BR_MAX_PLAYERS;
            char map[12];
            snprintf(map, sizeof map, "%d", rows[i].map);
            void *args[6] = { &players, &maxp, g_br.string_new(""), &mode, g_br.string_new(map), &lv }, *exc = 0;
            safe_write32(win + BR_WIN_TESTNAME, i + 1);   // the row's name: "<i+1>" (the dictionary is empty of it)
            g_br.invoke(m_test, (void *)win, args, &exc);
            if (exc) {
                char cls[64];
                trace_class_name((uintptr_t)exc, cls, sizeof cls);
                LOGW("browser: CreateRoom_Test threw %s at row %d; building the rest directly", cls, i);
                direct = 1;
            } else ok = 0;
        }
        if (ok != 0 && (direct || !m_test)) { direct = 1; ok = br_direct_row(win, dict, i, &rows[i]); }
        if (ok != 0) { LOGW("browser: row %d (mode %d map %d) not added; stopping", i, rows[i].mode, rows[i].map); break; }
        g_br_rows[i] = rows[i];
        g_br_room[i] = br_dict_last(dict);
        recent += rows[i].recent;
        added++;
    }
    g_br_n = added;
    g_br_fills++;
    int ordered = br_order_cache(win, added) == 0;
    char list[400]; int k = 0;
    list[0] = 0;
    for (int i = 0; i < added && k < (int)sizeof list - 16; i++)
        k += snprintf(list + k, sizeof list - (size_t)k, "%s%d@%d%s", i ? " " : "", g_br_rows[i].mode, g_br_rows[i].map,
                      g_br_rows[i].recent ? "r" : "");
    LOGI("browser: rows=%d session=%d lock=%s recent=%d via=%s order=%s [%s]", added, st.session_map, st.session_lock ? "on" : "off",
         recent, direct ? (m_test ? "CreateRoom_Test+direct" : "direct") : "CreateRoom_Test", ordered ? "rows" : "stock", list);
    return 0;
}

// The row index (0-based) the selected widget shows, or -1 when it is not one of the current rows.
static int br_selected_row(uintptr_t ctrl, uintptr_t *room_out) {
    uintptr_t sel = 0, room = 0, name = 0;
    int32_t len = 0;
    uint16_t w[8];
    *room_out = 0;
    if (safe_ptr(ctrl + BR_CTRL_SEL, &sel) || safe_ptr(sel + BR_SEL_ROOM, &room) || safe_ptr(room + BR_RI_NAME, &name) ||
        safe_read(name + 0x10, &len, 4) || len < 1 || len > 4 || safe_read(name + 0x14, w, (size_t)len * 2))
        return -1;
    *room_out = room;
    int idx = ms_utf16_uint(w, len, g_br_n);
    if (idx < 1) return -1;
    if (g_br_room[idx - 1] && g_br_room[idx - 1] != room) return -2;   // a widget left from an earlier fill
    return idx - 1;
}

static uintptr_t br_h_join(uintptr_t a0, uintptr_t a1, uintptr_t a2, uintptr_t a3, uintptr_t a4) {
    (void)a1; (void)a2; (void)a3; (void)a4;
    uintptr_t ctrl = a0, room = 0;
    int i = br_selected_row(ctrl, &room);
    if (i == -2) { LOGW("browser: join: the selected row is from an earlier list; stock path"); return 0; }
    if (i < 0) return 0;   // not ours (or nothing selected): the stock method decides
    if (!br_api()) return 0;
    const ms_row_t r = g_br_rows[i];
    uintptr_t k = ms_lobbymatchctrl_klass(), inst = ms_singleton(MS_LOBBYMATCH_INST_MI_RVA), ok = 0, st = 0;
    if (!inst && k) {   // never created yet: get_Instance creates it (a static generic method)
        uintptr_t mi = ms_got_var(MS_LOBBYMATCH_INST_MI_RVA);
        void *exc = 0;
        if (mi) inst = (uintptr_t)g_br.invoke((void *)mi, 0, 0, &exc);
        if (exc) { LOGW("browser: join: Singleton<LobbyMatchCtrl>.get_Instance threw"); inst = 0; }
        else if (inst) LOGI("browser: join: LobbyMatchCtrl created through get_Instance");
    }
    if (!k || !inst || safe_read(inst, &ok, 8) || ok != k || safe_ptr(k + 0xB8, &st)) {
        LOGW("browser: join row=%d: LobbyMatchCtrl not available (klass %p inst %p); stock path", i + 1, (void *)k, (void *)inst);
        return 0;
    }
    int32_t mode = r.mode;
    uint8_t no = 0;
    ms_set_pending(r.map);
    if (safe_write32(inst + BR_LMC_TAG, mode) || safe_write8(inst + BR_LMC_QUICK, 1) || safe_write8(st, 1)) {
        __atomic_store_n(&g_ms_pending, 0, __ATOMIC_RELEASE);
        LOGW("browser: join row=%d: LobbyMatchCtrl writes failed; stock path", i + 1);
        return 0;
    }
    br_call(ctrl, "Exit", 0, 0, "join: LobbyRoomCtrl.Exit");   // closes the list; a failure only leaves it open
    g_br_joins++;
    void *args[2] = { &mode, &no };
    if (br_call(inst, "MatchingJoinRoom", 2, args, "join: MatchingJoinRoom")) {
        __atomic_store_n(&g_ms_pending, 0, __ATOMIC_RELEASE);
        br_call(ctrl, "Enter", 0, 0, "join: LobbyRoomCtrl.Enter (back to the list)");
        return (uintptr_t)cnr_ret_stub;
    }
    LOGI("browser: join row=%d mode=%d map=%d%s pick=%d src=%s", i + 1, r.mode, r.map, r.recent ? " (recent)" : "",
         g_ms_last_pick, g_ms_last_src >= 0 ? MS_SRC_NAME[g_ms_last_src] : "none");
    return (uintptr_t)cnr_ret_stub;
}
