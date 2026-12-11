// mapsel_nav.c -- the per-battle nav-mesh swap (embNAV2; design docs/design/navmesh.md "Nav-mesh swap"). #included by
// mapsel.c. The rules (plan, verification, session lock, build-id parse, the address and word tables) are in
// navswap_pure.h and host-tested by mapsel_selftest.c; this file is the device glue, run on fake engine functions by
// mapsel_hosttest.c.
//
// One functional entry hook (TRACE_TARGETS row "NavMesh::AddNavMeshData", TF_FUNC | TF_ARM, outside the cnr_diag gate)
// replaces the managed NavMesh::AddNavMeshData 0x6C68CEC. Its only caller is LoadNavMeshScenes (0x330AE94), once per
// battle scene on the Unity main thread, after the previous battle's scene and bots are gone and before
// InitAllAIPlayer (0x330AE9C) creates the new bots. The handler:
//   1. validates the incoming NavMeshData first (wrapper non-null, m_CachedPtr non-null, the native object's vptr is the
//      NavMeshData vtable): anything else resumes the stock method (which throws its own ArgumentNullException for a
//      dead wrapper, as today), so no managed exception can start inside our C frames from bad input;
//   2. reads the engine's surface table (mgr+0xF8/+0x100, records of 0x58) and logs it (`nav: before ...`);
//   3. KEEP: a surface we recorded still carries this native object (a repeat of the loaded map): add nothing;
//   4. removes every surface this session recorded with NavMeshManager::UnloadData(GetNavMeshManager(), id) and
//      re-reads the table; for a surface still there it calls the NavMeshData slot 2 (MainThreadCleanup = PurgeData by
//      data pointer) after checking the object's vptr, and re-reads again (files/cnr_nav_slot2: slot 2 only);
//   5. clean table: AddNavMeshDataInternal(data) 0x6C68DC4 (the icall wrapper; the caller drops w0 anyway), records the
//      returned id, logs `nav: added ...` and resumes at cnr_ret_stub;
//   6. a surface of ours survives both routes: nothing is added, this battle is bot-less (g_ms_botless: ms_h_initai
//      skips InitAllAIPlayer, which runs next) and the swap is latched NAV_FAILED: the one-map-per-session rule comes
//      back with the map still loaded as the session map. Two overlapping meshes are never created: after a failure only
//      a repeat of a surface of ours is kept; other data is added (stock) only once nothing of ours is left, else that
//      battle is bot-less too (nav_failed_no_add). A table unreadable right after an add also latches NAV_FAILED.
// Every engine function is called exactly where the stock code calls the add icall (main thread, inside
// LoadNavMeshScenes). The only managed call is AddNavMeshDataInternal, made after the checks above; cnr_trace_common
// carries CFI, so if it threw anyway the exception would unwind into LoadNavMeshScenes as if AddNavMeshData had thrown.
// libunity is resolved once (gate thread, after libil2cpp): dl_iterate_phdr, GNU build-id from its PT_NOTE, then every
// word of NAV_LU_WORDS, the vtable slot and AddNavMeshDataInternal's first words; any mismatch = NAV_OFF (old rule).
// NAV_READY needs both that check and the installed AddNavMeshData hook (boot.c reports the row's install result through
// mapsel_nav_hook_result): until both are in, the state stays NAV_UNKNOWN (the old rule, lock on); a hook that is refused
// or never decoded = NAV_OFF, so the lock never drops while nothing would remove the previous surface.
// Start markers (read once, at the resolution): files/cnr_no_mapsel or files/cnr_nav_lock = NAV_OFF (cnr_nav_lock also
// forces the session lock, whatever cnr_mapsel_multi says); files/cnr_nav_slot2 = use only the slot-2 route (device test).
// The status page's "bot map swap" switch writes / deletes cnr_nav_lock (server/Services/LoaderSwitches.cs SetNavSwap).
// Crash breadcrumb: files/cnr_nav_inflight exists only while the handler is inside its engine calls (UnloadData, slot 2,
// AddNavMeshDataInternal). Found at the next start, it means that run stopped there (a fault, an ANR kill, or an exception
// that unwound past us): the resolution deletes it, writes cnr_nav_lock (the old rule from then on, until the player
// switches the swap back on from the status page) and stays NAV_OFF, so a crash in the swap can never repeat every run.
// The state is written to files/cnr_nav_state (pid, state, reason) for the status page (server/Services/LoaderSwitches.cs).
#include <link.h>

