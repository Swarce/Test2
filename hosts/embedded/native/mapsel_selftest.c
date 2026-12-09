// Host self-test for the map selection rules (mapsel_pure.h) and the nav-ready marker reader (mapsel_apk.h): per-mode
// pools, the picker (stock behaviour without a marker, pool, pending, session lock, force, fallback), the
// LoadNavMeshScenes guard, the marker format and the ZIP central-directory checks on synthetic APKs.
// Compiled and run on the build host by build-boot.sh (no NDK, no game):
//   mapsel_selftest <scratch dir> [apk ...]
// Extra APK paths (e.g. a base.apk patched by cnr-patch from your own copy) are only read and reported.
#include <stdio.h>
#include <string.h>
#include "mapsel_apk.h"

static int g_bad;
#define CHECK(cond, ...) do { if (!(cond)) { printf("FAIL %s:%d: ", __FILE__, __LINE__); printf(__VA_ARGS__); printf("\n"); g_bad = 1; } } while (0)

static const uint64_t ALL = ~0ULL;   // maps 1..64

static ms_in_t in_for(int mode, uint64_t ready) {
    ms_in_t in;
    memset(&in, 0, sizeof in);
    in.mode = mode; in.ready = ready; in.loadable = ready | MS_STOCK_LOADABLE; in.session_lock = 1;
    return in;
}

static void test_pools(void) {
    int pool_modes[] = { 2, 5, 3, 14, 20, 1 };
    for (int i = 0; i < (int)(sizeof pool_modes / sizeof pool_modes[0]); i++) {
        const ms_mode_t *m = ms_mode(pool_modes[i]);
        CHECK(m && m->policy == MS_POOL, "mode %d has no pool policy", pool_modes[i]);
    }
    for (int i = 0; i < MS_NMODES; i++) {
        for (int j = i + 1; j < MS_NMODES; j++) CHECK(MS_MODES[i].mode != MS_MODES[j].mode, "mode %d twice", MS_MODES[i].mode);
        // design §6 v1: every pool map is a system map; the stock map is in the KC and Ghost pools
        CHECK(!MS_MODES[i].warn_noobj || MS_MODES[i].pool == 0, "pool of mode %d", MS_MODES[i].mode);
    }
    CHECK(ms_has(ms_mode(2)->pool, 33) && ms_has(ms_mode(5)->pool, 33), "33 in KC/Ghost pools");
    CHECK(ms_mode(2)->pool == (MS_BIT(1) | MS_BIT(3) | MS_BIT(5) | MS_BIT(28) | MS_BIT(33) | MS_BIT(55)), "KC pool");
    CHECK(ms_mode(5)->pool == MS_BIT(33), "Ghost pool");
    // FFA/ArmRace: every map offering them has its births on several islands (review R1/R2): empty until a spawn filter
    CHECK(ms_mode(3)->pool == ms_mode(14)->pool && ms_mode(3)->pool == 0, "FFA/ArmRace pools");
    CHECK(MS_POOL_SESSION_SAFE == (MS_BIT(1) | MS_BIT(3) | MS_BIT(5) | MS_BIT(28) | MS_BIT(33) | MS_BIT(55) | MS_BIT(59)), "session-safe set");
    CHECK(ms_has(MS_POOL_SESSION_SAFE, MS_STOCK_MAP), "33 is session-safe");
    // the tag (+0x10) is written only for modes that play on their pick
    for (int m = 0; m < 64; m++)
        CHECK(ms_writes_tag(m) == (m == 2 || m == 3 || m == 5 || m == 14 || m == 20), "tag write for mode %d", m);
    // .got variable resolution rule
    CHECK(ms_resolved_ptr(0x7a12345670ULL) && !ms_resolved_ptr(0) && !ms_resolved_ptr(0x20013C8FULL) &&
          !ms_resolved_ptr(0x7a12345674ULL) && !ms_resolved_ptr(0x8000), "resolved ptr rule");
    CHECK(ms_mode(20)->pool == (MS_BIT(1) | MS_BIT(15) | MS_BIT(59)), "PartyWars pool");
    // excluded until off-mesh links / spawn filter / HnS work (design §6)
    int never_kc[] = { 2, 4, 6, 7, 8, 14 };
    for (int i = 0; i < 6; i++) CHECK(!ms_has(ms_mode(2)->pool, never_kc[i]), "map %d must stay out of KC", never_kc[i]);
    CHECK(!ms_has(ms_mode(5)->pool, 4) && !ms_has(ms_mode(5)->pool, 7) && !ms_has(ms_mode(5)->pool, 8), "Ghost exclusions");
    // modes without a pool: KEEP = the session map under the lock, else the stock map; never force/pending
    int keep[] = { 0, 4, 7, 8, 9, 10, 11, 12, 13, 15, 16, 17, 18, 19, 21, 63 };
    for (int i = 0; i < (int)(sizeof keep / sizeof keep[0]); i++) {
        ms_in_t in = in_for(keep[i], ALL);
        in.force = 5; in.pending = 5; in.session_map = 3;
        ms_out_t o = ms_pick(&in);
        CHECK(o.map == 3 && o.src == MS_SRC_KEEP && !o.botless, "mode %d KEEP with session -> %d", keep[i], o.map);
        in.session_lock = 0;
        o = ms_pick(&in);
        CHECK(o.map == 33 && o.src == MS_SRC_KEEP, "mode %d KEEP lock off -> %d", keep[i], o.map);
        in.session_lock = 1; in.session_map = 0;
        CHECK(ms_pick(&in).map == 33, "mode %d KEEP without session", keep[i]);
        in.session_map = 3; in.loadable = MS_STOCK_LOADABLE;
        CHECK(ms_pick(&in).map == 33, "mode %d KEEP: unloadable session map ignored", keep[i]);
    }
}

