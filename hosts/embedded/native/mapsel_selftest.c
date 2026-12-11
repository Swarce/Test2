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
    int pool_modes[] = { 2, 5, 3, 14, 20, 1, 7 };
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
        CHECK(ms_writes_tag(m) == (m == 2 || m == 3 || m == 5 || m == 14 || m == 20 || m == 7), "tag write for mode %d", m);
    // .got variable resolution rule
    CHECK(ms_resolved_ptr(0x7a12345670ULL) && !ms_resolved_ptr(0) && !ms_resolved_ptr(0x20013C8FULL) &&
          !ms_resolved_ptr(0x7a12345674ULL) && !ms_resolved_ptr(0x8000), "resolved ptr rule");
    CHECK(ms_mode(20)->pool == (MS_BIT(1) | MS_BIT(15) | MS_BIT(59)), "PartyWars pool");
    // excluded until off-mesh links / spawn filter / HnS work (design §6)
    int never_kc[] = { 2, 4, 6, 7, 8, 14 };
    for (int i = 0; i < 6; i++) CHECK(!ms_has(ms_mode(2)->pool, never_kc[i]), "map %d must stay out of KC", never_kc[i]);
    CHECK(!ms_has(ms_mode(5)->pool, 4) && !ms_has(ms_mode(5)->pool, 7) && !ms_has(ms_mode(5)->pool, 8), "Ghost exclusions");
    // modes without a pool: KEEP = the session map under the lock, else the stock map; never force/pending
    int keep[] = { 0, 4, 8, 9, 10, 11, 12, 13, 15, 16, 17, 18, 19, 21, 63 };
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
                int want = !safe && ms_has(MS_POOL_HNS, sm) ? MS_STOCK_MAP : sm;   // an HnS session map: bot-less on 33
                CHECK(o.map == want && o.src == MS_SRC_SESSION && o.botless == !safe, "mode %d session %d: map %d botless %d", modes2[i],
                      sm, o.map, o.botless);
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

// ---- the room list (embROOM1): rows, recent rooms, the row-name parser, the code words ------------------------------
static ms_in_t browser_in(uint64_t ready, int session, int lock, int force) {
    ms_in_t in;
    memset(&in, 0, sizeof in);
    in.ready = ready; in.loadable = ready | MS_STOCK_LOADABLE; in.session_map = session; in.session_lock = lock; in.force = force;
    return in;
}
static int has_row(const ms_row_t *r, int n, int mode, int map) { return ms_rows_find(r, n, mode, map) >= 0; }
// Invariant: Join on any row plays exactly that row (the picker, with pending = row map, gives the row's map whatever the
// random value, and no bot-less path). Also: every row is a browser mode on a ready-or-stock map, no row twice.
static void check_rows_invariant(const ms_in_t *base, const ms_row_t *r, int n, const char *what) {
    for (int i = 0; i < n; i++) {
        CHECK(ms_browser_mode(r[i].mode), "%s: row %d mode %d is not a browser mode", what, i, r[i].mode);
        CHECK(ms_has(base->ready | MS_BIT(MS_STOCK_MAP), r[i].map), "%s: row %d map %d not nav-ready", what, i, r[i].map);
        CHECK(ms_rows_find(r, i, r[i].mode, r[i].map) < 0, "%s: row %d (%d@%d) twice", what, i, r[i].mode, r[i].map);
        for (uint32_t rnd = 0; rnd < 7; rnd++) {
            ms_in_t in = *base;
            in.mode = r[i].mode; in.pending = r[i].map; in.rnd = rnd * 2654435761u;
            ms_out_t o = ms_pick(&in);
            CHECK(o.map == r[i].map && !o.botless && o.src == r[i].src, "%s: row %d@%d plays %d (src %s, botless %d)", what,
                  r[i].mode, r[i].map, o.map, MS_SRC_NAME[o.src], o.botless);
        }
        // pool rule (checker K2.4): a pool mode only on its pool, a pool-less mode only on 33
        const ms_mode_t *md = ms_mode(r[i].mode);
        uint64_t cand = md && md->policy == MS_POOL ? md->pool & base->ready : 0;
        CHECK(cand ? ms_has(cand, r[i].map) || (ms_stock_row(r[i].mode) && r[i].map == MS_STOCK_MAP) : r[i].map == MS_STOCK_MAP,
              "%s: row %d@%d breaks the pool rule", what, r[i].mode, r[i].map);
        CHECK(ms_row_pool_ok(r[i].mode, r[i].map, base->ready), "%s: ms_row_pool_ok disagrees for %d@%d", what, r[i].mode, r[i].map);
    }
}

