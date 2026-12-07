// ai_hooks.c -- Tier 3 "bots behave more like players" (embMATCH6); #included by boot.c inside #ifndef CNR_MINIMAL.
//
// A fragment meant to be #included into hosts/embedded/native/boot.c AFTER read_word / write_word /
// alloc_exec_b_range (boot.c:484/498/847) and the LOGI/LOGW macros. It defines everything else it needs with a
// t3_ / T3_ prefix, so it does not depend on boot.c's static helpers (safe_read, enc_b, trace_word_pc_relative)
// and cannot clash with them. All RVAs are for com.joydo.minestrikenew 18.6.0 arm64 and were checked in the
// decoded image recon_libil2cpp.so (file offset = rva - 0x4000) with capstone.
//
// What it does (all on the Unity main thread, inside AILogic.Update on the master client):
//   H_EXEC   AttackState::Execute(AILogic)      0x4140ECC  plain  peek state machine + last-seen recorder
//   H_HIDE   AILogic::FindHidePosition()        0x322F070  enc    LOS-aware cover (cnr_find_cover)
//   H_CLOSE  AILogic::FindClosetTarget(Int32)   0x322E5A8  enc    last-known-position search
//   H_WALK   NetworkCharacter::GetWalkDir()     0x32A7240  enc    strafe/backpedal/idle legs (no Unity calls)
//   H_TICK   AILogic::RandomJump()              0x322E270  enc    per-frame AILogic-side tick: table upkeep and
//                                                                 walk-direction sampling (+ optional hop)
//   H_JUMP   RemotePlayerAnimatorControl::PlayerJump() 0x4142594 plain  ONLY with T3_ENABLE_HOP (default off)
//
// Hook shape (generic, full replacement): the site's first word becomes `b slot`; the slot is
//   +00 ldr x16,#8 ; +04 br x16 ; +08 .quad C_fn          (no link: x0-x7, s0-s7, x8, x30 reach C unchanged)
//   +10 <displaced decoded first word> ; +14 ldr x16,#0xC ; +18 br x16 ; +1C nop ; +20 .quad site+4   (= original)
// Only x16 (IP0) is clobbered. C functions have the exact il2cpp prototype and return straight to the caller.

#include <math.h>
#include <stdint.h>
#include <string.h>
#include <unistd.h>
#include <sys/mman.h>
#include <sys/uio.h>

#ifndef T3_ENABLE_HOP
#define T3_ENABLE_HOP 0          // cosmetic hop: lifts hitboxes too; not verified safe on device -> off (see notes)
#endif
#ifndef T3_INCLUDE_SEARCH_BACKPEDAL
#define T3_INCLUDE_SEARCH_BACKPEDAL 0   // Tier 1 isOptimize site 3 (0x4140D80): conflicts with H_CLOSE, left stock
#endif
#ifndef T3_FFA_DAMAGE
#define T3_FFA_DAMAGE 1          // 0x387F7FC: same-team (free-for-all) bot damage 1.3x -> 1.0x
#endif
#define T3_MARKER "/data/data/com.joydo.minestrikenew/files/cnr_no_t3"   // exists => Tier 3 off (install + runtime)

// ================================================================================================
// Types, RVAs, layout
// ================================================================================================
typedef struct { float x, y, z; } t3_v3;   // Vector3: HFA, s0..s2
typedef struct { float x, y; } t3_v2;      // Vector2: HFA, s0..s1
typedef struct { t3_v3 pos, normal; float dist; int32_t mask, hit; } t3_navhit;   // NavMeshHit.cs, 0x24
_Static_assert(sizeof(t3_navhit) == 0x24, "NavMeshHit layout");

// hooked methods
#define T3_RVA_EXEC        0x4140ECCu   // AttackState::Execute(AILogic)        FC1D0FE8 str d8,[sp,#-0x30]!
#define T3_RVA_HIDE        0x322F070u   // AILogic::FindHidePosition()          D10283FF sub sp,sp,#0xa0
#define T3_RVA_CLOSEST     0x322E5A8u   // AILogic::FindClosetTarget(Int32)     D102C3FF sub sp,sp,#0xb0
#define T3_RVA_WALKDIR     0x32A7240u   // NetworkCharacter::GetWalkDir()       A9BF4FFE stp x30,x19,[sp,#-0x10]!
#define T3_RVA_RANDJUMP    0x322E270u   // AILogic::RandomJump()                FC1E0FE8 str d8,[sp,#-0x20]!
#define T3_RVA_PLAYERJUMP  0x4142594u   // RemotePlayerAnimatorControl::PlayerJump() A9BE57FE stp x30,x21,[sp,#-0x20]!
// game helpers in the HTProtect range (called from C; decode sentinels)
#define T3_RVA_CHECKOBST   0x3231CFCu   // AILogic::CheckObstacleWithTarget() : bool (1 = blocked)   6DBB33ED
#define T3_RVA_SETDEST     0x32301F4u   // AILogic::SetDestination(Vector3)                          FC1D0FEA
#define T3_RVA_SETSPEED    0x3230318u   // AILogic::SetSpeed(Single)                                 FC1E0FE8
#define T3_RVA_SETANGLE    0x3230414u   // AILogic::SetAngleSpeed(Single)                            FC1E0FE8
#define T3_RVA_SETATTACK   0x322F784u   // AILogic::SetAttackState(Boolean)                          D10143FF
// plain helpers (above 0x36C6000 or below 0x2CC6000)
#define T3_RVA_TIME        0x6CE3BA8u   // Time.get_time
#define T3_RVA_LEVELTIME   0x6CE3BD0u   // Time.get_timeSinceLevelLoad
#define T3_RVA_FRAMECOUNT  0x6CE3D30u   // Time.get_frameCount
#define T3_RVA_GETTR       0x6CD8080u   // Component.get_transform
#define T3_RVA_GETPOS      0x6CE6A40u   // Transform.get_position
#define T3_RVA_INVDIR      0x6CE872Cu   // Transform.InverseTransformDirection(Vector3)
#define T3_RVA_LOCALPOS    0x6CE5C40u   // Transform.get_localPosition
#define T3_RVA_SETLOCALPOS 0x6CE5CCCu   // Transform.set_localPosition
#define T3_RVA_LINECAST    0x6D38688u   // Physics.Linecast(V3,V3,int,QueryTriggerInteraction)
#define T3_RVA_NAVRAY      0x6C67490u   // NavMeshAgent.Raycast(V3, out NavMeshHit)
#define T3_RVA_ONMESH      0x6C67F54u   // NavMeshAgent.get_isOnNavMesh
#define T3_RVA_ENABLED     0x6CD7550u   // Behaviour.get_enabled
#define T3_RVA_INSTID      0x6CDF734u   // Object.GetInstanceID
#define T3_RVA_GCH_WEAK    0x2BF4C34u   // il2cpp_gchandle_new_weakref
#define T3_RVA_GCH_GET     0x2BF4C6Cu   // il2cpp_gchandle_get_target
#define T3_RVA_GCH_FREE    0x2BF4CB4u   // il2cpp_gchandle_free
#define T3_RVA_GOT_NETLOGIC 0x72FB6D0u  // .got -> metadata-usage slot (base+0x754D658) -> Il2CppClass* NetworkLogic
#define T3_RVA_RET_PICKROLL 0x3230008u  // return address of PickAndRoll's BL FindHidePosition (0x3230004)

// object layout (cpp2il DiffableCs, confirmed in code; see the plan)
#define UO_CACHED    0x10   // UnityEngine.Object.m_CachedPtr
#define AI_NPC       0x20   // AILogic.mNetPlayerController
#define AI_NC        0x28   // AILogic.mNetworkCharacter
#define AI_AGENT     0x38   // AILogic.mNavMeshAgent
#define AI_STATE     0x40   // AILogic.mAIState
#define AI_TARGET    0x48   // AILogic.mTarget (NetworkCharacter)
#define AI_ENEMYL    0x50   // AILogic.enemyLayer (LOS mask = ~enemyLayer, mvn at 0x3231E78)
#define AI_RELOADING 0x69   // AILogic.isReloading
#define ST_NEXTTIME  0x14   // AttackState.nextTime (AIState.isPatrol is +0x10: AttackState is NOT a Unity object)
#define NC_HP        0x68   // NetworkCharacter.mHp
#define NC_ISAI      0x88   // NetworkCharacter.isAIplayer
#define NC_STATUS    0x98   // NetworkCharacter._playerStatus (1 idle, 2 walk, 3 dead)
#define NC_WALKDIR   0xA0   // NetworkCharacter.walkDir
#define NPC_RPAC     0x30   // NetPlayerController -> RemotePlayerAnimatorControl (0x32C2010)
#define T3_RD(T, o, off) (*(T *)((uintptr_t)(o) + (off)))

// ================================================================================================
// Function pointer types (il2cpp ABI: explicit args, then MethodInfo*; we pass NULL)
// ================================================================================================
typedef float    (*t3_fn_f)(const void *mi);
typedef int32_t  (*t3_fn_i)(const void *mi);
typedef void    *(*t3_fn_tr)(void *component, const void *mi);
typedef t3_v3    (*t3_fn_v3)(void *obj, const void *mi);
typedef t3_v3    (*t3_fn_v3dir)(void *tr, t3_v3 dir, const void *mi);
typedef void     (*t3_fn_setv3)(void *tr, t3_v3 v, const void *mi);
typedef uint8_t  (*t3_fn_lc)(t3_v3 a, t3_v3 b, int32_t mask, int32_t qti, const void *mi);   // bool: bit 0 only
typedef uint8_t  (*t3_fn_navray)(void *agent, t3_v3 target, t3_navhit *hit, const void *mi);
typedef uint8_t  (*t3_fn_b)(void *obj, const void *mi);
typedef int32_t  (*t3_fn_iid)(void *obj, const void *mi);
typedef uint32_t (*t3_fn_gnew)(void *obj, uint8_t track_resurrection);
typedef void    *(*t3_fn_gget)(uint32_t handle);
typedef void     (*t3_fn_gfree)(uint32_t handle);
typedef void     (*t3_fn_setb)(void *ai, uint8_t on, const void *mi);
typedef void     (*t3_fn_setf)(void *ai, float v, const void *mi);
typedef void     (*t3_fn_setd)(void *ai, t3_v3 d, const void *mi);
// hooked prototypes (originals are reached ONLY through these trampolines, never base+rva)
typedef void  (*t3_fn_exec)(void *self, void *ai, const void *mi);
typedef t3_v3 (*t3_fn_hide)(void *ai, const void *mi);
typedef t3_v3 (*t3_fn_closest)(void *ai, int32_t addtive, const void *mi);
typedef t3_v2 (*t3_fn_walkdir)(void *nc, const void *mi);
typedef void  (*t3_fn_vv)(void *self, const void *mi);