#define MS_MARKER_NAV_LOCK  MS_FILES "cnr_nav_lock"
#define MS_MARKER_NAV_SLOT2 MS_FILES "cnr_nav_slot2"
#define MS_NAV_STATE_FILE   MS_FILES "cnr_nav_state"
#define MS_NAV_INFLIGHT     MS_FILES "cnr_nav_inflight"

// The engine entry points the handler calls. On the device they are bias + vaddr (libunity) and il2cpp base + RVA, set
// only after every check passed; the host test injects fakes.
typedef struct {
    void *(*getmgr)(void);                       // GetNavMeshManager
    void (*unload)(void *mgr, int32_t id);       // NavMeshManager::UnloadData
    void (*cleanup)(void *native);               // NavMeshData vtable slot 2 (MainThreadCleanup)
    int32_t (*addnav)(void *data, const void *mi);   // NavMesh::AddNavMeshDataInternal (mi unused: the wrapper overwrites x1)
    uintptr_t vptr;                              // NavMeshData vtable address (bias + NAV_LU_VTABLE)
} nav_engine_t;
static nav_engine_t g_nav_eng;
static int g_nav_state;                // NAV_* (navswap_pure.h); written by the gate thread once, then by the main thread
static char g_nav_why[120];
static int g_nav_force_lock;           // files/cnr_nav_lock at the resolution
static int g_nav_slot2;                // files/cnr_nav_slot2 at the resolution
static int g_nav_notfound;             // libunity.so was not loaded at the resolution (retried once at the first battle)
static int g_nav_retried, g_nav_busy;
static uintptr_t g_lu_bias;
// The AddNavMeshData hook as boot.c installed it: 0 not yet, 1 installed, -1 not installed (refused / never decoded /
// not wanted). g_nav_verified: the libunity check passed (g_nav_eng set). Both change under nav_tlock (gate thread, and
// the main thread's one retry), so the READY transition cannot be lost between them.
static int g_nav_hook, g_nav_verified, g_nav_tl;
static char g_nav_ok_why[120];
static void nav_tlock(void) { while (__atomic_exchange_n(&g_nav_tl, 1, __ATOMIC_ACQUIRE)) usleep(100); }
static void nav_tunlock(void) { __atomic_store_n(&g_nav_tl, 0, __ATOMIC_RELEASE); }
static nav_rec_t g_nav_rec[NAV_MAX_OURS];   // surfaces this session added (main thread only)
static int g_nav_nrec;
static int g_nav_cur_map;              // the map LoadNavMeshScenes was called with (ms_h_navload)

static int nav_state(void) { return __atomic_load_n(&g_nav_state, __ATOMIC_ACQUIRE); }
// The session lock as ms_pick and the room list see it now (navswap_pure.h ms_nav_session_lock).
static int ms_session_lock_now(void) {
    return ms_nav_session_lock(__atomic_load_n(&g_nav_force_lock, __ATOMIC_RELAXED), access(MS_MARKER_MULTI, F_OK) == 0, nav_state());
}

static void nav_write_state(void) {
    char buf[200];
    int st = nav_state();
    int n = snprintf(buf, sizeof buf, "pid %d\nstate %s\nwhy %s\n", (int)getpid(), nav_state_name(st), g_nav_why);
    if (n <= 0 || n >= (int)sizeof buf) return;
    int fd = open(MS_NAV_STATE_FILE ".tmp", O_WRONLY | O_CREAT | O_TRUNC | O_CLOEXEC, 0600);
    if (fd < 0) return;
    int ok = write(fd, buf, (size_t)n) == n;
    ok = close(fd) == 0 && ok;
    if (!ok || rename(MS_NAV_STATE_FILE ".tmp", MS_NAV_STATE_FILE) != 0) unlink(MS_NAV_STATE_FILE ".tmp");
}
static void nav_set_state(int st, const char *why) {
    snprintf(g_nav_why, sizeof g_nav_why, "%s", why);
    __atomic_store_n(&g_nav_state, st, __ATOMIC_RELEASE);
    nav_write_state();
}