static void test_stock_behaviour(void) {
    // No marker: every pool mode gets 33, whatever the random value, the pending selection or the session map
    // (all other maps are not ready). This is today's behaviour (AIMapId[0] = 33).
    int modes[] = { 2, 5, 3, 14, 20, 1 };
    for (int i = 0; i < 6; i++)
        for (uint32_t r = 0; r < 50; r++) {
            ms_in_t in = in_for(modes[i], MS_STOCK_READY);
            in.loadable = MS_STOCK_LOADABLE; in.rnd = r * 2654435761u; in.pending = (int)(r % 64) + 1;
            ms_out_t o = ms_pick(&in);
            CHECK(o.map == 33, "stock mode %d rnd %u -> %d", modes[i], r, o.map);
            int want = (modes[i] == 2 || modes[i] == 5) ? MS_SRC_POOL : MS_SRC_FALLBACK;
            if (in.pending == 33 && ms_has(ms_mode(modes[i])->pool, 33)) want = MS_SRC_PENDING;
            CHECK(o.src == want, "stock mode %d src %d", modes[i], o.src);
        }
    // the session map of a stock player is 33 anyway
    ms_in_t in = in_for(2, MS_STOCK_READY);
    in.loadable = MS_STOCK_LOADABLE; in.session_map = 33;
    CHECK(ms_pick(&in).map == 33 && ms_pick(&in).src == MS_SRC_SESSION, "stock session");
    CHECK(ms_pick(&in).warn_noobj == 0, "no warning for KC");
    in.mode = 1;
    CHECK(ms_pick(&in).warn_noobj == 1, "Stronghold warning");
}

