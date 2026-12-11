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
#include "stub.h"   // cnr_word_patch_t (the room-list words)
#include "navswap_pure.h"   // the per-battle nav-mesh swap rules (embNAV2) and ms_nav_session_lock

#define MS_MAX_MAP 64              // SystemMapMaxIndex: system maps are 1..64
#define MS_STOCK_MAP 33            // the device-proven map; the game's own AIMapId[0]
#define MS_BIT(m) (1ULL << ((m) - 1))
#define MS_STOCK_LOADABLE (MS_BIT(1) | MS_BIT(33))   // maps whose nav assets ship with the game
#define MS_STOCK_READY MS_BIT(33)                     // pickable without the generated bundle: today's behaviour

// ---- per-mode policy (design §6, v1: stock agent, no off-mesh links, no spawn filter) ------------------------------
// POOL: pick from the pool (intersected with the nav-ready set), else MS_STOCK_MAP.
// KEEP: no pool. AIMapId is set to the stock map 33, or to the session map under the session lock, so a KEEP mode
//       never inherits an older pick of another mode (it is written only if slot 0 differs). Under an HnS session map
//       (32) a KEEP mode gets 33 and no bots (the HnS session rule below).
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
// Hide and seek (mode 7) on its real maps (hide and seek W3; user decision of 2026-12-10: real HnS maps NOW, map 32 first,
// overriding the checker's "dev only" K6/K7.8). Of the four maps whose description offers mode 7 (17, 32, 35, 60) only 32
// has every hider and seeker birth on the mesh and on ONE island (the HnS pool rule: hider + seeker births, the wait room
// excluded, since all_Spawn never uses it); 17 splits its hiders over 2 islands, 35 over 3, 60 over 10. Map 32 keeps only
// 644 of 4108 m2 (16 %) of its walkable floor in the nav mesh (17 nav points, 3 with cover; checker K4): bots stay on that
// part (see docs/design/hide-and-seek.md, W3). The HnS maps are an own session class: mode 7 may START a session on one
// of them (MS_SESSION_OWN), and once the session map is an HnS map, every other mode is bot-less until the app restarts,
// because the old nav mesh is never removed (design R3; NavMesh.RemoveNavMeshData is stripped from the build). Such a
// bot-less match plays on the stock map 33, not on 32 (S4 review R1): 32 has no cop/robber/solo births, so a team or FFA
// human would have no spawn point there, and a bot-less pick loads no nav mesh anyway. Accepted caveat (user decision),
// shown on the status page. files/cnr_no_hns (hide and seek off) also turns this pool off (S4 review R4): mode 7 then
// plays the stock map 33 as before W3 (ms_mode_pool).
#define MS_POOL_HNS (MS_BIT(32))
static const ms_mode_t MS_MODES[] = {
    { 2,  MS_POOL, MS_BIT(1) | MS_BIT(3) | MS_BIT(5) | MS_BIT(28) | MS_BIT(33) | MS_BIT(55), "kc",        0 },
    { 5,  MS_POOL, MS_BIT(33),                                                                 "ghost",     0 },
    { 3,  MS_POOL, MS_POOL_FFA,                                                                "ffa",       0 },
    { 14, MS_POOL, MS_POOL_FFA,                                                                "armrace",   0 },
    { 20, MS_POOL, MS_BIT(1) | MS_BIT(15) | MS_BIT(59),                                        "partywars", 0 },
    // Stronghold: maps 6/7/12 have capture points, but bots have no objective code yet -> stock map, with a warning.
    { 1,  MS_POOL, 0,                                                                          "stronghold", 1 },
    { 7,  MS_POOL, MS_POOL_HNS,                                                                "hns",       0 },
};
#define MS_NMODES ((int)(sizeof(MS_MODES) / sizeof(MS_MODES[0])))

