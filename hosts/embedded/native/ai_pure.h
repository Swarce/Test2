// ai_pure.h -- the platform-free parts of ai_hooks.c (embMATCH7 "Bots v2"): vector/angle math, quaternion helpers
// and the per-bot profile table. No game calls, no platform headers beyond <stdint.h>/<math.h>, so the host
// self-test (ai_selftest.c, run by build-boot.sh) compiles exactly this code on the build machine.
// Everything here is our own tuning data and math; no game bytes.
#ifndef CNR_AI_PURE_H
#define CNR_AI_PURE_H
#include <math.h>
#include <stdint.h>

typedef struct { float x, y, z; } t3_v3;      // Vector3: HFA, s0..s2
typedef struct { float x, y; } t3_v2;         // Vector2: HFA, s0..s1
typedef struct { float x, y, z, w; } t3_q;    // Quaternion: HFA, s0..s3 (Transform.get_rotation returns it in s0..s3)

// ---- angles. Approximations so no libm symbol is needed on the device (boot.c links -llog only; sqrtf/fabsf are
// single instructions on arm64).
static inline float t3_atan2(float y, float x) {         // max error ~0.0015 rad
    float ax = fabsf(x), ay = fabsf(y), mx = ax > ay ? ax : ay, mn = ax > ay ? ay : ax;
    if (mx < 1e-20f) return 0.f;
    float a = mn / mx, s = a * a;
    float r = ((-0.0464964749f * s + 0.15931422f) * s - 0.327622764f) * s * a + a;
    if (ay > ax) r = 1.57079637f - r;
    if (x < 0.f) r = 3.14159274f - r;
    return y < 0.f ? -r : r;
}
static inline float t3_wrap(float a) {                   // to (-pi, pi]
    if (!(a > -1e6f && a < 1e6f)) return 0.f;            // NaN/inf guard (the loops below would never end)
    while (a > 3.14159274f) a -= 6.28318548f;
    while (a <= -3.14159274f) a += 6.28318548f;
    return a;
}
static inline void t3_sincos(float a, float *s, float *c) {   // |a| <= pi after wrap; Taylor to x^11 / x^10
    a = t3_wrap(a);
    float sg = 1.f;
    if (a > 1.57079637f) { a = 3.14159274f - a; sg = -1.f; }       // cos changes sign, sin does not
    else if (a < -1.57079637f) { a = -3.14159274f - a; sg = -1.f; }
    float x2 = a * a;
    *s = a * (1.f + x2 * (-1.f / 6 + x2 * (1.f / 120 + x2 * (-1.f / 5040 + x2 * (1.f / 362880 - x2 / 39916800.f)))));
    *c = sg * (1.f + x2 * (-0.5f + x2 * (1.f / 24 + x2 * (-1.f / 720 + x2 * (1.f / 40320 - x2 / 3628800.f)))));
}