static uintptr_t g_t3_base;
#define T3C(T, rva) ((T)(g_t3_base + (rva)))

static t3_fn_exec    o_exec;
static t3_fn_hide    o_hide;
static t3_fn_closest o_closest;
static t3_fn_walkdir o_walkdir;
static t3_fn_vv      o_tick;
#if T3_ENABLE_HOP
static t3_fn_vv      o_jump;
#endif

// ================================================================================================
// Small utilities
// ================================================================================================
static int t3_safe_read(uintptr_t addr, void *out, size_t len) {   // fault-free read (process_vm_readv on self)
    if (addr < 0x10000) return -1;
    struct iovec l = { out, len }, r = { (void *)addr, len };
    return process_vm_readv(getpid(), &l, 1, &r, 1, 0) == (ssize_t)len ? 0 : -1;
}
static uint32_t t3_enc_b(uintptr_t from, uintptr_t to) {
    int64_t d = (int64_t)to - (int64_t)from;
    if ((d & 3) || d < -(1LL << 27) || d >= (1LL << 27)) return 0;
    return 0x14000000u | (uint32_t)((d >> 2) & 0x03FFFFFFu);
}
static int t3_pc_relative(uint32_t w) {          // same classes as boot.c trace_word_pc_relative
    if ((w & 0x1F000000u) == 0x10000000u) return 1; // ADR/ADRP
    if ((w & 0x7C000000u) == 0x14000000u) return 1; // B/BL
    if ((w & 0xFF000010u) == 0x54000000u) return 1; // B.cond
    if ((w & 0x7E000000u) == 0x34000000u) return 1; // CBZ/CBNZ
    if ((w & 0x7E000000u) == 0x36000000u) return 1; // TBZ/TBNZ
    if ((w & 0x3B000000u) == 0x18000000u) return 1; // LDR literal
    return 0;
}
static inline int t3_alive(void *uobj) {         // ONLY for UnityEngine.Object (IsNativeObjectAlive 0x6CDFA84)
    return uobj && !((uintptr_t)uobj & 7) && T3_RD(uintptr_t, uobj, UO_CACHED) != 0;
}
static inline t3_v3 t3v(float x, float y, float z) { t3_v3 r = { x, y, z }; return r; }
static inline t3_v3 t3_sub(t3_v3 a, t3_v3 b) { return t3v(a.x - b.x, a.y - b.y, a.z - b.z); }
static inline float t3_len3(t3_v3 a) { return sqrtf(a.x * a.x + a.y * a.y + a.z * a.z); }
static inline float t3_lenxz(t3_v3 a) { return sqrtf(a.x * a.x + a.z * a.z); }
static inline float t3_dxz(t3_v3 a, t3_v3 b) { return t3_lenxz(t3_sub(a, b)); }
static inline int t3_is_zero(t3_v3 v) { return v.x * v.x + v.y * v.y + v.z * v.z < 1e-10f; }  // callers' 0x1264028

static uint32_t g_t3_rng = 0x9E3779B9u;
static float t3_rand(float a, float b) {
    g_t3_rng ^= g_t3_rng << 13; g_t3_rng ^= g_t3_rng >> 17; g_t3_rng ^= g_t3_rng << 5;
    return a + (b - a) * (float)(g_t3_rng >> 8) * (1.0f / 16777216.0f);
}
// Branch-free-enough approximations so no libm symbol is needed (boot.c links -llog only).
static float t3_atan2(float y, float x) {        // max error ~0.0015 rad
    float ax = fabsf(x), ay = fabsf(y), mx = ax > ay ? ax : ay, mn = ax > ay ? ay : ax;
    if (mx < 1e-20f) return 0.f;
    float a = mn / mx, s = a * a;
    float r = ((-0.0464964749f * s + 0.15931422f) * s - 0.327622764f) * s * a + a;
    if (ay > ax) r = 1.57079637f - r;
    if (x < 0.f) r = 3.14159274f - r;
    return y < 0.f ? -r : r;
}
static float t3_wrap(float a) {                  // to (-pi, pi]
    while (a > 3.14159274f) a -= 6.28318548f;
    while (a <= -3.14159274f) a += 6.28318548f;
    return a;
}
static void t3_sincos(float a, float *s, float *c) {   // |a| <= pi after wrap; Taylor to x^11 / x^10
    a = t3_wrap(a);
    float sg = 1.f;
    if (a > 1.57079637f) { a = 3.14159274f - a; sg = -1.f; }       // cos changes sign, sin does not
    else if (a < -1.57079637f) { a = -3.14159274f - a; sg = -1.f; }
    float x2 = a * a;
    *s = a * (1.f + x2 * (-1.f / 6 + x2 * (1.f / 120 + x2 * (-1.f / 5040 + x2 * (1.f / 362880 - x2 / 39916800.f)))));
    *c = sg * (1.f + x2 * (-0.5f + x2 * (1.f / 24 + x2 * (-1.f / 720 + x2 * (1.f / 40320 - x2 / 3628800.f)))));
}

// ================================================================================================
// Kill switch, thread guard, klass checks
// ================================================================================================
static volatile int g_t3_kill;                   // 1 => every hook forwards to the original (hooks stay in place)
static volatile int g_t3_anoms;
static pid_t g_t3_main_tid;
static void t3_kill_now(const char *why) {
    if (!g_t3_kill) LOGW("t3: KILL SWITCH set (%s); all hooks now forward to stock", why);
    g_t3_kill = 1;
}
static void t3_anomaly(const char *why) {
    int n = __atomic_add_fetch(&g_t3_anoms, 1, __ATOMIC_RELAXED);
    LOGW("t3: anomaly #%d: %s", n, why);
    if (n >= 3) t3_kill_now("3 anomalies");
}
// AILogic-side hooks only: learns the main thread on first entry (AILogic.Update runs on Unity's main thread).
static int t3_main(void) {
    pid_t t = gettid();                          // bionic: cached in the thread struct, no syscall
    if (!g_t3_main_tid) { g_t3_main_tid = t; LOGI("t3: main thread tid=%d", (int)t); }
    if (t != g_t3_main_tid) { t3_anomaly("AILogic hook off the main thread"); return 0; }
    return 1;
}
typedef struct { const char *ns, *name; uintptr_t klass; } t3_klass_t;
static t3_klass_t K_AILOGIC = { "Game.PL", "AILogic", 0 };          // no subclasses in DiffableCs
static t3_klass_t K_ATTACK  = { "", "AttackState", 0 };             // global namespace, no subclasses
static t3_klass_t K_NETCHAR = { "Game.PL", "NetworkCharacter", 0 }; // no subclasses
static int t3_str_eq(uintptr_t p, const char *s) {
    char buf[40]; size_t n = strlen(s) + 1;
    if (n > sizeof(buf) || t3_safe_read(p, buf, n)) return 0;
    return memcmp(buf, s, n) == 0;
}
static int t3_is(void *obj, t3_klass_t *k) {     // Il2CppObject.klass +0; Il2CppClass name +0x10, namespaze +0x18
    if (!obj || ((uintptr_t)obj & 7)) return 0;
    uintptr_t kl = T3_RD(uintptr_t, obj, 0);
    if (k->klass) return kl == k->klass;
    uintptr_t np = 0, nsp = 0;
    if (t3_safe_read(kl + 0x10, &np, 8) || t3_safe_read(kl + 0x18, &nsp, 8)) return 0;
    if (!t3_str_eq(np, k->name) || !t3_str_eq(nsp, k->ns)) return 0;
    k->klass = kl;
    LOGI("t3: learned klass %s%s%s = %p", k->ns, *k->ns ? "." : "", k->name, (void *)kl);
    return 1;
}

// ================================================================================================
// Per-bot table (keyed by AILogic*), frame clock
// ================================================================================================
enum { PH_NONE, PH_REACT, PH_ENGAGE, PH_DUCK, PH_HOLD, PH_PEEK, PH_N };
#define T3_MAX 32
typedef struct {
    // identity (stored managed pointers are only compared, never dereferenced, unless gch says alive)
    void *ai, *nc;
    uintptr_t ai_native, nc_native;
    int32_t inst_id;
    uint32_t gch;                    // weak GC handle on ai; never 0 for a live entry
    float touched_t; int32_t touched_frame, validated_frame;
    t3_v3 me; int32_t me_frame;      // bot position cached for this frame
    // peek state machine
    uint8_t phase, los_clear;
    int32_t last_hp;
    void *target;
    float pk_last, t_until, phase_t0, next_los, next_move, no_cover_until, react_anchor;
    t3_v3 cover, peek_spot, peek_dest, last_clear_pos;
    // last seen (written by H_EXEC, read by H_CLOSE)
    t3_v3 ls_pos; float ls_t; void *ls_target;
    // cover cache (cnr_find_cover)
    float cc_t; t3_v3 cc_thr, cc_p; uint8_t cc_ok, cc_valid, cc_fl;   // cc_fl: the flags the answer was computed under
    // search (H_CLOSE)
    void *lk_state; int32_t lk_last_add, lk_handled;
    // walk direction (sampled by H_TICK, returned by H_WALK)
    t3_v3 wd_p; float wd_t, wd_ang, wd_still; t3_v2 wd_out; int32_t wd_frame; uint8_t wd_valid, wd_has, wd_reads;
#if T3_ENABLE_HOP
    void *hop_tr; t3_v3 hop_base; float hop_t0; uint8_t hop_on;
#endif
} t3_bot_t;
static t3_bot_t g_t3_bots[T3_MAX];