static inline const ms_mode_t *ms_mode(int mode) {
    for (int i = 0; i < MS_NMODES; i++) if (MS_MODES[i].mode == mode) return &MS_MODES[i];
    return 0;   // every other mode: KEEP
}
// mSearchGameModeTag (+0x10) is written only for modes that play on the map the picker gives them (2, 3, 5, 14, 20, 7).
// Stronghold (and every KEEP mode) would get a room of its own mode on a map without its features (no capture
// points, a race that never ends, ...), so those keep the stock tag (a mode-2 room), as before this step.
static inline int ms_writes_tag(int mode) {
    const ms_mode_t *md = ms_mode(mode);
    return md && md->policy == MS_POOL && !md->warn_noobj;
}
// Maps a mode may start a session on although they are not session-safe (its own session class): the HnS maps for mode 7.
static inline uint64_t ms_session_own(int mode) { return mode == 7 ? MS_POOL_HNS : 0; }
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
    int session_lock;   // 1: one AI map per app session (ms_nav_session_lock: off while the nav swap is ready)
    int force;          // device-test override (map id, 0 = none)
    uint32_t rnd;       // random value for the pool pick
    int no_hns;         // files/cnr_no_hns: hide and seek off, so mode 7 has no pool and no session class of its own
} ms_in_t;
// map: the AIMapId to write (0 = write nothing). botless: the session map is not safe for this mode (bots could not
// reach each other on it) and a second navmesh must not be loaded, so this battle runs without bots.
typedef struct { int map; int src; int candidates; int warn_noobj; int botless; } ms_out_t;
// The pool of a POOL mode as this pick sees it: the table's, except mode 7's HnS pool while hide and seek is off.
static inline uint64_t ms_mode_pool(const ms_in_t *in, const ms_mode_t *md) {
    return in->no_hns && md->mode == 7 ? 0 : md->pool;
}

