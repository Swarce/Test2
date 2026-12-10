// Host self-test for the platform-free parts of ai_hooks.c (ai_pure.h): profile assignment, profile sanity and the
// quaternion/angle helpers used by H_ROT. Compiled and run on the build host by build-boot.sh (no NDK, no game).
#include <math.h>
#include <stdio.h>
#include <string.h>
#include "ai_pure.h"

static int g_bad;
#define CHECK(cond, ...) do { if (!(cond)) { printf("FAIL %s:%d: ", __FILE__, __LINE__); printf(__VA_ARGS__); printf("\n"); g_bad = 1; } } while (0)

static float qdist(t3_q a, t3_q b) {      // 0 when equal up to sign
    float d = fabsf(a.x * b.x + a.y * b.y + a.z * b.z + a.w * b.w);
    return 1.f - (d > 1.f ? 1.f : d);
}
static float qnorm(t3_q q) { return sqrtf(q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w); }
static float angdiff(float a, float b) { return fabsf(t3_wrap(a - b)); }
static const float PI = 3.14159265f;

static void test_profiles(void) {
    // Pattern: 3 rusher, 3 anchor, 1 sniper-ish, 4 average per 11 slots.
    int cnt[T3_NPROF] = { 0 };
    for (uint32_t n = 0; n < T3_PROF_SLOTS; n++) cnt[t3_prof_pick_seq(n)]++;
    CHECK(cnt[T3_PROF_RUSH] == 3 && cnt[T3_PROF_ANCHOR] == 3 && cnt[T3_PROF_SNIPER] == 1 && cnt[T3_PROF_AVG] == 4,
          "pattern mix %d/%d/%d/%d", cnt[0], cnt[1], cnt[2], cnt[3]);
    // Deterministic, and a level reload (counter back to 0) gives the same sequence; it cycles every 11.
    int a[33], b[33];
    for (uint32_t n = 0; n < 33; n++) a[n] = t3_prof_pick_seq(n);
    for (uint32_t n = 0; n < 33; n++) b[n] = t3_prof_pick_seq(n);
    CHECK(memcmp(a, b, sizeof a) == 0, "sequence not deterministic");
    for (int n = 0; n < 22; n++) CHECK(a[n] == a[n + 11], "pattern does not cycle at %d", n);
    // The first four inserts already give a mix (small matches).
    CHECK(a[0] != a[1] && a[1] != a[2], "first slots not mixed");
    // Hash pick (re-insert): stable per instance id, in range, and not all one profile.
    int hc[T3_NPROF] = { 0 };
    for (int32_t id = -5000; id < 5000; id += 7) {
        int p = t3_prof_pick_hash(id);
        CHECK(p >= 0 && p < T3_NPROF, "hash pick out of range");
        CHECK(p == t3_prof_pick_hash(id), "hash pick not stable");
        if (p >= 0 && p < T3_NPROF) hc[p]++;
    }
    for (int p = 0; p < T3_NPROF; p++) CHECK(hc[p] > 0, "hash never picks profile %d", p);
    // Sanity of every row (the loader relies on these bounds).
    for (int p = 0; p < T3_NPROF; p++) {
        const t3_prof_t *f = &T3_PROFS[p];
        CHECK(f->tick >= 0.15f && f->tick <= 2.0f && f->tick > PK_FORCE_TICK, "%s tick %f", f->name, f->tick);
        CHECK(f->fov >= 10.f && f->fov <= 180.f, "%s fov", f->name);
        CHECK(f->react_min > 0.f && f->react_min <= f->react_max && f->react_cap >= f->react_min, "%s react", f->name);
        CHECK(f->eng_min > 0.f && f->eng_min <= f->eng_max, "%s engage", f->name);
        CHECK(f->hold_min > 0.f && f->hold_min <= f->hold_max, "%s hold", f->name);
        CHECK(f->burst_dur >= 1.f && f->burst_dur <= 10.f && f->reload_delay >= 1.f && f->reload_delay <= 5.f, "%s burst", f->name);
        CHECK(f->turn_mul >= 0.5f && f->turn_mul <= 1.5f, "%s turn_mul", f->name);
        CHECK(f->chase > 0.f && f->move_spd >= 0.8f && f->move_spd <= 1.2f && f->peek_jit >= 0.f, "%s chase/move", f->name);
    }
    // The average row is exactly the global B1 constants (what every bot gets with group b2 off).
    const t3_prof_t *v = &T3_PROFS[T3_PROF_AVG];
    CHECK(v->react_min == 0.22f && v->react_max == 0.35f && v->react_cap == 0.35f, "average react != B1");
    CHECK(v->eng_min == 2.0f && v->eng_max == 3.5f && v->hold_min == 0.6f && v->hold_max == 1.4f, "average engage/hold != B1");
    CHECK(v->turn_mul == 1.0f && v->fov == 70.f && v->tick == T3_TICK_STOCK && v->chase == 1.0f && v->move_spd == 1.0f &&
          v->peek_jit == PK_PEEK_JIT && v->use_cover == 1, "average multipliers not neutral");
}