static void test_pool_pick(void) {
    // All maps ready: the first pick of a session (lock on) covers the session-safe part of the pool and nothing
    // else; with the lock off (cnr_mapsel_multi) the whole pool.
    int modes[] = { 2, 5, 20 };
    for (int i = 0; i < 3; i++)
        for (int lock = 0; lock < 2; lock++) {
            uint64_t seen = 0, pool = ms_mode(modes[i])->pool, want = lock ? pool & MS_POOL_SESSION_SAFE : pool;
            for (uint32_t r = 0; r < 600; r++) {
                ms_in_t in = in_for(modes[i], ALL);
                in.rnd = r; in.session_lock = lock;
                ms_out_t o = ms_pick(&in);
                CHECK(ms_has(want, o.map) && o.src == MS_SRC_POOL, "mode %d lock %d pick %d", modes[i], lock, o.map);
                CHECK(o.candidates == ms_popcount(pool), "candidates");
                seen |= MS_BIT(o.map);
            }
            CHECK(seen == want, "mode %d lock %d: not every pool map picked", modes[i], lock);
        }
    CHECK(!ms_has(MS_POOL_SESSION_SAFE, 15), "15 only with the lock off");
    for (int m = 3; m <= 14; m += 11) {
        ms_in_t in = in_for(m, ALL);
        ms_out_t o = ms_pick(&in);
        CHECK(o.map == 33 && o.src == MS_SRC_FALLBACK, "mode %d: empty pool -> 33", m);
    }
    // Partial delivery (--nav-maps 3): KC picks from {1,3,33} only; PartyWars {1}; FFA none -> fallback 33.
    uint64_t r3 = MS_BIT(1) | MS_BIT(3) | MS_BIT(33);
    uint64_t seen = 0;
    for (uint32_t r = 0; r < 100; r++) { ms_in_t in = in_for(2, r3); in.rnd = r; seen |= MS_BIT(ms_pick(&in).map); }
    CHECK(seen == r3, "KC with --nav-maps 3");
    ms_in_t in = in_for(20, r3);
    CHECK(ms_pick(&in).map == 1, "PartyWars with 1 ready");
    in = in_for(3, r3);
    ms_out_t o = ms_pick(&in);
    CHECK(o.map == 33 && o.src == MS_SRC_FALLBACK && o.candidates == 0, "FFA fallback");
    in = in_for(1, ALL);
    o = ms_pick(&in);
    CHECK(o.map == 33 && o.src == MS_SRC_FALLBACK && o.warn_noobj, "Stronghold fallback");
}

static void test_pending_session_force(void) {
    ms_in_t in = in_for(2, ALL);
    in.pending = 28;
    CHECK(ms_pick(&in).map == 28 && ms_pick(&in).src == MS_SRC_PENDING, "pending in pool");
    in.pending = 2;                                  // in the mask, disconnected: not in the pool
    CHECK(ms_pick(&in).src == MS_SRC_POOL && ms_pick(&in).map != 2, "pending outside the pool ignored");
    in = in_for(2, MS_BIT(1) | MS_BIT(33));
    in.pending = 28;                                 // in the pool, not delivered
    CHECK(ms_pick(&in).src == MS_SRC_POOL && ms_pick(&in).map != 28, "pending not ready ignored");
    in = in_for(5, ALL);
    in.pending = 3;                                  // KC map, not a Ghost pool map
    CHECK(ms_pick(&in).map == 33, "pending for another mode ignored");
    // pending lifetime: consumed by the caller; valid only for MS_PENDING_TTL_MS after the press
    CHECK(ms_pending_valid(5, 1000, 1000 + MS_PENDING_TTL_MS), "pending inside TTL");
    CHECK(!ms_pending_valid(5, 1000, 1001 + MS_PENDING_TTL_MS), "pending expired");
    CHECK(!ms_pending_valid(5, 0, 10) && !ms_pending_valid(0, 1, 2) && !ms_pending_valid(65, 1, 2) && !ms_pending_valid(5, 10, 5), "pending bounds");

    // session lock: once a map loaded, every pool mode keeps it (NavMeshData is never removed)
    in = in_for(5, ALL);
    in.session_map = 3;
    CHECK(ms_pick(&in).map == 3 && ms_pick(&in).src == MS_SRC_SESSION && !ms_pick(&in).botless, "session map kept across modes");
    // a session map that is not safe for the mode (only via force or the lock toggled): bot-less, no second navmesh
    {
        int modes2[] = { 2, 5, 3, 14, 20, 1 };
        for (int i = 0; i < 6; i++)
            for (int sm = 1; sm <= 64; sm++) {
                ms_in_t s2 = in_for(modes2[i], ALL);
                s2.session_map = sm;
                ms_out_t o = ms_pick(&s2);
                int safe = ms_has(MS_POOL_SESSION_SAFE | ms_mode(modes2[i])->pool, sm);
                CHECK(o.map == sm && o.src == MS_SRC_SESSION && o.botless == !safe, "mode %d session %d botless %d", modes2[i], sm, o.botless);
            }
        ms_in_t s3 = in_for(20, ALL);
        s3.session_map = 15;
        CHECK(!ms_pick(&s3).botless, "15 is fine for PartyWars (its own pool)");
        s3.mode = 2;
        CHECK(ms_pick(&s3).botless, "15 is not safe for KC");
        s3.mode = 3; s3.session_map = 12;
        CHECK(ms_pick(&s3).botless, "12 not safe for FFA");
    }
    in.pending = 33;
    CHECK(ms_pick(&in).map == 3, "session lock beats pending");
    in.session_lock = 0;
    CHECK(ms_pick(&in).map == 33 && ms_pick(&in).src == MS_SRC_PENDING, "lock off: pending");
    in = in_for(2, MS_STOCK_READY);
    in.loadable = MS_STOCK_LOADABLE; in.session_map = 3;     // not loadable (marker gone): ignored
    CHECK(ms_pick(&in).map == 33, "unloadable session map ignored");

    // force: any loadable map, also without a marker (map-1 test build); ignored when not loadable
    in = in_for(2, MS_STOCK_READY);
    in.loadable = MS_STOCK_LOADABLE; in.force = 1; in.session_map = 33;
    CHECK(ms_pick(&in).map == 1 && ms_pick(&in).src == MS_SRC_FORCE, "force map 1 without marker");
    in.force = 3;
    CHECK(ms_pick(&in).map == 33, "force of a map without nav ignored");
    in = in_for(2, ALL);
    in.force = 9;                                    // loadable, outside the KC pool: device tests may do that
    CHECK(ms_pick(&in).map == 9 && !ms_pick(&in).botless, "force outside the pool");
    in.pending = 15; in.force = 0; in.session_lock = 1;
    in.mode = 20;                                    // pending 15: in the PartyWars pool, not session-safe
    CHECK(ms_pick(&in).map != 15, "lock on: pending outside the session-safe set ignored");
    in.session_lock = 0;
    CHECK(ms_pick(&in).map == 15 && ms_pick(&in).src == MS_SRC_PENDING, "lock off: pending 15");
}