// ---- quaternions (Unity convention: v' = q v q*, +Y up, LookRotation((sin a, 0, cos a)) = yaw a about +Y)
static inline int t3_q_finite(t3_q q) {
    float n = q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w;
    return n > 0.25f && n < 4.f;                         // also false for NaN
}
static inline t3_q t3_q_norm(t3_q q) {
    float n = sqrtf(q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w);
    if (!(n > 1e-6f)) { t3_q id = { 0.f, 0.f, 0.f, 1.f }; return id; }
    t3_q r = { q.x / n, q.y / n, q.z / n, q.w / n };
    return r;
}
// Yaw-only rotation (pitch 0, roll 0): x = z = 0 exactly.
static inline t3_q t3_q_yaw(float yaw) {
    float s, c; t3_sincos(0.5f * yaw, &s, &c);
    t3_q r = { 0.f, s, 0.f, c };
    return t3_q_norm(r);
}
// Heading of q's forward axis (q * (0,0,1)) projected on the ground plane: atan2(f.x, f.z).
static inline float t3_q_heading(t3_q q) {
    float fx = 2.f * (q.x * q.z + q.w * q.y), fz = 1.f - 2.f * (q.x * q.x + q.y * q.y);
    return t3_atan2(fx, fz);
}
static inline t3_v3 t3_q_rotate(t3_q q, t3_v3 v) {      // q * v (for the self-test and diagnostics)
    float tx = 2.f * (q.y * v.z - q.z * v.y), ty = 2.f * (q.z * v.x - q.x * v.z), tz = 2.f * (q.x * v.y - q.y * v.x);
    t3_v3 r = { v.x + q.w * tx + (q.y * tz - q.z * ty), v.y + q.w * ty + (q.z * tx - q.x * tz),
                v.z + q.w * tz + (q.x * ty - q.y * tx) };
    return r;
}
// Spherical interpolation along the shorter arc; t is clamped to [0,1] like Unity's Quaternion.Lerp/Slerp.
// t = 0 returns a exactly (normalised); t = 1 returns b (sign-aligned with a). Small angles fall back to nlerp.
static inline t3_q t3_q_slerp(t3_q a, t3_q b, float t) {
    if (!(t > 0.f)) t = 0.f; else if (t > 1.f) t = 1.f;
    float d = a.x * b.x + a.y * b.y + a.z * b.z + a.w * b.w;
    if (d < 0.f) { b.x = -b.x; b.y = -b.y; b.z = -b.z; b.w = -b.w; d = -d; }
    float wa, wb;
    if (d > 0.9995f) { wa = 1.f - t; wb = t; }
    else {
        float sn = sqrtf(1.f - d * d), th = t3_atan2(sn, d);
        float s1, c1, s2, c2; t3_sincos((1.f - t) * th, &s1, &c1); t3_sincos(t * th, &s2, &c2);
        (void)c1; (void)c2;
        wa = s1 / sn; wb = s2 / sn;
        if (t == 0.f) { wa = 1.f; wb = 0.f; } else if (t == 1.f) { wa = 0.f; wb = 1.f; }
    }
    t3_q r = { wa * a.x + wb * b.x, wa * a.y + wb * b.y, wa * a.z + wb * b.z, wa * a.w + wb * b.w };
    return t3_q_norm(r);
}
// One step of a yaw-only turn: from cur's heading toward heading `want` by fraction t (0..1). The result has no
// pitch and no roll whatever cur holds (the bot root only ever gets yaw from stock RotateToTarget's flat LookRotation).
static inline t3_q t3_q_yaw_step(t3_q cur, float want, float t) {
    return t3_q_slerp(t3_q_yaw(t3_q_heading(cur)), t3_q_yaw(want), t);
}

// ---- per-bot profiles (B2). The "average" row equals the global B1 constants, and is what every bot gets while the
// B2 group is not installed or is disabled by its marker.
#define PK_ENGAGE_MIN 2.0f      // B1: 1.2 -> 2.0
#define PK_ENGAGE_MAX 3.5f      // B1: 2.5 -> 3.5
#define PK_HOLD_MIN   0.6f      // B1: 0.8 -> 0.6
#define PK_HOLD_MAX   1.4f      // B1: 2.0 -> 1.4
#define PK_REACT_MIN  0.22f     // B1: 0.25 -> 0.22
#define PK_REACT_MAX  0.35f     // B1: 0.40 -> 0.35
#define PK_REACT_CAP  0.35f     // B1: 0.40 -> 0.35
#define PK_PEEK_JIT   0.8f
#define PK_FORCE_TICK 0.05f     // < AttackState.delay (0.2 / 0.6125) so the stale reset at 0x4140F90 is not taken
#define T3_TICK_STOCK 0.6125f   // AttackState.delay after the Tier 2 movk words (0x4140B74/E68/1240)
#define T3_DUCK_HP    0.4f      // use_cover == 0: duck only below this fraction of the highest HP seen