// The crash breadcrumb (main thread): written just before the first engine call of a swap, removed after the last table
// re-read. A plain create is enough: a process that faults leaves the file in the kernel's cache.
static void nav_inflight_set(int map) {
    char b[64];
    int n = snprintf(b, sizeof b, "pid %d map %d\n", (int)getpid(), map);
    int fd = open(MS_NAV_INFLIGHT, O_WRONLY | O_CREAT | O_TRUNC | O_CLOEXEC, 0600);
    if (fd < 0) return;
    if (n > 0 && n < (int)sizeof b && write(fd, b, (size_t)n) != n) { /* the file's presence is what counts */ }
    close(fd);
}
static void nav_inflight_clear(void) { unlink(MS_NAV_INFLIGHT); }
// The resolution found the breadcrumb: the old rule from now on, until the player switches the swap back on (status page).
static void nav_after_crash(void) {
    unlink(MS_NAV_INFLIGHT);
    char b[200];
    int n = snprintf(b, sizeof b, "Bot map swap switched off by the loader: the previous run stopped inside a nav swap "
                     "(detected by pid %d). Switch it back on from the status page.\n", (int)getpid());
    int fd = open(MS_MARKER_NAV_LOCK, O_WRONLY | O_CREAT | O_TRUNC | O_CLOEXEC, 0600);
    if (fd >= 0) {
        if (n > 0 && n < (int)sizeof b && write(fd, b, (size_t)n) != n) { /* the file's presence is what counts */ }
        close(fd);
    }
}
static double nav_ms_since(const struct timespec *t0) {
    struct timespec t;
    clock_gettime(CLOCK_MONOTONIC, &t);
    return (double)(t.tv_sec - t0->tv_sec) * 1000.0 + (double)(t.tv_nsec - t0->tv_nsec) / 1e6;
}

typedef struct { uintptr_t bias; uintptr_t note; size_t notesz; int found; } nav_lu_find_t;
static int nav_lu_cb(struct dl_phdr_info *info, size_t size, void *data) {
    (void)size;
    nav_lu_find_t *f = (nav_lu_find_t *)data;
    const char *n = info->dlpi_name;
    size_t l = n ? strlen(n) : 0;
    if (l < 11 || strcmp(n + l - 11, "libunity.so") != 0 || (l > 11 && n[l - 12] != '/')) return 0;
    f->found = 1; f->bias = (uintptr_t)info->dlpi_addr;
    for (int i = 0; i < info->dlpi_phnum; i++)
        if (info->dlpi_phdr[i].p_type == PT_NOTE && !f->note) {
            f->note = f->bias + (uintptr_t)info->dlpi_phdr[i].p_vaddr; f->notesz = (size_t)info->dlpi_phdr[i].p_memsz;
        }
    return 1;
}

static void nav_log_ready(void) {
    LOGI("mapsel: nav-swap ready (libunity " NAV_LU_BUILD_ID_HEX " bias=%p, %d word groups ok, AddNavMeshData hooked)%s: the "
         "previous map's nav surface is removed before the next one is added; no one-map-per-session lock", (void *)g_lu_bias,
         NAV_N_LU_WORDS, __atomic_load_n(&g_nav_slot2, __ATOMIC_RELAXED) ? " slot2-only (files/cnr_nav_slot2)" : "");
}
// The libunity check passed (under nav_tlock): READY once the AddNavMeshData hook is in, NAV_UNKNOWN (lock on) while it
// is pending, NAV_OFF when it was not installed.
static void nav_verified_locked(const char *why) {
    g_nav_verified = 1;
    snprintf(g_nav_ok_why, sizeof g_nav_ok_why, "%s", why);
    if (g_nav_hook > 0) { nav_set_state(NAV_READY, why); nav_log_ready(); return; }
    if (g_nav_hook < 0) {
        nav_set_state(NAV_OFF, "libunity ok but the NavMesh::AddNavMeshData hook is not installed: one AI map per session");
        LOGW("mapsel: nav-swap off: the NavMesh::AddNavMeshData hook is not installed -> one AI map per session (old rule)");
        return;
    }
    char w[200];
    snprintf(w, sizeof w, "%s; AddNavMeshData hook pending (lock on)", why);
    nav_set_state(NAV_UNKNOWN, w);
    LOGI("mapsel: nav-swap: libunity words ok; the one-map-per-session lock stays until the AddNavMeshData hook is installed");
}
// boot.c gate thread: the AddNavMeshData row's install result (installed = install_trace returned 1; else refused, not
// wanted, or still not decoded when the install loop ended; `what` says which).
__attribute__((unused)) static void mapsel_nav_hook_result(int installed, const char *what) {
    nav_tlock();
    g_nav_hook = installed ? 1 : -1;
    int st = nav_state();
    if (installed && g_nav_verified && st == NAV_UNKNOWN) {
        nav_set_state(NAV_READY, g_nav_ok_why);
        nav_log_ready();
    } else if (!installed && (st == NAV_UNKNOWN || st == NAV_READY)) {
        char w[120];
        snprintf(w, sizeof w, "NavMesh::AddNavMeshData hook not installed (%s): one AI map per session", what);
        nav_set_state(NAV_OFF, w);
        LOGW("mapsel: nav-swap off: NavMesh::AddNavMeshData hook not installed (%s) -> one AI map per session (old rule)", what);
    }
    nav_tunlock();
}