static float   g_t3_now;                 // Time.time of g_t3_frame (set by AILogic-side hooks only)
static int32_t g_t3_frame = INT32_MIN;   // Time.frameCount of the last AILogic-side hook entry
static float   g_t3_lvl;
static int     g_t3_cover_budget;        // cover searches left this frame
static uint32_t g_t3_nframes;            // frames seen by AILogic-side hooks
static uint32_t g_st_exec, g_st_exec_sm, g_st_hide, g_st_hide_own, g_st_close, g_st_close_own, g_st_walk_own,
                g_st_tick, g_st_cover_calls, g_st_cover_hits, g_st_cover_lc, g_st_ph[PH_N];
#define T3_IS_STALE(fr, lim) ((uint32_t)g_t3_frame - (uint32_t)(fr) > (uint32_t)(lim))   // also true if frame went backwards

static void t3_free(t3_bot_t *e) {
    if (e->gch) T3C(t3_fn_gfree, T3_RVA_GCH_FREE)(e->gch);   // free(0) is a no-op (0x2C47E94..A0) but skip anyway
    memset(e, 0, sizeof(*e));
}
static void t3_flush(const char *why) {
    int n = 0;
    for (int i = 0; i < T3_MAX; i++) if (g_t3_bots[i].ai) { t3_free(&g_t3_bots[i]); n++; }
    if (n) LOGI("t3: table flushed (%s), %d entries", why, n);
}
static void t3_log_stats(void) {
    int n = 0;
    for (int i = 0; i < T3_MAX; i++) if (g_t3_bots[i].ai) n++;
    LOGI("t3: stats f=%d bots=%d exec=%u sm=%u hide=%u/%u close=%u/%u walk=%u tick=%u cover=%u hit=%u lc=%u "
         "ph R/E/D/H/P=%u/%u/%u/%u/%u kill=%d", (int)g_t3_frame, n, g_st_exec, g_st_exec_sm, g_st_hide_own, g_st_hide,
         g_st_close_own, g_st_close, g_st_walk_own, g_st_tick, g_st_cover_calls, g_st_cover_hits, g_st_cover_lc,
         g_st_ph[PH_REACT], g_st_ph[PH_ENGAGE], g_st_ph[PH_DUCK], g_st_ph[PH_HOLD], g_st_ph[PH_PEEK], g_t3_kill);
}
// Once per frame (first AILogic-side hook entry of the frame): clock, scene-change flush, budgets, marker, stats.
static int t3_frame_begin(void) {
    int32_t f = T3C(t3_fn_i, T3_RVA_FRAMECOUNT)(0);
    if (f == g_t3_frame) return 1;
    float now = T3C(t3_fn_f, T3_RVA_TIME)(0);
    if (!isfinite(now)) { t3_anomaly("Time.time not finite"); return 0; }
    float lvl = T3C(t3_fn_f, T3_RVA_LEVELTIME)(0);
    if (g_t3_frame != INT32_MIN && lvl + 0.001f < g_t3_lvl) t3_flush("level reloaded");
    g_t3_lvl = lvl; g_t3_now = now; g_t3_frame = f;
    g_t3_cover_budget = 3;
    g_t3_nframes++;
    if ((g_t3_nframes % 300) == 0 && access(T3_MARKER, F_OK) == 0) t3_kill_now("marker file");
    if ((g_t3_nframes % 1800) == 1) t3_log_stats();
    return 1;
}
// Full validation; order matters: the weak handle first, before ANY dereference of the stored pointer.
static int t3_validate(t3_bot_t *e) {
    if (!e->gch || T3C(t3_fn_gget, T3_RVA_GCH_GET)(e->gch) != e->ai) return 0;
    if (T3_RD(uintptr_t, e->ai, 0) != K_AILOGIC.klass) return 0;
    uintptr_t nat = T3_RD(uintptr_t, e->ai, UO_CACHED);
    if (!nat || nat != e->ai_native) return 0;
    if (T3C(t3_fn_iid, T3_RVA_INSTID)(e->ai, 0) != e->inst_id) return 0;
    if (T3_RD(void *, e->ai, AI_NC) != e->nc) return 0;
    if (e->nc && T3_RD(uintptr_t, e->nc, UO_CACHED) != e->nc_native) return 0;
    e->validated_frame = g_t3_frame;
    return 1;
}
static int t3_insert(t3_bot_t *e, void *ai) {    // ai: klass-checked, alive, passed in by the game
    uint32_t h = T3C(t3_fn_gnew, T3_RVA_GCH_WEAK)(ai, 0);
    if (!h) return 0;                            // do not track
    memset(e, 0, sizeof(*e));
    e->ai = ai; e->gch = h;
    e->ai_native = T3_RD(uintptr_t, ai, UO_CACHED);
    e->inst_id = T3C(t3_fn_iid, T3_RVA_INSTID)(ai, 0);
    void *nc = T3_RD(void *, ai, AI_NC);
    if (t3_is(nc, &K_NETCHAR) && t3_alive(nc)) { e->nc = nc; e->nc_native = T3_RD(uintptr_t, nc, UO_CACHED); }
    e->validated_frame = e->touched_frame = g_t3_frame;
    e->touched_t = g_t3_now;
    return 1;
}
// From AILogic-side hooks only (ai klass-checked + alive, frame clock current). NULL => forward to stock.
static t3_bot_t *t3_bot_get(void *ai) {
    t3_bot_t *freeslot = 0, *oldest = 0;
    for (int i = 0; i < T3_MAX; i++) {
        t3_bot_t *e = &g_t3_bots[i];
        if (e->ai == ai) {
            if (T3_IS_STALE(e->validated_frame, 30) && !t3_validate(e)) {
                t3_free(e);
                if (!t3_insert(e, ai)) return 0;
            }
            e->touched_t = g_t3_now; e->touched_frame = g_t3_frame;
            return e;
        }
        if (!e->ai) { if (!freeslot) freeslot = e; }
        else if (!oldest || e->touched_t < oldest->touched_t) oldest = e;
    }
    if (!freeslot && oldest && (g_t3_now - oldest->touched_t > 5.0f || g_t3_now < oldest->touched_t)) {
        t3_free(oldest); freeslot = oldest;      // evicted without dereferencing its pointers
    }
    if (!freeslot || !t3_insert(freeslot, ai)) return 0;
    return freeslot;
}
// Common AILogic-side guard. busy: per-hook frame stamp (set around C-only work; a managed exception that
// unwinds past it disables that hook for the rest of the current frame only).
static t3_bot_t *t3_enter(void *ai, const int32_t *busy) {
    if (g_t3_kill || !t3_main()) return 0;
    if (!t3_is(ai, &K_AILOGIC)) { if (ai) t3_anomaly("AILogic klass mismatch"); return 0; }
    if (!t3_alive(ai)) return 0;
    if (!t3_frame_begin()) return 0;
    if (*busy == g_t3_frame) return 0;           // true re-entry
    return t3_bot_get(ai);
}
static t3_v3 t3_pos(void *comp) {                // comp must be alive
    void *tr = T3C(t3_fn_tr, T3_RVA_GETTR)(comp, 0);
    return t3_alive(tr) ? T3C(t3_fn_v3, T3_RVA_GETPOS)(tr, 0) : t3v(0, 0, 0);
}
static t3_v3 t3_bot_pos(t3_bot_t *e, void *ai) {
    if (e->me_frame != g_t3_frame) { e->me = t3_pos(ai); e->me_frame = g_t3_frame; }
    return e->me;
}

// ================================================================================================
// LOS-aware cover (cnr_find_cover) -- spec "LOS-aware cover" v2
// ================================================================================================
#define CV_EYE_H        1.0f    // +1.0 on both ends like the game (0x3231E18 / 0x3231E60)
#define CV_QTI          1       // QueryTriggerInteraction 1 (0x3231E9C)
#define CV_PULLBACK     0.6f
#define CV_NP_MIN       1.5f
#define CV_NP_MAX       14.0f
#define CV_NP_SCAN      192
#define CV_NP_KEEP      6
#define CV_RING_N       8
#define CV_RING_R       5.0f
#define CV_RING_MIN     2.0f
#define CV_THREAT_MIN   5.0f
#define CV_MAX_CAND     14
#define CV_MAX_LC       8       // candidates tested per search (each costs up to 2 Linecasts: gun + head line)
#define CV_CACHE_S      1.0f
#define CV_CACHE_MOVE   2.0f
#define CF_GAME_LOS     1       // thr is mTarget's live position: hold test may use CheckObstacleWithTarget
#define CF_NO_HOLD      2       // never answer "stay here"