enum { T3_PROF_RUSH, T3_PROF_ANCHOR, T3_PROF_SNIPER, T3_PROF_AVG, T3_NPROF };
typedef struct {
    const char *name;
    float spread_deg;                 // B4 only (H_FIRE); not applied in this build
    float turn_mul;                   // H_ROT: RotateToTarget speed multiplier
    float fov;                        // H_CHK: CheckEnemy angle (deg, full cone)
    float react_min, react_max, react_cap;
    float tick;                       // AttackState.delay (+0x18); >= 0.15, > PK_FORCE_TICK
    float burst_dur, reload_delay;    // AILogic +0x70 (burst seconds) / +0x74 (reload pause), written at REACT entry
    float eng_min, eng_max, hold_min, hold_max;
    float chase;                      // h_closest: LK_GO_T multiplier (time spent walking straight to last-seen)
    float move_spd;                   // pk_go speed multiplier (duck/hold/peek walks)
    float peek_jit;                   // lateral jitter of the re-peek spot (m)
    uint8_t use_cover;                // 0: no DUCK while HP >= T3_DUCK_HP x highest HP seen
} t3_prof_t;

static const t3_prof_t T3_PROFS[T3_NPROF] = {
    //  name      spread turn  fov  react min/max/cap    tick           burst reload engage    hold      chase move jit cover
    { "rusher",   2.5f, 1.3f, 70.f, 0.20f, 0.30f, 0.30f, 0.5f,          6.f, 1.5f, 3.0f, 5.0f, 0.4f, 0.8f, 1.5f, 1.15f, 0.8f, 0 },
    { "anchor",   1.5f, 1.0f, 90.f, 0.25f, 0.35f, 0.35f, T3_TICK_STOCK, 4.f, 2.0f, 1.5f, 2.5f, 1.0f, 2.0f, 0.5f, 1.0f, 0.2f, 1 },
    { "sniper",   1.0f, 0.7f, 45.f, 0.35f, 0.50f, 0.50f, T3_TICK_STOCK, 2.f, 2.5f, 1.0f, 1.5f, 1.0f, 2.0f, 0.75f, 0.9f, 0.5f, 1 },
    { "average",  1.75f, 1.0f, 70.f, PK_REACT_MIN, PK_REACT_MAX, PK_REACT_CAP, T3_TICK_STOCK, 4.f, 2.0f,
                  PK_ENGAGE_MIN, PK_ENGAGE_MAX, PK_HOLD_MIN, PK_HOLD_MAX, 1.0f, 1.0f, PK_PEEK_JIT, 1 },
};
// Fixed 11-slot pattern (3 rusher, 3 anchor, 1 sniper-ish, 4 average), interleaved so that small matches get a mix.
#define T3_PROF_SLOTS 11
static const uint8_t T3_PROF_PATTERN[T3_PROF_SLOTS] = {
    T3_PROF_AVG, T3_PROF_RUSH, T3_PROF_ANCHOR, T3_PROF_AVG, T3_PROF_RUSH, T3_PROF_SNIPER,
    T3_PROF_ANCHOR, T3_PROF_AVG, T3_PROF_RUSH, T3_PROF_ANCHOR, T3_PROF_AVG,
};
// ---- B3 awareness (H_DMG / H_SHOT) and B5 tactics: constants and pure helpers (our own tuning, no game data).
#define AW_HEAR_R      35.0f    // m: a shot is heard by tracked enemy bots within this distance (no wall test: no Linecast per shot)
#define AW_HEAR_FUZZ0  0.10f    // heard position error: 10..20 % of the distance, random direction
#define AW_HEAR_FUZZ1  0.20f
#define AW_HURT_FRAC   0.15f    // attacker memory error: uniform in a disc of radius max(1.5 m, 0.15 x distance)
#define AW_HURT_MIN    1.5f
#define AW_FRESH       3.0f     // s: an event older than this is not acted on
#define AW_REACT_MIN   0.2f     // s: reaction delay before a Search bot turns to a heard/hurt event
#define AW_REACT_MAX   0.5f
#define AW_POLL        0.25f    // s: consumption poll per bot (H_TICK)
#define AW_ENGAGED_S   0.3f     // s: "LOS-engaged" = pk_pre ran this recently and saw its target
#define AW_EN_MAX      24       // enemy-list cache per bot (pointer compare only in the per-shot hook)
#define AW_EN_REFRESH  0.5f
#define AW_REROUTE_S   1.75f    // s: at most one heard/hurt re-route per bot in this window (newer points update last-seen quietly)
#define AW_SAME_MIN    3.0f     // m: a new shot from the same shooter within max(AW_SAME_MIN, AW_SAME_FRAC x distance) of the
#define AW_SAME_FRAC   0.25f    //    episode's source keeps the episode's heard point (no new fuzz, no new re-route)
#define AW_CLOSER      0.6f     // another shooter replaces a fresh episode only when it is closer than this x the episode's distance
#define RP_PERIOD      0.5f     // s: target re-pick per bot (ENGAGE only)
#define RP_LC_BUDGET   4        // Linecasts per frame for re-picks, all bots together
#define RP_RANGE       40.0f    // m: CheckEnemy's view distance
#define RP_MARGIN      25.0f    // a candidate must beat the current target by more than this
#define RP_HURT_S      3.0f     // s: "damaged me recently" window
#define RU_DMAX        20.0f    // reload rush: target closer than this, farther than RU_DMIN
#define RU_DMIN        4.0f
#define RU_HP          50       // own hp needed to rush
#define RU_TIME        1.5f     // s: at most this long
#define RU_SHORT       2.0f     // m: stop this short of the target
#define RU_SPEED       5.5f
#define RT_HP          30       // low-HP retreat below this (stock LowHealth uses the same threshold, raw hp < 30)
#define RT_HOLD_MIN    3.0f     // s: hold in cover
#define RT_HOLD_MAX    6.0f
#define RT_QUIET       2.0f     // s undamaged before a retreating bot peeks
#define RT_HOLD_CAP    8.0f     // s: never hold longer than this (bounds the "never peek while being hit" rule)
#define RT_ENG_MIN     1.0f     // s: a retreating bot that peeked and saw its target fights this long before it ducks again
#define RT_ENG_MAX     1.5f     //    (it ducks at once only on entering retreat or when hit)