static void test_angles(void) {
    float worst_at = 0.f, worst_sc = 0.f;
    for (int i = -3600; i <= 3600; i++) {
        float a = (float)i * 0.001f * PI;              // -3.6pi .. 3.6pi
        float s, c; t3_sincos(a, &s, &c);
        float es = fabsf(s - sinf(a)), ec = fabsf(c - cosf(a));
        if (es > worst_sc) worst_sc = es;
        if (ec > worst_sc) worst_sc = ec;
        float y = sinf(a) * 3.f, x = cosf(a) * 2.f;
        float e = angdiff(t3_atan2(y, x), atan2f(y, x));
        if (e > worst_at) worst_at = e;
        float w = t3_wrap(a);
        CHECK(w > -PI - 1e-4f && w <= PI + 1e-4f && angdiff(w, a) < 1e-3f, "wrap %f -> %f", a, w);
    }
    CHECK(worst_sc < 1e-4f, "sincos error %g", worst_sc);
    CHECK(worst_at < 0.002f, "atan2 error %g", worst_at);
    CHECK(t3_wrap(NAN) == 0.f && t3_wrap(INFINITY) == 0.f, "wrap of non-finite must not loop");
}

static void test_quaternions(void) {
    // Yaw-only rotations: x = z = 0, unit norm, forward = (sin a, 0, cos a), up stays (0,1,0) (no roll, no pitch).
    for (int i = -180; i <= 180; i += 15) {
        float a = (float)i * PI / 180.f;
        t3_q q = t3_q_yaw(a);
        CHECK(q.x == 0.f && q.z == 0.f, "yaw %d has x/z", i);
        CHECK(fabsf(qnorm(q) - 1.f) < 1e-5f, "yaw %d norm", i);
        t3_v3 f = t3_q_rotate(q, (t3_v3){ 0.f, 0.f, 1.f }), u = t3_q_rotate(q, (t3_v3){ 0.f, 1.f, 0.f });
        CHECK(fabsf(f.x - sinf(a)) < 1e-4f && fabsf(f.y) < 1e-6f && fabsf(f.z - cosf(a)) < 1e-4f, "yaw %d forward", i);
        CHECK(fabsf(u.x) < 1e-6f && fabsf(u.y - 1.f) < 1e-5f && fabsf(u.z) < 1e-6f, "yaw %d up (roll)", i);
        CHECK(angdiff(t3_q_heading(q), a) < 0.002f, "heading of yaw %d", i);
    }
    // Slerp endpoints (general rotations, not only yaw), clamping, and the shorter arc.
    t3_q a = t3_q_norm((t3_q){ 0.2f, 0.5f, -0.1f, 0.8f }), b = t3_q_norm((t3_q){ -0.4f, 0.1f, 0.6f, 0.3f });
    CHECK(qdist(t3_q_slerp(a, b, 0.f), a) < 1e-6f, "slerp t=0 != a");
    CHECK(qdist(t3_q_slerp(a, b, 1.f), b) < 1e-6f, "slerp t=1 != b");
    CHECK(qdist(t3_q_slerp(a, b, -3.f), a) < 1e-6f && qdist(t3_q_slerp(a, b, 7.f), b) < 1e-6f, "slerp clamp");
    CHECK(qdist(t3_q_slerp(a, (t3_q){ -b.x, -b.y, -b.z, -b.w }, 1.f), b) < 1e-6f, "slerp with -b");
    CHECK(fabsf(qnorm(t3_q_slerp(a, b, 0.37f)) - 1.f) < 1e-5f, "slerp norm");
    // Between two yaw-only rotations: stays yaw-only and moves the heading proportionally (constant angular speed).
    t3_q y0 = t3_q_yaw(0.f), y90 = t3_q_yaw(PI / 2);
    for (int k = 0; k <= 10; k++) {
        float t = (float)k / 10.f;
        t3_q m = t3_q_slerp(y0, y90, t);
        CHECK(fabsf(m.x) < 1e-7f && fabsf(m.z) < 1e-7f, "yaw slerp t=%.1f has roll/pitch", t);
        CHECK(angdiff(t3_q_heading(m), t * PI / 2) < 0.003f, "yaw slerp t=%.1f heading %f", t, t3_q_heading(m));
    }
    // Shorter arc across +-180: 170 deg -> -170 deg passes 180, not 0.
    t3_q h = t3_q_slerp(t3_q_yaw(170.f * PI / 180), t3_q_yaw(-170.f * PI / 180), 0.5f);
    CHECK(angdiff(t3_q_heading(h), PI) < 0.003f, "short arc heading %f", t3_q_heading(h));
    // yaw_step drops any pitch/roll in cur and lands exactly on the target heading at t = 1.
    t3_q tilted = t3_q_norm((t3_q){ 0.08f, 0.38f, 0.03f, 0.92f });
    t3_q s1 = t3_q_yaw_step(tilted, 1.0f, 1.f), s0 = t3_q_yaw_step(tilted, 1.0f, 0.f), sh = t3_q_yaw_step(tilted, 1.0f, 0.5f);
    CHECK(s1.x == 0.f && s1.z == 0.f && s0.x == 0.f && s0.z == 0.f && fabsf(sh.x) < 1e-7f && fabsf(sh.z) < 1e-7f,
          "yaw_step leaves roll/pitch");
    CHECK(angdiff(t3_q_heading(s1), 1.0f) < 0.003f, "yaw_step t=1 heading");
    CHECK(angdiff(t3_q_heading(s0), t3_q_heading(tilted)) < 0.003f, "yaw_step t=0 heading");
    CHECK(!t3_q_finite((t3_q){ NAN, 0.f, 0.f, 1.f }) && !t3_q_finite((t3_q){ 0.f, 0.f, 0.f, 0.f }) &&
          t3_q_finite(t3_q_yaw(0.3f)), "q_finite");
}