// Resolve libunity and check every word; sets NAV_READY (with the hook), NAV_UNKNOWN (hook pending) or NAV_OFF with a reason (logged once). Gate thread at the
// start; once more from the first LoadNavMeshScenes if libunity.so was not loaded yet.
static void mapsel_nav_install(void) {
    if (__atomic_exchange_n(&g_nav_busy, 1, __ATOMIC_ACQUIRE)) return;
    char why[120];
    __atomic_store_n(&g_nav_notfound, 0, __ATOMIC_RELAXED);
    int crashed = access(MS_NAV_INFLIGHT, F_OK) == 0;   // the previous run stopped inside a swap's engine calls
    if (crashed) {
        nav_after_crash();
        LOGW("mapsel: nav-swap: files/cnr_nav_inflight found: the previous run stopped inside a nav swap; files/cnr_nav_lock "
             "written (the old rule until the bot map swap is switched back on from the status page)");
    }
    __atomic_store_n(&g_nav_force_lock, access(MS_MARKER_NAV_LOCK, F_OK) == 0 || crashed, __ATOMIC_RELAXED);
    __atomic_store_n(&g_nav_slot2, access(MS_MARKER_NAV_SLOT2, F_OK) == 0, __ATOMIC_RELAXED);
    nav_lu_find_t f = { 0, 0, 0, 0 };
    uint8_t note[256];
    uint32_t w[6];
    uintptr_t slot = 0;
    if (access(MS_MARKER_OFF, F_OK) == 0) {
        snprintf(why, sizeof why, "files/cnr_no_mapsel at the start");
        goto off;
    }
    if (crashed) {
        snprintf(why, sizeof why, "the previous run stopped inside a nav swap (files/cnr_nav_lock written)");
        goto off;
    }
    if (g_nav_force_lock) {
        snprintf(why, sizeof why, "files/cnr_nav_lock at the start (forced)");
        goto off;
    }
    dl_iterate_phdr(nav_lu_cb, &f);
    if (!f.found) { __atomic_store_n(&g_nav_notfound, 1, __ATOMIC_RELAXED); snprintf(why, sizeof why, "libunity.so not loaded"); goto off; }
    if (!f.note || f.notesz < 16 || f.notesz > sizeof note || safe_read(f.note, note, f.notesz) || !nav_build_id_ok(note, f.notesz)) {
        snprintf(why, sizeof why, "libunity build-id is not " NAV_LU_BUILD_ID_HEX " (another Unity build)");
        goto off;
    }
    for (int i = 0; i < NAV_N_LU_WORDS; i++) {
        const nav_word_check_t *c = &NAV_LU_WORDS[i];
        if (safe_read(f.bias + c->vaddr, w, (size_t)c->n * 4) || !nav_words_eq(w, c->w, c->n)) {
            snprintf(why, sizeof why, "libunity word mismatch at %#x (%s)", c->vaddr, c->what);
            goto off;
        }
    }
    if (safe_read(f.bias + NAV_LU_VT_SLOT2, &slot, 8) || slot != f.bias + NAV_LU_SLOT2) {
        snprintf(why, sizeof why, "NavMeshData vtable slot 2 is %p, not bias+%#x", (void *)slot, NAV_LU_SLOT2);
        goto off;
    }
    if (!g_il2cpp_base || safe_read(g_il2cpp_base + NAV_IL_ADDNAV_INTERNAL, w, 16) || !nav_words_eq(w, NAV_IL_ADDNAV_INTERNAL_WORDS, 4)) {
        snprintf(why, sizeof why, "NavMesh::AddNavMeshDataInternal words differ (another game build)");
        goto off;
    }
    g_lu_bias = f.bias;
    nav_tlock();
    g_nav_eng.getmgr = (void *(*)(void))(f.bias + NAV_LU_GETMGR);
    g_nav_eng.unload = (void (*)(void *, int32_t))(f.bias + NAV_LU_UNLOAD);
    g_nav_eng.cleanup = (void (*)(void *))(f.bias + NAV_LU_SLOT2);
    g_nav_eng.addnav = (int32_t (*)(void *, const void *))(g_il2cpp_base + NAV_IL_ADDNAV_INTERNAL);
    g_nav_eng.vptr = f.bias + NAV_LU_VTABLE;
    snprintf(why, sizeof why, "libunity " NAV_LU_BUILD_ID_HEX " words ok%s", g_nav_slot2 ? "; files/cnr_nav_slot2: slot-2 route only" : "");
    nav_verified_locked(why);
    nav_tunlock();
    __atomic_store_n(&g_nav_busy, 0, __ATOMIC_RELEASE);
    return;
off:
    nav_tlock();
    g_nav_verified = 0;
    nav_set_state(NAV_OFF, why);
    nav_tunlock();
    LOGW("mapsel: nav-swap off: %s -> one AI map per session (old rule)", why);
    __atomic_store_n(&g_nav_busy, 0, __ATOMIC_RELEASE);
}
// ms_h_navload: once per run, retry a resolution that found no libunity.so.
static void nav_retry_install(void) {
    if (nav_state() == NAV_OFF && __atomic_load_n(&g_nav_notfound, __ATOMIC_RELAXED) &&
        !__atomic_exchange_n(&g_nav_retried, 1, __ATOMIC_RELAXED))
        mapsel_nav_install();
}