typedef struct { t3_v3 p; float cost; } t3_cand_t;
static void t3_cand_push(t3_cand_t *c, int *n, int cap, t3_v3 p, float cost) {
    int i = *n;
    if (i == cap) { if (cost >= c[cap - 1].cost) return; i = cap - 1; } else (*n)++;
    while (i > 0 && c[i - 1].cost > cost) { c[i] = c[i - 1]; i--; }
    c[i].p = p; c[i].cost = cost;
}
static float t3_cover_score(t3_v3 bot, t3_v3 thr, float d_bt, t3_v3 p) {   // < 0 => reject
    t3_v3 bp = t3_sub(p, bot), tp = t3_sub(thr, p), bt = t3_sub(thr, bot);
    float d = t3_lenxz(bp), dt = t3_lenxz(tp);
    if (dt < CV_THREAT_MIN) return -1.f;
    float cs = (d > 0.01f && d_bt > 0.01f) ? (bp.x * bt.x + bp.z * bt.z) / (d * d_bt) : 0.f;
    if (cs > 0.7f && dt < d_bt) return -1.f;
    float c = d;
    if (cs > 0.f) c += 1.5f * d * cs;
    if (dt < d_bt) c += 2.f * (d_bt - dt);
    return c;
}
#define CV_HEAD_H 1.6f   // head line (head ~1.7 m: IsHeadInWater 0x31F18C0, rodata 0x12643F8); review G1
static int t3_lc_blocked_h(t3_v3 p, t3_v3 thr, float h, int32_t mask) {   // p+h -> thr+h, pulled back from thr
    t3_v3 te = t3v(thr.x, thr.y + h, thr.z);
    t3_v3 a = t3v(p.x, p.y + h, p.z), dl = t3_sub(te, a);
    float L = t3_len3(dl);
    if (L < 0.5f) return 0;
    float pb = CV_PULLBACK < 0.15f * L ? CV_PULLBACK : 0.15f * L;
    t3_v3 b = t3v(te.x - dl.x / L * pb, te.y - dl.y / L * pb, te.z - dl.z / L * pb);
    return T3C(t3_fn_lc, T3_RVA_LINECAST)(a, b, mask, CV_QTI, 0) & 1;
}
// Cover only if both the gun line (eye height) and the head line are blocked, so a waist-high crate does not count.
static int t3_los_blocked(t3_v3 p, t3_v3 thr_eye, int32_t mask) {
    t3_v3 thr = t3v(thr_eye.x, thr_eye.y - CV_EYE_H, thr_eye.z);
    if (!t3_lc_blocked_h(p, thr, CV_EYE_H, mask)) return 0;
    return t3_lc_blocked_h(p, thr, CV_HEAD_H, mask);
}
static uintptr_t g_t3_netlogic_klass;
static void *t3_nav_points(void) {               // NetworkLogic.mInstance.navPoints (List<Transform>) or NULL
    uintptr_t slotp = T3_RD(uintptr_t, g_t3_base, T3_RVA_GOT_NETLOGIC);   // .got: relocated slot address
    uintptr_t k = 0;
    if (!slotp || t3_safe_read(slotp, &k, 8)) return 0;
    if (!k || (k & 7) || k < 0x10000) return 0;  // odd = unresolved metadata token (0x20013C8F at rest)
    if (k != g_t3_netlogic_klass) {
        uintptr_t np = 0, nsp = 0;
        if (t3_safe_read(k + 0x10, &np, 8) || t3_safe_read(k + 0x18, &nsp, 8)) return 0;
        if (!t3_str_eq(np, "NetworkLogic") || !t3_str_eq(nsp, "Game.PL")) return 0;
        g_t3_netlogic_klass = k;
    }
    if (T3_RD(uint32_t, k, 0xE0) == 0) return 0; // cctor not finished (0x322F1DC)
    uintptr_t sf = T3_RD(uintptr_t, k, 0xB8);
    if (!sf) return 0;
    void *inst = T3_RD(void *, sf, 0);           // static mInstance
    if (!t3_alive(inst)) return 0;
    return T3_RD(void *, inst, 0x20);            // navPoints
}
// 1 found (*out set, never exactly 0,0,0), 0 none, -1 frame budget exhausted (caller: stock / retry next frame).
static int cnr_find_cover(t3_bot_t *e, void *ai, t3_v3 thr, t3_v3 *out, int flags) {
    float now = g_t3_now;
    if (e->cc_valid && e->cc_fl == (uint8_t)flags && now >= e->cc_t && now - e->cc_t < CV_CACHE_S &&
        t3_len3(t3_sub(thr, e->cc_thr)) < CV_CACHE_MOVE) {   // review F1: a hold answer is not valid for CF_NO_HOLD
        if (e->cc_ok) *out = e->cc_p;
        return e->cc_ok;
    }
    int has_prev = e->cc_valid && e->cc_ok && now >= e->cc_t && now - e->cc_t < 5.f;
    t3_v3 prev = e->cc_p;
    if (g_t3_cover_budget <= 0) return -1;
    g_t3_cover_budget--;
    g_st_cover_calls++;
    void *tr = T3C(t3_fn_tr, T3_RVA_GETTR)(ai, 0);
    if (!t3_alive(tr)) return 0;
    t3_v3 bot = T3C(t3_fn_v3, T3_RVA_GETPOS)(tr, 0);
    int32_t mask = ~T3_RD(int32_t, ai, AI_ENEMYL);
    t3_v3 thr_eye = t3v(thr.x, thr.y + CV_EYE_H, thr.z);
    float d_bt = t3_dxz(thr, bot);
    int lc = 0, found = 0, n = 0;
    t3_v3 best = bot;
    if (!(flags & CF_NO_HOLD) && d_bt >= CV_THREAT_MIN) {            // already in cover?
        lc++;
        int b = (flags & CF_GAME_LOS) ? ((T3C(t3_fn_b, T3_RVA_CHECKOBST)(ai, 0) & 1) && t3_lc_blocked_h(bot, thr, CV_HEAD_H, mask))
                                      : t3_los_blocked(bot, thr_eye, mask);   // gun line (game) + head line
        if (b) { found = 1; best = bot; }
    }
    if (!found && has_prev && t3_dxz(prev, bot) <= CV_NP_MAX && fabsf(prev.y - bot.y) <= 1.5f &&
        t3_cover_score(bot, thr, d_bt, prev) >= 0.f &&
        (!(flags & CF_NO_HOLD) || t3_dxz(prev, bot) >= CV_RING_MIN)) {   // hysteresis: keep the old cover
        lc++;
        if (t3_los_blocked(prev, thr_eye, mask)) { found = 1; best = prev; }
    }
    if (!found) {
        t3_cand_t c[CV_MAX_CAND], np[CV_NP_KEEP]; int nn = 0;
        void *list = t3_nav_points();
        if (list) {
            void *items = T3_RD(void *, list, 0x10);
            int32_t size = T3_RD(int32_t, list, 0x18);
            if (items) {
                int32_t cap = (int32_t)T3_RD(uint64_t, items, 0x18);
                if (size > cap) size = cap;
                if (size > CV_NP_SCAN) size = CV_NP_SCAN;
                for (int32_t i = 0; i < size; i++) {
                    void *t = T3_RD(void *, items, 0x20 + 8 * (uintptr_t)i);
                    if (!t3_alive(t)) continue;
                    t3_v3 p = T3C(t3_fn_v3, T3_RVA_GETPOS)(t, 0);
                    float d = t3_dxz(p, bot);
                    if (d < CV_NP_MIN || d > CV_NP_MAX || fabsf(p.y - bot.y) > 1.5f) continue;   // same floor (review G6)
                    float s = t3_cover_score(bot, thr, d_bt, p);
                    if (s >= 0.f) t3_cand_push(np, &nn, CV_NP_KEEP, p, s);
                }
            }
        }
        for (int i = 0; i < nn; i++) t3_cand_push(c, &n, CV_MAX_CAND, np[i].p, np[i].cost);
        void *ag = T3_RD(void *, ai, AI_AGENT);
        if (t3_alive(ag) && (T3C(t3_fn_b, T3_RVA_ENABLED)(ag, 0) & 1) && (T3C(t3_fn_b, T3_RVA_ONMESH)(ag, 0) & 1)) {
            float ax = bot.x - thr.x, az = bot.z - thr.z, al = sqrtf(ax * ax + az * az);
            if (al < 0.01f) { ax = 1.f; az = 0.f; al = 1.f; }
            ax /= al; az /= al;
            static const float cs[CV_RING_N] = { 1.f, 0.7071f, 0.7071f, 0.f, 0.f, -0.7071f, -0.7071f, -1.f };
            static const float sn[CV_RING_N] = { 0.f, 0.7071f, -0.7071f, 1.f, -1.f, 0.7071f, -0.7071f, 0.f };
            for (int k = 0; k < CV_RING_N; k++) {
                float dx = ax * cs[k] - az * sn[k], dz = ax * sn[k] + az * cs[k];
                t3_v3 dst = t3v(bot.x + dx * CV_RING_R, bot.y, bot.z + dz * CV_RING_R), p = dst;
                t3_navhit h; memset(&h, 0, sizeof h);
                int hit = T3C(t3_fn_navray, T3_RVA_NAVRAY)(ag, dst, &h, 0) & 1;
                if (hit) p = h.pos;
                else if (t3_dxz(h.pos, dst) < 0.25f && fabsf(h.pos.y - bot.y) < 2.f) p = h.pos;
                if (t3_dxz(p, bot) < CV_RING_MIN) continue;
                float s = t3_cover_score(bot, thr, d_bt, p);
                if (s >= 0.f) t3_cand_push(c, &n, CV_MAX_CAND, p, s);
            }
        }
        for (int i = 0; i < n && lc < CV_MAX_LC; i++) {
            lc++;
            if (t3_los_blocked(c[i].p, thr_eye, mask)) { found = 1; best = c[i].p; break; }
        }
    }
    g_st_cover_lc += (uint32_t)lc;
    if (found) g_st_cover_hits++;
    if (found && best.x == 0.f && best.y == 0.f && best.z == 0.f) best.y = 0.001f;
    e->cc_valid = 1; e->cc_fl = (uint8_t)flags; e->cc_t = now; e->cc_thr = thr; e->cc_p = best; e->cc_ok = (uint8_t)found;
    if (found) *out = best;
    return found;
}

// ================================================================================================
// H_EXEC: peek state machine around AttackState::Execute -- spec "PEEK STATE MACHINE" (cnr_peek_v2)
// ================================================================================================
#define PK_ENGAGE_MIN 1.2f
#define PK_ENGAGE_MAX 2.5f
#define PK_HOLD_MIN   0.8f
#define PK_HOLD_MAX   2.0f
#define PK_HOLD_CAP   3.5f
#define PK_REACT_MIN  0.25f
#define PK_REACT_MAX  0.40f
#define PK_REACT_CAP  0.40f
#define PK_REACT_WIN  1.5f
#define PK_DUCK_TMO   2.5f
#define PK_PEEK_TMO   2.5f
#define PK_PEEK_JIT   0.8f
#define PK_LOS_DT     0.10f
#define PK_MOVE_DT    0.20f
#define PK_STALE_DT   0.50f
#define PK_FORCE_TICK 0.05f    // < AttackState.delay (0.2 / 0.6125) so the stale reset at 0x4140F90 is not taken
#define PK_SUPPRESS   3600.f
static int32_t g_busy_exec = INT32_MIN, g_busy_hide = INT32_MIN, g_busy_close = INT32_MIN, g_busy_tick = INT32_MIN;