static void test_guard(void) {
    CHECK(ms_guard_allows(33, MS_STOCK_LOADABLE) && ms_guard_allows(1, MS_STOCK_LOADABLE), "stock maps load");
    for (int m = 2; m <= 64; m++) if (m != 33) CHECK(!ms_guard_allows(m, MS_STOCK_LOADABLE), "map %d without nav must be bot-less", m);
    CHECK(ms_guard_allows(0, 0) && ms_guard_allows(65, 0) && ms_guard_allows(1000, 0) && ms_guard_allows(-1, 0), "non-system ids untouched");
    CHECK(ms_guard_allows(3, MS_BIT(3) | MS_STOCK_LOADABLE), "marker map loads");
    // the picker never chooses a map the guard would stop
    for (int mode = 0; mode < 32; mode++)
        for (uint32_t r = 0; r < 20; r++) {
            uint64_t sets[] = { MS_STOCK_READY, ALL, MS_BIT(3) | MS_BIT(33) };
            for (int s = 0; s < 3; s++) {
                ms_in_t in = in_for(mode, sets[s]);
                in.rnd = r; in.pending = (int)r + 1; in.force = (int)(r * 7 % 70);
                ms_out_t o = ms_pick(&in);
                CHECK(o.map == 0 || ms_guard_allows(o.map, in.loadable), "mode %d pick %d not loadable", mode, o.map);
            }
        }
    char b[64];
    CHECK(strcmp(ms_mask_str("kc", ms_mode(2)->pool, b, sizeof b), "kc{1,3,5,28,33,55}") == 0, "mask str %s", b);
    CHECK(strcmp(ms_mask_str("none", 0, b, sizeof b), "none{}") == 0, "empty mask str %s", b);
    ms_mask_str("x", ALL, b, 20);
    CHECK(strlen(b) < 20, "mask str truncation");
}