// The surface table (reads only, through safe_read, at most NAV_MAX_RECORDS records).
static void nav_read(void *mgr, nav_table_t *t) {
    static uint8_t buf[NAV_MAX_RECORDS * NAV_REC_STRIDE];   // main thread only
    uint64_t be[2] = { 0, 0 };
    t->ok = 0; t->n = 0;
    if (!mgr || safe_read((uintptr_t)mgr + NAV_MGR_BEGIN, be, 16)) return;
    int n = nav_table_count(be[0], be[1]);
    if (n < 0 || (n && safe_read((uintptr_t)be[0], buf, (size_t)n * NAV_REC_STRIDE))) return;
    nav_table_parse(buf, n, t);
}
// cnr_diag witness: the dtNavMesh surface count ([mgr+0xA8]+0x38/+0x40, records of 0xE0), or -1.
static int nav_dt_count(void *mgr) {
    uintptr_t dt = 0; uint64_t be[2];
    if (!mgr || safe_read((uintptr_t)mgr + NAV_MGR_DT, &dt, 8) || dt < 0x10000 || safe_read(dt + NAV_DT_BEGIN, be, 16)) return -1;
    return nav_vec_count(be[0], be[1], NAV_DT_STRIDE, NAV_MAX_RECORDS);
}
// The asset's own tile count (m_NavMeshTiles), or -1.
static int nav_asset_tiles(uintptr_t native) {
    uint64_t be[2];
    if (safe_read(native + NAV_DATA_TILES_BEGIN, be, 16)) return -1;
    return nav_vec_count(be[0], be[1], NAV_DATA_TILE_STRIDE, 1 << 20);
}
static void nav_log_table(const char *what, int map, const nav_table_t *t, void *mgr) {
    char b[420], dt[24] = "";
    int o = 0;
    b[0] = 0;
    for (int i = 0; t->ok && i < t->n && i < 6 && o < (int)sizeof b - 80; i++) {
        int r = snprintf(b + o, sizeof b - (size_t)o, " [id=%d data=%p tiles=%llu links=%d]", t->s[i].id, (void *)(uintptr_t)t->s[i].data,
                         (unsigned long long)t->s[i].tiles, t->s[i].links);
        if (r < 0) break;
        o += r;
        if (o >= (int)sizeof b) { o = (int)sizeof b - 1; break; }   // truncated (garbage values): stop here
    }
    if (t->ok && t->n > 6 && o < (int)sizeof b - 5) snprintf(b + o, sizeof b - (size_t)o, " ...");
    if (g_diag) snprintf(dt, sizeof dt, " dt=%d", nav_dt_count(mgr));
    if (t->ok) LOGI("nav: %s map=%d surfaces=%d%s%s", what, map, t->n, b, dt);
    else LOGW("nav: %s map=%d surfaces=unreadable%s", what, map, dt);
}
// g_ms_session_map keeps its meaning "the system map whose nav is loaded now" (a non-system map id leaves it alone, as
// ms_h_navload does).
static void nav_set_session(int map) { if (map >= 1 && map <= MS_MAX_MAP) __atomic_store_n(&g_ms_session_map, map, __ATOMIC_RELAXED); }
// 1 when native looks like a live NavMeshData (its first word is the NavMeshData vtable).
static int nav_vptr_ok(uintptr_t native) {
    uintptr_t vp = 0;
    return native >= 0x10000 && !safe_read(native, &vp, 8) && vp == g_nav_eng.vptr;
}

