// mapsel_pure.h -- the platform-free parts of the offline-match map selection (mapsel.c, design docs/design/navmesh.md
// "Loader" and docs/design/offline-matches.md "Map selection"): the per-mode map pools, the picker, the
// LoadNavMeshScenes guard rule, the nav-ready marker format and a minimal ZIP central-directory reader used to check
// the marker against the installed base.apk. No game calls and no platform headers beyond <stdint.h>/<string.h>, so the
// host self-test (mapsel_selftest.c, run by build-boot.sh) compiles exactly this code on the build machine.
//
// The pools are lists of map ids (facts about the game, like the RVAs; the same lists are in the design). Which modes a
// map offers comes from the game's own map descriptions and is NOT stored here: a CNR_XAPK test checks every pool
// against the player's copy (NavGenRealGameTests.Loader_pools_match_the_game). No game bytes in this file.
#ifndef CNR_MAPSEL_PURE_H
#define CNR_MAPSEL_PURE_H
#include <stdint.h>
#include <string.h>

#define MS_MAX_MAP 64              // SystemMapMaxIndex: system maps are 1..64
#define MS_STOCK_MAP 33            // the device-proven map; the game's own AIMapId[0]
#define MS_BIT(m) (1ULL << ((m) - 1))
#define MS_STOCK_LOADABLE (MS_BIT(1) | MS_BIT(33))   // maps whose nav assets ship with the game
#define MS_STOCK_READY MS_BIT(33)                     // pickable without the generated bundle: today's behaviour

// ---- per-mode policy (design §6, v1: stock agent, no off-mesh links, no spawn filter) ------------------------------
// POOL: pick from the pool (intersected with the nav-ready set), else MS_STOCK_MAP.
// KEEP: no pool. AIMapId is set to the stock map 33, or to the session map under the session lock, so a KEEP mode
//       never inherits an older pick of another mode (it is written only if slot 0 differs).
// One rule for every pool, whatever the mode: every birth of the lists the mode uses (cop/robber for team modes, all
// lists for no-team modes, since those bots spawn on all_Spawn) lies on the mesh and on ONE navmesh island, so every
// bot can reach every other one; the kept walkable area is >= 350 m2; and the map's own description offers the mode.
// NavGenRealGameTests.Loader_pools_match_the_game checks all of it on the player's copy.
enum { MS_KEEP = 0, MS_POOL = 1 };
typedef struct { int mode; int policy; uint64_t pool; const char *name; int warn_noobj; } ms_mode_t;
// No-team modes: every map whose description offers FFA/ArmRace (6, 9, 11, 12, 13) has its births spread over several
// islands (or off the mesh), so the pool is empty and these modes keep the stock map 33 until off-mesh links or a
// spawn filter exist.
#define MS_POOL_FFA (0)
// Session-safe maps: every birth list on one island and on the mesh, cop and robber births present, kept >= 350 m2, so
// bots reach each other whatever mode is played on it (checked on the player's copy by the same test). Under the
// session lock (one AI map per app session) the FIRST map of a session comes from here, because every later mode of
// the session plays on it. (15 is not: its solo births lie on two islands; it is picked only with cnr_mapsel_multi.)
#define MS_POOL_SESSION_SAFE (MS_BIT(1) | MS_BIT(3) | MS_BIT(5) | MS_BIT(28) | MS_BIT(33) | MS_BIT(55) | MS_BIT(59))
static const ms_mode_t MS_MODES[] = {
    { 2,  MS_POOL, MS_BIT(1) | MS_BIT(3) | MS_BIT(5) | MS_BIT(28) | MS_BIT(33) | MS_BIT(55), "kc",        0 },
    { 5,  MS_POOL, MS_BIT(33),                                                                 "ghost",     0 },
    { 3,  MS_POOL, MS_POOL_FFA,                                                                "ffa",       0 },
    { 14, MS_POOL, MS_POOL_FFA,                                                                "armrace",   0 },
    { 20, MS_POOL, MS_BIT(1) | MS_BIT(15) | MS_BIT(59),                                        "partywars", 0 },
    // Stronghold: maps 6/7/12 have capture points, but bots have no objective code yet -> stock map, with a warning.
    { 1,  MS_POOL, 0,                                                                          "stronghold", 1 },
};
#define MS_NMODES ((int)(sizeof(MS_MODES) / sizeof(MS_MODES[0])))