// Hide and seek W3: the mode-7 pool {32} under the session lock (user decision: real HnS maps now; own session class).
static void test_hns_pool(void) {
    CHECK(ms_mode(7) && ms_mode(7)->policy == MS_POOL && ms_mode(7)->pool == MS_BIT(32) && MS_POOL_HNS == MS_BIT(32), "HnS pool {32}");
    CHECK(!ms_has(MS_POOL_SESSION_SAFE, 32), "32 is not session-safe (no cop/robber births)");
    CHECK(ms_session_own(7) == MS_BIT(32) && ms_session_own(2) == 0 && ms_session_own(3) == 0, "own session class");
    // the first match of a session: HnS picks 32 (random pool pick and pending)
    ms_in_t in = in_for(7, ALL);
    in.session_lock = 1; in.session_map = 0;
    for (uint32_t r = 0; r < 5; r++) { in.rnd = r; ms_out_t o = ms_pick(&in); CHECK(o.map == 32 && o.src == MS_SRC_POOL && !o.botless, "HnS first pick %d", o.map); }
    in.pending = 32;
    CHECK(ms_pick(&in).map == 32 && ms_pick(&in).src == MS_SRC_PENDING, "HnS pending 32");
    in.pending = 33;
    CHECK(ms_pick(&in).map == 32, "HnS pending 33 under the lock: the pool (33 does not offer mode 7)");
    // other modes never start a session on 32
    ms_in_t t2 = in_for(2, ALL); t2.session_lock = 1; t2.session_map = 0; t2.pending = 32;
    CHECK(ms_pick(&t2).map != 32, "Team never picks 32");
    // an HnS session (session map 32): HnS keeps 32; a team match is bot-less (the accepted caveat: restart the app)
    in.pending = 0; in.session_map = 32;
    CHECK(ms_pick(&in).map == 32 && ms_pick(&in).src == MS_SRC_SESSION && !ms_pick(&in).botless, "HnS after HnS");
    int others[] = { 2, 3, 5, 14, 20 };
    for (int i = 0; i < 5; i++) {
        ms_in_t o = in_for(others[i], ALL); o.session_lock = 1; o.session_map = 32;
        ms_out_t r = ms_pick(&o);
        CHECK(r.map == 33 && r.botless && r.src == MS_SRC_SESSION, "mode %d after an HnS session: bot-less on 33, which has its "
              "births (got %d, botless %d)", others[i], r.map, r.botless);
    }
    int keeps[] = { 4, 8, 10 };
    for (int i = 0; i < 3; i++) {
        ms_in_t k = in_for(keeps[i], ALL); k.session_lock = 1; k.session_map = 32;
        ms_out_t r = ms_pick(&k);
        CHECK(r.map == 33 && r.botless && r.src == MS_SRC_KEEP, "KEEP mode %d after an HnS session: 33, bot-less", keeps[i]);
        k.session_map = 3;
        r = ms_pick(&k);
        CHECK(r.map == 3 && !r.botless, "KEEP mode %d on a session-safe map: the session map, bots", keeps[i]);
    }
    // files/cnr_no_hns: no HnS pool and no own session class, so HnS plays the stock map 33 as before W3 (S4 review R4)
    ms_in_t nh = in_for(7, ALL); nh.session_lock = 1; nh.session_map = 0; nh.no_hns = 1;
    for (uint32_t r = 0; r < 5; r++) { nh.rnd = r; ms_out_t o = ms_pick(&nh); CHECK(o.map == 33 && o.src == MS_SRC_FALLBACK && !o.botless, "no_hns: HnS on 33"); }
    nh.pending = 32;
    CHECK(ms_pick(&nh).map == 33, "no_hns: pending 32 ignored");
    nh.pending = 0; nh.session_lock = 0;
    CHECK(ms_pick(&nh).map == 33, "no_hns, no lock: 33");
    nh.session_lock = 1; nh.session_map = 32;        // the marker appeared after an HnS session started
    CHECK(ms_pick(&nh).map == 33 && ms_pick(&nh).botless, "no_hns on an HnS session: 33, bot-less");
    ms_in_t t2n = in_for(2, ALL); t2n.session_lock = 1; t2n.no_hns = 1;
    CHECK(ms_pick(&t2n).map != 32 && ms_has(ms_mode(2)->pool, ms_pick(&t2n).map), "no_hns leaves the other pools alone");
    // a session that started on a team map: HnS plays there (W0 spawn fallbacks), with bots
    in.session_map = 3;
    CHECK(ms_pick(&in).map == 3 && !ms_pick(&in).botless, "HnS after a team session plays the session map");
    in.session_map = 33;
    CHECK(ms_pick(&in).map == 33 && !ms_pick(&in).botless, "HnS after a 33 session");
    // without the nav bundle (stock): 33, as before W3
    ms_in_t st = in_for(7, MS_STOCK_READY); st.session_lock = 1; st.session_map = 0;
    CHECK(ms_pick(&st).map == 33 && ms_pick(&st).src == MS_SRC_FALLBACK, "HnS without the bundle: 33");
    // cnr_mapsel_multi: no lock, 32 at once
    ms_in_t mu = in_for(7, ALL); mu.session_lock = 0; mu.session_map = 3;
    CHECK(ms_pick(&mu).map == 32, "multi: 32");
    printf("ok   HnS pool: first pick 32 under the lock (own session class), HnS session keeps 32, later modes bot-less on 33, "
           "cnr_no_hns -> 33, stock 33\n");
}