// The failure path (step 6): no add, a bot-less battle, the old rule back with the map still loaded as the session map.
static uintptr_t nav_fail(const nav_table_t *t, int map, const char *why, const struct timespec *t0) {
    int still = nav_map_still_loaded(t, g_nav_rec, g_nav_nrec, __atomic_load_n(&g_ms_session_map, __ATOMIC_RELAXED));
    char w[120];
    snprintf(w, sizeof w, "a removal did not verify (%s): one AI map per session again, map %d pinned", why, still);
    nav_set_state(NAV_FAILED, w);
    __atomic_store_n(&g_ms_botless, 1, __ATOMIC_RELAXED);
    nav_set_session(still);
    char nleft[16];
    if (t->ok) snprintf(nleft, sizeof nleft, "%d", nav_leftovers(t, g_nav_rec, g_nav_nrec, 0, 0));
    else snprintf(nleft, sizeof nleft, "unknown");
    LOGW("nav: removal NOT verified (%s; surfaces of ours left: %s) after %.1f ms: map %d not added, this battle is bot-less, "
         "the one-map-per-session rule is back for this run with map %d as the session map", why, nleft, nav_ms_since(t0), map, still);
    return (uintptr_t)cnr_ret_stub;
}

// NAV_FAILED and a surface of ours may still be loaded: add nothing, this battle is bot-less (as in nav_fail).
static uintptr_t nav_failed_no_add(int map, const char *why) {
    __atomic_store_n(&g_ms_botless, 1, __ATOMIC_RELAXED);
    LOGW("nav: map=%d not added after the failed removal (%s): this battle is bot-less (restart the game for bots on another map)", map, why);
    return (uintptr_t)cnr_ret_stub;
}