static void test_base_apk_line(void) {
    struct { const char *line; const char *want; } t[] = {
        { "7a000-7b000 r--p 00000000 fd:05 123  /data/app/~~Ab12==/com.joydo.minestrikenew-Xy9==/base.apk\n",
          "/data/app/~~Ab12==/com.joydo.minestrikenew-Xy9==/base.apk" },
        { "7a000-7b000 r--p 00000000 fd:05 123  /data/app/com.joydo.minestrikenew-1/base.apk\n", "/data/app/com.joydo.minestrikenew-1/base.apk" },
        { "7a000-7b000 r--p 00000000 fd:05 123  /data/app/~~Q==/com.google.android.webview-Z==/base.apk\n", 0 },
        { "7a000-7b000 r--p 00000000 fd:05 123  /data/app/~~Q==/com.joydo.minestrikenewer-Z==/base.apk\n", 0 },
        { "7a000-7b000 r--p 00000000 fd:05 123  /data/app/~~Q==/com.joydo.minestrikenew-Z==/split_config.arm64_v8a.apk\n", 0 },
        { "7a000-7b000 r--p 00000000 fd:05 123  /data/app/~~Q==/com.joydo.minestrikenew/base.apk\n", 0 },
        { "7a000-7b000 r--p 00000000 fd:05 123  /data/app/~~Q==/com.joydo.minestrikenew-Z==/base.apk.bak\n", 0 },
        { "7a000-7b000 rw-p 00000000 00:00 0 \n", 0 },
        { "7a000-7b000 r--p 00000000 fd:05 123  /base.apk\n", 0 },
    };
    for (unsigned i = 0; i < sizeof t / sizeof t[0]; i++) {
        char line[256];
        snprintf(line, sizeof line, "%s", t[i].line);
        const char *got = ms_maps_line_base_apk(line);
        CHECK(t[i].want ? got && strcmp(got, t[i].want) == 0 : got == 0, "maps line %u -> %s", i, got ? got : "(none)");
    }
}

static const char GOOD[] =
    "cnrnav-ready 1\n"
    "bundle assets/aa/Android/cnrnav_assets_all_0123456789abcdef0123456789abcdef.bundle 12\n"
    "catalog assets/aa/catalog.json 1A2b3C4d\n"
    "maps 1,2,3,33,64\n";