static void test_browser_rows(void) {
    ms_row_t r[MS_BROWSER_MAX_ROWS];
    // every browser mode is listed in a fresh session (user decision: also HnS, Peace, Parkour); Stronghold never
    CHECK(MS_BROWSER_NMODES == 8 && ms_browser_mode(7) && ms_browser_mode(4) && ms_browser_mode(10) && !ms_browser_mode(1) &&
          !ms_browser_mode(0) && !ms_browser_mode(11), "browser modes");

    // stock (no marker): every mode on 33, pool modes src=pending/fallback, KEEP modes src=keep
    ms_in_t st = browser_in(MS_STOCK_READY, 0, 1, 0);
    int n = ms_browser_rows(&st, 0, r, MS_BROWSER_MAX_ROWS);
    CHECK(n == 8, "stock: %d rows", n);
    for (int i = 0; i < n; i++) CHECK(r[i].map == 33 && !r[i].recent, "stock row %d: %d@%d", i, r[i].mode, r[i].map);
    CHECK(r[0].mode == 2 && r[0].src == MS_SRC_PENDING && r[1].mode == 3 && r[1].src == MS_SRC_FALLBACK, "stock order / src");
    check_rows_invariant(&st, r, n, "stock");

    // fresh session with every map ready: the v1 rows
    ms_in_t fresh = browser_in(ALL, 0, 1, 0);
    n = ms_browser_rows(&fresh, 0, r, MS_BROWSER_MAX_ROWS);
    CHECK(n == 14, "fresh: %d rows", n);
    int team[] = { 1, 3, 5, 28, 33, 55 };
    for (int i = 0; i < 6; i++) CHECK(has_row(r, n, 2, team[i]) && r[ms_rows_find(r, n, 2, team[i])].src == MS_SRC_PENDING, "Team@%d", team[i]);
    CHECK(has_row(r, n, 3, 33) && r[ms_rows_find(r, n, 3, 33)].src == MS_SRC_FALLBACK, "FFA@33 fallback (pool-less, K2.4)");
    CHECK(has_row(r, n, 14, 33) && r[ms_rows_find(r, n, 14, 33)].src == MS_SRC_FALLBACK, "ArmRace@33 fallback");
    CHECK(has_row(r, n, 5, 33) && has_row(r, n, 20, 1) && has_row(r, n, 20, 59), "Ghost@33, PartyWars@{1,59}");
    CHECK(!has_row(r, n, 20, 15), "PartyWars@15 is not session-safe: the picker would choose at random");
    CHECK(has_row(r, n, 7, 32) && !has_row(r, n, 7, 33) && r[ms_rows_find(r, n, 7, 32)].src == MS_SRC_PENDING,
          "HnS on its real map 32 (W3 pool; pending)");
    CHECK(has_row(r, n, 4, 33) && has_row(r, n, 10, 33) && r[ms_rows_find(r, n, 4, 33)].src == MS_SRC_KEEP, "Peace / Parkour on 33 (keep)");
    CHECK(!has_row(r, n, 1, 33), "no Stronghold row");
    check_rows_invariant(&fresh, r, n, "fresh");

    // a map that is not nav-ready is never listed
    ms_in_t no3 = browser_in(ALL & ~MS_BIT(3) & ~MS_BIT(59), 0, 1, 0);
    n = ms_browser_rows(&no3, 0, r, MS_BROWSER_MAX_ROWS);
    for (int i = 0; i < n; i++) CHECK(r[i].map != 3 && r[i].map != 59, "map %d listed but not nav-ready", r[i].map);
    CHECK(n == 12, "without 3 and 59: %d rows", n);
    check_rows_invariant(&no3, r, n, "no3");

    // after the first match (session lock): only modes whose pool holds the session map; pool-less modes only on 33
    ms_in_t s28 = browser_in(ALL, 28, 1, 0);
    n = ms_browser_rows(&s28, 0, r, MS_BROWSER_MAX_ROWS);
    CHECK(n == 1 && r[0].mode == 2 && r[0].map == 28 && r[0].src == MS_SRC_SESSION, "session 28: %d rows", n);
    check_rows_invariant(&s28, r, n, "s28");
    ms_in_t s33 = browser_in(ALL, 33, 1, 0);
    n = ms_browser_rows(&s33, 0, r, MS_BROWSER_MAX_ROWS);
    CHECK(n == 7 && !has_row(r, n, 20, 33), "session 33: %d rows (Team, FFA, ArmRace, Ghost, HnS, Peace, Parkour)", n);
    for (int i = 0; i < n; i++) CHECK(r[i].map == 33, "session 33: row on %d", r[i].map);
    check_rows_invariant(&s33, r, n, "s33");
    ms_in_t s1 = browser_in(ALL, 1, 1, 0);
    n = ms_browser_rows(&s1, 0, r, MS_BROWSER_MAX_ROWS);
    CHECK(n == 2 && has_row(r, n, 2, 1) && has_row(r, n, 20, 1), "session 1: Team and PartyWars (%d rows)", n);
    check_rows_invariant(&s1, r, n, "s1");
    ms_in_t s59 = browser_in(ALL, 59, 1, 0);
    n = ms_browser_rows(&s59, 0, r, MS_BROWSER_MAX_ROWS);
    CHECK(n == 1 && has_row(r, n, 20, 59), "session 59: PartyWars only (%d rows)", n);

    // cnr_mapsel_multi: whole pools, whatever the session map
    ms_in_t multi = browser_in(ALL, 28, 0, 0);
    n = ms_browser_rows(&multi, 0, r, MS_BROWSER_MAX_ROWS);
    CHECK(n == 15 && has_row(r, n, 20, 15) && r[ms_rows_find(r, n, 20, 15)].src == MS_SRC_PENDING, "multi: %d rows, 20@15", n);
    check_rows_invariant(&multi, r, n, "multi");

    // cnr_mapsel_force: pool modes play the forced map, so only those whose pool holds it are listed
    ms_in_t f5 = browser_in(ALL, 0, 1, 5);
    n = ms_browser_rows(&f5, 0, r, MS_BROWSER_MAX_ROWS);
    CHECK(has_row(r, n, 2, 5) && !has_row(r, n, 2, 3) && !has_row(r, n, 5, 33) && !has_row(r, n, 3, 33) && has_row(r, n, 4, 33) &&
          !has_row(r, n, 7, 33) && !has_row(r, n, 7, 5), "force 5: Team@5 and the KEEP modes only (%d rows)", n);
    check_rows_invariant(&f5, r, n, "force");

    // hide and seek W3: a session that started on map 32 is HnS-only (the accepted "restart for a team match" caveat)
    ms_in_t s32 = browser_in(ALL, 32, 1, 0);
    n = ms_browser_rows(&s32, 0, r, MS_BROWSER_MAX_ROWS);
    CHECK(n == 1 && r[0].mode == 7 && r[0].map == 32 && r[0].src == MS_SRC_SESSION, "session 32: HnS only (%d rows)", n);
    check_rows_invariant(&s32, r, n, "s32");
    // files/cnr_no_hns: the HnS row is on 33
    ms_in_t nh = browser_in(ALL, 0, 1, 0); nh.no_hns = 1;
    n = ms_browser_rows(&nh, 0, r, MS_BROWSER_MAX_ROWS);
    CHECK(has_row(r, n, 7, 33) && !has_row(r, n, 7, 32), "no_hns: HnS@33");
    check_rows_invariant(&nh, r, n, "no_hns");
    // without 32 nav-ready (no bundle), HnS keeps its stock-map row
    ms_in_t no32 = browser_in(ALL & ~MS_BIT(32), 0, 1, 0);
    n = ms_browser_rows(&no32, 0, r, MS_BROWSER_MAX_ROWS);
    CHECK(has_row(r, n, 7, 33) && !has_row(r, n, 7, 32) && r[ms_rows_find(r, n, 7, 33)].src == MS_SRC_FALLBACK, "no 32: HnS@33");
    check_rows_invariant(&no32, r, n, "no32");

    // max caps the output
    CHECK(ms_browser_rows(&fresh, 0, r, 3) == 3, "max");

    // recent rooms come first (newest first, marked), only if still rows, never twice
    ms_recent_t rc = { .n = 0 };
    ms_recent_push(&rc, 3, 28);    // not a row in a fresh session (FFA only on 33)
    ms_recent_push(&rc, 2, 3);
    ms_recent_push(&rc, 20, 59);
    n = ms_browser_rows(&fresh, &rc, r, MS_BROWSER_MAX_ROWS);
    CHECK(n == 14 && r[0].mode == 20 && r[0].map == 59 && r[0].recent && r[1].mode == 2 && r[1].map == 3 && r[1].recent &&
          !r[2].recent, "recent first (%d rows; %d@%d %d@%d)", n, r[0].mode, r[0].map, r[1].mode, r[1].map);
    CHECK(!has_row(r, n, 3, 28), "a recent room the picker would not play is not listed");
    n = ms_browser_rows(&s28, &rc, r, MS_BROWSER_MAX_ROWS);
    CHECK(n == 1 && !r[0].recent, "session 28: the recent rooms are filtered by the same rule");
    printf("ok   browser rows: stock 8, fresh 14 (HnS on 32), session 28 -> 1, session 33 -> 7, session 32 -> HnS only, multi 15, force, recent first; Join plays each row\n");
}