// Steps 4-6: the engine calls (UnloadData, slot 2, AddNavMeshDataInternal) and the re-reads, between the breadcrumb's
// write and removal in ms_h_addnav. t holds the table read at the handler's entry; t0 is the handler's entry time.
static uintptr_t nav_swap_engine(uintptr_t a0, uintptr_t native, int map, void *mgr, const nav_table_t *tp, const nav_plan_t *pp,
                                 int slot2_only, const struct timespec *t0) {
    nav_table_t t = *tp;
    const nav_plan_t p = *pp;
    // 4. remove our surfaces
    int before = t.n, unloaded = 0, slot2 = 0;
    for (int i = 0; i < p.nunload; i++) { g_nav_eng.unload(mgr, p.unload[i]); unloaded++; }
    if (unloaded) nav_read(mgr, &t);
    uint64_t left[NAV_MAX_OURS];
    int nleft = slot2_only ? p.nslot2 : nav_leftover_natives(&t, g_nav_rec, g_nav_nrec, p.keep_id, p.keep_id ? native : 0, left, NAV_MAX_OURS);
    if (slot2_only) memcpy(left, p.slot2, sizeof left);
    for (int i = 0; i < nleft; i++) {
        if (!nav_vptr_ok((uintptr_t)left[i])) { LOGW("nav: slot 2 skipped for %p (vptr check failed)", (void *)(uintptr_t)left[i]); continue; }
        g_nav_eng.cleanup((void *)(uintptr_t)left[i]); slot2++;
    }
    if (slot2) nav_read(mgr, &t);
    if (unloaded || slot2 || p.stale) {
        char ids[120]; int o = 0;
        ids[0] = 0;
        for (int i = 0; i < g_nav_nrec && o < (int)sizeof ids - 40; i++)
            o += snprintf(ids + o, sizeof ids - (size_t)o, " id%d(map %d)=%s data %p=%s", g_nav_rec[i].id, g_nav_rec[i].map,
                          nav_find_id(&t, g_nav_rec[i].id) >= 0 ? "LEFT" : "gone", (void *)(uintptr_t)g_nav_rec[i].native,
                          nav_find_data(&t, g_nav_rec[i].native) >= 0 && g_nav_rec[i].native != native ? "LEFT" : "gone");
        char dt[24] = "";
        if (g_diag) snprintf(dt, sizeof dt, " dt=%d", nav_dt_count(mgr));
        LOGI("nav: unload%s%s%s -> surfaces %d -> %s%d,%s%s", unloaded ? " UnloadData" : "", slot2 ? " slot2" : "",
             p.stale ? " (stale: the bundle was already released)" : "", before, t.ok ? "" : "unreadable ", t.ok ? t.n : -1, ids, dt);
    }
    double removal_ms = nav_ms_since(t0);
    if (!nav_clean(&t, g_nav_rec, g_nav_nrec, p.keep_id, p.keep_id ? native : 0)) return nav_fail(&t, map, t.ok ? "a surface survived" : "table unreadable after the unload", t0);
    if (p.keep_id) {   // our other surfaces are gone, the incoming one is still loaded
        LOGI("nav: keep surface id=%d map=%d (same data) after removing the others in %.1f ms", p.keep_id, map, removal_ms);
        g_nav_rec[0].id = p.keep_id; g_nav_rec[0].native = native; g_nav_rec[0].map = map; g_nav_nrec = 1;
        nav_set_session(map);
        return (uintptr_t)cnr_ret_stub;
    }
    // 5. add (the stock method's own work, by its icall wrapper)
    g_nav_nrec = 0;   // every recorded surface is verified gone
    struct timespec ta;
    clock_gettime(CLOCK_MONOTONIC, &ta);
    int32_t id = g_nav_eng.addnav((void *)a0, 0);
    double add_ms = nav_ms_since(&ta);   // the stock method's own work (the same icall): the swap's extra cost is the rest
    nav_read(mgr, &t);
    int i = nav_find_id(&t, id), j = i < 0 ? nav_find_data(&t, native) : -1;
    int32_t rid = (id && i >= 0) ? id : j >= 0 ? t.s[j].id : id;   // by id; else by its data pointer; else the returned id
    // recorded even when the re-read misses it (UnloadData on a missing id is a no-op; the data pointer still matches)
    if (rid) { g_nav_rec[0].id = rid; g_nav_rec[0].native = native; g_nav_rec[0].map = map; g_nav_nrec = 1; }
    nav_set_session(map);
    if (!t.ok) {   // cannot tell what is loaded now: the old rule from here on, this map pinned (the add itself ran)
        char w[120];
        snprintf(w, sizeof w, "surface table unreadable after the add: one AI map per session again, map %d pinned", map);
        nav_set_state(NAV_FAILED, w);
        LOGW("nav: added map=%d returned id=%d but the surface table is unreadable after the add%s: the one-map-per-session "
             "rule is back for this run with map %d as the session map", map, id, g_nav_nrec ? " (recorded by the returned id)" : "", map);
        return (uintptr_t)cnr_ret_stub;
    }
    char dt[24] = "";
    if (g_diag) snprintf(dt, sizeof dt, " dt=%d", nav_dt_count(mgr));
    char tm[64];
    snprintf(tm, sizeof tm, " in %.1f ms (removal %.1f ms, add %.1f ms)", nav_ms_since(t0), removal_ms, add_ms);
    if (i >= 0 && id)
        LOGI("nav: added map=%d id=%d tiles=%llu links=%d surfaces=%d (asset tiles %d)%s%s", map, id, (unsigned long long)t.s[i].tiles,
             t.s[i].links, t.ok ? t.n : -1, nav_asset_tiles(native), tm, dt);
    else
        LOGW("nav: added map=%d returned id=%d but no such surface in the table (surfaces=%d, asset tiles %d)%s%s%s", map, id,
             t.n, nav_asset_tiles(native), j >= 0 ? "; recorded by its data pointer" : g_nav_nrec ? "; recorded by the returned id" : "", tm, dt);
    return (uintptr_t)cnr_ret_stub;
}