// Uniform point in the ground-plane disc of radius r around c (u_ang, u_rad in [0,1)). y unchanged.
static inline t3_v3 t3_fuzz_disc(t3_v3 c, float r, float u_ang, float u_rad) {
    float s, co; t3_sincos((u_ang * 2.f - 1.f) * 3.14159274f, &s, &co);
    float rr = r * sqrtf(!(u_rad > 0.f) ? 0.f : (u_rad > 1.f ? 1.f : u_rad));   // NaN -> 0
    t3_v3 o = { c.x + rr * co, c.y, c.z + rr * s };
    return o;
}
// Point at distance r (exactly) from c in direction u_ang (ground plane).
static inline t3_v3 t3_fuzz_ring(t3_v3 c, float r, float u_ang) { return t3_fuzz_disc(c, r, u_ang, 1.f); }
// Hearing hysteresis: 1 when p is close enough to the episode source src (ground plane) to keep the episode's point.
// d is the bot -> shot distance; NaN anywhere -> 0 (a new episode).
static inline int t3_aw_same_place(t3_v3 p, t3_v3 src, float d) {
    float dx = p.x - src.x, dz = p.z - src.z, lim = AW_SAME_FRAC * d;
    if (!(lim >= AW_SAME_MIN)) lim = AW_SAME_MIN;
    return dx * dx + dz * dz <= lim * lim;
}
// Re-pick score (design B5): +100 damaged me recently, +40 x (1 - hp fraction), +30 x (1 - d/40), +20 current target,
// -50 when >= 2 teammate bots already target it; the current target loses 40 while it is out of sight.
static inline float t3_tgt_score(float d, float hpfrac, int hurt_me, int mates, int is_cur, int cur_hidden) {
    if (!(hpfrac >= 0.f)) hpfrac = 1.f; else if (hpfrac > 1.f) hpfrac = 1.f;
    float dd = d < 0.f ? 0.f : (d > RP_RANGE ? RP_RANGE : d);
    float s = 40.f * (1.f - hpfrac) + 30.f * (1.f - dd / RP_RANGE);
    if (hurt_me) s += 100.f;
    if (mates >= 2) s -= 50.f;
    if (is_cur) { s += 20.f; if (cur_hidden) s -= 40.f; }
    return s;
}
// Reload-rush destination: RU_SHORT short of the target on the bot->target line (ground plane), target height.
static inline t3_v3 t3_rush_dest(t3_v3 me, t3_v3 tp) {
    float dx = tp.x - me.x, dz = tp.z - me.z, l = sqrtf(dx * dx + dz * dz);
    t3_v3 r = tp;
    if (l > RU_SHORT + 0.01f) { r.x = tp.x - dx / l * RU_SHORT; r.z = tp.z - dz / l * RU_SHORT; }
    else { r.x = me.x; r.z = me.z; }
    return r;
}
// Per-(weapon, frame) dedupe of the two sound hooks (TriggerSpecialSound, then TriggerSound for the same shot).
#define T3_SHOT_RING 8
typedef struct { const void *ws; int32_t fr; } t3_shot_seen_t;
static inline int t3_shot_dedupe(t3_shot_seen_t *ring, uint32_t *pos, const void *ws, int32_t fr) {   // 1 = duplicate
    for (int i = 0; i < T3_SHOT_RING; i++) if (ring[i].ws == ws && ring[i].fr == fr) return 1;
    ring[*pos % T3_SHOT_RING].ws = ws; ring[*pos % T3_SHOT_RING].fr = fr; *pos = (*pos + 1) % T3_SHOT_RING;
    return 0;
}