static void test_recent(void) {
    ms_recent_t rc = { .n = 0 };
    for (int i = 1; i <= 10; i++) ms_recent_push(&rc, 2, i);         // more than 8: the oldest fall off
    CHECK(rc.n == MS_RECENT_MAX && rc.r[0].map == 10 && rc.r[7].map == 3, "push cap (%d, newest %d, oldest %d)", rc.n, rc.r[0].map, rc.r[7].map);
    ms_recent_push(&rc, 2, 5);                                         // a repeat moves to the front, no duplicate
    CHECK(rc.n == 8 && rc.r[0].map == 5 && rc.r[1].map == 10 && rc.r[5].map == 6 && rc.r[6].map == 4, "repeat to front");
    ms_recent_push(&rc, 1, 33); ms_recent_push(&rc, 2, 0); ms_recent_push(&rc, 2, 65);   // Stronghold / bad maps ignored
    CHECK(rc.n == 8 && rc.r[0].map == 5, "invalid pushes ignored");
    char buf[256];
    int len = ms_recent_format(&rc, buf, sizeof buf);
    CHECK(len > 0 && strncmp(buf, "2 5\n2 10\n2 9\n", 12) == 0, "format: %s", buf);
    ms_recent_t back;
    ms_recent_parse(buf, len, &back);
    CHECK(back.n == rc.n && memcmp(back.r, rc.r, sizeof(ms_room_t) * (size_t)rc.n) == 0, "round trip");
    CHECK(ms_recent_format(&rc, buf, 10) == -1, "small buffer refused");
    // lenient reader: bad lines skipped, unknown modes dropped, a cut last line ignored, more than 8 ignored
    const char *t1 = "20 59\nx y\n1 33\n2 3 4\n7 33\r\n2 99\n2  28\n 3 33\n20 59\n2 1\n2 5\n2 55\n4 33\n10 33\n2 33\n5 3";
    ms_recent_parse(t1, (int)strlen(t1), &back);
    CHECK(back.n == 8 && back.r[0].mode == 20 && back.r[0].map == 59 && back.r[1].mode == 7 && back.r[1].map == 33 &&
          back.r[2].mode == 2 && back.r[2].map == 28 && back.r[3].mode == 3 && back.r[4].map == 1 && back.r[7].mode == 4,
          "lenient parse (%d)", back.n);
    ms_recent_parse("2 33", 4, &back);
    CHECK(back.n == 0, "a last line without newline (cut short) is ignored");
    ms_recent_parse("", 0, &back);
    CHECK(back.n == 0, "empty file");
    ms_recent_parse("2 3\n", -5, &back);
    CHECK(back.n == 0, "negative length");
    printf("ok   recent rooms: max 8 newest first, repeats move up, lenient reader, cut lines ignored\n");
}