static inline const ms_mode_t *ms_mode(int mode) {
    for (int i = 0; i < MS_NMODES; i++) if (MS_MODES[i].mode == mode) return &MS_MODES[i];
    return 0;   // every other mode: KEEP
}
// mSearchGameModeTag (+0x10) is written only for modes that play on the map the picker gives them (2, 3, 5, 14, 20).
// Stronghold (and every KEEP mode) would get a room of its own mode on a map without its features (no capture
// points, a race that never ends, ...), so those keep the stock tag (a mode-2 room), as before this step.
static inline int ms_writes_tag(int mode) {
    const ms_mode_t *md = ms_mode(mode);
    return md && md->policy == MS_POOL && !md->warn_noobj;
}
static inline int ms_popcount(uint64_t m) { int n = 0; while (m) { m &= m - 1; n++; } return n; }
static inline int ms_has(uint64_t mask, int map) { return map >= 1 && map <= MS_MAX_MAP && (mask & MS_BIT(map)) != 0; }
// The n-th (0-based) set map of mask, or 0.
static inline int ms_nth(uint64_t mask, int n) {
    for (int m = 1; m <= MS_MAX_MAP; m++) if (ms_has(mask, m) && n-- == 0) return m;
    return 0;
}

// An il2cpp metadata variable (the target of a .got slot: Il2CppClass* or MethodInfo*) is usable only once the runtime
// has resolved it: before that it holds an odd metadata token. Same rule as ai_hooks.c t3_nav_points.
static inline int ms_resolved_ptr(uint64_t v) { return v != 0 && (v & 7) == 0 && v >= 0x10000; }

// ---- the picker --------------------------------------------------------------------------------------------------
enum { MS_SRC_KEEP = 0, MS_SRC_FORCE, MS_SRC_SESSION, MS_SRC_PENDING, MS_SRC_POOL, MS_SRC_FALLBACK };
static const char *const MS_SRC_NAME[] = { "keep", "force", "session", "pending", "pool", "fallback" };
typedef struct {
    int mode;           // the GameMode MatchingJoinRoom was called with
    uint64_t ready;     // maps the picker may choose: the marker's list if it enables pools, else MS_STOCK_READY
    uint64_t loadable;  // maps whose nav assets exist (marker list | stock): the guard's set; force must be in it
    int pending;        // create-room selection (map id, 0 = none); the caller consumes it after this call
    int session_map;    // map the last LoadNavMeshScenes of this app session loaded (0 = none yet)
    int session_lock;   // 1: one AI map per app session (design R3: NavMeshData is never removed)
    int force;          // device-test override (map id, 0 = none)
    uint32_t rnd;       // random value for the pool pick
} ms_in_t;
// map: the AIMapId to write (0 = write nothing). botless: the session map is not safe for this mode (bots could not
// reach each other on it) and a second navmesh must not be loaded, so this battle runs without bots.
typedef struct { int map; int src; int candidates; int warn_noobj; int botless; } ms_out_t;