static void pk_go(void *ai, t3_v3 d, float spd) {
    T3C(t3_fn_setd, T3_RVA_SETDEST)(ai, d, 0);
    T3C(t3_fn_setf, T3_RVA_SETSPEED)(ai, spd, 0);
    T3C(t3_fn_setf, T3_RVA_SETANGLE)(ai, 0.f, 0);   // stock RotateToTarget keeps the bot facing the threat
}
static void pk_phase(t3_bot_t *e, uint8_t ph) { e->phase = ph; e->phase_t0 = g_t3_now; if (ph < PH_N) g_st_ph[ph]++; }
static void pk_react(t3_bot_t *e, void *ai, int fresh) {
    float now = g_t3_now;
    if (fresh || now - e->react_anchor > PK_REACT_WIN) e->react_anchor = now;
    float u = now + t3_rand(PK_REACT_MIN, PK_REACT_MAX), cap = e->react_anchor + PK_REACT_CAP;
    e->t_until = u < cap ? u : cap;
    pk_phase(e, PH_REACT);
    if (!T3_RD(uint8_t, ai, AI_RELOADING)) T3C(t3_fn_setb, T3_RVA_SETATTACK)(ai, 0, 0);
}
static void pk_engage(t3_bot_t *e, void *self) {
    pk_phase(e, PH_ENGAGE);
    e->t_until = g_t3_now + t3_rand(PK_ENGAGE_MIN, PK_ENGAGE_MAX);
    T3_RD(float, self, ST_NEXTTIME) = g_t3_now - PK_FORCE_TICK;   // one stock tick this frame
}
static void pk_hold(t3_bot_t *e, void *ai, t3_v3 me) {
    float far = t3_dxz(me, e->cover);
    if (far <= 1.0f) T3C(t3_fn_setf, T3_RVA_SETSPEED)(ai, 0.f, 0);   // else keep walking in (review G5)
    pk_phase(e, PH_HOLD);
    e->t_until = g_t3_now + t3_rand(PK_HOLD_MIN, PK_HOLD_MAX) + (far > 1.0f ? far / 4.5f : 0.f);   // PK_HOLD_CAP bounds it
}
// Returns 1 = suppress the stock tick this frame, 0 = run stock unmodified (ENGAGE / pass-through).
static int pk_pre(t3_bot_t *e, void *self, void *ai) {
    float now = g_t3_now;
    void *nc = T3_RD(void *, ai, AI_NC), *tgt = T3_RD(void *, ai, AI_TARGET);
    if (nc != e->nc || !t3_alive(nc) || !t3_is(tgt, &K_NETCHAR) || !t3_alive(tgt) || T3_RD(uint8_t, tgt, NC_STATUS) == 3)
        return 0;                                // stock handles dead/null target (-> SearchState at 0x4140F18)
    g_st_exec_sm++;
    if (now - e->pk_last > PK_STALE_DT || now < e->pk_last) e->phase = PH_NONE;   // left Attack by another path
    e->pk_last = now;
    if (tgt != e->target) { e->target = tgt; e->phase = PH_NONE; }
    int32_t hp = T3_RD(int32_t, nc, NC_HP); int damaged = hp < e->last_hp; e->last_hp = hp;
    t3_v3 me = t3_bot_pos(e, ai), tp = t3_pos(tgt);
    if (now >= e->next_los || now + 1.f < e->next_los) {
        e->next_los = now + PK_LOS_DT;
        e->los_clear = !(T3C(t3_fn_b, T3_RVA_CHECKOBST)(ai, 0) & 1);
        if (e->los_clear) { e->ls_pos = tp; e->ls_t = now; e->ls_target = tgt; }
    }
    if (e->los_clear) e->last_clear_pos = me;
    int move_tick = now >= e->next_move || now + 1.f < e->next_move;
    if (move_tick) e->next_move = now + PK_MOVE_DT;
    uint8_t reloading = T3_RD(uint8_t, ai, AI_RELOADING);
    switch (e->phase) {
    case PH_NONE: pk_react(e, ai, 0); break;
    case PH_REACT: if (now >= e->t_until) pk_engage(e, self); break;
    case PH_ENGAGE:
        if (e->los_clear && now >= e->no_cover_until && (now >= e->t_until || reloading)) {
            t3_v3 c;
            int r = cnr_find_cover(e, ai, tp, &c, CF_NO_HOLD);
            if (r > 0) {
                e->cover = c; e->peek_spot = e->last_clear_pos;
                if (!reloading) T3C(t3_fn_setb, T3_RVA_SETATTACK)(ai, 0, 0);
                pk_go(ai, c, t3_rand(4.5f, 5.5f));
                pk_phase(e, PH_DUCK); e->t_until = now + PK_DUCK_TMO;
            } else if (r == 0) { e->no_cover_until = now + 1.0f; e->t_until = now + t3_rand(0.6f, 1.2f); }
            // r < 0: cover budget used up this frame; try again next frame
        }
        break;
    case PH_DUCK:
        if (t3_dxz(me, e->cover) < 0.7f || (!e->los_clear && t3_dxz(me, e->peek_spot) > 0.5f)) pk_hold(e, ai, me);
        else if (now >= e->t_until) {
            if (e->los_clear) { e->no_cover_until = now + 1.5f; pk_engage(e, self); }
            else pk_hold(e, ai, me);
        } else if (move_tick) pk_go(ai, e->cover, t3_rand(4.5f, 5.5f));
        break;
    case PH_HOLD:
        if (e->los_clear) { e->no_cover_until = now + 1.0f; pk_react(e, ai, 0); break; }   // no duck ping-pong
        if (damaged && e->t_until > now + 0.3f) e->t_until = now + 0.3f;
        if ((now >= e->t_until && !reloading) || now - e->phase_t0 > PK_HOLD_CAP) {
            float dx = tp.x - e->peek_spot.x, dz = tp.z - e->peek_spot.z, l = sqrtf(dx * dx + dz * dz);
            float j = t3_rand(-PK_PEEK_JIT, PK_PEEK_JIT);
            e->peek_dest = e->peek_spot;
            if (l > 0.01f) { e->peek_dest.x += -dz / l * j; e->peek_dest.z += dx / l * j; }
            pk_go(ai, e->peek_dest, t3_rand(3.0f, 4.0f));
            pk_phase(e, PH_PEEK); e->t_until = now + PK_PEEK_TMO;
        } else if (move_tick) {
            if (t3_dxz(me, e->cover) > 1.0f) pk_go(ai, e->cover, 4.5f);
            else T3C(t3_fn_setf, T3_RVA_SETSPEED)(ai, 0.f, 0);
        }
        break;
    case PH_PEEK:
        if (e->los_clear) { pk_react(e, ai, 1); break; }
        if (now >= e->t_until || t3_dxz(me, e->peek_dest) < 0.5f) { pk_engage(e, self); break; }
        if (move_tick) pk_go(ai, e->peek_dest, t3_rand(3.0f, 4.0f));
        break;
    default: e->phase = PH_NONE; break;
    }
    return e->phase == PH_REACT || e->phase == PH_DUCK || e->phase == PH_HOLD || e->phase == PH_PEEK;
}

// A suppress value (now+3600) left in AttackState.nextTime by a managed exception that unwound through o_exec must
// never survive into a pass-through call, or that AttackState would never tick again (reviews F2/N1/G4).
static void pk_heal(void *self) {
    if (!self || !K_ATTACK.klass || T3_RD(uintptr_t, self, 0) != K_ATTACK.klass) return;
    float t = T3C(t3_fn_f, T3_RVA_TIME)(0);
    if (T3_RD(float, self, ST_NEXTTIME) > t + 60.f) T3_RD(float, self, ST_NEXTTIME) = t - PK_FORCE_TICK;
}
static void h_exec(void *self, void *ai, const void *mi) {
    g_st_exec++;
    if (g_t3_kill || !self || !ai || !t3_main()) { if (g_t3_main_tid && gettid() == g_t3_main_tid) pk_heal(self); o_exec(self, ai, mi); return; }
    if (!t3_is(self, &K_ATTACK)) { t3_anomaly("AttackState klass mismatch"); o_exec(self, ai, mi); return; }
    t3_bot_t *e = t3_enter(ai, &g_busy_exec);
    if (!e) { pk_heal(self); o_exec(self, ai, mi); return; }
    g_busy_exec = g_t3_frame;
    int suppress = pk_pre(e, self, ai);
    g_busy_exec = INT32_MIN;                     // cleared BEFORE the original (it has 3 NRE throw sites)
    float now = g_t3_now;
    float saved = T3_RD(float, self, ST_NEXTTIME);
    if (saved > now + 60.f) saved = now - PK_FORCE_TICK;   // heal a suppress value left by an unwound throw
    if (suppress) T3_RD(float, self, ST_NEXTTIME) = now + PK_SUPPRESS;
    else if (T3_RD(float, self, ST_NEXTTIME) > now + 60.f) T3_RD(float, self, ST_NEXTTIME) = saved;   // healed
    o_exec(self, ai, mi);                        // exactly once; stock dead-target switch + RotateToTarget always run
    if (suppress) T3_RD(float, self, ST_NEXTTIME) = saved;
    if (e->ai == ai && T3_RD(void *, ai, AI_STATE) != self) e->phase = PH_NONE;   // stock left AttackState
}

// ================================================================================================
// H_HIDE: AILogic::FindHidePosition -> LOS-aware cover
// ================================================================================================
static t3_v3 h_hide(void *ai, const void *mi) {  // mi is GARBAGE (callers set only x0): pass through, never read
    uintptr_t ra = (uintptr_t)__builtin_return_address(0);   // stub is ldr/br: this is the game caller's LR
    g_st_hide++;
    t3_bot_t *e = t3_enter(ai, &g_busy_hide);
    if (!e) return o_hide(ai, mi);
    void *tgt = T3_RD(void *, ai, AI_TARGET);
    if (!t3_is(tgt, &K_NETCHAR) || !t3_alive(tgt)) return o_hide(ai, mi);
    g_busy_hide = g_t3_frame;
    t3_v3 thr = t3_pos(tgt), p;
    int fl = CF_GAME_LOS | (ra == g_t3_base + T3_RVA_RET_PICKROLL ? 0 : CF_NO_HOLD);   // hold only for PickAndRoll
    int r = cnr_find_cover(e, ai, thr, &p, fl);
    g_busy_hide = INT32_MIN;
    if (r > 0) { g_st_hide_own++; return p; }
    return o_hide(ai, mi);                       // stock: first navPoint < 10 m, or zero
}