static void test_marker(void) {
    ms_marker_t m;
    CHECK(ms_marker_parse(GOOD, (int)strlen(GOOD), &m) == 0, "good marker");
    CHECK(m.maps == (MS_BIT(1) | MS_BIT(2) | MS_BIT(3) | MS_BIT(33) | MS_BIT(64)), "maps");
    CHECK(m.bundle_size == 12 && m.catalog_crc == 0x1A2B3C4Du && strcmp(m.catalog, "assets/aa/catalog.json") == 0, "fields");
    const char *crlf = "cnrnav-ready 1\r\nbundle assets/b 5\r\ncatalog assets/c 00000000\r\nfuture x y\r\nmaps 7\r\n";
    CHECK(ms_marker_parse(crlf, (int)strlen(crlf), &m) == 0 && m.maps == MS_BIT(7), "CRLF + unknown key");
    CHECK(ms_marker_parse(GOOD, (int)strlen(GOOD), &m) == 0 && m.pools == 0, "no pools line: pools off");
    const char *pools1 = "cnrnav-ready 1\nbundle assets/b 5\ncatalog assets/c 00000000\nmaps 7\npools 1\n";
    CHECK(ms_marker_parse(pools1, (int)strlen(pools1), &m) == 0 && m.pools == 1, "pools 1");
    const char *pools0 = "cnrnav-ready 1\npools 0\nbundle assets/b 5\ncatalog assets/c 00000000\nmaps 7\n";
    CHECK(ms_marker_parse(pools0, (int)strlen(pools0), &m) == 0 && m.pools == 0, "pools 0");
    const char *bad[] = {
        "bundle assets/b 5\ncatalog assets/c 00000000\nmaps 7\n",                                   // no header
        "cnrnav-ready 2\nbundle assets/b 5\ncatalog assets/c 00000000\nmaps 7\n",                   // version
        "cnrnav-ready 1\ncatalog assets/c 00000000\nmaps 7\n",                                      // no bundle
        "cnrnav-ready 1\nbundle assets/b 5\ncatalog assets/c 00000000\nmaps 7\npools 2\n",          // pools value
        "cnrnav-ready 1\nbundle assets/b 5\ncatalog assets/c 00000000\nmaps 7\npools 1\npools 1\n", // pools twice
        "cnrnav-ready 1\nbundle assets/b 5\ncatalog assets/c 00000000\nmaps 7\npools\n",            // pools empty
        "cnrnav-ready 1\nbundle assets/b 5\nmaps 7\n",                                              // no catalog
        "cnrnav-ready 1\nbundle assets/b 5\ncatalog assets/c 00000000\n",                           // no maps
        "cnrnav-ready 1\nbundle assets/b 5\ncatalog assets/c 00000000\nmaps \n",                    // empty maps
        "cnrnav-ready 1\nbundle assets/b 5\ncatalog assets/c 00000000\nmaps 0\n",                   // map 0
        "cnrnav-ready 1\nbundle assets/b 5\ncatalog assets/c 00000000\nmaps 65\n",                  // map 65
        "cnrnav-ready 1\nbundle assets/b 5\ncatalog assets/c 00000000\nmaps 3,3\n",                 // duplicate
        "cnrnav-ready 1\nbundle assets/b 5\ncatalog assets/c 00000000\nmaps 3,,4\n",                // empty id
        "cnrnav-ready 1\nbundle assets/b 5\ncatalog assets/c 00000000\nmaps 3 4\n",                 // separator
        "cnrnav-ready 1\nbundle assets/b 5\ncatalog assets/c 0000000g\nmaps 3\n",                   // hex
        "cnrnav-ready 1\nbundle assets/b 5\ncatalog assets/c 0000000\nmaps 3\n",                    // hex length
        "cnrnav-ready 1\nbundle lib/b 5\ncatalog assets/c 00000000\nmaps 3\n",                      // path
        "cnrnav-ready 1\nbundle assets/b 0\ncatalog assets/c 00000000\nmaps 3\n",                   // size 0
        "cnrnav-ready 1\nbundle assets/b x\ncatalog assets/c 00000000\nmaps 3\n",                   // size
        "cnrnav-ready 1\nbundle assets/b 5\nbundle assets/b 5\ncatalog assets/c 00000000\nmaps 3\n",// twice
    };
    for (int i = 0; i < (int)(sizeof bad / sizeof bad[0]); i++)
        CHECK(ms_marker_parse(bad[i], (int)strlen(bad[i]), &m) != 0, "bad marker %d accepted", i);
    CHECK(ms_marker_parse(GOOD, 0, &m) != 0 && ms_marker_parse(GOOD, MS_MARKER_MAX + 1, &m) != 0, "length bounds");
    CHECK(ms_crc32(0, (const uint8_t *)"123456789", 9) == 0xCBF43926u, "crc32 check value");
}