static inline ms_out_t ms_pick(const ms_in_t *in) {
    ms_out_t o = { 0, MS_SRC_KEEP, 0, 0, 0 };
    const ms_mode_t *md = ms_mode(in->mode);
    int session = in->session_lock && in->session_map && ms_has(in->loadable, in->session_map) ? in->session_map : 0;
    // an HnS session map (32): no other mode can have bots on it, and it has none of their births (team, solo)
    int hns_session = session && ms_has(MS_POOL_HNS, session);
    if (!md || md->policy != MS_POOL) {   // KEEP: stock map, or the map this session already loaded
        o.map = session && !hns_session ? session : MS_STOCK_MAP;
        o.botless = hns_session;          // 33 would be a second nav mesh
        return o;
    }
    uint64_t cand = ms_mode_pool(in, md) & in->ready;
    o.candidates = ms_popcount(cand);
    o.warn_noobj = md->warn_noobj;
    if (in->force && ms_has(in->loadable, in->force)) { o.map = in->force; o.src = MS_SRC_FORCE; return o; }
    if (session) {
        o.map = session; o.src = MS_SRC_SESSION;
        // safe: session-safe, the stock map, or a map of this mode's own pool
        o.botless = !ms_has(MS_POOL_SESSION_SAFE | cand | MS_BIT(MS_STOCK_MAP), session);
        if (o.botless && hns_session) o.map = MS_STOCK_MAP;   // bot-less anyway: on a map with this mode's births
        return o;
    }
    // under the lock this pick becomes the map of every later mode: session-safe maps only
    // (or a map of the mode's own session class: an HnS map for mode 7, whose session then stays HnS-only)
    uint64_t first = in->session_lock ? cand & (MS_POOL_SESSION_SAFE | (in->no_hns ? 0 : ms_session_own(in->mode))) : cand;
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
//   pools 1                      (optional; cnr-patch writes it by default, not with --no-nav-pools)
// Without "pools 1" the listed maps are loadable (cnr_mapsel_force, the guard) but the picker keeps the stock map 33:
// random per-mode pools are off.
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

// ---- server browser: the classic lobby's room list (embROOM1; docs/design/server-browser.md) --------------------------
// The room list (LobbyRoomWindow) shows one local bot room per (mode, map) the picker would really play. A row is the
// pair the player sees; Join sets it as the pending selection and calls the stock MatchingJoinRoom, whose handler runs
// ms_pick. So a row is listed only if ms_pick with pending = that map returns that map deterministically (src pending,
// session, force, fallback or keep; never a random pool pick) and does not take the bot-less path. On top, the checker's
// pool rule (K2.4): a pool mode is listed only on a map of its own pool; a mode without a pool map (FFA, ArmRace and the
// KEEP modes) only on the stock map 33 (the map whose description offers them all). Under the session lock this leaves,
// after the first match, only the modes whose pool holds the session map (or every pool-less mode when it is 33).
// v1 modes (user decision 2026-12-10): Team, FFA, ArmRace, Ghost, PartyWars, plus Hide and Seek, Peace and Parkour,
// which start but whose bots may be idle or missing. Stronghold stays out (bots without an objective, a mode-2 room).
// When a mode gains a pool (hide and seek W3: map 32), its rows follow from the same rule; HnS also keeps a stock-map row
// (ms_stock_row) for a session that started on 33.
static const int MS_BROWSER_MODES[] = { 2, 3, 14, 5, 20, 7, 4, 10 };
#define MS_BROWSER_NMODES ((int)(sizeof(MS_BROWSER_MODES) / sizeof(MS_BROWSER_MODES[0])))
#define MS_BROWSER_MAX_ROWS 48     // 8 modes x at most 6 maps today; the window pages 8 rows per page
#define MS_RECENT_MAX 8
static inline int ms_browser_mode(int mode) {
    for (int i = 0; i < MS_BROWSER_NMODES; i++) if (MS_BROWSER_MODES[i] == mode) return 1;
    return 0;
}
typedef struct { int mode, map; } ms_room_t;
typedef struct { ms_room_t r[MS_RECENT_MAX]; int n; } ms_recent_t;   // newest first, no duplicates
typedef struct { int mode, map, src, recent; } ms_row_t;

// A pool mode that also plays on the stock map 33: Hide and Seek (its W1 test bed; the W0 spawn fallbacks cover the missing
// HnS births). Its row is on 32 before the first match and stays listed, on 33, after a session that started on 33.
static inline int ms_stock_row(int mode) { return mode == 7; }
// 1 when (mode, map) may be listed under the pool rule above.
static inline int ms_row_pool_ok(int mode, int map, uint64_t ready) {
    const ms_mode_t *md = ms_mode(mode);
    uint64_t cand = md && md->policy == MS_POOL ? md->pool & ready : 0;
    return cand ? ms_has(cand, map) || (ms_stock_row(mode) && map == MS_STOCK_MAP) : map == MS_STOCK_MAP;
}
// The row ms_pick gives for (mode, pending = map), or 0 when that pick is random, bot-less or outside the pool rule.
static inline int ms_row_for(const ms_in_t *base, int mode, int map, ms_row_t *row) {
    ms_in_t in = *base;
    in.mode = mode; in.pending = map; in.rnd = 0;
    ms_out_t o = ms_pick(&in);
    if (o.src == MS_SRC_POOL || o.botless || o.map < 1 || o.map > MS_MAX_MAP) return 0;
    if (!ms_row_pool_ok(mode, o.map, in.ready)) return 0;
    row->mode = mode; row->map = o.map; row->src = o.src; row->recent = 0;
    return 1;
}
static inline int ms_rows_find(const ms_row_t *rows, int n, int mode, int map) {
    for (int i = 0; i < n; i++) if (rows[i].mode == mode && rows[i].map == map) return i;
    return -1;
}
// The rows for the window, in display order: the recent rooms that are still rows (newest first, marked recent), then
// every other row in MS_BROWSER_MODES order, maps ascending. `base` carries ready / loadable / session_map /
// session_lock / force exactly as ms_h_join would see them (mode, pending and rnd are ignored). Returns the count.
static inline int ms_browser_rows(const ms_in_t *base, const ms_recent_t *recent, ms_row_t *out, int max) {
    ms_row_t all[MS_BROWSER_MAX_ROWS];
    int n = 0;
    for (int i = 0; i < MS_BROWSER_NMODES; i++) {
        int mode = MS_BROWSER_MODES[i];
        const ms_mode_t *md = ms_mode(mode);
        uint64_t cand = md && md->policy == MS_POOL ? md->pool & base->ready : 0;
        uint64_t tries = cand ? cand | (ms_stock_row(mode) ? MS_BIT(MS_STOCK_MAP) : 0) : MS_BIT(MS_STOCK_MAP);
        for (int m = 1; m <= MS_MAX_MAP && n < MS_BROWSER_MAX_ROWS; m++) {
            ms_row_t r;
            if (!ms_has(tries, m) || !ms_row_for(base, mode, m, &r)) continue;
            if (ms_rows_find(all, n, r.mode, r.map) < 0) all[n++] = r;
        }
    }
    int k = 0;
    uint8_t used[MS_BROWSER_MAX_ROWS] = { 0 };
    for (int i = 0; recent && i < recent->n && k < max; i++) {
        int j = ms_rows_find(all, n, recent->r[i].mode, recent->r[i].map);
        if (j < 0 || used[j]) continue;
        used[j] = 1; out[k] = all[j]; out[k].recent = 1; k++;
    }
    for (int j = 0; j < n && k < max; j++) if (!used[j]) out[k++] = all[j];
    return k;
}

// Recent rooms: (mode, map) of the rooms the player played, newest first, at most MS_RECENT_MAX, kept by the loader in
// files/cnr_recent_rooms (written at LobbyManager::CreateRoom, read when the room list opens). Text, one room per
// line: "<mode> <map>\n". The reader is lenient: a malformed line, an unknown mode, a map outside 1..64 or a duplicate is
// skipped, lines past the first MS_RECENT_MAX valid ones are ignored, and a last line without its newline (a write cut
// short) is ignored too. Only browser modes are kept: nothing else can become a row.
static inline void ms_recent_push(ms_recent_t *rc, int mode, int map) {
    if (!ms_browser_mode(mode) || map < 1 || map > MS_MAX_MAP) return;
    int at = rc->n;
    for (int i = 0; i < rc->n; i++) if (rc->r[i].mode == mode && rc->r[i].map == map) { at = i; break; }
    if (at == rc->n && rc->n < MS_RECENT_MAX) rc->n++;
    if (at >= rc->n) at = rc->n - 1;   // full: the oldest falls off
    for (int i = at; i > 0; i--) rc->r[i] = rc->r[i - 1];
    rc->r[0].mode = mode; rc->r[0].map = map;
}
static inline void ms_recent_parse(const char *txt, int len, ms_recent_t *rc) {
    memset(rc, 0, sizeof *rc);
    const char *p = txt, *end = txt + (len > 0 ? len : 0);
    while (p < end && rc->n < MS_RECENT_MAX) {
        const char *eol = p;
        while (eol < end && *eol != '\n') eol++;
        int v[2] = { -1, -1 }, k = 0, bad = 0;
        for (const char *q = p; q < eol && !bad; q++) {
            char c = *q;
            if (ms_isdigit(c)) {
                if (k >= 2) { bad = 1; break; }
                v[k] = (v[k] < 0 ? 0 : v[k] * 10) + (c - '0');
                if (v[k] > 999) bad = 1;
            } else if (c == ' ' || c == '\r') {
                if (k < 2 && v[k] >= 0) k++;
            } else bad = 1;
        }
        if (eol == end) bad = 1;   // no newline: cut short
        if (!bad && k < 2 && v[k] >= 0) k++;
        if (!bad && k == 2 && v[0] >= 0 && v[1] >= 0 && ms_browser_mode(v[0]) && v[1] >= 1 && v[1] <= MS_MAX_MAP) {
            int dup = 0;
            for (int i = 0; i < rc->n; i++) if (rc->r[i].mode == v[0] && rc->r[i].map == v[1]) dup = 1;
            if (!dup) { rc->r[rc->n].mode = v[0]; rc->r[rc->n].map = v[1]; rc->n++; }
        }
        p = eol < end ? eol + 1 : end;
    }
}
// Writes the list (newest first); returns the length, or -1 if cap is too small.
static inline int ms_recent_format(const ms_recent_t *rc, char *buf, int cap) {
    int n = 0;
    for (int i = 0; i < rc->n; i++) {
        char line[16]; int k = 0, a = rc->r[i].mode, b = rc->r[i].map;
        if (a >= 10) line[k++] = (char)('0' + a / 10 % 10);
        line[k++] = (char)('0' + a % 10); line[k++] = ' ';
        if (b >= 10) line[k++] = (char)('0' + b / 10 % 10);
        line[k++] = (char)('0' + b % 10); line[k++] = '\n';
        if (n + k >= cap) return -1;
        memcpy(buf + n, line, (size_t)k); n += k;
    }
    if (n < cap) buf[n] = 0;
    return n;
}

// A decimal number of 1..max written in UTF-16 (an Il2CppString's chars), or 0: the room names of our rows ("1".."N",
// CreateRoom_Test's counter) and LobbyManager::CreateRoom's mapName (AIMapId as text). No sign, no spaces, no leading 0.
static inline int ms_utf16_uint(const uint16_t *s, int len, int max) {
    if (len <= 0 || len > 4 || s[0] == '0') return 0;
    int v = 0;
    for (int i = 0; i < len; i++) { if (s[i] < '0' || s[i] > '9') return 0; v = v * 10 + (s[i] - '0'); }
    return v <= max ? v : 0;
}

// The room list's code words (LobbyRoomWindow, all clear at rest: disk word = memory word, dg6 + chk/w.py) and the two
// create-room redirects. Applied by boot.c's gate thread at tick 0 unless files/cnr_no_rooms. The list source needs no
// code word: the browser handler sets the window's own test flag m_Test_A (+0x144), which GetAllSortedRoomList reads at
// 0x44044A0 to take mRoomList.Values (+0x148) instead of PhotonNetwork.GetRoomList() (checker K2.1).
#define MS_ROOM_CREATE_CLICK_RVA 0x43F6E9CULL   // LobbyCreateRoomWindow::OnCreateRoomBtnClick (first word)
#define MS_ROOM_PRESS_MATCH_RVA  0x43F8504ULL   // LobbyCreateRoomWindow::PressMathingButton (same `this` type)
#define MS_ROOM_RANDOM_HNS_RVA   0x3FAB58CULL   // LobbyMatchCtrl::RandomMatchRoom: b.ne after `cmp w20,#7`
#define MS_ROOM_RANDOM_JOIN_RVA  0x3FAB5ACULL   //   the non-HnS tail: MatchingJoinRoom(mode, flag) at 0x3FAB5C4
static const cnr_word_patch_t MS_ROOM_WORD_PATCHES[] = {
    { "LobbyRoomWindow::Update: Create button always shown (bl get_insideLobby -> mov w0,#1)",
      0x44036F4ULL, 0x97ABB04Au, 0x52800020u },
    { "LobbyRoomWindow::Update: Join button always shown (bl get_insideLobby -> mov w0,#1)",
      0x4403724ULL, 0x97ABB03Eu, 0x52800020u },
    { "LobbyRoomWindow::Update: skip the _LobbyMatch Disconnect + hide block (bl get_insideLobby -> mov w0,#0)",
      0x4403740ULL, 0x97ABB037u, 0x52800000u },
    { "LobbyRoomWindow::Update: refresh the list in every connection state (b.ne connState!=2 -> nop)",
      0x440384CULL, 0x540000C1u, 0xD503201Fu },
    { "LobbyCreateRoomWindow::OnCreateRoomBtnClick: Create = Match (b PressMathingButton)",
      MS_ROOM_CREATE_CLICK_RVA, 0xD102C3FFu, 0x1400059Au },
    { "LobbyMatchCtrl::RandomMatchRoom: create-room HnS Match via MatchingJoinRoom (b.ne -> b)",
      MS_ROOM_RANDOM_HNS_RVA, 0x54000101u, 0x14000008u },
};
#define MS_N_ROOM_WORD_PATCHES ((int)(sizeof(MS_ROOM_WORD_PATCHES) / sizeof(MS_ROOM_WORD_PATCHES[0])))
// 1 when the gate thread installs the room-list words; the two TF_ROOM hooks follow the same switch (cnr_trace_wanted).
static inline int ms_rooms_wanted(int no_rooms) { return !no_rooms; }

// Pending create-room selection: mCurCustomIndex + 1 (the game's own MapSelectName), valid for a short time only.
#define MS_PENDING_TTL_MS 15000
static inline int ms_pending_valid(int pending, int64_t set_ms, int64_t now_ms) {
    return pending >= 1 && pending <= MS_MAX_MAP && set_ms > 0 && now_ms >= set_ms && now_ms - set_ms <= MS_PENDING_TTL_MS;
}
#endif