static void test_b3b5(void) {
    // Disc fuzz: inside the radius, y unchanged, covers the disc; ring fuzz: exactly on the radius.
    t3_v3 c = { 10.f, 2.f, -4.f };
    float maxr = 0.f, minr = 1e9f; int quad[4] = { 0 };
    for (int i = 0; i < 64; i++) for (int j = 0; j < 16; j++) {
        float ua = (float)i / 64.f, ur = (float)j / 16.f;
        t3_v3 p = t3_fuzz_disc(c, 3.f, ua, ur);
        float r = sqrtf((p.x - c.x) * (p.x - c.x) + (p.z - c.z) * (p.z - c.z));
        CHECK(r <= 3.f + 1e-4f && p.y == c.y, "disc fuzz r=%f y=%f", r, p.y);
        if (r > maxr) maxr = r;
        if (r < minr) minr = r;
        if (r > 0.5f) quad[(p.x > c.x) + 2 * (p.z > c.z)]++;
        t3_v3 q = t3_fuzz_ring(c, 2.5f, ua);
        float rq = sqrtf((q.x - c.x) * (q.x - c.x) + (q.z - c.z) * (q.z - c.z));
        CHECK(fabsf(rq - 2.5f) < 1e-3f, "ring fuzz r=%f", rq);
    }
    CHECK(maxr > 2.8f && minr < 0.01f, "disc fuzz does not cover the disc (%f..%f)", minr, maxr);
    CHECK(quad[0] > 50 && quad[1] > 50 && quad[2] > 50 && quad[3] > 50, "disc fuzz not isotropic");
    t3_v3 o = t3_fuzz_disc(c, 1.f, 0.3f, NAN);   // bad random input: stays at a finite point within the disc
    CHECK(isfinite(o.x) && isfinite(o.z), "disc fuzz NaN");
    // Hearing hysteresis: within max(3 m, 0.25 d) of the source keeps the point; farther or NaN starts a new episode.
    t3_v3 src = { 0.f, 0.f, 0.f }, p1 = { 2.9f, 5.f, 0.f }, p2 = { 3.1f, 0.f, 0.f }, p3 = { 7.f, 0.f, 0.f };
    CHECK(t3_aw_same_place(p1, src, 4.f) && !t3_aw_same_place(p2, src, 4.f), "same place min radius");
    CHECK(t3_aw_same_place(p3, src, 30.f) && !t3_aw_same_place(p3, src, 20.f), "same place 0.25 d");
    t3_v3 pn = { NAN, 0.f, 0.f };
    CHECK(!t3_aw_same_place(pn, src, 30.f) && t3_aw_same_place(p1, src, NAN), "same place NaN");
    // Re-pick score: the attacker bonus dominates, low hp and short distance add, crowding subtracts, hysteresis.
    float base = t3_tgt_score(20.f, 1.f, 0, 0, 0, 0);
    CHECK(fabsf(base - 15.f) < 1e-4f, "score base %f", base);
    CHECK(t3_tgt_score(20.f, 1.f, 1, 0, 0, 0) - base == 100.f, "hurt bonus");
    CHECK(t3_tgt_score(20.f, 0.f, 0, 0, 0, 0) - base == 40.f, "hp term");
    CHECK(t3_tgt_score(0.f, 1.f, 0, 0, 0, 0) == 30.f && t3_tgt_score(80.f, 1.f, 0, 0, 0, 0) == 0.f, "distance term clamp");
    CHECK(t3_tgt_score(20.f, 1.f, 0, 2, 0, 0) - base == -50.f && t3_tgt_score(20.f, 1.f, 0, 1, 0, 0) == base, "crowding");
    CHECK(t3_tgt_score(20.f, 1.f, 0, 0, 1, 0) - base == 20.f && t3_tgt_score(20.f, 1.f, 0, 0, 1, 1) - base == -20.f, "current");
    CHECK(t3_tgt_score(20.f, NAN, 0, 0, 0, 0) == base && t3_tgt_score(20.f, 7.f, 0, 0, 0, 0) == base, "hp clamp");
    // Same distance and hp: a visible current target is not dropped for an equal candidate (needs > RP_MARGIN).
    CHECK(!(t3_tgt_score(15.f, 0.5f, 0, 0, 0, 0) > t3_tgt_score(15.f, 0.5f, 0, 0, 1, 0) + RP_MARGIN), "hysteresis");
    // The one who just shot me beats a healthy visible current target at the same range.
    CHECK(t3_tgt_score(15.f, 1.f, 1, 0, 0, 0) > t3_tgt_score(15.f, 1.f, 0, 0, 1, 0) + RP_MARGIN, "attacker switch");
    // Rush destination: RU_SHORT short of the target on the line, never past the bot.
    t3_v3 me = { 0.f, 0.f, 0.f }, tp = { 0.f, 1.f, 10.f };
    t3_v3 d = t3_rush_dest(me, tp);
    CHECK(fabsf(d.x) < 1e-5f && fabsf(d.z - (10.f - RU_SHORT)) < 1e-4f && d.y == 1.f, "rush dest");
    t3_v3 tn = { 1.f, 0.f, 1.f }, dn = t3_rush_dest(me, tn);
    CHECK(dn.x == me.x && dn.z == me.z, "rush dest when already close");
    // Dedupe ring: same (ws, frame) once; the same ws next frame and another ws the same frame pass.
    t3_shot_seen_t ring[T3_SHOT_RING]; uint32_t pos = 0; memset(ring, 0, sizeof ring);
    int a1 = 0, a2 = 0, b1 = 0;
    CHECK(t3_shot_dedupe(ring, &pos, &a1, 5) == 0 && t3_shot_dedupe(ring, &pos, &a1, 5) == 1, "dedupe same frame");
    CHECK(t3_shot_dedupe(ring, &pos, &a1, 6) == 0 && t3_shot_dedupe(ring, &pos, &a2, 6) == 0, "dedupe other");
    for (int k = 0; k < T3_SHOT_RING; k++) t3_shot_dedupe(ring, &pos, &b1, 100 + k);
    CHECK(t3_shot_dedupe(ring, &pos, &a1, 5) == 0, "dedupe ring overwrites the oldest");
    CHECK(pos < T3_SHOT_RING, "dedupe pos");
    // Constants the loader relies on.
    CHECK(AW_REACT_MIN > 0.f && AW_REACT_MIN < AW_REACT_MAX && AW_REACT_MAX < AW_FRESH, "reaction window");
    CHECK(RT_HOLD_MIN <= RT_HOLD_MAX && RT_HOLD_MAX < RT_HOLD_CAP && RT_QUIET < RT_HOLD_CAP, "retreat holds");
    CHECK(RU_DMIN > RU_SHORT && RU_DMIN < RU_DMAX && RU_HP > RT_HP, "rush bounds");
}