static inline ms_out_t ms_pick(const ms_in_t *in) {
    ms_out_t o = { 0, MS_SRC_KEEP, 0, 0, 0 };
    const ms_mode_t *md = ms_mode(in->mode);
    int session = in->session_lock && in->session_map && ms_has(in->loadable, in->session_map) ? in->session_map : 0;
    if (!md || md->policy != MS_POOL) {   // KEEP: stock map, or the map this session already loaded
        o.map = session ? session : MS_STOCK_MAP;
        return o;
    }
    uint64_t cand = md->pool & in->ready;
    o.candidates = ms_popcount(cand);
    o.warn_noobj = md->warn_noobj;
    if (in->force && ms_has(in->loadable, in->force)) { o.map = in->force; o.src = MS_SRC_FORCE; return o; }
    if (session) {
        o.map = session; o.src = MS_SRC_SESSION;
        // safe: session-safe, the stock map, or a map of this mode's own pool
        o.botless = !ms_has(MS_POOL_SESSION_SAFE | cand | MS_BIT(MS_STOCK_MAP), session);
        return o;
    }
    // under the lock this pick becomes the map of every later mode: session-safe maps only
    uint64_t first = in->session_lock ? cand & MS_POOL_SESSION_SAFE : cand;
    int n = ms_popcount(first);
    if (in->pending && ms_has(first, in->pending)) { o.map = in->pending; o.src = MS_SRC_PENDING; return o; }
    if (n > 0) { o.map = ms_nth(first, (int)(in->rnd % (uint32_t)n)); o.src = MS_SRC_POOL; return o; }
    o.map = MS_STOCK_MAP; o.src = MS_SRC_FALLBACK;
    return o;
}

// Guard on LoadNavMeshScenes(map): 1 = let the stock code load it, 0 = take the bot-less path. Only system maps
// without nav assets are stopped; any other id (none is known on this path) goes to the stock code unchanged.
static inline int ms_guard_allows(int map, uint64_t loadable) {
    if (map < 1 || map > MS_MAX_MAP) return 1;
    return ms_has(loadable, map);
}

// Pool as text for the breadcrumb: "kc{1,3,5,28,33,55}". Returns buf.
static inline const char *ms_mask_str(const char *name, uint64_t mask, char *buf, int cap) {
    int n = 0;
    if (cap <= 0) return buf;
    buf[0] = 0;
    for (const char *p = name; p && *p && n < cap - 1; p++) buf[n++] = *p;
    if (n < cap - 1) buf[n++] = '{';
    int first = 1;
    for (int m = 1; m <= MS_MAX_MAP; m++) {
        if (!ms_has(mask, m)) continue;
        char d[4]; int k = 0;
        if (m >= 10) d[k++] = (char)('0' + m / 10);
        d[k++] = (char)('0' + m % 10);
        if (n + k + 2 >= cap) break;
        if (!first) buf[n++] = ',';
        for (int i = 0; i < k; i++) buf[n++] = d[i];
        first = 0;
    }
    if (n < cap - 1) buf[n++] = '}';
    buf[n < cap ? n : cap - 1] = 0;
    return buf;
}

// ---- nav-ready marker (written by cnr-patch with the nav bundle; Cnr.NavGen.NavReadyMarker is the writer) -------
// assets/cnr/nav_ready.txt, Stored, ASCII, '\n' lines:
//   cnrnav-ready 1
//   bundle <apk entry path> <size in bytes>
//   catalog <apk entry path> <crc32 of the patched catalog, 8 hex digits>
//   maps <comma-separated map ids whose four nav keys resolve in the patched catalog>
//   pools 1                      (optional; only cnr-patch --nav-pools writes it)
// Without "pools 1" the listed maps are loadable (cnr_mapsel_force, the guard) but the picker keeps the stock map 33:
// random per-mode pools stay off until the device tests pass (design: staged rollout).
// The loader trusts the list only if the bundle entry exists with that size and the catalog entry has that CRC, i.e.
// the installed base.apk still carries exactly what the patcher wrote.
#define MS_MARKER_PATH "assets/cnr/nav_ready.txt"
#define MS_MARKER_MAX 2048
#define MS_PATH_MAX 160
typedef struct {
    char bundle[MS_PATH_MAX]; uint64_t bundle_size;
    char catalog[MS_PATH_MAX]; uint32_t catalog_crc;
    uint64_t maps;
    int pools;          // 1: the picker may use the maps (random per-mode pools)
} ms_marker_t;