// ================================================================================================
// H_CLOSE: AILogic::FindClosetTarget(addtive) -> last-known-position search
// ================================================================================================
#define LK_GO_T     4.0f
#define LK_SWEEP_T  9.0f
#define LK_SWEEP_R  12.0f
#define LK_GOOD_R   4.0f
static t3_v3 h_closest(void *ai, int32_t addtive, const void *mi) {
    g_st_close++;
    t3_bot_t *e = t3_enter(ai, &g_busy_close);
    if (!e) return o_closest(ai, addtive, mi);
    void *st = T3_RD(void *, ai, AI_STATE);      // the calling SearchState (only caller: 0x4140C9C)
    if (st != e->lk_state || addtive < e->lk_last_add) { e->lk_state = st; e->lk_handled = 0; }
    e->lk_last_add = addtive;
    int32_t eff = addtive - e->lk_handled;
    if (eff < 0) eff = 0;
    void *tgt = T3_RD(void *, ai, AI_TARGET);
    if (e->ls_t <= 0.f || !t3_alive(tgt) || e->ls_target != tgt || e->nc != T3_RD(void *, ai, AI_NC) ||
        T3_RD(uint8_t, tgt, NC_STATUS) == 3)
        return o_closest(ai, eff, mi);
    float age = g_t3_now - e->ls_t;
    if (age < 0.f || age >= LK_SWEEP_T) return o_closest(ai, eff, mi);
    e->lk_handled++;
    g_st_close_own++;
    g_busy_close = g_t3_frame;                   // until return; a throw from o_closest leaves it for this frame only
    t3_v3 lk = e->ls_pos, out = lk;
    if (age < LK_GO_T) { out.x += t3_rand(-0.5f, 0.5f); out.z += t3_rand(-0.5f, 0.5f); }
    else {
        t3_v3 best = lk; float bd = 1e9f;
        for (int k = 0; k < 3; k++) {            // stock nav-point branch, forced by addtive=-1000
            t3_v3 c = o_closest(ai, -1000, mi);
            if (t3_is_zero(c)) break;            // no nav point within 25 m (0x322EA30)
            float d = t3_dxz(c, lk);
            if (d < bd) { bd = d; best = c; }
            if (bd <= LK_GOOD_R) break;
        }
        if (bd <= LK_SWEEP_R) out = best;
        else {
            float s, c, r = t3_rand(2.f, 4.f);
            t3_sincos(t3_rand(-3.14159f, 3.14159f), &s, &c);
            t3_v3 ring = t3v(lk.x + r * c, lk.y, lk.z + r * s);
            // NavMeshAgent.Raycast traces from the BOT, so its hit is an edge between the bot and the ring point,
            // not a snap of the ring point (review G2). SetDestination snaps the raw point itself; use the ray only
            // to fall back to lk when the bot is near lk and the ring point is clearly blocked from there.
            void *ag = T3_RD(void *, ai, AI_AGENT);
            t3_v3 me = t3_bot_pos(e, ai);   // the ray starts at the bot, so it only says something about ring when near lk
            if (t3_dxz(me, lk) < 4.f && t3_alive(ag) && (T3C(t3_fn_b, T3_RVA_ENABLED)(ag, 0) & 1) &&
                (T3C(t3_fn_b, T3_RVA_ONMESH)(ag, 0) & 1)) {
                t3_navhit h; memset(&h, 0, sizeof h);
                int hit = T3C(t3_fn_navray, T3_RVA_NAVRAY)(ag, ring, &h, 0) & 1;
                if (hit && h.hit && t3_dxz(h.pos, ring) > 1.0f) ring = lk;
            }
            out = ring;
        }
    }
    if (t3_is_zero(out)) out.y += 0.01f;         // never hand back the "no destination" sentinel
    g_busy_close = INT32_MIN;
    return out;
}

// ================================================================================================
// H_TICK: AILogic::RandomJump wrapper (per frame per bot with Tier 1 0x322E150) + walk-direction sampling
// ================================================================================================
#define WD_STOP   0.35f     // m/s: below this => idle legs (0,0)
#define WD_HOLD   0.15f     // s below WD_STOP before switching to idle
#define WD_GAP    0.25f     // s: sample gap that re-seeds
#define WD_VMAX   15.0f     // m/s: faster = teleport
#define WD_RATE   12.5f     // rad/s max turn of the leg direction (~720 deg/s)
static void wd_sample(t3_bot_t *e, void *ai) {
    e->wd_reads = 0;
    void *nc = T3_RD(void *, ai, AI_NC);
    if (!nc || nc != e->nc || !t3_alive(nc) || !T3_RD(uint8_t, nc, NC_ISAI)) { e->wd_has = e->wd_valid = 0; return; }
    t3_v2 sw = T3_RD(t3_v2, nc, NC_WALKDIR);     // what stock GetWalkDir returns (0x32A7278)
    if (sw.x * sw.x + sw.y * sw.y < 1e-6f || T3_RD(uint8_t, nc, NC_STATUS) == 3) { e->wd_has = e->wd_valid = 0; return; }
    void *tr = T3C(t3_fn_tr, T3_RVA_GETTR)(ai, 0);   // AILogic, NetworkCharacter, NavMeshAgent share the root
    if (!t3_alive(tr)) { e->wd_has = 0; return; }
    t3_v3 p = e->me_frame == g_t3_frame ? e->me : T3C(t3_fn_v3, T3_RVA_GETPOS)(tr, 0);
    float now = g_t3_now, dt = now - e->wd_t;
    if (!e->wd_valid || dt > WD_GAP || dt < 0.f) {
        e->wd_p = p; e->wd_t = now; e->wd_valid = 1; e->wd_still = 0.f; e->wd_has = 0;
        e->wd_ang = t3_atan2(sw.x, sw.y);
        return;
    }
    if (dt < 1e-4f) return;                      // same frame
    float vx = (p.x - e->wd_p.x) / dt, vz = (p.z - e->wd_p.z) / dt, v2 = vx * vx + vz * vz;
    e->wd_p = p; e->wd_t = now;
    if (v2 > WD_VMAX * WD_VMAX) { e->wd_valid = 0; e->wd_has = 0; return; }
    if (v2 < WD_STOP * WD_STOP) {
        e->wd_still += dt;
        if (e->wd_still > WD_HOLD) { e->wd_out.x = 0.f; e->wd_out.y = 0.f; e->wd_has = 1; }
        if (e->wd_has) e->wd_frame = g_t3_frame;
        return;
    }
    e->wd_still = 0.f;
    t3_v3 l = T3C(t3_fn_v3dir, T3_RVA_INVDIR)(tr, t3v(vx, 0.f, vz), 0);   // x right, z forward
    if (l.x * l.x + l.z * l.z < 1e-8f) return;
    float want = t3_atan2(l.x, l.z), diff = t3_wrap(want - e->wd_ang), step = WD_RATE * dt;
    if (diff > step) diff = step; else if (diff < -step) diff = -step;
    e->wd_ang = t3_wrap(e->wd_ang + diff);
    float s, c; t3_sincos(e->wd_ang, &s, &c);
    e->wd_out.x = s; e->wd_out.y = c; e->wd_has = 1; e->wd_frame = g_t3_frame;
}

#if T3_ENABLE_HOP
// ---- optional cosmetic hop (spec H3/H4). OFF by default: it raises the bot's hitbox colliders 0.3 m for
// 0.35 s, and its interaction with death/ragdoll/respawn of the remote model root is not verified on a device.
#define HOP_T 0.35f
#define HOP_H 0.30f
static void *volatile g_jump_ai;
static volatile int g_jump_hit;
static void h_jump(void *rpac, const void *mi) {
    o_jump(rpac, mi);                            // stock SetTrigger(jump), always
    void *ai = g_jump_ai;                        // non-NULL only inside our RandomJump wrapper
    if (!ai || g_t3_kill || !g_t3_main_tid || gettid() != g_t3_main_tid) return;
    void *npc = T3_RD(void *, ai, AI_NPC);       // ai is the live wrapper argument
    if (npc && T3_RD(void *, npc, NPC_RPAC) == rpac) g_jump_hit = 1;   // pointer compare only
}
static void hop_tick(t3_bot_t *e, void *ai, int force_end) {
    if (!e->hop_on) return;
    void *npc = T3_RD(void *, ai, AI_NPC);
    void *trn = t3_alive(npc) ? T3C(t3_fn_tr, T3_RVA_GETTR)(npc, 0) : 0;
    if (!trn || trn != e->hop_tr || !t3_alive(trn)) { e->hop_on = 0; return; }   // stale: never touch hop_tr
    float t = g_t3_now - e->hop_t0;
    void *nc = T3_RD(void *, ai, AI_NC);
    if (force_end || t >= HOP_T || t < 0.f || !t3_alive(nc) || T3_RD(uint8_t, nc, NC_STATUS) == 3) {
        e->hop_on = 0;
        T3C(t3_fn_setv3, T3_RVA_SETLOCALPOS)(trn, e->hop_base, 0);
        return;
    }
    float u = t / HOP_T;
    T3C(t3_fn_setv3, T3_RVA_SETLOCALPOS)(trn, t3v(e->hop_base.x, e->hop_base.y + 4.f * HOP_H * u * (1.f - u), e->hop_base.z), 0);
}
static void hop_start(t3_bot_t *e, void *ai) {
    if (e->hop_on) return;
    void *npc = T3_RD(void *, ai, AI_NPC);
    if (!t3_alive(npc)) return;
    void *tr = T3C(t3_fn_tr, T3_RVA_GETTR)(npc, 0);
    if (!t3_alive(tr)) return;
    e->hop_tr = tr; e->hop_base = T3C(t3_fn_v3, T3_RVA_LOCALPOS)(tr, 0); e->hop_t0 = g_t3_now; e->hop_on = 1;
}
#endif

static void h_tick(void *ai, const void *mi) {   // mi: x1 is not set by Update (0x322E160): pass through only
    g_st_tick++;
#if T3_ENABLE_HOP
    g_jump_ai = 0; g_jump_hit = 0;
    if (g_t3_kill) {                             // restore a lifted model once, then plain stock
        if (ai && K_AILOGIC.klass && t3_is(ai, &K_AILOGIC) && t3_alive(ai) && g_t3_main_tid == gettid())
            for (int i = 0; i < T3_MAX; i++) if (g_t3_bots[i].ai == ai && g_t3_bots[i].hop_on) hop_tick(&g_t3_bots[i], ai, 1);
        o_tick(ai, mi); return;
    }
#endif
    t3_bot_t *e = t3_enter(ai, &g_busy_tick);
    if (!e) { o_tick(ai, mi); return; }
    g_busy_tick = g_t3_frame;
    wd_sample(e, ai);
    g_busy_tick = INT32_MIN;
#if T3_ENABLE_HOP
    g_jump_ai = ai;
#endif
    o_tick(ai, mi);                              // stock RandomJump (may tail-call PlayerJump -> h_jump)
#if T3_ENABLE_HOP
    g_jump_ai = 0;
    if (e->ai == ai) { if (g_jump_hit) hop_start(e, ai); hop_tick(e, ai, 0); }
    g_jump_hit = 0;
#endif
}