static void test_room_names_and_words(void) {
    const uint16_t one[] = { '1' }, n12[] = { '1', '2' }, zero[] = { '0' }, lead[] = { '0', '5' }, us[] = { '3', '_' },
                   big[] = { '1', '2', '3', '4', '5' }, minus[] = { '-', '1' };
    CHECK(ms_utf16_uint(one, 1, 14) == 1 && ms_utf16_uint(n12, 2, 14) == 12 && ms_utf16_uint(n12, 2, 11) == 0, "names in range");
    CHECK(!ms_utf16_uint(zero, 1, 14) && !ms_utf16_uint(lead, 2, 64) && !ms_utf16_uint(us, 2, 64) && !ms_utf16_uint(big, 5, 99999) &&
          !ms_utf16_uint(minus, 2, 64) && !ms_utf16_uint(one, 0, 64), "foreign names refused");
    // the code words: the four LobbyRoomWindow::Update words and the two create-room redirects (expect words read with dg6
    // from the dump and checked against the disk image: chk/w.py, research/sb/room1_words.txt)
    CHECK(MS_N_ROOM_WORD_PATCHES == 6, "%d room words", MS_N_ROOM_WORD_PATCHES);
    static const struct { uint64_t rva; uint32_t expect, word; } want[] = {
        { 0x44036F4ULL, 0x97ABB04Au, 0x52800020u }, { 0x4403724ULL, 0x97ABB03Eu, 0x52800020u },
        { 0x4403740ULL, 0x97ABB037u, 0x52800000u }, { 0x440384CULL, 0x540000C1u, 0xD503201Fu },
        { 0x43F6E9CULL, 0xD102C3FFu, 0x1400059Au }, { 0x3FAB58CULL, 0x54000101u, 0x14000008u },
    };
    for (int i = 0; i < 6 && i < MS_N_ROOM_WORD_PATCHES; i++)
        CHECK(MS_ROOM_WORD_PATCHES[i].rva == want[i].rva && MS_ROOM_WORD_PATCHES[i].expect == want[i].expect &&
              MS_ROOM_WORD_PATCHES[i].word == want[i].word, "room word %d", i);
    // the three get_insideLobby calls are bl to the same getter (0x2EEF81C)
    for (int i = 0; i < 3; i++) {
        uint32_t e = MS_ROOM_WORD_PATCHES[i].expect;
        int64_t off = (int64_t)((int32_t)(e << 6) >> 6) * 4;
        CHECK((e >> 26) == 0x25 && MS_ROOM_WORD_PATCHES[i].rva + (uint64_t)off == 0x2EEF81CULL, "word %d is not bl get_insideLobby", i);
    }
    CHECK(cnr_encode_branch(MS_ROOM_CREATE_CLICK_RVA, MS_ROOM_PRESS_MATCH_RVA) == MS_ROOM_WORD_PATCHES[4].word, "Create = Match branch");
    CHECK(cnr_encode_branch(MS_ROOM_RANDOM_HNS_RVA, MS_ROOM_RANDOM_JOIN_RVA) == MS_ROOM_WORD_PATCHES[5].word, "HnS Match branch");
    // the b.ne it replaces goes to the same place (only the condition is dropped)
    uint32_t bne = MS_ROOM_WORD_PATCHES[5].expect;
    CHECK((bne & 0xFF00001Fu) == 0x54000001u && MS_ROOM_RANDOM_HNS_RVA + ((bne >> 5) & 0x7FFFF) * 4 == MS_ROOM_RANDOM_JOIN_RVA, "b.ne target");
    CHECK(ms_rooms_wanted(0) && !ms_rooms_wanted(1), "cnr_no_rooms switch");
    printf("ok   room names \"1\"..\"N\" parsed, foreign names refused; 6 room-list words and both redirects encode right\n");
}