static inline int ms_isdigit(char c) { return c >= '0' && c <= '9'; }
static inline int ms_hexval(char c) {
    if (c >= '0' && c <= '9') return c - '0';
    if (c >= 'a' && c <= 'f') return c - 'a' + 10;
    if (c >= 'A' && c <= 'F') return c - 'A' + 10;
    return -1;
}
// Copies a token (non-space run) starting at *p; 0 on success.
static inline int ms_tok(const char **p, const char *end, char *out, int cap) {
    while (*p < end && **p == ' ') (*p)++;
    int n = 0;
    while (*p < end && **p != ' ' && **p != '\n' && **p != '\r') {
        if (n >= cap - 1) return -1;
        out[n++] = *(*p)++;
    }
    out[n] = 0;
    return n > 0 ? 0 : -1;
}
static inline int ms_u64(const char *s, uint64_t *v) {
    uint64_t r = 0;
    if (!*s) return -1;
    for (; *s; s++) { if (!ms_isdigit(*s) || r > 1000000000000ULL) return -1; r = r * 10 + (uint64_t)(*s - '0'); }
    *v = r; return 0;
}
static inline int ms_entry_path_ok(const char *s) {
    if (strncmp(s, "assets/", 7) != 0) return 0;
    for (; *s; s++) if ((unsigned char)*s <= 0x20 || (unsigned char)*s >= 0x7f || *s == '\\') return 0;
    return 1;
}
// 0 on success. Strict: every field once, known version, ids 1..64 without duplicates, at least one map.
static inline int ms_marker_parse(const char *txt, int len, ms_marker_t *m) {
    memset(m, 0, sizeof(*m));
    if (len <= 0 || len > MS_MARKER_MAX) return -1;
    const char *p = txt, *end = txt + len;
    int seen = 0;
    while (p < end) {
        const char *eol = p;
        while (eol < end && *eol != '\n') eol++;
        const char *q = p;
        char key[16], a[MS_PATH_MAX], b[24];
        if (eol > p && !(eol - p == 1 && *p == '\r')) {
            if (ms_tok(&q, eol, key, sizeof key)) return -1;
            if (strcmp(key, "cnrnav-ready") == 0) {
                if ((seen & 1) || ms_tok(&q, eol, b, sizeof b) || strcmp(b, "1") != 0) return -1;
                seen |= 1;
            } else if (strcmp(key, "bundle") == 0) {
                if ((seen & 2) || ms_tok(&q, eol, a, sizeof a) || ms_tok(&q, eol, b, sizeof b)) return -1;
                if (!ms_entry_path_ok(a) || ms_u64(b, &m->bundle_size) || m->bundle_size == 0) return -1;
                memcpy(m->bundle, a, sizeof a);
                seen |= 2;
            } else if (strcmp(key, "catalog") == 0) {
                if ((seen & 4) || ms_tok(&q, eol, a, sizeof a) || ms_tok(&q, eol, b, sizeof b)) return -1;
                if (!ms_entry_path_ok(a) || strlen(b) != 8) return -1;
                uint32_t c = 0;
                for (int i = 0; i < 8; i++) { int h = ms_hexval(b[i]); if (h < 0) return -1; c = (c << 4) | (uint32_t)h; }
                memcpy(m->catalog, a, sizeof a); m->catalog_crc = c;
                seen |= 4;
            } else if (strcmp(key, "maps") == 0) {
                if (seen & 8) return -1;
                const char *le = eol;
                if (le > q && le[-1] == '\r') le--;
                while (q < le && *q == ' ') q++;
                int v = -1;
                for (; q <= le; q++) {
                    char c = q < le ? *q : ',';   // the end of the line closes the last id
                    if (ms_isdigit(c)) {
                        v = (v < 0 ? 0 : v * 10) + (c - '0');
                        if (v > MS_MAX_MAP) return -1;
                    } else if (c == ',') {
                        if (v < 1 || (m->maps & MS_BIT(v))) return -1;
                        m->maps |= MS_BIT(v);
                        v = -1;
                    } else return -1;
                }
                seen |= 8;
            } else if (strcmp(key, "pools") == 0) {
                if ((seen & 16) || ms_tok(&q, eol, b, sizeof b) || (strcmp(b, "0") != 0 && strcmp(b, "1") != 0)) return -1;
                m->pools = b[0] == '1';
                seen |= 16;
            } // unknown keys: ignored (forward compatible)
        }
        p = eol < end ? eol + 1 : end;
    }
    return ((seen & 15) == 15 && m->maps) ? 0 : -1;
}