static void test_tick_guard(void) {
    // synthetic AILogic-shaped buffer: only +0x20 (mNetPlayerController) matters
    void *obj[16]; memset(obj, 0, sizeof obj);
    CHECK(!t3_tick_stock_ok(0), "null AILogic must not reach stock RandomJump");
    CHECK(!t3_tick_stock_ok(obj), "unset mNetPlayerController must skip stock RandomJump");
    obj[1] = (void *)obj; obj[3] = (void *)obj;        // +0x08 / +0x18 set, +0x20 still null
    CHECK(!t3_tick_stock_ok(obj), "neighbouring fields must not count");
    obj[T3_AI_NPC_OFF / sizeof(void *)] = (void *)obj;
    CHECK(t3_tick_stock_ok(obj), "set mNetPlayerController must call stock RandomJump");
}

// The Tier 1 word that forces RandomJump every frame must never apply without H_TICK (its guard).
static void test_tick_word_gate(void) {
    CHECK(t3_word_gate(T3_RVA_T1_TICKGATE, 0) == 0, "tick gate word must wait while core is pending");
    CHECK(t3_word_gate(T3_RVA_T1_TICKGATE, -1) == -1, "tick gate word must be skipped when core is refused/off");
    CHECK(t3_word_gate(T3_RVA_T1_TICKGATE, 1) == 1, "tick gate word must apply once core (H_TICK) is installed");
    const uint32_t others[] = { 0x322FDE0u, 0x322E15Cu, 0x4141040u, 0x41411C4u, 0x387F1D4u };   // other isOptimize/T1 sites
    for (int i = 0; i < (int)(sizeof others / sizeof others[0]); i++)
        for (int st = -1; st <= 1; st++)
            CHECK(t3_word_gate(others[i], st) == 1, "word %#x must not depend on Tier 3 (state %d)", others[i], st);
}

int main(void) {
    test_profiles();
    test_tick_guard();
    test_tick_word_gate();
    test_angles();
    test_quaternions();
    test_b3b5();
    if (g_bad) { printf("ai self-test FAILED\n"); return 1; }
    printf("ai self-test passed (profiles, angles, quaternions, B3/B5 helpers, tick guard, tick word gate)\n");
    return 0;
}