// ---- embNAV2: the per-battle nav-mesh swap rules (navswap_pure.h) -------------------------------------------------
static void put_rec(uint8_t *buf, int i, int32_t id, uint64_t data, uint64_t tiles, int32_t links) {
    uint8_t *r = buf + (size_t)i * NAV_REC_STRIDE;
    memset(r, 0xAB, NAV_REC_STRIDE);   // junk in the fields the reader must ignore
    memcpy(r + NAV_REC_ID, &id, 4); memcpy(r + NAV_REC_DATA, &data, 8); memcpy(r + NAV_REC_TILES, &tiles, 8); memcpy(r + NAV_REC_LINKS, &links, 4);
}
static void test_navswap(void) {
    // session lock: cnr_nav_lock beats everything; READY -> 0; FAILED / OFF / UNKNOWN -> the old rule (!multi)
    const int states[4] = { NAV_UNKNOWN, NAV_READY, NAV_OFF, NAV_FAILED };
    for (int l = 0; l < 2; l++)
        for (int m = 0; m < 2; m++)
            for (int k = 0; k < 4; k++) {
                int want = l ? 1 : states[k] == NAV_READY ? 0 : !m;
                CHECK(ms_nav_session_lock(l, m, states[k]) == want, "lock(%d,%d,%s)", l, m, nav_state_name(states[k]));
            }
    // table geometry (stride 0x58, at most 64 records)
    CHECK(nav_table_count(0, 0) == 0 && nav_table_count(0x7000000000ULL, 0x7000000000ULL) == 0, "empty vector");
    CHECK(nav_table_count(0x7000000000ULL, 0x7000000000ULL + 3 * 0x58) == 3, "3 records");
    CHECK(nav_table_count(0x7000000058ULL, 0x7000000000ULL) == -1, "end < begin");
    CHECK(nav_table_count(0x7000000000ULL, 0x7000000000ULL + 0x58 + 8) == -1, "not a multiple of the stride");
    CHECK(nav_table_count(0x7000000000ULL, 0x7000000000ULL + 65 * 0x58) == -1 && nav_table_count(0x7000000000ULL, 0x7000000000ULL + 64 * 0x58) == 64,
          "more than 64 records");
    CHECK(nav_table_count(0x100, 0x100 + 0x58) == -1, "non-empty table at a null-ish address");
    CHECK(nav_vec_count(0x7000000000ULL, 0x7000000000ULL + 2 * 0xE0, NAV_DT_STRIDE, 64) == 2, "dtNavMesh stride");
    static uint8_t buf[NAV_MAX_RECORDS * NAV_REC_STRIDE];
    nav_table_t t;
    put_rec(buf, 0, 1, 0x7100001000ULL, 40, 0); put_rec(buf, 1, 7, 0x7100002000ULL, 12, 3);
    nav_table_parse(buf, 2, &t);
    CHECK(t.ok && t.n == 2 && t.s[1].id == 7 && t.s[1].data == 0x7100002000ULL && t.s[1].tiles == 12 && t.s[1].links == 3, "parse");
    CHECK(nav_find_id(&t, 7) == 1 && nav_find_id(&t, 2) == -1 && nav_find_data(&t, 0x7100001000ULL) == 0 && nav_find_data(&t, 0) == -1, "find");
    nav_table_parse(buf, 65, &t);
    CHECK(!t.ok, "65 records: unreadable");
    // plans
    nav_rec_t rec[2] = { { 1, 0x7100001000ULL, 32 }, { 7, 0x7100002000ULL, 3 } };
    uint64_t newp = 0x7100009000ULL;
    nav_table_parse(buf, 0, &t);
    nav_plan_t p = nav_plan(&t, rec, 0, newp, 0);
    CHECK(!p.unreadable && !p.keep_id && !p.nunload && !p.stale, "fresh session: plain add");
    nav_table_parse(buf, 1, &t);   // map 32's surface id 1 loaded
    p = nav_plan(&t, rec, 1, newp, 0);
    CHECK(!p.keep_id && p.nunload == 1 && p.unload[0] == 1 && !p.nslot2 && !p.stale, "different data: unload id 1, then add");
    p = nav_plan(&t, rec, 1, 0x7100001000ULL, 0);
    CHECK(p.keep_id == 1 && !p.nunload, "same data still loaded: keep");
    nav_table_parse(buf, 0, &t);
    p = nav_plan(&t, rec, 1, newp, 0);
    CHECK(!p.nunload && p.stale == 1, "recorded id gone (bundle released): add, stale noted");
    nav_table_parse(buf, 2, &t);
    p = nav_plan(&t, rec, 2, newp, 0);
    CHECK(p.nunload == 2 && p.unload[0] == 1 && p.unload[1] == 7, "several records: unload all");
    p = nav_plan(&t, rec, 2, newp, 1);
    CHECK(!p.nunload && p.nslot2 == 2 && p.slot2[0] == 0x7100001000ULL && p.slot2[1] == 0x7100002000ULL, "slot2_only: data pointers, no ids");
    p = nav_plan(&t, rec, 2, 0x7100002000ULL, 0);
    CHECK(p.keep_id == 7 && p.nunload == 1 && p.unload[0] == 1, "keep one, unload the other");
    t.ok = 0;
    p = nav_plan(&t, rec, 1, newp, 0);
    CHECK(p.unreadable, "unreadable table");
    // a scene-owned surface (id 5, not ours) is never touched or counted
    put_rec(buf, 0, 5, 0x7100005000ULL, 9, 0);
    nav_table_parse(buf, 1, &t);
    p = nav_plan(&t, rec, 1, newp, 0);
    CHECK(!p.nunload && p.stale == 1 && nav_clean(&t, rec, 1, 0, 0), "scene-owned surfaces are not ours");
    // verification
    nav_table_parse(buf, 0, &t);
    CHECK(nav_clean(&t, rec, 2, 0, 0), "empty table: clean");
    put_rec(buf, 0, 1, 0x7100001000ULL, 40, 0);
    nav_table_parse(buf, 1, &t);
    CHECK(!nav_clean(&t, rec, 1, 0, 0) && nav_leftovers(&t, rec, 1, 0, 0) == 1, "an id left");
    put_rec(buf, 0, 9, 0x7100001000ULL, 40, 0);   // a new id over our old data pointer (a second add of it)
    nav_table_parse(buf, 1, &t);
    CHECK(!nav_clean(&t, rec, 1, 0, 0), "a data pointer left");
    uint64_t left[NAV_MAX_OURS];
    CHECK(nav_leftover_natives(&t, rec, 1, 0, 0, left, NAV_MAX_OURS) == 1 && left[0] == 0x7100001000ULL, "slot-2 list");
    CHECK(nav_clean(&t, rec, 1, 9, 0x7100001000ULL), "the kept surface itself is not a leftover");
    t.ok = 0;
    CHECK(!nav_clean(&t, rec, 1, 0, 0), "unreadable is never clean");
    put_rec(buf, 0, 7, 0x7100002000ULL, 12, 0);
    nav_table_parse(buf, 1, &t);
    CHECK(nav_map_still_loaded(&t, rec, 2, 99) == 3 && nav_map_still_loaded(&t, rec, 0, 99) == 99, "map still loaded");
    // build-id note (two notes: the Android ident first, then GNU) and the word compare
    uint8_t note[64]; memset(note, 0, sizeof note);
    uint32_t h1[3] = { 8, 4, 1 }, h2[3] = { 4, 8, 3 };
    memcpy(note, h1, 12); memcpy(note + 12, "Android", 8); memcpy(note + 20, "\x16\0\0\0", 4);
    memcpy(note + 24, h2, 12); memcpy(note + 36, "GNU", 4); memcpy(note + 40, NAV_LU_BUILD_ID, 8);
    CHECK(nav_build_id_ok(note, 48), "build-id f1ffdb3a3a4ea748 found after another note");
    note[47] ^= 1;
    CHECK(!nav_build_id_ok(note, 48), "another build refused");
    note[47] ^= 1;
    CHECK(!nav_build_id_ok(note, 44), "truncated note refused");
    uint32_t bad[3] = { 0xFFFFFFF0u, 4, 3 };
    memcpy(note + 24, bad, 12);
    CHECK(!nav_build_id_ok(note, 48), "corrupt name size refused");
    CHECK(nav_words_eq(NAV_LU_WORDS[0].w, NAV_LU_WORDS[0].w, 3), "word compare");
    uint32_t w[3] = { 0x900062C8u, 0xF946B500u, 0xD65F03C1u };
    CHECK(!nav_words_eq(w, NAV_LU_WORDS[0].w, 3), "word mismatch");
    // the table rows are what the design checked (and the vtable slot is slot 2)
    CHECK(NAV_LU_WORDS[0].vaddr == NAV_LU_GETMGR && NAV_LU_WORDS[1].vaddr == NAV_LU_UNLOAD && NAV_LU_WORDS[2].vaddr == NAV_LU_SLOT2 &&
          NAV_LU_VT_SLOT2 == NAV_LU_VTABLE + 0x10, "word table order");
    for (int i = 0; i < NAV_N_LU_WORDS; i++) CHECK(NAV_LU_WORDS[i].n >= 1 && NAV_LU_WORDS[i].n <= 6, "word group %d", i);
    printf("ok   nav swap: session lock (32 cases), table geometry, plans (add/unload/keep/stale/slot2), verification, build-id, words\n");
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
    test_hns_pool();
    test_browser_rows();
    test_recent();
    test_room_names_and_words();
    test_navswap();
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
    printf("mapsel self-test passed (pools, picker, guard, marker, zip, room list, nav swap)\n");
    return 0;
}