// ---- ZIP (APK) central directory, read-only; no ZIP64, no encryption -----------------------------------------------
static inline uint16_t ms_le16(const uint8_t *p) { return (uint16_t)(p[0] | (p[1] << 8)); }
static inline uint32_t ms_le32(const uint8_t *p) { return (uint32_t)p[0] | ((uint32_t)p[1] << 8) | ((uint32_t)p[2] << 16) | ((uint32_t)p[3] << 24); }

static inline uint32_t ms_crc32(uint32_t crc, const uint8_t *p, uint64_t n) {
    crc = ~crc;
    while (n--) { crc ^= *p++; for (int k = 0; k < 8; k++) crc = (crc >> 1) ^ (0xEDB88320u & (0u - (crc & 1u))); }
    return ~crc;
}

typedef struct { uint32_t cd_off, cd_size, count; } ms_eocd_t;
// tail = the last tail_len bytes of a file of file_size bytes. 0 on success.
static inline int ms_zip_eocd(const uint8_t *tail, uint32_t tail_len, uint64_t file_size, ms_eocd_t *e) {
    if (tail_len < 22 || file_size < tail_len) return -1;
    for (int64_t i = (int64_t)tail_len - 22; i >= 0; i--) {
        const uint8_t *p = tail + i;
        if (ms_le32(p) != 0x06054b50u) continue;
        if ((uint64_t)i + 22 + ms_le16(p + 20) != tail_len) continue;   // the comment must end the file
        uint16_t disk = ms_le16(p + 4), cdisk = ms_le16(p + 6), n_disk = ms_le16(p + 8), n = ms_le16(p + 10);
        uint32_t size = ms_le32(p + 12), off = ms_le32(p + 16);
        if (disk || cdisk || n_disk != n) return -1;                                       // multi-disk
        if (n == 0xFFFF || size == 0xFFFFFFFFu || off == 0xFFFFFFFFu) return -1;            // ZIP64: refused
        uint64_t eocd_at = file_size - tail_len + (uint64_t)i;
        if ((uint64_t)off + size > eocd_at) return -1;
        e->cd_off = off; e->cd_size = size; e->count = n;
        return 0;
    }
    return -1;
}