// ================================================================================================
// H_WALK: NetworkCharacter::GetWalkDir -> stored local walk direction. NO Unity/il2cpp calls here.
// ================================================================================================
static t3_v2 h_walkdir(void *nc, const void *mi) {
    t3_v2 st = o_walkdir(nc, mi);                // stock first (ldp s0,s1,[nc,#0xa0] or the IFix wrapper)
    if (g_t3_kill || !nc || !g_t3_main_tid || gettid() != g_t3_main_tid) return st;
    if (st.x * st.x + st.y * st.y < 1e-6f) return st;     // idle/dead status: stock (0,0)
    uintptr_t nat = T3_RD(uintptr_t, nc, UO_CACHED);       // nc: live argument (callers cbz it)
    if (!nat) return st;
    for (int i = 0; i < T3_MAX; i++) {
        t3_bot_t *e = &g_t3_bots[i];
        if (!e->ai || e->nc != nc) continue;
        if (e->nc_native != nat || !T3_RD(uint8_t, nc, NC_ISAI)) return st;
        if (T3_IS_STALE(e->validated_frame, 30) || T3_IS_STALE(e->wd_frame, 2) || !e->wd_has) return st;
        if (g_t3_now - e->touched_t > 1.0f || g_t3_now < e->touched_t) return st;
        if (e->wd_reads >= 8) return st;           // no H_TICK sample since 8 reads: clocks may be frozen (review N2)
        e->wd_reads++;
        g_st_walk_own++;
        return e->wd_out;
    }
    return st;
}

// ================================================================================================
// Install (two-phase, all-or-nothing). 1 installed, 0 not ready (retry), -1 terminal.
// ================================================================================================
typedef struct { const char *name; uint32_t rva, expect; uint8_t enc; void *repl; void *orig; uint32_t *slot; uint32_t w0; } t3_hook_t;
static t3_hook_t g_t3_hooks[] = {
    { "AttackState::Execute",               T3_RVA_EXEC,       0xFC1D0FE8u, 0, (void *)h_exec,    (void *)&o_exec,    0, 0 },
    { "AILogic::FindHidePosition",          T3_RVA_HIDE,       0xD10283FFu, 1, (void *)h_hide,    (void *)&o_hide,    0, 0 },
    { "AILogic::FindClosetTarget",          T3_RVA_CLOSEST,    0xD102C3FFu, 1, (void *)h_closest, (void *)&o_closest, 0, 0 },
    { "NetworkCharacter::GetWalkDir",       T3_RVA_WALKDIR,    0xA9BF4FFEu, 1, (void *)h_walkdir, (void *)&o_walkdir, 0, 0 },
    { "AILogic::RandomJump (tick)",         T3_RVA_RANDJUMP,   0xFC1E0FE8u, 1, (void *)h_tick,    (void *)&o_tick,    0, 0 },
#if T3_ENABLE_HOP
    { "RemotePlayerAnimatorControl::PlayerJump", T3_RVA_PLAYERJUMP, 0xA9BE57FEu, 0, (void *)h_jump, (void *)&o_jump, 0, 0 },
#endif
};
#define T3_NHOOKS ((int)(sizeof(g_t3_hooks) / sizeof(g_t3_hooks[0])))

// Words that must read their decoded/expected value before anything is installed.
typedef struct { uint32_t rva, expect; uint8_t enc; const char *what; } t3_sentinel_t;
static const t3_sentinel_t g_t3_sentinels[] = {
    { 0x3231CFCu, 0x6DBB33EDu, 1, "AILogic::CheckObstacleWithTarget" },
    { 0x32301F4u, 0xFC1D0FEAu, 1, "AILogic::SetDestination" },
    { 0x3230318u, 0xFC1E0FE8u, 1, "AILogic::SetSpeed" },
    { 0x3230414u, 0xFC1E0FE8u, 1, "AILogic::SetAngleSpeed" },
    { 0x322F784u, 0xD10143FFu, 1, "AILogic::SetAttackState" },
    { 0x3231318u, 0xD10243FFu, 1, "AILogic::RotateToTarget" },
    { 0x322F480u, 0xF81E0FFEu, 1, "AILogic::SetTarget" },
    { 0x322E3F0u, 0xF81E0FFEu, 1, "AILogic::GetState" },
    { 0x322F4E4u, 0xF81E0FFEu, 1, "AILogic::GetTargetState" },
    { 0x32C1FD8u, 0xA9BF4FFEu, 1, "NetPlayerController::GetRemotePlayerAnimatorControl" },
    // plain helpers: a mismatch means a different build (never becomes ready; logged on timeout)
    { T3_RVA_TIME,        0xA9BF4FFEu, 0, "Time.get_time" },
    { T3_RVA_LEVELTIME,   0xA9BF4FFEu, 0, "Time.get_timeSinceLevelLoad" },
    { T3_RVA_FRAMECOUNT,  0xA9BF4FFEu, 0, "Time.get_frameCount" },
    { T3_RVA_GETTR,       0xF81E0FFEu, 0, "Component.get_transform" },
    { T3_RVA_GETPOS,      0xD100C3FFu, 0, "Transform.get_position" },
    { T3_RVA_INVDIR,      0xD10103FFu, 0, "Transform.InverseTransformDirection" },
    { T3_RVA_LINECAST,    0x6DBA33EDu, 0, "Physics.Linecast(V3,V3,int,QTI)" },
    { T3_RVA_NAVRAY,      0xD100C3FFu, 0, "NavMeshAgent.Raycast" },
    { T3_RVA_ONMESH,      0xF81E0FFEu, 0, "NavMeshAgent.get_isOnNavMesh" },
    { T3_RVA_ENABLED,     0xF81E0FFEu, 0, "Behaviour.get_enabled" },
    { T3_RVA_INSTID,      0xD100C3FFu, 0, "Object.GetInstanceID" },
    { T3_RVA_GCH_WEAK,    0xD10103FFu, 0, "il2cpp_gchandle_new_weakref" },
    { T3_RVA_GCH_GET,     0x14014C1Au, 0, "il2cpp_gchandle_get_target" },
    { T3_RVA_GCH_FREE,    0x14014C73u, 0, "il2cpp_gchandle_free" },
#if T3_ENABLE_HOP
    { T3_RVA_LOCALPOS,    0xD100C3FFu, 0, "Transform.get_localPosition" },
    { T3_RVA_SETLOCALPOS, 0xD100C3FFu, 0, "Transform.set_localPosition" },
#endif
};
#define T3_NSENT ((int)(sizeof(g_t3_sentinels) / sizeof(g_t3_sentinels[0])))

static int g_t3_install_state;                   // 0 pending, 1 installed, -1 refused
static uint32_t *g_t3_pages[8]; static size_t g_t3_page_used[8]; static int g_t3_npages;

static uint32_t *t3_slot_for(uintptr_t site) {   // 0x28-byte slot whose start is within B range of site
    long ps = sysconf(_SC_PAGESIZE);
    for (int p = 0; p < g_t3_npages; p++) {
        if (g_t3_page_used[p] + 0x28 > (size_t)ps) continue;
        uint32_t *s = (uint32_t *)((uintptr_t)g_t3_pages[p] + g_t3_page_used[p]);
        if (t3_enc_b(site, (uintptr_t)s)) { g_t3_page_used[p] += 0x28; return s; }
    }
    if (g_t3_npages >= 8) return 0;
    uint32_t *pg = (uint32_t *)alloc_exec_b_range(site);   // never unmapped
    if (!pg) return 0;
    g_t3_pages[g_t3_npages] = pg; g_t3_page_used[g_t3_npages] = 0x28; g_t3_npages++;
    return t3_enc_b(site, (uintptr_t)pg) ? pg : 0;
}

static int t3_ready(uintptr_t base) {
    uint32_t w = 0;
    for (int i = 0; i < T3_NHOOKS; i++)
        if (read_word(base + g_t3_hooks[i].rva, &w) != 0 || w != g_t3_hooks[i].expect) return 0;
    for (int i = 0; i < T3_NSENT; i++)
        if (read_word(base + g_t3_sentinels[i].rva, &w) != 0 || w != g_t3_sentinels[i].expect) return 0;
    return 1;
}