// n-th insert since the last level reload -> profile index (deterministic).
static inline int t3_prof_pick_seq(uint32_t n) { return T3_PROF_PATTERN[n % T3_PROF_SLOTS]; }
// Re-insert of a bot whose entry failed validation: pick by its instance id, so it is stable for that object.
static inline int t3_prof_pick_hash(int32_t inst_id) {
    uint32_t h = (uint32_t)inst_id * 2654435761u;
    h ^= h >> 16;
    return T3_PROF_PATTERN[h % T3_PROF_SLOTS];
}

// H_TICK guard (stock AILogic::RandomJump, 0x322E270). Stock never reaches RandomJump: AILogic.Update gates it on
// isOptimize (+0x81), which nothing writes; our Tier 1 word at 0x322E150 forces that gate, so it runs every frame
// from the first Update. AILogic.Init is async: mNetPlayerController (+0x20) is stored only by InitComponnets
// (0x322C200), after InitPlayerModel's await. In that window the jump branch (2-8% of the first roll, 0x322E370
// ldr x0,[x19,#0x20]; cbz -> 0x322E3EC) raises NullReferenceException. Before that branch RandomJump only rolls
// jumpFactor (+0x7C, once) and advances jumpTime (+0x78); skipping the call until the field is set just moves that
// bookkeeping to the first initialised frame. Bots never jump in that window anyway (the jump would need +0x20).
#define T3_AI_NPC_OFF 0x20   // AILogic.mNetPlayerController
static inline int t3_tick_stock_ok(const void *ai) {
    return ai && *(void *const *)((const char *)ai + T3_AI_NPC_OFF) != 0;
}
// The guard lives only in H_TICK, so the Tier 1 word that forces the gate (0x322E150) is applied only once the core
// group (which holds H_TICK) is installed; with Tier 3 off (files/cnr_no_t3) or refused it is skipped and Update keeps
// stock's closed gate (no CheckStopWalk, no RandomJump). core_state: 0 pending, 1 installed, -1 refused.
// Returns 1 apply now, 0 wait (core still pending), -1 skip for good. Other words: always 1.
#define T3_RVA_T1_TICKGATE 0x322E150u   // AILogic.Update: ldrb w8,[x19,#0x81] (isOptimize) -> mov w8,#1
static inline int t3_word_gate(uint32_t rva, int core_state) {
    if (rva != T3_RVA_T1_TICKGATE) return 1;
    return core_state > 0 ? 1 : core_state < 0 ? -1 : 0;
}
#endif