// ---- a minimal ZIP writer for synthetic APKs (stored entries only) ----
typedef struct { const char *name; const uint8_t *data; uint32_t len; uint16_t method; uint32_t crc_override; } zent_t;
static void put16(uint8_t **p, uint16_t v) { (*p)[0] = (uint8_t)v; (*p)[1] = (uint8_t)(v >> 8); *p += 2; }
static void put32(uint8_t **p, uint32_t v) { put16(p, (uint16_t)v); put16(p, (uint16_t)(v >> 16)); }
static size_t make_zip(uint8_t *buf, const zent_t *e, int n, int zip64_eocd, const char *comment) {
    uint8_t *p = buf;
    uint32_t off[16];
    for (int i = 0; i < n; i++) {
        off[i] = (uint32_t)(p - buf);
        uint32_t crc = e[i].crc_override ? e[i].crc_override : ms_crc32(0, e[i].data, e[i].len);
        put32(&p, 0x04034b50u); put16(&p, 20); put16(&p, 0); put16(&p, e[i].method); put32(&p, 0);
        put32(&p, crc); put32(&p, e[i].len); put32(&p, e[i].len);
        put16(&p, (uint16_t)strlen(e[i].name)); put16(&p, 3);
        memcpy(p, e[i].name, strlen(e[i].name)); p += strlen(e[i].name);
        memcpy(p, "pad", 3); p += 3;                              // local extra field (alignment padding in APKs)
        memcpy(p, e[i].data, e[i].len); p += e[i].len;
    }
    uint32_t cd = (uint32_t)(p - buf);
    for (int i = 0; i < n; i++) {
        uint32_t crc = e[i].crc_override ? e[i].crc_override : ms_crc32(0, e[i].data, e[i].len);
        put32(&p, 0x02014b50u); put16(&p, 20); put16(&p, 20); put16(&p, 0); put16(&p, e[i].method); put32(&p, 0);
        put32(&p, crc); put32(&p, e[i].len); put32(&p, e[i].len);
        put16(&p, (uint16_t)strlen(e[i].name)); put16(&p, 0); put16(&p, 0); put16(&p, 0); put16(&p, 0); put32(&p, 0);
        put32(&p, off[i]);
        memcpy(p, e[i].name, strlen(e[i].name)); p += strlen(e[i].name);
    }
    uint32_t cds = (uint32_t)(p - buf) - cd;
    put32(&p, 0x06054b50u); put16(&p, 0); put16(&p, 0);
    put16(&p, zip64_eocd ? 0xFFFF : (uint16_t)n); put16(&p, zip64_eocd ? 0xFFFF : (uint16_t)n);
    put32(&p, cds); put32(&p, cd);
    put16(&p, (uint16_t)strlen(comment)); memcpy(p, comment, strlen(comment)); p += strlen(comment);
    return (size_t)(p - buf);
}
static int write_file(const char *path, const uint8_t *b, size_t n) {
    FILE *f = fopen(path, "wb");
    if (!f) return -1;
    int ok = fwrite(b, 1, n, f) == n;
    return fclose(f) == 0 && ok ? 0 : -1;
}