static int install_ai_hooks(uintptr_t base) {
    if (g_t3_install_state) return g_t3_install_state;
    if (access(T3_MARKER, F_OK) == 0) { LOGW("t3: disabled by marker %s; nothing installed", T3_MARKER); return g_t3_install_state = -1; }
    if (!t3_ready(base)) return 0;
    {   // klass learning and every alive/table check read through process_vm_readv; without it, refuse the group
        uint64_t probe = 0x5A5A5A5A5A5A5A5AULL, got = 0;   // (review F4: read_word has a maps fallback, we do not)
        if (t3_safe_read((uintptr_t)&probe, &got, 8) != 0 || got != probe) {
            LOGW("t3: process_vm_readv unavailable; group refused"); return g_t3_install_state = -1;
        }
    }
    g_t3_base = base;
    g_t3_rng ^= (uint32_t)base ^ (uint32_t)getpid();
    // ---- Phase A: build every slot; touch no site.
    for (int i = 0; i < T3_NHOOKS; i++) {
        t3_hook_t *h = &g_t3_hooks[i];
        uintptr_t site = base + h->rva;
        if (read_word(site, &h->w0) != 0 || h->w0 != h->expect) return 0;   // raced: retry next tick
        if (t3_pc_relative(h->w0)) { LOGW("t3: %s first word %08x is PC-relative; group refused", h->name, h->w0); return g_t3_install_state = -1; }
        uint32_t *s = t3_slot_for(site);
        if (!s) { LOGW("t3: %s no slot within branch range; group refused", h->name); return g_t3_install_state = -1; }
        uintptr_t fn = (uintptr_t)h->repl, back = site + 4, orig = (uintptr_t)&s[4];
        s[0] = 0x58000050u; s[1] = 0xD61F0200u; memcpy(&s[2], &fn, 8);                 // ldr x16,#8 ; br x16 ; .quad fn
        s[4] = h->w0; s[5] = 0x58000070u; s[6] = 0xD61F0200u; s[7] = 0xD503201Fu;      // orig: w0 ; ldr x16,#0xC ; br ; nop
        memcpy(&s[8], &back, 8);                                                         // .quad site+4
        __builtin___clear_cache((char *)s, (char *)&s[10]);
        memcpy(h->orig, &orig, sizeof(orig));    // publish the trampoline before any site goes live
        h->slot = s;
    }
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
    // ---- Phase B0: make every site page writable by rewriting its own word (no behaviour change).
    for (int i = 0; i < T3_NHOOKS; i++) {
        int rc = write_word(base + g_t3_hooks[i].rva, g_t3_hooks[i].w0);
        if (rc != 0) { LOGW("t3: %s mprotect failed (errno=%d); group refused, nothing changed", g_t3_hooks[i].name, -rc); return g_t3_install_state = -1; }
    }
    // ---- Phase B: flip the sites; roll back on a (should-be-impossible) failure.
    for (int i = 0; i < T3_NHOOKS; i++) {
        t3_hook_t *h = &g_t3_hooks[i];
        uintptr_t site = base + h->rva;
        int rc = write_word(site, t3_enc_b(site, (uintptr_t)h->slot));
        if (rc != 0) {
            LOGW("t3: %s site write failed (errno=%d); rolling back %d hook(s)", h->name, -rc, i);
            for (int j = 0; j < i; j++) write_word(base + g_t3_hooks[j].rva, g_t3_hooks[j].w0);
            return g_t3_install_state = -1;
        }
    }
    for (int i = 0; i < T3_NHOOKS; i++) {
        uint32_t w = 0; t3_hook_t *h = &g_t3_hooks[i];
        read_word(base + h->rva, &w);
        LOGI("t3: hooked %s @%p rva=%#x was %08x now %08x slot %p orig %p", h->name, (void *)(base + h->rva), h->rva,
             h->w0, w, (void *)h->slot, (void *)&h->slot[4]);
    }
    LOGI("t3: %d hooks installed (hop=%d); kill marker %s", T3_NHOOKS, T3_ENABLE_HOP, T3_MARKER);
    return g_t3_install_state = 1;
}
static void t3_log_pending(uintptr_t base) {     // gate_thread timeout: say which words never matched
    uint32_t w = 0;
    for (int i = 0; i < T3_NHOOKS; i++) {
        int r = read_word(base + g_t3_hooks[i].rva, &w);
        if (r != 0 || w != g_t3_hooks[i].expect)
            LOGW("t3: NOT installed: %s rva=%#x word %08x expected %08x%s", g_t3_hooks[i].name, g_t3_hooks[i].rva, r ? 0 : w,
                 g_t3_hooks[i].expect, r ? " (unreadable)" : "");
    }
    for (int i = 0; i < T3_NSENT; i++) {
        int r = read_word(base + g_t3_sentinels[i].rva, &w);
        if (r != 0 || w != g_t3_sentinels[i].expect)
            LOGW("t3: NOT installed: sentinel %s rva=%#x word %08x expected %08x enc=%d", g_t3_sentinels[i].what,
                 g_t3_sentinels[i].rva, r ? 0 : w, g_t3_sentinels[i].expect, g_t3_sentinels[i].enc);
    }
}

// ================================================================================================
// Tier 1 + 2 word patches (corrected): verifier-dropped 0x4140FA0 and 0x32307D4 are NOT here.
// Independent of the Tier 3 group (each word is expect-checked and applied on its own).
// ================================================================================================
typedef struct { const char *name; uint32_t rva, expect, word; uint8_t enc; } t3_word_t;
static const t3_word_t AI_WORD_PATCHES[] = {
    // Tier 1
    { "AI spread 0.8 -> 3.0 deg",                     0x387F1D4u, 0xBD431503u, 0x1E211003u, 0 },
    { "RotateToTarget min 6 -> 3",                    0x4140FC4u, 0x1E231000u, 0x1E211000u, 0 },
    { "RotateToTarget max 12 -> 6",                   0x4140FC8u, 0x1E251001u, 0x1E231001u, 0 },
    { "CheckEnemy <15 m needs LOS",                   0x3231A14u, 0x5400148Du, 0xD503201Fu, 1 },
    { "CheckEnemy 15-40 m needs LOS",                 0x3231C7Cu, 0x54FFECECu, 0x17FFFF67u, 1 },
    { "CheckEnemy 360 radius 15 -> 10 m",             0x32319F4u, 0x1E25D001u, 0x1E249001u, 1 },
    { "FindClosetTarget chase +7 -> +3",              0x322E700u, 0x11001E88u, 0x11000E88u, 1 },
    { "reload pause 30% -> 60%",                      0x322F940u, 0x7100081Fu, 0x7100141Fu, 1 },
    { "burst first 4 bots 5.0 -> 2.5",                0x322C060u, 0x1E229000u, 0x1E209000u, 1 },
    { "burst bots 5+ 4.0 -> 2.0",                     0x322C064u, 0x1E221001u, 0x1E201001u, 1 },
    { "isOptimize 1/5 Update (RandomJump = T3 tick)", 0x322E150u, 0x39420668u, 0x52800028u, 1 },
    { "isOptimize 2/5 PickAndRoll low-HP hide",       0x322FDE0u, 0x39420668u, 0x52800028u, 1 },
#if T3_INCLUDE_SEARCH_BACKPEDAL
    { "isOptimize 3/5 Search backpedal",              0x4140D80u, 0x39420668u, 0x52800028u, 0 },
#endif
    { "isOptimize 4/5 blocked LOS -> Warning 80%",    0x4141040u, 0x39420668u, 0x52800028u, 0 },
    { "isOptimize 5/5 Warning dwell 2-4 s",           0x41411C4u, 0x39420668u, 0x52800028u, 0 },
    { "NOP bl CheckStopWalk",                         0x322E15Cu, 0x94000009u, 0xD503201Fu, 1 },
    // Tier 2
    { "PickAndRoll probe left/right only",            0x322FFECu, 0x710012FFu, 0x71000AFFu, 1 },
    { "PickAndRoll strafe threshold 4 -> 8",          0x322FDE8u, 0x52800096u, 0x52800116u, 1 },
    { "PickAndRoll strafe leg 1.5 -> 3.0 m",          0x322FF98u, 0x1E2F1005u, 0x1E211005u, 1 },
    { "PickAndRoll SphereCast 1.0 -> 2.5",            0x322FF30u, 0x1E2E1007u, 0x1E209007u, 1 },
    { "PickAndRoll strafe speed min 5.5 -> 3.5",      0x3230110u, 0x1E22D000u, 0x1E219000u, 1 },
    { "PickAndRoll strafe speed max 6.5 -> 4.5",      0x3230114u, 0x1E235001u, 0x1E225001u, 1 },
    { "AttackState delay 0.2 -> 0.6125 (ctor)",       0x4140B74u, 0x72A7C988u, 0x72A7E388u, 0 },
    { "AttackState delay (Search->Attack)",           0x4140E68u, 0x72A7C988u, 0x72A7E388u, 0 },
    { "AttackState delay (Warning->Attack)",          0x4141240u, 0x72A7C988u, 0x72A7E388u, 0 },
    { "fireTime +0.5 -> +1.0",                        0x322F8E0u, 0x1E2C1001u, 0x1E2E1001u, 1 },
    { "blocked LOS -> Warning 100%",                  0x4141044u, 0x52800109u, 0x52800149u, 0 },
    { "Warnning side-step 30% -> 50%",                0x32305FCu, 0x7100081Fu, 0x7100101Fu, 1 },
    { "Warnning hide 20% -> 10%",                     0x3230604u, 0x7100101Fu, 0x7100141Fu, 1 },
    { "OnDamaged while firing: retaliate",            0x3230D54u, 0x36000080u, 0xD503201Fu, 1 },
#if T3_FFA_DAMAGE
    // free-for-all: ldr s1,[x9,#0x2dc] (1.3, rodata 0x12642DC) -> fmov s1,#1.0; fcsel s1,s1,s2,eq at 0x387F810
    { "same-team bot damage 1.3 -> 1.0",              0x387F7FCu, 0xBD42DD21u, 0x1E2E1001u, 0 },
#endif
};
#define T3_NWORDS ((int)(sizeof(AI_WORD_PATCHES) / sizeof(AI_WORD_PATCHES[0])))
static uint8_t g_t3_word_done[T3_NWORDS];
// Returns the number of words still pending (0 = all applied or failed). Call every gate tick until 0.
static int apply_ai_word_patches(uintptr_t base) {
    int left = 0;
    for (int i = 0; i < T3_NWORDS; i++) {
        if (g_t3_word_done[i]) continue;
        const t3_word_t *p = &AI_WORD_PATCHES[i];
        uint32_t w = 0;
        if (read_word(base + p->rva, &w) != 0 || w != p->expect) { left++; continue; }
        int rc = write_word(base + p->rva, p->word);
        if (rc == 0) LOGI("ai: %s @rva %#x %08x -> %08x", p->name, p->rva, w, p->word);
        else LOGW("ai: %s @rva %#x FAILED (errno=%d)", p->name, p->rva, -rc);
        g_t3_word_done[i] = 1;
    }
    return left;
}
static void ai_words_log_pending(uintptr_t base) {
    for (int i = 0; i < T3_NWORDS; i++) {
        if (g_t3_word_done[i]) continue;
        uint32_t w = 0; int r = read_word(base + AI_WORD_PATCHES[i].rva, &w);
        LOGW("ai: NOT applied: %s rva=%#x word %08x expected %08x enc=%d", AI_WORD_PATCHES[i].name,
             AI_WORD_PATCHES[i].rva, r ? 0 : w, AI_WORD_PATCHES[i].expect, AI_WORD_PATCHES[i].enc);
    }
}