typedef struct { uint16_t method, flags; uint32_t crc, csize, usize, local_off; } ms_zent_t;
// Finds name in the central directory. 1 found, 0 not found, -1 malformed.
static inline int ms_zip_find(const uint8_t *cd, uint32_t cd_size, uint32_t count, const char *name, ms_zent_t *z) {
    size_t nl = strlen(name);
    uint32_t pos = 0;
    for (uint32_t i = 0; i < count; i++) {
        if ((uint64_t)pos + 46 > cd_size || ms_le32(cd + pos) != 0x02014b50u) return -1;
        const uint8_t *h = cd + pos;
        uint32_t n = ms_le16(h + 28), x = ms_le16(h + 30), c = ms_le16(h + 32);
        if ((uint64_t)pos + 46 + n + x + c > cd_size) return -1;
        if (n == nl && memcmp(h + 46, name, nl) == 0) {
            z->flags = ms_le16(h + 8); z->method = ms_le16(h + 10); z->crc = ms_le32(h + 16);
            z->csize = ms_le32(h + 20); z->usize = ms_le32(h + 24); z->local_off = ms_le32(h + 42);
            if (z->csize == 0xFFFFFFFFu || z->usize == 0xFFFFFFFFu || z->local_off == 0xFFFFFFFFu) return -1;
            return 1;
        }
        pos += 46 + n + x + c;
    }
    return 0;
}
// Offset of an entry's data from its 30-byte local header; 0 on a bad header.
static inline uint64_t ms_zip_data_off(const uint8_t *lh, uint32_t local_off) {
    if (ms_le32(lh) != 0x04034b50u) return 0;
    return (uint64_t)local_off + 30 + ms_le16(lh + 26) + ms_le16(lh + 28);
}

// Marker checked against the central directory: 0 ok (*ready = marker maps), else a reason code.
enum { MS_MK_OK = 0, MS_MK_NO_BUNDLE, MS_MK_BUNDLE_SIZE, MS_MK_NO_CATALOG, MS_MK_CATALOG_CRC, MS_MK_BAD_CD };
static const char *const MS_MK_WHY[] = { "ok", "bundle entry missing", "bundle size differs", "catalog entry missing",
                                         "catalog CRC differs (catalog replaced after patching?)", "bad central directory" };
static inline int ms_marker_check(const ms_marker_t *m, const uint8_t *cd, uint32_t cd_size, uint32_t count) {
    ms_zent_t b, c;
    int rb = ms_zip_find(cd, cd_size, count, m->bundle, &b);
    if (rb < 0) return MS_MK_BAD_CD;
    if (rb == 0) return MS_MK_NO_BUNDLE;
    if (b.method != 0 || b.usize != m->bundle_size || b.csize != b.usize) return MS_MK_BUNDLE_SIZE;
    int rc = ms_zip_find(cd, cd_size, count, m->catalog, &c);
    if (rc < 0) return MS_MK_BAD_CD;
    if (rc == 0) return MS_MK_NO_CATALOG;
    if (c.crc != m->catalog_crc) return MS_MK_CATALOG_CRC;
    return MS_MK_OK;
}

// ---- which base.apk is ours ----------------------------------------------------------------------------------------
// /proc/self/maps also maps OTHER packages' base.apk (WebView, Play services, ...), so a line is accepted only if its
// path ends in "/base.apk" and its folder is this package's install folder ("/data/app/[~~x==/]<pkg>-<y>/base.apk").
// Returns the start of the path inside line (cut at the newline), or 0.
#define MS_PKG "com.joydo.minestrikenew"
static inline char *ms_maps_line_base_apk(char *line) {
    char *p = strchr(line, '/');
    if (!p) return 0;
    size_t n = strcspn(p, "\n");
    p[n] = 0;
    if (n < 9 || strcmp(p + n - 9, "/base.apk") != 0) return 0;
    const char *dir_end = p + n - 9;          // the '/' before base.apk
    const char *dir = dir_end;
    while (dir > p && dir[-1] != '/') dir--;  // the install folder's own name: "<pkg>-<y>"
    size_t pl = strlen(MS_PKG);
    if ((size_t)(dir_end - dir) <= pl || strncmp(dir, MS_PKG, pl) != 0 || dir[pl] != '-') return 0;
    return p;
}

// Pending create-room selection: mCurCustomIndex + 1 (the game's own MapSelectName), valid for a short time only.
#define MS_PENDING_TTL_MS 15000
static inline int ms_pending_valid(int pending, int64_t set_ms, int64_t now_ms) {
    return pending >= 1 && pending <= MS_MAX_MAP && set_ms > 0 && now_ms >= set_ms && now_ms - set_ms <= MS_PENDING_TTL_MS;
}
#endif