// AddNavMeshData(NavMeshData x0): returns 0 to run the stock method, or cnr_ret_stub (the caller ignores w0).
static uintptr_t ms_h_addnav(uintptr_t a0, uintptr_t a1, uintptr_t a2, uintptr_t a3, uintptr_t a4) {
    (void)a1; (void)a2; (void)a3; (void)a4;
    int st = nav_state(), map = g_nav_cur_map;
    if (st != NAV_READY && st != NAV_FAILED) return 0;   // NAV_OFF / NAV_UNKNOWN: stock add, the old rule
    struct timespec t0;   // the battle-start cost of the swap: printed on the added / keep / failure lines
    clock_gettime(CLOCK_MONOTONIC, &t0);
    uintptr_t native = 0;
    // 1. validate first: a null or dead wrapper runs the stock method, which throws its own ArgumentNullException
    if (!a0 || safe_read(a0 + NAV_WRAPPER_PTR, &native, 8) || !native) {
        LOGW("nav: map=%d data %p has no native object; stock AddNavMeshData (it throws as before)", map, (void *)a0);
        return 0;
    }
    void *mgr = g_nav_eng.getmgr ? g_nav_eng.getmgr() : 0;
    nav_table_t t;
    nav_read(mgr, &t);
    if (!nav_vptr_ok(native)) {   // not a NavMeshData we can reason about: never feed it to the engine ourselves
        if (st == NAV_READY && g_nav_nrec && nav_leftovers(&t, g_nav_rec, g_nav_nrec, 0, 0)) return nav_fail(&t, map, "incoming data is not a NavMeshData", &t0);
        if (st == NAV_READY) nav_set_state(NAV_FAILED, "incoming nav data is not a NavMeshData: stock add, one AI map per session");
        LOGW("nav: map=%d native %p is not a NavMeshData (vptr check); stock AddNavMeshData, one-map-per-session rule from now on",
             map, (void *)native);
        return 0;
    }
    nav_log_table("before", map, &t, mgr);
    int slot2_only = __atomic_load_n(&g_nav_slot2, __ATOMIC_RELAXED);
    nav_plan_t p = nav_plan(&t, g_nav_rec, g_nav_nrec, native, slot2_only);
    if (p.unreadable) {
        if (st == NAV_FAILED) return g_nav_nrec ? nav_failed_no_add(map, "the surface table is unreadable") : 0;
        if (!g_nav_nrec) {   // nothing of ours can be loaded: the old rule from here on, starting with this (stock) add
            nav_set_state(NAV_FAILED, "surface table unreadable: stock add, one AI map per session");
            LOGW("nav: map=%d surface table unreadable (mgr %p); stock AddNavMeshData, one-map-per-session rule from now on", map, mgr);
            return 0;
        }
        return nav_fail(&t, map, "surface table unreadable", &t0);
    }
    // 3. a repeat of the loaded map: keep its surface (even after a failure: nothing is added)
    if (p.keep_id && !p.nunload && !p.nslot2 && nav_clean(&t, g_nav_rec, g_nav_nrec, p.keep_id, native)) {
        int i = nav_find_id(&t, p.keep_id);
        LOGI("nav: keep surface id=%d map=%d (same data %p still loaded, tiles=%llu): nothing added in %.1f ms", p.keep_id, map,
             (void *)native, i >= 0 ? (unsigned long long)t.s[i].tiles : 0ULL, nav_ms_since(&t0));
        g_nav_rec[0].id = p.keep_id; g_nav_rec[0].native = native; g_nav_rec[0].map = map; g_nav_nrec = 1;
        nav_set_session(map);
        return (uintptr_t)cnr_ret_stub;
    }
    // after a failure: never add next to a surface of ours that is still loaded (whatever map this battle asks for); with
    // none left, the stock add (the lock keeps this map the loaded one)
    if (st == NAV_FAILED) return nav_leftovers(&t, g_nav_rec, g_nav_nrec, 0, 0) > 0 ? nav_failed_no_add(map, "a surface of ours is still loaded") : 0;
    // 4-6. the engine calls, bracketed by the crash breadcrumb (files/cnr_nav_inflight; see the top of this file)
    nav_inflight_set(map);
    uintptr_t r = nav_swap_engine(a0, native, map, mgr, &t, &p, slot2_only, &t0);
    nav_inflight_clear();
    return r;
}