static void test_apk(const char *dir) {
    static uint8_t zip[1 << 16];
    char path[512];
    snprintf(path, sizeof path, "%s/mapsel_selftest.apk", dir);
    const uint8_t bundle[12] = "UnityFS....";
    const char *cat = "{\"m_LocatorId\":\"synthetic\"}";
    char marker[512];
    snprintf(marker, sizeof marker, "cnrnav-ready 1\nbundle assets/aa/Android/cnrnav_assets_all_x.bundle 12\n"
             "catalog assets/aa/catalog.json %08x\nmaps 1,3,33\n", ms_crc32(0, (const uint8_t *)cat, strlen(cat)));
    zent_t e[4] = {
        { "AndroidManifest.xml", (const uint8_t *)"<m/>", 4, 0, 0 },
        { "assets/aa/catalog.json", (const uint8_t *)cat, (uint32_t)strlen(cat), 0, 0 },
        { "assets/aa/Android/cnrnav_assets_all_x.bundle", bundle, 12, 0, 0 },
        { MS_MARKER_PATH, (const uint8_t *)marker, (uint32_t)strlen(marker), 0, 0 },
    };
    ms_marker_t m; int detail;
    size_t n = make_zip(zip, e, 4, 0, "apk comment");
    CHECK(write_file(path, zip, n) == 0, "write %s", path);
    int rc = ms_apk_read_marker(path, &m, &detail);
    CHECK(rc == MS_APK_OK && m.maps == (MS_BIT(1) | MS_BIT(3) | MS_BIT(33)), "synthetic APK: rc %d detail %d", rc, detail);

    // the installed catalog is not the one the patcher wrote (CRC differs)
    zent_t e2[4]; memcpy(e2, e, sizeof e);
    e2[1].data = (const uint8_t *)"{\"m_LocatorId\":\"other\"}"; e2[1].len = (uint32_t)strlen((const char *)e2[1].data);
    write_file(path, zip, make_zip(zip, e2, 4, 0, ""));
    CHECK(ms_apk_read_marker(path, &m, &detail) == MS_APK_MISMATCH && detail == MS_MK_CATALOG_CRC, "catalog CRC mismatch");
    // bundle missing / different size / compressed
    memcpy(e2, e, sizeof e); e2[2].name = "assets/aa/Android/other.bundle";
    write_file(path, zip, make_zip(zip, e2, 4, 0, ""));
    CHECK(ms_apk_read_marker(path, &m, &detail) == MS_APK_MISMATCH && detail == MS_MK_NO_BUNDLE, "bundle missing");
    memcpy(e2, e, sizeof e); e2[2].len = 11;
    write_file(path, zip, make_zip(zip, e2, 4, 0, ""));
    CHECK(ms_apk_read_marker(path, &m, &detail) == MS_APK_MISMATCH && detail == MS_MK_BUNDLE_SIZE, "bundle size");
    memcpy(e2, e, sizeof e); e2[1].name = "assets/aa/catalog.bin";
    write_file(path, zip, make_zip(zip, e2, 4, 0, ""));
    CHECK(ms_apk_read_marker(path, &m, &detail) == MS_APK_MISMATCH && detail == MS_MK_NO_CATALOG, "catalog missing");
    // no marker: an APK patched without the nav step (or an unpatched one)
    write_file(path, zip, make_zip(zip, e, 3, 0, ""));
    CHECK(ms_apk_read_marker(path, &m, &detail) == MS_APK_NO_MARKER, "no marker");
    // marker compressed / damaged (CRC) / malformed
    memcpy(e2, e, sizeof e); e2[3].method = 8;
    write_file(path, zip, make_zip(zip, e2, 4, 0, ""));
    CHECK(ms_apk_read_marker(path, &m, &detail) == MS_APK_BAD_MARKER, "compressed marker");
    memcpy(e2, e, sizeof e); e2[3].crc_override = 0x12345678u;
    write_file(path, zip, make_zip(zip, e2, 4, 0, ""));
    CHECK(ms_apk_read_marker(path, &m, &detail) == MS_APK_BAD_MARKER, "marker CRC");
    memcpy(e2, e, sizeof e); e2[3].data = (const uint8_t *)"cnrnav-ready 1\n"; e2[3].len = 15;
    write_file(path, zip, make_zip(zip, e2, 4, 0, ""));
    CHECK(ms_apk_read_marker(path, &m, &detail) == MS_APK_BAD_MARKER, "malformed marker");
    // ZIP64 end record, truncated file, missing file
    write_file(path, zip, make_zip(zip, e, 4, 1, ""));
    CHECK(ms_apk_read_marker(path, &m, &detail) == MS_APK_NOT_ZIP, "zip64 refused");
    n = make_zip(zip, e, 4, 0, "");
    write_file(path, zip, n - 30);
    CHECK(ms_apk_read_marker(path, &m, &detail) == MS_APK_NOT_ZIP, "truncated");
    write_file(path, zip, 10);
    CHECK(ms_apk_read_marker(path, &m, &detail) == MS_APK_NOT_ZIP, "tiny file");
    remove(path);
    CHECK(ms_apk_read_marker(path, &m, &detail) == MS_APK_OPEN, "missing file");
}

int main(int argc, char **argv) {
    test_pools();
    test_stock_behaviour();
    test_pool_pick();
    test_pending_session_force();
    test_guard();
    test_base_apk_line();
    test_marker();
    test_apk(argc > 1 ? argv[1] : ".");
    for (int i = 2; i < argc; i++) {   // report only
        ms_marker_t m; int detail = 0;
        int rc = ms_apk_read_marker(argv[i], &m, &detail);
        char s[256];
        printf("apk %s: %s%s%s", argv[i], MS_APK_WHY[rc], rc == MS_APK_MISMATCH ? ": " : "", rc == MS_APK_MISMATCH ? MS_MK_WHY[detail] : "");
        if (rc == MS_APK_OK) printf("; %d maps %s; bundle %s %llu B; catalog crc %08x", ms_popcount(m.maps),
                                    ms_mask_str("", m.maps, s, sizeof s), m.bundle, (unsigned long long)m.bundle_size, m.catalog_crc);
        printf("\n");
    }
    if (g_bad) { printf("mapsel self-test FAILED\n"); return 1; }
    printf("mapsel self-test passed (pools, picker, guard, marker, zip)\n");
    return 0;
}
