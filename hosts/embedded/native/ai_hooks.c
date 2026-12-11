// ai_hooks.c -- Tier 3 "bots behave more like players" (embMATCH6, embMATCH7 "Bots v2");
// #included by boot.c. Platform-free math and the profile table live in ai_pure.h (also compiled by the host
// self-test ai_selftest.c).
//
// A fragment meant to be #included into hosts/embedded/native/boot.c AFTER its helpers: read_word, write_word,
// safe_read, trace_word_pc_relative, slab_alloc (the shared hook-slot slab), cnr_encode_branch (stub.h) and the
// LOGI/LOGW macros. Everything it defines itself has a t3_ / T3_ prefix, so it cannot clash with boot.c. All RVAs
// are for com.joydo.minestrikenew 18.6.0 arm64 and were checked in the decoded image recon_libil2cpp.so (file
// offset = rva - 0x4000) with capstone.
//
// What it does (all on the Unity main thread, inside AILogic.Update on the master client):
//   H_EXEC   AttackState::Execute(AILogic)      0x4140ECC  plain  peek state machine + last-seen recorder
//   H_HIDE   AILogic::FindHidePosition()        0x322F070  enc    LOS-aware cover (cnr_find_cover)
//   H_CLOSE  AILogic::FindClosetTarget(Int32)   0x322E5A8  enc    last-known-position search
//   H_WALK   NetworkCharacter::GetWalkDir()     0x32A7240  enc    strafe/backpedal/idle legs (no Unity calls)
//   H_TICK   AILogic::RandomJump()              0x322E270  enc    per-frame AILogic-side tick: table upkeep and
//                                                                 walk-direction sampling (+ optional hop)
//   H_JUMP   RemotePlayerAnimatorControl::PlayerJump() 0x4142594 plain  ONLY with T3_ENABLE_HOP (default off)
//   --- group "b2" (embMATCH7; installed only after core, own sentinels, marker files/cnr_no_b2) ---
//   H_ROT    AILogic::RotateToTarget(Single)    0x3231318  enc    turn_mul pass-through; own yaw lerp while hidden
//   H_CHK    AILogic::CheckEnemy(Single)        0x32317F4  enc    per-bot FOV (angle argument)
//   --- group "b1" (no hooks; one sentinel): one-shot `t3: record10=` breadcrumb via GetAvatarRecord(10) ---
//   --- group "b3" (awareness; marker files/cnr_no_b3) ---
//   H_DMG    AILogic::OnDamaged(DamageEventArgs) 0x3230A58 enc    attacker memory (fuzzed) + last-seen update
//   H_SHOT   WeaponShoot::TriggerSpecialSound()  0x38787F0 plain  heard shots (deduped per weapon and frame)
//            WeaponShoot::TriggerSound()         0x3878904 plain  (same event; the game skips it when the first returns 1)
//            consumption in H_TICK: a Search bot turns to a fresh heard/hurt event after 0.2-0.5 s
//   --- group "b5" (no hooks; tactics in pk_pre; needs b3; marker files/cnr_no_b5) ---
//            target re-pick (Linecast budget), reload rush, low-HP retreat
//
// Install groups: "core" = the five embMATCH6 hooks and their sentinels (unchanged). Every other group is installed
// only after core succeeded, two-phase with its own sentinels; a group that cannot install logs
// "t3: group <name> NOT installed: ..." and leaves core alone. The kill switch (3 anomalies or files/cnr_no_t3) is
// global: every hook of every group forwards to stock once it is set.
//
// Hook shape (generic, full replacement): the site's first word becomes `b slot`; the slot is
//   +00 ldr x16,#8 ; +04 br x16 ; +08 .quad C_fn          (no link: x0-x7, s0-s7, x8, x30 reach C unchanged)
//   +10 <displaced decoded first word> ; +14 ldr x16,#0xC ; +18 br x16 ; +1C nop ; +20 .quad site+4   (= original)
// Only x16 (IP0) is clobbered. C functions have the exact il2cpp prototype and return straight to the caller.

#include <math.h>
#include <stdint.h>
#include <string.h>
#include "ai_pure.h"
#include <unistd.h>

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
#define T3_MARKER_B2 "/data/data/com.joydo.minestrikenew/files/cnr_no_b2" // exists => group b2 off (install + runtime)
#define T3_MARKER_B3 "/data/data/com.joydo.minestrikenew/files/cnr_no_b3" // exists => group b3 off (install + runtime)
#define T3_MARKER_B5 "/data/data/com.joydo.minestrikenew/files/cnr_no_b5" // exists => group b5 off (install + runtime)
#define T3_MARKER_HNS "/data/data/com.joydo.minestrikenew/files/" CNR_MARKER_NO_HNS   // exists => hide and seek W0 + W1 off

// ================================================================================================
// Types, RVAs, layout
// ================================================================================================
typedef struct { t3_v3 pos, normal; float dist; int32_t mask, hit; } t3_navhit;   // NavMeshHit.cs, 0x24
_Static_assert(sizeof(t3_navhit) == 0x24, "NavMeshHit layout");

// hooked methods
#define T3_RVA_EXEC        0x4140ECCu   // AttackState::Execute(AILogic)        FC1D0FE8 str d8,[sp,#-0x30]!
#define T3_RVA_HIDE        0x322F070u   // AILogic::FindHidePosition()          D10283FF sub sp,sp,#0xa0
#define T3_RVA_CLOSEST     0x322E5A8u   // AILogic::FindClosetTarget(Int32)     D102C3FF sub sp,sp,#0xb0
#define T3_RVA_WALKDIR     0x32A7240u   // NetworkCharacter::GetWalkDir()       A9BF4FFE stp x30,x19,[sp,#-0x10]!
#define T3_RVA_RANDJUMP    0x322E270u   // AILogic::RandomJump()                FC1E0FE8 str d8,[sp,#-0x20]!
#define T3_RVA_PLAYERJUMP  0x4142594u   // RemotePlayerAnimatorControl::PlayerJump() A9BE57FE stp x30,x21,[sp,#-0x20]!
#define T3_RVA_ROT         0x3231318u   // AILogic::RotateToTarget(Single)      D10243FF sub sp,sp,#0x90   (group b2)
#define T3_RVA_CHKENEMY    0x32317F4u   // AILogic::CheckEnemy(Single) : bool   D10303FF sub sp,sp,#0xc0   (group b2)
#define T3_RVA_ONDMG       0x3230A58u   // AILogic::OnDamaged(DamageEventArgs)  F81C0FFD str x29,[sp,#-0x40]!  (group b3)
#define T3_RVA_SPSND       0x38787F0u   // WeaponShoot::TriggerSpecialSound() : bool  F81E0FFE str x30,[sp,#-0x20]!  (b3)
#define T3_RVA_SND         0x3878904u   // WeaponShoot::TriggerSound()          A9BE57FE stp x30,x21,[sp,#-0x20]!  (b3)
// return addresses of the melee callers (BL+4): a knife swing is not a gunshot. TriggerSpecialSound is called at
// 0x387BE74 (MeleeOneShot) / 0x387C09C (RemoteMeleeOneShot), TriggerSound at 0x387BE80 / 0x387C0A8.
#define T3_RA_SPSND_MELEE  0x387BE78u
#define T3_RA_SPSND_RMELEE 0x387C0A0u
#define T3_RA_SND_MELEE    0x387BE84u
#define T3_RA_SND_RMELEE   0x387C0ACu
// grenade throws are not gunshots either: TriggerSound at 0x387FE0C (GrenadeOneShot) / 0x38800E0 (RemoteGrenadeOneShot)
#define T3_RA_SND_GREN     0x387FE10u
#define T3_RA_SND_RGREN    0x38800E4u
#define T3_RVA_GETHP       0x32A735Cu   // NetworkCharacter::GetHP() : Int32 (bots: +0x68; local human: PlayerLogic.curHp) (b5)
#define T3_RVA_GETMAXHP    0x32A75B0u   // NetworkCharacter::GetMaxHP() : Int32 (bots: 100)                              (b5)
// game helpers in the HTProtect range (called from C; decode sentinels)
#define T3_RVA_CHECKOBST   0x3231CFCu   // AILogic::CheckObstacleWithTarget() : bool (1 = blocked)   6DBB33ED
#define T3_RVA_SETDEST     0x32301F4u   // AILogic::SetDestination(Vector3)                          FC1D0FEA
#define T3_RVA_SETSPEED    0x3230318u   // AILogic::SetSpeed(Single)                                 FC1E0FE8
#define T3_RVA_SETANGLE    0x3230414u   // AILogic::SetAngleSpeed(Single)                            FC1E0FE8
#define T3_RVA_SETATTACK   0x322F784u   // AILogic::SetAttackState(Boolean)                          D10143FF
#define T3_RVA_SETTARGET   0x322F480u   // AILogic::SetTarget(NetworkCharacter) (write barrier; never store +0x48) F81E0FFE
#define T3_RVA_AVREC       0x33BE480u   // NewUserDataPrefs::GetAvatarRecord(UInt32) : UInt32 (static) F81E0FFE (group b1)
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
#define T3_RVA_GOT_USERPREFS 0x72F0858u // .got -> slot -> Il2CppClass* NewUserDataPrefs (GetAvatarRecord 0x33BE4E8/EC)
#define T3_RVA_DELTATIME   0x6CCE220u   // Time.get_deltaTime (what stock RotateToTarget multiplies, 0x323153C)
#define T3_RVA_GETROT      0x6CE6E30u   // Transform.get_rotation : Quaternion in s0..s3 (0x6CE6E70/74)
#define T3_RVA_SETROT      0x6CE6EB8u   // Transform.set_rotation(Quaternion s0..s3) (0x6CE6ED0/D4)
#define T3_RVA_RET_PICKROLL 0x3230008u  // return address of PickAndRoll's BL FindHidePosition (0x3230004)

// object layout (cpp2il DiffableCs, confirmed in code; see the plan)
#define UO_CACHED    0x10   // UnityEngine.Object.m_CachedPtr
#define AI_NPC       0x20   // AILogic.mNetPlayerController
_Static_assert(AI_NPC == T3_AI_NPC_OFF, "ai_pure.h tick guard offset");
#define AI_NC        0x28   // AILogic.mNetworkCharacter
#define AI_AGENT     0x38   // AILogic.mNavMeshAgent
#define AI_STATE     0x40   // AILogic.mAIState
#define AI_TARGET    0x48   // AILogic.mTarget (NetworkCharacter)
#define AI_ENEMIES   0x30   // AILogic.mEnemyNetworkCharacter (List<NC>: items +0x10, size +0x18; ldr at 0x32318BC)
#define AI_ENEMYL    0x50   // AILogic.enemyLayer (LOS mask = ~enemyLayer, mvn at 0x3231E78)
#define AI_RELOADING 0x69   // AILogic.isReloading
#define AI_BURST     0x70   // AILogic burst duration (private float; stores only in SetFireParam 0x322C050/0x322C08C)
#define AI_RELOADT   0x74   // AILogic reload pause (Invoke(DeactiveReloadState, +0x74) at 0x322F9BC)
#define ST_NEXTTIME  0x14   // AttackState.nextTime (AIState.isPatrol is +0x10: AttackState is NOT a Unity object)
#define ST_DELAY     0x18   // AttackState.delay (ldp s2,s1,[x20,#0x14] at 0x4140F80; re-arm 0x41410A8)
#define NC_PSM       0x58   // NetworkCharacter.mPlayerStateManager (ldr at 0x32A5444)
#define NC_HP        0x68   // NetworkCharacter.mHp
#define NC_ISAI      0x88   // NetworkCharacter.isAIplayer
#define NC_STATUS    0x98   // NetworkCharacter._playerStatus (1 idle, 2 walk, 3 dead)
#define NC_WALKDIR   0xA0   // NetworkCharacter.walkDir
#define NC_PID       0xCC   // NetworkCharacter.playerId (ldr at 0x32A7470)
#define PSM_FIRE     0x28   // PlayerStateManager._FireStatus (get_mFireStatus 0x326EF3C); 3 = reload (0x3836770)
#define WS_HPC       0x18   // WeaponShoot.mHandheldPropCtrl (ldr at 0x3878850)
#define HPC_NC       0x60   // HandheldPropControl.mNetworkCharacter (GetBulletTeam, remote branch, 0x3879934)
#define WS_FIREPT    0x40   // WeaponShoot.firePoint (ldr at 0x387F0FC)
#define WS_ISAI      0x98   // WeaponShoot.isAIPlayer (ldrb at 0x387F1B8)
#define SS_NEXTTIME  0x14   // SearchState.nextTime (ldp s8,s1,[x20,#0x14] at 0x4140BE8; delay +0x18). Not written since review
                            // ldr-behav:R1; the b3 sentinel on 0x4140BE8 stays as a SearchState layout pin
#define DEA_ID       0x04   // DamageEventArgs.Id (attacker playerId; ldr at 0x3230B5C)
#define DEA_DMG      0x08   // DamageEventArgs.Damage (ldr at 0x3230C38)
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
typedef t3_q     (*t3_fn_getq)(void *tr, const void *mi);
typedef void     (*t3_fn_setq)(void *tr, t3_q q, const void *mi);
typedef uint32_t (*t3_fn_avrec)(uint32_t key, const void *mi);   // static: no `this`
// hooked prototypes (originals are reached ONLY through these trampolines, never base+rva)
typedef void  (*t3_fn_exec)(void *self, void *ai, const void *mi);
typedef t3_v3 (*t3_fn_hide)(void *ai, const void *mi);
typedef t3_v3 (*t3_fn_closest)(void *ai, int32_t addtive, const void *mi);
typedef t3_v2 (*t3_fn_walkdir)(void *nc, const void *mi);
typedef void  (*t3_fn_vv)(void *self, const void *mi);
typedef void     (*t3_fn_rot)(void *ai, float speed, const void *mi);
typedef uint32_t (*t3_fn_chk)(void *ai, float angle, const void *mi);   // bool in w0 bit 0 (callers: tbz w0,#0); passed raw
typedef void     (*t3_fn_dmg)(void *ai, const uint8_t *args, const void *mi);   // DamageEventArgs by reference (caller copy)
typedef uint32_t (*t3_fn_snd)(void *ws, const void *mi);   // TriggerSpecialSound bool (tbnz w0,#0) / TriggerSound void
typedef void     (*t3_fn_settgt)(void *ai, void *nc, const void *mi);

static uintptr_t g_t3_base;
#define T3C(T, rva) ((T)(g_t3_base + (rva)))

static t3_fn_exec    o_exec;
static t3_fn_hide    o_hide;
static t3_fn_closest o_closest;
static t3_fn_walkdir o_walkdir;
static t3_fn_vv      o_tick;
static t3_fn_rot     o_rot;
static t3_fn_chk     o_chk;
static t3_fn_dmg     o_dmg;
static t3_fn_snd     o_spsnd, o_snd;
#if T3_ENABLE_HOP
static t3_fn_vv      o_jump;
#endif

// ================================================================================================
// Small utilities
// ================================================================================================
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
// ================================================================================================
// Kill switch, thread guard, klass checks
// ================================================================================================
static volatile int g_t3_kill;                   // 1 => every hook forwards to the original (hooks stay in place)
static volatile int g_t3_anoms;
static volatile int g_t3_b2;                     // group b2 installed and not disabled: profiles, H_ROT, H_CHK active
static volatile int g_t3_b1;                     // group b1 installed: the record10 breadcrumb may call GetAvatarRecord
static volatile int g_t3_b3;                     // group b3 installed and not disabled: H_DMG / H_SHOT / consumption
static volatile int g_t3_b5;                     // group b5 live (installed only after b3; also needs g_t3_b3 at run time)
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
static t3_klass_t K_SEARCH  = { "", "SearchState", 0 };             // global namespace (B3 consumption)
static t3_klass_t K_PSM     = { "Game.PL", "PlayerStateManager", 0 }; // B5 reload rush (human target)
static int t3_str_eq(uintptr_t p, const char *s) {
    char buf[40]; size_t n = strlen(s) + 1;
    if (n > sizeof(buf) || safe_read(p, buf, n)) return 0;
    return memcmp(buf, s, n) == 0;
}
static int t3_is(void *obj, t3_klass_t *k) {     // Il2CppObject.klass +0; Il2CppClass name +0x10, namespaze +0x18
    if (!obj || ((uintptr_t)obj & 7)) return 0;
    uintptr_t kl = T3_RD(uintptr_t, obj, 0);
    if (k->klass) return kl == k->klass;
    uintptr_t np = 0, nsp = 0;
    if (safe_read(kl + 0x10, &np, 8) || safe_read(kl + 0x18, &nsp, 8)) return 0;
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
    uint8_t prof_ix;                 // T3_PROFS index, assigned at insert (applied only while g_t3_b2)
    int32_t last_hp, hp_peak;        // hp_peak: highest HP seen (rusher no-duck threshold)
    int32_t pk_frame;                // frame pk_pre last ran for this bot with a live target (H_ROT hidden test)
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
    // B3 awareness: attacker memory (H_DMG), heard shot (H_SHOT), pending reaction (H_TICK), enemy-list cache
    float hurt_t, heard_t, dmg_t;    // dmg_t: last time this bot lost hp (H_DMG or pk_pre)
    void *hurt_by, *heard_by;        // NetworkCharacter pointers: compared only, dereferenced after klass/alive checks
    t3_v3 hurt_pos, heard_pos;
    t3_v3 hurt_src, heard_src;       // unfuzzed source of the current episode (hysteresis: same place keeps the point)
    float hurt_pt_t, heard_pt_t;     // when the episode's point was last (re)set: what consumption compares to aw_used_t
    float heard_d;                   // bot -> shot distance of the current heard episode
    float aw_next, aw_due, aw_used_t, aw_react_t; t3_v3 aw_pos; void *aw_by; uint8_t aw_hurt;
    void *unconf_tgt;                // target given by hearing/damage and not yet seen (compare only): H_CLOSE never goes live
    void *en[AW_EN_MAX]; void *en_human; float en_t; uint8_t en_n;
    // B5 tactics
    float repick_next, rush_until, rush_t0, rush_poll; uint8_t rush_seen, retreat, rt_fresh;
    // B2 burst / pause: the values found before our first write (given back once when b2 goes off at runtime)
    float fire_burst0, fire_reload0, fire_burst_w, fire_reload_w; uint8_t fire_saved;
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
static double   g_st_pht[PH_N];          // B1: seconds spent in each phase (summed per pk_pre frame)
static uint32_t g_st_rot, g_st_rot_own, g_st_chk, g_st_chk_own;          // B2
static uint32_t g_st_dmg, g_st_heard, g_st_repick, g_st_rush, g_st_retreat;   // B3: memories / reactions; B5
static uint32_t g_st_heard_rec, g_st_shot, g_st_dmg_calls;                   // B3: bot-hearings, shot events, OnDamaged calls
static int      g_t3_lc_budget;          // B5 re-pick Linecasts left this frame
static uint32_t g_t3_prof_ctr;           // inserts since the last level reload (profile pattern position)
static int      g_t3_rec10_pending = 1;  // B1 breadcrumb: read GetAvatarRecord(10) once per level
static int32_t  g_t3_rec10_tries;
#define T3_IS_STALE(fr, lim) ((uint32_t)g_t3_frame - (uint32_t)(fr) > (uint32_t)(lim))   // also true if frame went backwards

static void t3_free(t3_bot_t *e) {
    if (e->gch) T3C(t3_fn_gfree, T3_RVA_GCH_FREE)(e->gch);   // free(0) is a no-op (0x2C47E94..A0) but skip anyway
    memset(e, 0, sizeof(*e));
}
static void t3_flush(const char *why) {          // only caller: level reload (t3_frame_begin)
    int n = 0;
    for (int i = 0; i < T3_MAX; i++) if (g_t3_bots[i].ai) { t3_free(&g_t3_bots[i]); n++; }
    if (n) LOGI("t3: table flushed (%s), %d entries", why, n);
    g_t3_prof_ctr = 0;                           // profile pattern restarts per level
    g_t3_rec10_pending = 1; g_t3_rec10_tries = 0;
}
static void t3_log_stats(void) {                 // one line, < ~400 chars
    int n = 0, pf[T3_NPROF] = { 0 };
    for (int i = 0; i < T3_MAX; i++) if (g_t3_bots[i].ai) { n++; if (g_t3_bots[i].prof_ix < T3_NPROF) pf[g_t3_bots[i].prof_ix]++; }
    // dmg=memories/OnDamaged calls, heard=Search reactions/bot-hearings, shot=shot events (deduped); g=b2/b3/b5 live
    LOGI("t3: stats f=%d bots=%d exec=%u sm=%u hide=%u/%u close=%u/%u walk=%u tick=%u cover=%u hit=%u lc=%u "
         "ph R/E/D/H/P=%u/%u/%u/%u/%u pht=%.0f/%.0f/%.0f/%.0f/%.0f rot=%u/%u chk=%u/%u dmg=%u/%u heard=%u/%u shot=%u "
         "repick=%u rush=%u retreat=%u pf=%d/%d/%d/%d g=%d%d%d kill=%d", (int)g_t3_frame, n, g_st_exec,
         g_st_exec_sm, g_st_hide_own, g_st_hide, g_st_close_own, g_st_close, g_st_walk_own, g_st_tick, g_st_cover_calls,
         g_st_cover_hits, g_st_cover_lc, g_st_ph[PH_REACT], g_st_ph[PH_ENGAGE], g_st_ph[PH_DUCK], g_st_ph[PH_HOLD],
         g_st_ph[PH_PEEK], g_st_pht[PH_REACT], g_st_pht[PH_ENGAGE], g_st_pht[PH_DUCK], g_st_pht[PH_HOLD],
         g_st_pht[PH_PEEK], g_st_rot_own, g_st_rot, g_st_chk_own, g_st_chk, g_st_dmg, g_st_dmg_calls, g_st_heard,
         g_st_heard_rec, g_st_shot, g_st_repick, g_st_rush, g_st_retreat, pf[T3_PROF_RUSH], pf[T3_PROF_ANCHOR],
         pf[T3_PROF_SNIPER], pf[T3_PROF_AVG], g_t3_b2, g_t3_b3, g_t3_b5, g_t3_kill);
}
static void t3_groups_runtime_markers(void);     // install section: per-group marker files (every 300 frames)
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
    g_t3_lc_budget = RP_LC_BUDGET;
    g_t3_nframes++;
    if ((g_t3_nframes % 300) == 0) {
        if (access(T3_MARKER, F_OK) == 0) t3_kill_now("marker file");
        t3_groups_runtime_markers();
    }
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
// reinsert: the same ai failed validation -> profile by instance id (stable for that object), else the next
// slot of the per-level pattern.
static int t3_insert(t3_bot_t *e, void *ai, int reinsert) {   // ai: klass-checked, alive, passed in by the game
    uint32_t h = T3C(t3_fn_gnew, T3_RVA_GCH_WEAK)(ai, 0);
    if (!h) return 0;                            // do not track
    memset(e, 0, sizeof(*e));
    e->ai = ai; e->gch = h;
    e->ai_native = T3_RD(uintptr_t, ai, UO_CACHED);
    e->inst_id = T3C(t3_fn_iid, T3_RVA_INSTID)(ai, 0);
    int pi = reinsert ? t3_prof_pick_hash(e->inst_id) : t3_prof_pick_seq(g_t3_prof_ctr++);
    e->prof_ix = (uint8_t)(pi >= 0 && pi < T3_NPROF ? pi : T3_PROF_AVG);
    LOGI("t3: profile %s -> bot %d%s%s", T3_PROFS[e->prof_ix].name, (int)e->inst_id, reinsert ? " (re-insert)" : "",
         g_t3_b2 ? "" : " (b2 off: average applied)");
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
                if (!t3_insert(e, ai, 1)) return 0;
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
    if (!freeslot || !t3_insert(freeslot, ai, 0)) return 0;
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
    if (!slotp || safe_read(slotp, &k, 8)) return 0;
    if (!k || (k & 7) || k < 0x10000) return 0;  // odd = unresolved metadata token (0x20013C8F at rest)
    if (k != g_t3_netlogic_klass) {
        uintptr_t np = 0, nsp = 0;
        if (safe_read(k + 0x10, &np, 8) || safe_read(k + 0x18, &nsp, 8)) return 0;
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
// PK_ENGAGE_*, PK_HOLD_MIN/MAX, PK_REACT_MIN/MAX/CAP, PK_PEEK_JIT and PK_FORCE_TICK live in ai_pure.h (they are the
// "average" profile row); the per-bot values come from t3_prof(e).
#define PK_HOLD_CAP   3.5f
#define PK_REACT_WIN  1.5f
#define PK_DUCK_TMO   2.5f
#define PK_PEEK_TMO   2.5f
#define PK_LOS_DT     0.10f
#define PK_MOVE_DT    0.20f
#define PK_STALE_DT   0.50f
#define PK_SUPPRESS   3600.f
static int32_t g_busy_exec = INT32_MIN, g_busy_hide = INT32_MIN, g_busy_close = INT32_MIN, g_busy_tick = INT32_MIN,
               g_busy_rot = INT32_MIN, g_busy_chk = INT32_MIN, g_busy_dmg = INT32_MIN, g_busy_shot = INT32_MIN;
static int g_t3_once_dmg, g_t3_once_heard, g_t3_once_react, g_t3_once_rush, g_t3_once_retreat, g_t3_once_repick;

// The profile in force for e: its own while group b2 is live, else "average" (= the global B1 constants).
static const t3_prof_t *t3_prof(const t3_bot_t *e) {
    return (g_t3_b2 && !g_t3_kill && e->prof_ix < T3_NPROF) ? &T3_PROFS[e->prof_ix] : &T3_PROFS[T3_PROF_AVG];
}
static void pk_go(void *ai, t3_v3 d, float spd) {
    T3C(t3_fn_setd, T3_RVA_SETDEST)(ai, d, 0);
    T3C(t3_fn_setf, T3_RVA_SETSPEED)(ai, spd, 0);
    T3C(t3_fn_setf, T3_RVA_SETANGLE)(ai, 0.f, 0);   // stock RotateToTarget keeps the bot facing the threat
}
static void pk_phase(t3_bot_t *e, uint8_t ph) {
    e->phase = ph; e->phase_t0 = g_t3_now; e->rush_until = 0.f;   // a rush lives inside one ENGAGE only
    if (ph == PH_DUCK || ph == PH_HOLD || ph == PH_PEEK) e->rt_fresh = 0;   // B5: in the cover cycle, no "duck at once"
    if (ph < PH_N) g_st_ph[ph]++;
}
static void pk_react(t3_bot_t *e, void *ai, int fresh) {
    const t3_prof_t *pf = t3_prof(e);
    float now = g_t3_now;
    if (fresh || now - e->react_anchor > PK_REACT_WIN) e->react_anchor = now;
    float u = now + t3_rand(pf->react_min, pf->react_max), cap = e->react_anchor + pf->react_cap;
    e->t_until = u < cap ? u : cap;
    pk_phase(e, PH_REACT);
    if (!T3_RD(uint8_t, ai, AI_RELOADING)) T3C(t3_fn_setb, T3_RVA_SETATTACK)(ai, 0, 0);
}
static void pk_engage(t3_bot_t *e, void *self) {
    const t3_prof_t *pf = t3_prof(e);
    pk_phase(e, PH_ENGAGE);
    // B5 retreat: a short fight after a peek (RT_ENG_*) before the retreat duck applies again (review ldr-behav:R4)
    e->t_until = g_t3_now + (e->retreat ? t3_rand(RT_ENG_MIN, RT_ENG_MAX) : t3_rand(pf->eng_min, pf->eng_max));
    T3_RD(float, self, ST_NEXTTIME) = g_t3_now - PK_FORCE_TICK;   // one stock tick this frame
}
static void pk_hold(t3_bot_t *e, void *ai, t3_v3 me) {
    const t3_prof_t *pf = t3_prof(e);
    float far = t3_dxz(me, e->cover);
    if (far <= 1.0f) T3C(t3_fn_setf, T3_RVA_SETSPEED)(ai, 0.f, 0);   // else keep walking in (review G5)
    pk_phase(e, PH_HOLD);
    float hold = e->retreat ? t3_rand(RT_HOLD_MIN, RT_HOLD_MAX) : t3_rand(pf->hold_min, pf->hold_max);   // B5 retreat: long hold
    e->t_until = g_t3_now + hold + (far > 1.0f ? far / 4.5f : 0.f);   // PK_HOLD_CAP (RT_HOLD_CAP when retreating) bounds it
}
// B2: burst duration / reload pause (AILogic +0x70/+0x74, private floats, no write barrier). Written on the
// PH_NONE -> REACT transition, never at insert: SetFireParam runs from the <Init>d__29 coroutine and may come after the
// first Update. Only while group b2 is live; values are our own table constants (finite, 1.5..6).
// The values found there before our first write (SetFireParam's, 0x322C050 / 0x322C08C) are kept in the entry, and
// re-taken whenever the fields no longer hold what we wrote (SetFireParam ran again), so t3_fire_restore can give them
// back once when b2 goes off at runtime. The kill switch restores nothing (every hook forwards at once).
static void t3_apply_fire(t3_bot_t *e, void *ai) {
    if (!g_t3_b2 || g_t3_kill) return;
    const t3_prof_t *pf = t3_prof(e);
    float cb = T3_RD(float, ai, AI_BURST), cr = T3_RD(float, ai, AI_RELOADT);
    if (!e->fire_saved || cb != e->fire_burst_w || cr != e->fire_reload_w) {
        e->fire_saved = cb >= 0.f && cb <= 60.f && cr >= 0.f && cr <= 60.f;   // finite, sane: else never written back
        e->fire_burst0 = cb; e->fire_reload0 = cr;
    }
    if (cb != pf->burst_dur) T3_RD(float, ai, AI_BURST) = pf->burst_dur;
    if (cr != pf->reload_delay) T3_RD(float, ai, AI_RELOADT) = pf->reload_delay;
    e->fire_burst_w = pf->burst_dur; e->fire_reload_w = pf->reload_delay;
}
// b2 off at runtime (files/cnr_no_b2): put the saved burst / pause back once, only where our value is still in place.
// Called from H_TICK for a validated entry (ai is the live argument). AttackState.delay is per instance and is not
// restored: it lasts until the next AttackState (docs).
static void t3_fire_restore(t3_bot_t *e, void *ai) {
    if (!e->fire_saved || g_t3_b2 || g_t3_kill || e->ai != ai) return;
    e->fire_saved = 0;
    if (T3_RD(float, ai, AI_BURST) == e->fire_burst_w) T3_RD(float, ai, AI_BURST) = e->fire_burst0;
    if (T3_RD(float, ai, AI_RELOADT) == e->fire_reload_w) T3_RD(float, ai, AI_RELOADT) = e->fire_reload0;
}
// ---- B5 (group b5, needs b3 live): tactics inside pk_pre. Re-pick, reload rush, low-HP retreat. Game calls: SetTarget,
// GetHP/GetMaxHP (human only), positions, and at most RP_LC_BUDGET Linecasts per frame for all bots together.
static inline int t3_b5_on(void) { return g_t3_b5 && g_t3_b3 && !g_t3_kill; }
// The bot's LIVE enemy list (AILogic+0x30 List<NetworkCharacter>, read now from the live ai): klass-checked, alive
// entries other than the bot itself, at most cap. Only these fresh pointers are ever dereferenced; the per-bot cache
// e->en[] (filled from here every AW_EN_REFRESH) is used for pointer compares only.
static int t3_enemies_live(void *ai, void *self_nc, void **out, int cap) {
    void *list = T3_RD(void *, ai, AI_ENEMIES);  // CheckEnemy walks the same list (0x32318BC)
    if (!list || ((uintptr_t)list & 7)) return 0;
    void *items = T3_RD(void *, list, 0x10);
    int32_t size = T3_RD(int32_t, list, 0x18);
    if (!items || ((uintptr_t)items & 7) || size <= 0) return 0;
    int32_t mx = (int32_t)T3_RD(uint64_t, items, 0x18);
    if (size > mx) size = mx;
    if (size > 64) size = 64;
    int n = 0;
    for (int32_t i = 0; i < size && n < cap; i++) {
        void *c = T3_RD(void *, items, 0x20 + 8 * (uintptr_t)i);
        if (c == self_nc || !t3_is(c, &K_NETCHAR) || !t3_alive(c)) continue;
        out[n++] = c;
    }
    return n;
}
static int t3_in_en(const t3_bot_t *e, const void *nc) {   // pointer compare against the cached enemy list
    for (int i = 0; i < e->en_n && i < AW_EN_MAX; i++) if (e->en[i] == nc) return 1;
    return 0;
}
// 1 reloading, 0 not, -1 unknown. Human: NC+0x58 PlayerStateManager +0x28 == 3 (machine-gun reload, 0x3836770; never
// NC+0xB4 / get_mFireStatus, not written for the local NC). Bot: its own AILogic+0x69 through its validated table entry.
static int t3_target_reloading(void *tgt) {
    if (!T3_RD(uint8_t, tgt, NC_ISAI)) {
        void *psm = T3_RD(void *, tgt, NC_PSM);
        if (!t3_is(psm, &K_PSM) || !t3_alive(psm)) return -1;
        return T3_RD(int32_t, psm, PSM_FIRE) == 3;
    }
    for (int i = 0; i < T3_MAX; i++) {
        t3_bot_t *o = &g_t3_bots[i];
        if (!o->ai || o->nc != tgt) continue;
        if (o->validated_frame != g_t3_frame && !t3_validate(o)) return -1;   // weak handle first, then dereference
        return T3_RD(uint8_t, o->ai, AI_RELOADING) != 0;
    }
    return -1;
}
// Reload rush in ENGAGE: 1 while rushing (the caller skips the DUCK branch). The stock AttackState tick keeps running
// (it keeps calling SetAttackState, so the bot keeps firing); we only re-issue the destination every move tick.
static int b5_rush(t3_bot_t *e, void *ai, void *tgt, t3_v3 me, t3_v3 tp, int32_t hp, int move_tick) {
    float now = g_t3_now, spd = RU_SPEED * t3_prof(e)->move_spd;
    int poll = now >= e->rush_poll || now + 1.f < e->rush_poll;
    if (poll) e->rush_poll = now + PK_MOVE_DT;
    if (e->rush_until > 0.f) {
        int trl = poll ? t3_target_reloading(tgt) : -1;
        if (now >= e->rush_until || now < e->rush_t0 || (trl == 0 && now - e->rush_t0 > 0.3f) || hp < RU_HP ||
            t3_dxz(me, tp) < RU_SHORT + 1.f) { e->rush_until = 0.f; return 0; }
        if (move_tick) pk_go(ai, t3_rush_dest(me, tp), spd);
        return 1;
    }
    if (!poll) return 0;
    int trl = t3_target_reloading(tgt);
    if (trl == 0) { e->rush_seen = 0; return 0; }
    if (trl < 0 || e->rush_seen) return 0;
    e->rush_seen = 1;                            // at most one rush per reload
    float d = t3_dxz(me, tp);
    if (!e->los_clear || d > RU_DMAX || d < RU_DMIN || hp < RU_HP) return 0;
    e->rush_t0 = now; e->rush_until = now + RU_TIME;
    g_st_rush++;
    if (!g_t3_once_rush) { g_t3_once_rush = 1; LOGI("t3: b5 first reload rush: bot %d d=%.1f m hp=%d", (int)e->inst_id, d, (int)hp); }
    pk_go(ai, t3_rush_dest(me, tp), spd);
    return 1;
}
static int b5_mates_on(const t3_bot_t *e, const void *c) {   // teammate bots (not in my enemy list) fighting c right now
    int n = 0;
    for (int i = 0; i < T3_MAX; i++) {
        const t3_bot_t *o = &g_t3_bots[i];
        if (o == e || !o->ai || !o->nc || o->target != c || t3_in_en(e, o->nc)) continue;
        if (g_t3_now - o->pk_last > 1.0f || g_t3_now < o->pk_last) continue;
        n++;
    }
    return n;
}
static float b5_hpfrac(void *nc) {               // nc: klass-checked, alive
    // bots: what GetHP / GetMaxHP return for them (+0x68 at 0x32A73E4, 100 at 0x32A765C) without the calls
    if (T3_RD(uint8_t, nc, NC_ISAI)) return (float)T3_RD(int32_t, nc, NC_HP) / 100.f;
    int32_t h = T3C(t3_fn_iid, T3_RVA_GETHP)(nc, 0), m = T3C(t3_fn_iid, T3_RVA_GETMAXHP)(nc, 0);
    return m > 0 ? (float)h / (float)m : 1.f;
}
// Hide and seek N2 (hns_bots.c): the guard for Tier 3's own switches onto the human hider, and the count after one took.
static int hns_t3_gate(void *ai, void *c, float d, int heard);
static void hns_t3_took(void *ai, int acq, float d, int heard);
// Every RP_PERIOD in ENGAGE: score the cached enemies, Linecast at most the two best that could win, SetTarget the first
// visible one. Never stores AILogic+0x48 itself. A disguised, unfound human hider is no candidate (hns_t3_gate).
static void b5_repick(t3_bot_t *e, void *ai, void *tgt, t3_v3 me, t3_v3 tp) {
    float now = g_t3_now;
    if (now < e->repick_next && now + 1.f >= e->repick_next) return;
    if (g_t3_lc_budget <= 0) return;             // used up this frame by other bots: try next frame
    e->repick_next = now + RP_PERIOD;
    int recent = e->hurt_t > 0.f && now >= e->hurt_t && now - e->hurt_t < RP_HURT_S;
    float cur = t3_tgt_score(t3_dxz(me, tp), b5_hpfrac(tgt), recent && e->hurt_by == tgt, b5_mates_on(e, tgt), 1,
                             !e->los_clear);
    void *best[2] = { 0, 0 }; float bs[2] = { -1e9f, -1e9f }, bdst[2] = { 0, 0 }; t3_v3 bp[2] = { { 0, 0, 0 }, { 0, 0, 0 } };
    int bq[2] = { -1, -1 };                      // hns_t3_gate's answer for each (-1: not the mode-7 human hider)
    void *en[AW_EN_MAX];
    int nen = t3_enemies_live(ai, e->nc, en, AW_EN_MAX);
    for (int i = 0; i < nen; i++) {
        void *c = en[i];
        if (c == tgt || T3_RD(uint8_t, c, NC_STATUS) == 3) continue;
        int hm = recent && e->hurt_by == c;
        t3_v3 cp = t3_pos(c);
        float d = t3_dxz(me, cp);
        if (!(d <= RP_RANGE)) continue;
        float ub = t3_tgt_score(d, 0.f, hm, 0, 0, 0);      // upper bound: hp 0, nobody else on it
        if (ub <= cur + RP_MARGIN || ub <= bs[1]) continue;
        int q = hns_t3_gate(ai, c, d, 0);
        if (q == HNS_HACQ_NO) continue;          // hide and seek N2: a disguised, still, unfound human hider
        float sc = t3_tgt_score(d, b5_hpfrac(c), hm, b5_mates_on(e, c), 0, 0);
        if (sc <= cur + RP_MARGIN) continue;
        if (sc > bs[0]) {
            best[1] = best[0]; bs[1] = bs[0]; bp[1] = bp[0]; bdst[1] = bdst[0]; bq[1] = bq[0];
            best[0] = c; bs[0] = sc; bp[0] = cp; bdst[0] = d; bq[0] = q;
        } else if (sc > bs[1]) { best[1] = c; bs[1] = sc; bp[1] = cp; bdst[1] = d; bq[1] = q; }
    }
    int32_t mask = ~T3_RD(int32_t, ai, AI_ENEMYL);
    for (int k = 0; k < 2 && best[k]; k++) {
        if (g_t3_lc_budget <= 0) { e->repick_next = now; return; }   // finish next frame
        g_t3_lc_budget--;
        if (t3_lc_blocked_h(me, bp[k], CV_EYE_H, mask)) continue;     // must be visible (eye line, like CheckObstacle)
        T3C(t3_fn_settgt, T3_RVA_SETTARGET)(ai, best[k], 0);
        if (T3_RD(void *, ai, AI_TARGET) != best[k]) return;           // patched away: nothing changed
        g_st_repick++;
        if (bq[k] > 0) hns_t3_took(ai, bq[k], bdst[k], 0);             // the human hider: counted as an acquisition
        if (!g_t3_once_repick) {
            g_t3_once_repick = 1;
            LOGI("t3: b5 first re-pick: bot %d score %.0f > current %.0f + %.0f", (int)e->inst_id, bs[k], cur, RP_MARGIN);
        }
        return;
    }
}

// Returns 1 = suppress the stock tick this frame, 0 = run stock unmodified (ENGAGE / pass-through).
static int pk_pre(t3_bot_t *e, void *self, void *ai) {
    float now = g_t3_now;
    void *nc = T3_RD(void *, ai, AI_NC), *tgt = T3_RD(void *, ai, AI_TARGET);
    if (nc != e->nc || !t3_alive(nc) || !t3_is(tgt, &K_NETCHAR) || !t3_alive(tgt) || T3_RD(uint8_t, tgt, NC_STATUS) == 3)
        return 0;                                // stock handles dead/null target (-> SearchState at 0x4140F18)
    g_st_exec_sm++;
    const t3_prof_t *pf = t3_prof(e);
    float dtp = now - e->pk_last;                // B1 time-in-phase: the interval since the last pk_pre frame
    if (dtp > 0.f && dtp <= PK_STALE_DT && e->phase < PH_N) g_st_pht[e->phase] += dtp;
    if (now - e->pk_last > PK_STALE_DT || now < e->pk_last) e->phase = PH_NONE;   // left Attack by another path
    e->pk_last = now;
    e->pk_frame = g_t3_frame;
    if (tgt != e->target) {                      // new target: LOS against it this frame, before the switch and H_ROT (R5)
        e->target = tgt; e->phase = PH_NONE; e->rush_until = 0.f; e->rush_seen = 0; e->next_los = now;
    }
    int32_t hp = T3_RD(int32_t, nc, NC_HP); int damaged = hp < e->last_hp; e->last_hp = hp;
    if (hp > e->hp_peak) e->hp_peak = hp;
    if (damaged) e->dmg_t = now;
    if (t3_b5_on() && hp > 0 && hp < RT_HP) {   // B5 low-HP retreat (raw hp, as stock LowHealth 0x323019C)
        if (!e->retreat) {
            e->retreat = 1; e->rt_fresh = 1; g_st_retreat++;   // rt_fresh: duck at once on entering retreat
            if (!g_t3_once_retreat) { g_t3_once_retreat = 1; LOGI("t3: b5 first low-HP retreat: bot %d hp=%d", (int)e->inst_id, (int)hp); }
        }
    } else e->retreat = 0;
    t3_v3 me = t3_bot_pos(e, ai), tp = t3_pos(tgt);
    if (now >= e->next_los || now + 1.f < e->next_los) {
        e->next_los = now + PK_LOS_DT;
        e->los_clear = !(T3C(t3_fn_b, T3_RVA_CHECKOBST)(ai, 0) & 1);
        if (e->los_clear) {
            e->ls_pos = tp; e->ls_t = now; e->ls_target = tgt;
            if (e->unconf_tgt == tgt) e->unconf_tgt = 0;   // seen: the heard/hurt target is confirmed
        }
    }
    if (e->los_clear) e->last_clear_pos = me;
    int move_tick = now >= e->next_move || now + 1.f < e->next_move;
    if (move_tick) e->next_move = now + PK_MOVE_DT;
    uint8_t reloading = T3_RD(uint8_t, ai, AI_RELOADING);
    switch (e->phase) {
    case PH_NONE: t3_apply_fire(e, ai); pk_react(e, ai, 0); break;
    case PH_REACT: if (now >= e->t_until) pk_engage(e, self); break;
    case PH_ENGAGE:
        if (t3_b5_on() && !e->retreat) {
            if (b5_rush(e, ai, tgt, me, tp, hp, move_tick)) break;   // rushing: no DUCK, stock keeps firing
            b5_repick(e, ai, tgt, me, tp);
            if (T3_RD(void *, ai, AI_TARGET) != tgt) break;           // switched: REACT on the new target next frame
        }
        if (!e->retreat && !pf->use_cover && (float)hp >= T3_DUCK_HP * (float)e->hp_peak) {   // rusher: no duck while healthy
            if (now >= e->t_until) e->t_until = now + t3_rand(pf->eng_min, pf->eng_max);
            break;
        }
        // retreat skips the engage timer only on entering retreat or when hit (this frame, or since ENGAGE began: dmg_t
        // also comes from H_DMG); after a peek it fights RT_ENG_* first (review ldr-behav:R4)
        int hit = damaged || (e->dmg_t >= e->phase_t0 && e->dmg_t <= now);
        if (e->los_clear && now >= e->no_cover_until &&
            (now >= e->t_until || reloading || (e->retreat && (e->rt_fresh || hit)))) {
            t3_v3 c;
            int r = cnr_find_cover(e, ai, tp, &c, CF_NO_HOLD);
            if (r > 0) {
                e->cover = c; e->peek_spot = e->last_clear_pos;
                if (!reloading) T3C(t3_fn_setb, T3_RVA_SETATTACK)(ai, 0, 0);
                pk_go(ai, c, t3_rand(4.5f, 5.5f) * pf->move_spd);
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
        } else if (move_tick) pk_go(ai, e->cover, t3_rand(4.5f, 5.5f) * pf->move_spd);
        break;
    case PH_HOLD:
        if (e->los_clear) { e->no_cover_until = now + 1.0f; pk_react(e, ai, 0); break; }   // no duck ping-pong
        if (damaged && !e->retreat && e->t_until > now + 0.3f) e->t_until = now + 0.3f;
        if ((now >= e->t_until && !reloading && (!e->retreat || now - e->dmg_t >= RT_QUIET || now < e->dmg_t)) ||
            now - e->phase_t0 > (e->retreat ? RT_HOLD_CAP : PK_HOLD_CAP)) {   // retreat: peek only after RT_QUIET undamaged
            float dx = tp.x - e->peek_spot.x, dz = tp.z - e->peek_spot.z, l = sqrtf(dx * dx + dz * dz);
            float j = t3_rand(-pf->peek_jit, pf->peek_jit);
            e->peek_dest = e->peek_spot;
            if (l > 0.01f) { e->peek_dest.x += -dz / l * j; e->peek_dest.z += dx / l * j; }
            pk_go(ai, e->peek_dest, t3_rand(3.0f, 4.0f) * pf->move_spd);
            pk_phase(e, PH_PEEK); e->t_until = now + PK_PEEK_TMO;
        } else if (move_tick) {
            if (t3_dxz(me, e->cover) > 1.0f) pk_go(ai, e->cover, 4.5f * pf->move_spd);
            else T3C(t3_fn_setf, T3_RVA_SETSPEED)(ai, 0.f, 0);
        }
        break;
    case PH_PEEK:
        if (e->los_clear) { pk_react(e, ai, 1); break; }
        if (now >= e->t_until || t3_dxz(me, e->peek_dest) < 0.5f) { pk_engage(e, self); break; }
        if (move_tick) pk_go(ai, e->peek_dest, t3_rand(3.0f, 4.0f) * pf->move_spd);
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
static int hns_exec_skip_ai(void *ai);
static int hns_chk(void *ai, float angle);
static void hns_pre_dmg(void *ai, const uint8_t *a);
static int hns_goal_of(void *ai, t3_v3 *out);
static void h_exec(void *self, void *ai, const void *mi) {
    g_st_exec++;
    if (hns_exec_skip_ai(ai)) return;            // hide and seek: hiders never shoot, seekers frozen in the hide phase
    if (g_t3_kill || !self || !ai || !t3_main()) { if (g_t3_main_tid && gettid() == g_t3_main_tid) pk_heal(self); o_exec(self, ai, mi); return; }
    if (!t3_is(self, &K_ATTACK)) { t3_anomaly("AttackState klass mismatch"); o_exec(self, ai, mi); return; }
    t3_bot_t *e = t3_enter(ai, &g_busy_exec);
    if (!e) { pk_heal(self); o_exec(self, ai, mi); return; }
    g_busy_exec = g_t3_frame;
    int suppress = pk_pre(e, self, ai);
    g_busy_exec = INT32_MIN;                     // cleared BEFORE the original (it has 3 NRE throw sites)
    float now = g_t3_now;
    if (g_t3_b2 && e->ai == ai) {                // B2 per-bot tick: AttackState.delay, read at 0x4140F80 / 0x41410A8
        float tk = t3_prof(e)->tick;
        if (tk >= 0.15f && tk <= 2.0f && T3_RD(float, self, ST_DELAY) != tk) T3_RD(float, self, ST_DELAY) = tk;
    }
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
    { t3_v3 g; if (hns_goal_of(ai, &g)) return g; }   // hide and seek W2: a tracked bot walks to its own goal
    t3_bot_t *e = t3_enter(ai, &g_busy_close);
    if (!e) return o_closest(ai, addtive, mi);
    void *st = T3_RD(void *, ai, AI_STATE);      // the calling SearchState (only caller: 0x4140C9C)
    if (st != e->lk_state || addtive < e->lk_last_add) { e->lk_state = st; e->lk_handled = 0; }
    e->lk_last_add = addtive;
    int32_t eff = addtive - e->lk_handled;
    if (eff < 0) eff = 0;
    void *tgt = T3_RD(void *, ai, AI_TARGET);
    // A target given by hearing/damage (B3) that the bot has not seen yet: stock's live-position branch (0x322E9B0,
    // Random(0,10) <= addtive+3) would walk it to the target through walls, so stock answers from its nav-point branch
    // (addtive -1000) instead (review ldr-behav:R2). Counted as handled so eff stays the stock-answered count.
    int unconf = tgt && tgt == e->unconf_tgt;    // pointer compare only
    if (e->ls_t <= 0.f || !t3_alive(tgt) || e->ls_target != tgt || e->nc != T3_RD(void *, ai, AI_NC) ||
        T3_RD(uint8_t, tgt, NC_STATUS) == 3) {
        if (unconf) { e->lk_handled++; return o_closest(ai, -1000, mi); }
        return o_closest(ai, eff, mi);
    }
    float age = g_t3_now - e->ls_t;
    if (age < 0.f || age >= LK_SWEEP_T) {
        if (unconf) { e->lk_handled++; return o_closest(ai, -1000, mi); }
        return o_closest(ai, eff, mi);
    }
    e->lk_handled++;
    g_st_close_own++;
    g_busy_close = g_t3_frame;                   // until return; a throw from o_closest leaves it for this frame only
    t3_v3 lk = e->ls_pos, out = lk;
    if (age < LK_GO_T * t3_prof(e)->chase) { out.x += t3_rand(-0.5f, 0.5f); out.z += t3_rand(-0.5f, 0.5f); }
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
    e->me = p; e->me_frame = g_t3_frame;         // same value t3_bot_pos would cache (get_transform(ai).position)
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

// ---- B1 breadcrumb: GetAvatarRecord(10) once per level (expected 0 => BulletDamageFactory::GetAIDamageFactor 1.0).
// The game function NREs (0x33BE568) when avatarData.records_ is null, so that case is checked here first, through the
// same class statics it reads (klass from .got slot 0x72F0858, +0xB8 statics, +0x30 avatarData, +0x28 records_).
static uintptr_t g_t3_prefs_klass;
static int32_t g_t3_rec10_frame = INT32_MIN;
static void t3_rec10_tick(void) {
    if (!g_t3_rec10_pending || !g_t3_b1 || g_t3_kill || g_t3_rec10_frame == g_t3_frame) return;
    g_t3_rec10_frame = g_t3_frame;               // at most one attempt per frame (H_TICK runs once per bot)
    if (++g_t3_rec10_tries > 600) { g_t3_rec10_pending = 0; LOGW("t3: record10=? (NewUserDataPrefs not readable)"); return; }
    uintptr_t slotp = T3_RD(uintptr_t, g_t3_base, T3_RVA_GOT_USERPREFS), k = 0;
    if (!slotp || safe_read(slotp, &k, 8) || !k || (k & 7) || k < 0x10000) return;   // unresolved token: retry
    if (k != g_t3_prefs_klass) {
        uintptr_t np = 0, nsp = 0;
        if (safe_read(k + 0x10, &np, 8) || safe_read(k + 0x18, &nsp, 8)) return;
        if (!t3_str_eq(np, "NewUserDataPrefs") || !t3_str_eq(nsp, "Game.PL")) {
            g_t3_rec10_pending = 0; LOGW("t3: record10=? (.got slot is not NewUserDataPrefs)"); return;
        }
        g_t3_prefs_klass = k;
    }
    uint32_t cctor = 0; uintptr_t sf = 0, ad = 0, rec = 0;
    if (safe_read(k + 0xE0, &cctor, 4) || !cctor) return;                 // class not initialised yet: retry
    if (safe_read(k + 0xB8, &sf, 8) || !sf || safe_read(sf + 0x30, &ad, 8)) return;
    if (ad && (safe_read(ad + 0x28, &rec, 8) || !rec)) return;            // records_ null: the call would throw
    g_t3_rec10_pending = 0;
    uint32_t v = T3C(t3_fn_avrec, T3_RVA_AVREC)(10u, 0);
    LOGI("t3: record10=%u%s", v, ad ? "" : " (no avatarData)");
}

// ================================================================================================
// B3 (group b3) H_TICK side: enemy-list cache (for the per-shot hook's pointer compares) and the consumption of heard /
// hurt events by Search bots, after a 0.2-0.5 s reaction delay.
// ================================================================================================
static void aw_en_refresh(t3_bot_t *e, void *ai) {   // the cache is for pointer compares only (H_SHOT, mates)
    float now = g_t3_now;
    if (now < e->en_t && now + 1.f >= e->en_t) return;
    e->en_t = now + AW_EN_REFRESH;
    e->en_n = (uint8_t)t3_enemies_live(ai, e->nc, e->en, AW_EN_MAX);
    e->en_human = 0;
    for (int i = 0; i < e->en_n; i++) if (!T3_RD(uint8_t, e->en[i], NC_ISAI)) { e->en_human = e->en[i]; break; }
}
// The reaction steers the bot itself (SetDestination + SetSpeed, both core sentinels, as pk_go does) and leaves
// SearchState.nextTime alone: forcing the stock re-route would add a stock 20% roll to WarnningState (0x4140C44 ->
// 0x4140C50) per reaction (review ldr-behav:R1). The stock re-route that comes on its own schedule asks H_CLOSE, which
// answers the same last-seen point. At most one re-route per AW_REROUTE_S per bot; a newer point from the same shooter
// inside that window only updates the last-seen point (review ldr-behav:R3).
static void aw_tick(t3_bot_t *e, void *ai) {
    float now = g_t3_now;
    if (e->aw_due > 0.f) {
        if (now < e->aw_due && now + 2.f > e->aw_due) return;   // reaction delay running
        e->aw_due = 0.f;
        void *st = T3_RD(void *, ai, AI_STATE), *who = e->aw_by;
        if (!t3_is(st, &K_SEARCH)) return;      // left Search meanwhile (CheckEnemy acquired someone, or stock moved on)
        void *en[AW_EN_MAX]; int nen = t3_enemies_live(ai, e->nc, en, AW_EN_MAX), live = 0;
        for (int i = 0; i < nen; i++) if (en[i] == who) { live = 1; break; }   // still an enemy, from the live list
        if (!who || !live || T3_RD(uint8_t, who, NC_STATUS) == 3) return;
        float hd = t3_dxz(t3_bot_pos(e, ai), t3_pos(who));
        int hq = hns_t3_gate(ai, who, hd, 1);
        if (hq == HNS_HACQ_NO) return;          // hide and seek N2: a disguised human hider without a tell is no target
        if (T3_RD(void *, ai, AI_TARGET) != who) {
            T3C(t3_fn_settgt, T3_RVA_SETTARGET)(ai, who, 0);
            if (T3_RD(void *, ai, AI_TARGET) != who) return;   // SetTarget did not take (IFix): leave stock alone
            e->unconf_tgt = who;                 // known by ear only until pk_pre sees it (H_CLOSE never goes live)
            if (hq > 0) hns_t3_took(ai, hq, hd, 1);   // the human hider: a detection (reason shot / moved) or found
        }
        e->ls_pos = e->aw_pos; e->ls_t = now; e->ls_target = who;
        e->aw_react_t = now;
        float spd = (t3_rand(0.f, 1.f) < 0.5f ? t3_rand(3.0f, 4.0f) : t3_rand(5.5f, 6.5f)) * t3_prof(e)->move_spd;   // stock Search speeds (0x4140D50..0x4140D68)
        T3C(t3_fn_setd, T3_RVA_SETDEST)(ai, e->aw_pos, 0);
        T3C(t3_fn_setf, T3_RVA_SETSPEED)(ai, spd, 0);
        g_st_heard++;
        if (!g_t3_once_react) {
            g_t3_once_react = 1;
            LOGI("t3: b3 first reaction: Search bot %d turns to a %s event", (int)e->inst_id, e->aw_hurt ? "damage" : "gunshot");
        }
        return;
    }
    if (now < e->aw_next && now + 1.f >= e->aw_next) return;
    e->aw_next = now + AW_POLL;
    float t = 0.f; t3_v3 p = { 0, 0, 0 }; void *by = 0; uint8_t hurt = 0;
    if (e->hurt_by && e->hurt_pt_t > e->aw_used_t && now >= e->hurt_t && now - e->hurt_t < AW_FRESH)
        { t = e->hurt_pt_t; p = e->hurt_pos; by = e->hurt_by; hurt = 1; }
    if (e->heard_by && e->heard_pt_t > e->aw_used_t && e->heard_pt_t > t && now >= e->heard_t && now - e->heard_t < AW_FRESH)
        { t = e->heard_pt_t; p = e->heard_pos; by = e->heard_by; hurt = 0; }
    if (!by) return;
    if (!t3_is(T3_RD(void *, ai, AI_STATE), &K_SEARCH)) return;   // Search only (Warning -> Search is B3b, not in this build)
    if (now >= e->aw_react_t && now - e->aw_react_t < AW_REROUTE_S) {   // re-routed recently
        if (e->ls_target == by && T3_RD(void *, ai, AI_TARGET) == by) { e->ls_pos = p; e->ls_t = now; e->aw_used_t = t; }
        return;                                  // same shooter: quiet update; another shooter: wait for the window
    }
    e->aw_used_t = t; e->aw_pos = p; e->aw_by = by; e->aw_hurt = hurt;
    e->aw_due = now + t3_rand(AW_REACT_MIN, AW_REACT_MAX);
}

// Stock RandomJump only once the bot's async Init has stored mNetPlayerController (see t3_tick_stock_ok in
// ai_pure.h): before that its jump branch throws NullReferenceException (forced per-frame call, Tier 1 0x322E150).
static uint32_t g_st_tick_skip;
static void tick_stock(void *ai, const void *mi) {
    if (!t3_tick_stock_ok(ai)) {
        if (g_st_tick_skip++ == 0) LOGI("t3: RandomJump skipped while mNetPlayerController is null (bot initialising)");
        return;
    }
    o_tick(ai, mi);
}

static void h_tick(void *ai, const void *mi) {   // mi: x1 is not set by Update (0x322E160): pass through only
    g_st_tick++;
#if T3_ENABLE_HOP
    g_jump_ai = 0; g_jump_hit = 0;
    if (g_t3_kill) {                             // restore a lifted model once, then plain stock
        if (ai && K_AILOGIC.klass && t3_is(ai, &K_AILOGIC) && t3_alive(ai) && g_t3_main_tid == gettid())
            for (int i = 0; i < T3_MAX; i++) if (g_t3_bots[i].ai == ai && g_t3_bots[i].hop_on) hop_tick(&g_t3_bots[i], ai, 1);
        tick_stock(ai, mi); return;
    }
#endif
    t3_bot_t *e = t3_enter(ai, &g_busy_tick);
    if (!e) { tick_stock(ai, mi); return; }
    g_busy_tick = g_t3_frame;
    wd_sample(e, ai);
    t3_fire_restore(e, ai);                      // b2 switched off at runtime: stock burst / pause back once
    if (g_t3_b3 && !g_t3_kill && e->ai == ai) {  // B3: position for the per-shot distance test, enemy cache, reactions
        t3_bot_pos(e, ai);
        aw_en_refresh(e, ai);
        aw_tick(e, ai);
    }
    g_busy_tick = INT32_MIN;
    t3_rec10_tick();                             // after the busy stamp: it calls one managed method
#if T3_ENABLE_HOP
    g_jump_ai = ai;
#endif
    tick_stock(ai, mi);                          // stock RandomJump (may tail-call PlayerJump -> h_jump)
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
// H_ROT (group b2): AILogic::RotateToTarget(speed). Callers: IdleState 0x4140AEC, AttackState 0x4140FDC (80% of frames).
// Stock: this.transform.rotation = Lerp(rotation, LookRotation(flat dir to mTarget), deltaTime*speed), then the hand
// pitch on +0x60 (0x3231428..0x32317B8). That tracks the LIVE target position through walls. While the bot is hidden
// (DUCK/HOLD/PEEK whatever the last-seen age, or no LOS with a last-seen younger than ROT_FRESH_S) we turn the body
// toward our aim point ourselves and skip stock (hand pitch keeps its last value); otherwise stock runs with
// speed * turn_mul.
// ================================================================================================
#define ROT_FRESH_S LK_SWEEP_T   // last-seen older than this: stock tracking (no "staring at a wall")
static int rot_aim(t3_bot_t *e, void *ai, t3_v3 *aim) {   // 1 = hidden: aim at *aim, skip stock
    if (e->pk_frame != g_t3_frame) return 0;    // pk_pre ran this frame: we are inside AttackState::Execute
    void *tgt = T3_RD(void *, ai, AI_TARGET);
    if (!tgt || tgt != e->target || e->ls_target != tgt || e->ls_t <= 0.f) return 0;
    float age = g_t3_now - e->ls_t;
    int cover = e->phase == PH_DUCK || e->phase == PH_HOLD || e->phase == PH_PEEK;
    if (age < 0.f || (age >= ROT_FRESH_S && !cover)) return 0;   // in the cover cycle any age keeps our yaw (review R6)
    int hidden = cover || !e->los_clear;
    if (!hidden) return 0;
    *aim = e->ls_pos;
    if (e->phase == PH_HOLD) {                   // face the corner the target would come round: peek spot + 3 m toward ls
        float dx = e->ls_pos.x - e->peek_spot.x, dz = e->ls_pos.z - e->peek_spot.z, l = sqrtf(dx * dx + dz * dz);
        if (l > 0.5f) *aim = t3v(e->peek_spot.x + dx / l * 3.f, e->ls_pos.y, e->peek_spot.z + dz / l * 3.f);
    }
    return 1;
}
// 1 = rotation handled (or nothing to turn), 0 = let stock run.
static int rot_own(t3_bot_t *e, void *ai, t3_v3 aim, float speed) {
    void *tr = T3C(t3_fn_tr, T3_RVA_GETTR)(ai, 0);   // the transform stock rotates (0x3231508 get_transform(this))
    if (!t3_alive(tr)) return 0;
    t3_v3 me = t3_bot_pos(e, ai);
    float dx = aim.x - me.x, dz = aim.z - me.z;
    if (dx * dx + dz * dz < 0.04f) return 1;     // standing on the aim point: keep the heading
    float dt = T3C(t3_fn_f, T3_RVA_DELTATIME)(0);
    if (!(dt >= 0.f && dt < 1.f)) return 0;
    float t = dt * speed;                         // Unity's Lerp clamps t to [0,1]; t3_q_slerp does the same
    t3_q cur = T3C(t3_fn_getq, T3_RVA_GETROT)(tr, 0);
    if (!t3_q_finite(cur)) return 0;
    t3_q q = t3_q_yaw_step(cur, t3_atan2(dx, dz), t);
    if (!t3_q_finite(q)) return 0;
    T3C(t3_fn_setq, T3_RVA_SETROT)(tr, q, 0);
    return 1;
}
static void h_rot(void *ai, float speed, const void *mi) {
    g_st_rot++;
    if (!g_t3_b2 || g_t3_kill) { o_rot(ai, speed, mi); return; }
    t3_bot_t *e = t3_enter(ai, &g_busy_rot);
    if (!e) { o_rot(ai, speed, mi); return; }
    float sp = speed * t3_prof(e)->turn_mul;
    if (!(sp >= 0.f && sp <= 100.f)) sp = speed;
    t3_v3 aim;
    if (rot_aim(e, ai, &aim)) {
        g_busy_rot = g_t3_frame;
        int done = rot_own(e, ai, aim, sp);
        g_busy_rot = INT32_MIN;
        if (done) { g_st_rot_own++; return; }
    }
    o_rot(ai, sp, mi);
}

// ================================================================================================
// H_CHK (group b2): AILogic::CheckEnemy(angle) : bool. Callers Search 0x4140E4C / Warning 0x4141224 pass s0 = angle
// (50.0 stock, 70.0 after the B1 words) and x1 = xzr; both test `tbz w0,#0`. We only replace the angle with the bot's
// profile FOV; radius 12 m / 40 m and the LOS requirement stay code constants. The raw w0 is passed back unchanged.
// ================================================================================================
static uint32_t h_chk(void *ai, float angle, const void *mi) {
    g_st_chk++;
    { int r = hns_chk(ai, angle); if (r >= 0) return (uint32_t)r; }   // hide and seek (mode 7) targeting
    if (!g_t3_b2 || g_t3_kill) return o_chk(ai, angle, mi);
    t3_bot_t *e = t3_enter(ai, &g_busy_chk);
    if (!e) return o_chk(ai, angle, mi);
    float fov = t3_prof(e)->fov;
    if (!(fov >= 10.f && fov <= 180.f)) fov = angle;
    if (fov != angle) g_st_chk_own++;
    return o_chk(ai, fov, mi);
}

// ================================================================================================
// H_DMG (group b3): AILogic::OnDamaged(DamageEventArgs) 0x3230A58. Only caller HitBox_AIPlayer::TakeDamage (bl 0x320D674)
// passes x1 = a caller-side copy of the 0x60-byte struct (writes would be lost; we only read +0x4 Id, +0x8 Damage).
// Stock: attacker = NetworkCharacter::Get(Id), same team -> return (0x3230BD8), hp -= Damage, then 80% SetTarget +
// PickAndRoll + new AttackState when not firing. We call it exactly once and add memory: where the hit came from
// (fuzzed), and the last-seen point when the bot now targets the attacker without seeing it.
// ================================================================================================
static void *t3_find_pid(void *ai, void *self_nc, int32_t id) {   // attacker by playerId in the live enemy list, or NULL
    void *en[AW_EN_MAX];
    int n = t3_enemies_live(ai, self_nc, en, AW_EN_MAX);
    for (int i = 0; i < n; i++) if (T3_RD(int32_t, en[i], NC_PID) == id) return en[i];
    return 0;
}
static void aw_clear(t3_bot_t *e) {              // the bot died: drop transient state (phase, memories, B5 flags)
    e->phase = PH_NONE; e->hurt_t = e->heard_t = 0.f; e->hurt_by = e->heard_by = e->aw_by = 0; e->aw_due = 0.f;
    e->rush_until = 0.f; e->rush_seen = 0; e->retreat = 0; e->rt_fresh = 0; e->ls_t = 0.f; e->ls_target = 0;
    e->hurt_pt_t = e->heard_pt_t = 0.f; e->aw_react_t = 0.f; e->unconf_tgt = 0;
}
static void h_dmg(void *ai, const uint8_t *a, const void *mi) {
    g_st_dmg_calls++;
    hns_pre_dmg(ai, a);                          // hide and seek: a hidden hider's agent back before a lethal hit; T4 line
    // thread first, silently: OnDamaged is not called from AILogic.Update, so an unexpected thread just forwards
    if (!g_t3_b3 || g_t3_kill || !ai || !a || !g_t3_main_tid || gettid() != g_t3_main_tid) { o_dmg(ai, a, mi); return; }
    t3_bot_t *e = t3_enter(ai, &g_busy_dmg);
    if (!e) { o_dmg(ai, a, mi); return; }
    g_busy_dmg = g_t3_frame;
    void *nc = T3_RD(void *, ai, AI_NC), *att = 0;
    int ok = nc && nc == e->nc && t3_alive(nc);
    int32_t hp0 = ok ? T3_RD(int32_t, nc, NC_HP) : 0;
    t3_v3 ap = { 0, 0, 0 };
    void *tgt0 = ok ? T3_RD(void *, ai, AI_TARGET) : 0;   // compared only: did stock retarget in this call?
    if (ok && hp0 > 0 && T3_RD(int32_t, a, DEA_DMG) > 0) {
        att = t3_find_pid(ai, nc, T3_RD(int32_t, a, DEA_ID));
        if (att) { ap = t3_pos(att); if (t3_is_zero(ap) || !isfinite(ap.x + ap.y + ap.z)) att = 0; }
    }
    g_busy_dmg = INT32_MIN;                      // cleared BEFORE the original
    o_dmg(ai, a, mi);                            // exactly once
    if (!ok || e->ai != ai || T3_RD(void *, ai, AI_NC) != nc || !t3_alive(nc)) return;
    int32_t hp1 = T3_RD(int32_t, nc, NC_HP);
    if (hp1 <= 0) { if (hp0 > 0) aw_clear(e); return; }
    if (!att || hp1 >= hp0) return;              // stock ignored the hit (same team, invincible) or attacker unknown
    float now = g_t3_now;
    t3_v3 me = t3_bot_pos(e, ai);
    float d = t3_len3(t3_sub(ap, me)), r = AW_HURT_FRAC * d;
    if (!(r >= AW_HURT_MIN)) r = AW_HURT_MIN;
    // same attacker from (about) the same place inside a fresh episode keeps the point: no new fuzz, no new re-route
    int same = e->hurt_by == att && now >= e->hurt_t && now - e->hurt_t < AW_FRESH && t3_aw_same_place(ap, e->hurt_src, d);
    if (!same) { e->hurt_pos = t3_fuzz_disc(ap, r, t3_rand(0.f, 1.f), t3_rand(0.f, 1.f)); e->hurt_src = ap; e->hurt_pt_t = now; }
    e->hurt_t = now; e->hurt_by = att; e->dmg_t = now;
    g_st_dmg++;
    int engaged = now >= e->pk_last && now - e->pk_last <= AW_ENGAGED_S && e->los_clear && e->target == att;
    int upd = !engaged && T3_RD(void *, ai, AI_TARGET) == att;   // stock retargeted (80%) and we do not see it
    if (upd) {
        e->ls_pos = e->hurt_pos; e->ls_t = now; e->ls_target = att;
        if (tgt0 != att) e->unconf_tgt = att;    // stock made it the target in this call: not seen yet
    }
    if (!g_t3_once_dmg) {
        g_t3_once_dmg = 1;
        LOGI("t3: b3 first attacker memory: bot %d d=%.1f m fuzz<=%.1f m last-seen %s", (int)e->inst_id, d, r, upd ? "updated" : "kept");
    }
}

// ================================================================================================
// H_SHOT (group b3): WeaponShoot::TriggerSpecialSound() 0x38787F0 and TriggerSound() 0x3878904 (both plain, (ws, mi)).
// At 4 of TriggerSound's 6 call sites the game skips it when TriggerSpecialSound returns 1, so both are hooked and one
// shot is counted once per (weapon, frame). Per-shot hot path: no allocation, no Linecast, no il2cpp API; one
// Transform.get_position on the firePoint; O(32 x 24) pointer compares against the per-bot enemy caches.
// Shooter: ws+0x18 mHandheldPropCtrl -> +0x60 mNetworkCharacter (what GetBulletTeam uses for remote shooters); for the
// local human (ws+0x98 isAIPlayer == 0) whose owner pointer is not a NetworkCharacter, the bot's cached human enemy.
// ================================================================================================
// Knife swings and grenade throws (their TriggerSound / TriggerSpecialSound call sites) are not gunshots.
static inline int t3_ra_not_gunshot(uintptr_t off) {
    return off == T3_RA_SPSND_MELEE || off == T3_RA_SPSND_RMELEE || off == T3_RA_SND_MELEE || off == T3_RA_SND_RMELEE ||
           off == T3_RA_SND_GREN || off == T3_RA_SND_RGREN;
}
static void hns_note_shot(void *ws, uintptr_t ra);   // hide and seek N2: the human's "fired" tell (hns_bots.c)
static t3_shot_seen_t g_t3_shot_ring[T3_SHOT_RING];
static uint32_t g_t3_shot_pos;
static void t3_shot_event(void *ws, uintptr_t ra) {
    if (!g_t3_b3 || g_t3_kill || !ws || ((uintptr_t)ws & 7) || !g_t3_main_tid || gettid() != g_t3_main_tid) return;
    if (!K_NETCHAR.klass || g_t3_frame == INT32_MIN || g_busy_shot == g_t3_frame) return;
    if (t3_ra_not_gunshot(ra - g_t3_base)) return;   // knife swings and grenade throws are not gunshots
    if (t3_shot_dedupe(g_t3_shot_ring, &g_t3_shot_pos, ws, g_t3_frame)) return;
    void *snc = 0, *hpc = T3_RD(void *, ws, WS_HPC);
    if (hpc && !((uintptr_t)hpc & 7)) {
        void *n = T3_RD(void *, hpc, HPC_NC);
        if (n && !((uintptr_t)n & 7) && T3_RD(uintptr_t, n, 0) == K_NETCHAR.klass) snc = n;
    }
    int is_ai = T3_RD(uint8_t, ws, WS_ISAI) != 0;
    if (!snc && is_ai) return;                   // a bot weapon whose owner we cannot name: ignore
    void *fp = T3_RD(void *, ws, WS_FIREPT);
    if (!t3_alive(fp)) return;
    g_busy_shot = g_t3_frame;
    t3_v3 o = T3C(t3_fn_v3, T3_RVA_GETPOS)(fp, 0);
    g_busy_shot = INT32_MIN;
    if (!isfinite(o.x + o.y + o.z)) return;
    g_st_shot++;
    o.y -= 1.2f;                                 // firePoint ~ hand height; last-seen points are character roots
    float now = g_t3_now;
    for (int i = 0; i < T3_MAX; i++) {
        t3_bot_t *e = &g_t3_bots[i];
        if (!e->ai || !e->nc || e->nc == snc || !e->en_n) continue;
        if (T3_IS_STALE(e->validated_frame, 30) || T3_IS_STALE(e->me_frame, 30)) continue;
        void *who = snc;
        if (snc) { if (!t3_in_en(e, snc)) continue; }   // FFA and team modes: enemy = in this bot's enemy list
        else if (!(who = e->en_human)) continue;
        float d = t3_len3(t3_sub(o, e->me));
        if (!(d < AW_HEAR_R)) continue;
        if (now >= e->pk_last && now - e->pk_last <= AW_ENGAGED_S && e->los_clear) continue;   // LOS-engaged
        // hysteresis (review ldr-behav:R3): a fresh episode keeps its shooter unless another one is clearly closer, and
        // keeps its point while the same shooter fires from about the same place (only the episode's age is refreshed)
        int fresh = e->heard_by && now >= e->heard_t && now - e->heard_t < AW_FRESH;
        if (fresh && who != e->heard_by && !(d < AW_CLOSER * e->heard_d)) continue;
        g_st_heard_rec++;
        if (fresh && who == e->heard_by && t3_aw_same_place(o, e->heard_src, d)) { e->heard_t = now; e->heard_d = d; continue; }
        e->heard_pos = t3_fuzz_ring(o, d * t3_rand(AW_HEAR_FUZZ0, AW_HEAR_FUZZ1), t3_rand(0.f, 1.f));
        e->heard_src = o; e->heard_d = d; e->heard_t = e->heard_pt_t = now; e->heard_by = who;
        if (!g_t3_once_heard) {
            g_t3_once_heard = 1;
            LOGI("t3: b3 first heard shot: bot %d d=%.1f m (%s shooter)", (int)e->inst_id, d, is_ai ? "bot" : "human");
        }
    }
}
static uint32_t h_spsnd(void *ws, const void *mi) {   // mi: callers do not set x1; passed through, never read
    uintptr_t ra = (uintptr_t)__builtin_return_address(0);   // stub is ldr/br: the game caller's LR
    hns_note_shot(ws, ra);
    t3_shot_event(ws, ra);
    return o_spsnd(ws, mi);                      // raw w0 (callers: tbnz w0,#0)
}
static uint32_t h_snd(void *ws, const void *mi) {
    uintptr_t ra = (uintptr_t)__builtin_return_address(0);
    hns_note_shot(ws, ra);
    t3_shot_event(ws, ra);
    return o_snd(ws, mi);
}

#include "hns_bots.c"   // hide and seek W1 (group "hns" below; hooks into H_EXEC / H_CHK / H_DMG above)

// ================================================================================================
// Install (two-phase per group). 1 installed, 0 not ready (retry), -1 terminal.
// ================================================================================================
// shape 0: the generic slot below; shape 1: hns_pure.h's role slot (`mov x4, sp` before the branch: H_ROLE needs the entry
// sp; checker K3.1).
typedef struct { const char *name; uint32_t rva, expect; uint8_t enc; void *repl; void *orig; uint32_t *slot; uint32_t w0; uint8_t shape; } t3_hook_t;
// ---- group "core": the five embMATCH6 hooks and their sentinels, unchanged.
static t3_hook_t g_t3_hooks_core[] = {
    { "AttackState::Execute",               T3_RVA_EXEC,       0xFC1D0FE8u, 0, (void *)h_exec,    (void *)&o_exec,    0, 0, 0 },
    { "AILogic::FindHidePosition",          T3_RVA_HIDE,       0xD10283FFu, 1, (void *)h_hide,    (void *)&o_hide,    0, 0, 0 },
    { "AILogic::FindClosetTarget",          T3_RVA_CLOSEST,    0xD102C3FFu, 1, (void *)h_closest, (void *)&o_closest, 0, 0, 0 },
    { "NetworkCharacter::GetWalkDir",       T3_RVA_WALKDIR,    0xA9BF4FFEu, 1, (void *)h_walkdir, (void *)&o_walkdir, 0, 0, 0 },
    { "AILogic::RandomJump (tick)",         T3_RVA_RANDJUMP,   0xFC1E0FE8u, 1, (void *)h_tick,    (void *)&o_tick,    0, 0, 0 },
#if T3_ENABLE_HOP
    { "RemotePlayerAnimatorControl::PlayerJump", T3_RVA_PLAYERJUMP, 0xA9BE57FEu, 0, (void *)h_jump, (void *)&o_jump, 0, 0, 0 },
#endif
};

// Words that must read their decoded/expected value before a group is installed.
typedef struct { uint32_t rva, expect; uint8_t enc; const char *what; } t3_sentinel_t;
static const t3_sentinel_t g_t3_sent_core[] = {
    { T3_RVA_CHECKOBST,   0x6DBB33EDu, 1, "AILogic::CheckObstacleWithTarget" },
    { T3_RVA_SETDEST,     0xFC1D0FEAu, 1, "AILogic::SetDestination" },
    { T3_RVA_SETSPEED,    0xFC1E0FE8u, 1, "AILogic::SetSpeed" },
    { T3_RVA_SETANGLE,    0xFC1E0FE8u, 1, "AILogic::SetAngleSpeed" },
    { T3_RVA_SETATTACK,   0xD10143FFu, 1, "AILogic::SetAttackState" },
    { T3_RVA_ROT,         0xD10243FFu, 1, "AILogic::RotateToTarget" },   // (group b2 hooks it later; core is checked first)
    { T3_RVA_SETTARGET,   0xF81E0FFEu, 1, "AILogic::SetTarget" },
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
// ---- group "b1": no hooks; GetAvatarRecord is called once per level for the `t3: record10=` breadcrumb.
static const t3_sentinel_t g_t3_sent_b1[] = {
    { T3_RVA_AVREC,       0xF81E0FFEu, 1, "NewUserDataPrefs::GetAvatarRecord" },
};
// ---- group "b2": per-bot profiles, turn speed / no wall tracking (H_ROT), per-bot FOV (H_CHK).
static t3_hook_t g_t3_hooks_b2[] = {
    { "AILogic::RotateToTarget",            T3_RVA_ROT,        0xD10243FFu, 1, (void *)h_rot,     (void *)&o_rot,     0, 0, 0 },
    { "AILogic::CheckEnemy",                T3_RVA_CHKENEMY,   0xD10303FFu, 1, (void *)h_chk,     (void *)&o_chk,     0, 0, 0 },
};
static const t3_sentinel_t g_t3_sent_b2[] = {
    { T3_RVA_DELTATIME,   0xA9BF4FFEu, 0, "Time.get_deltaTime" },
    { T3_RVA_GETROT,      0xD100C3FFu, 0, "Transform.get_rotation" },
    { T3_RVA_SETROT,      0xD100C3FFu, 0, "Transform.set_rotation" },
};
// ---- group "b3": awareness. Hook first words are not PC-relative (the install refuses those anyway). The sentinels
// pin the field offsets the hooks read (each is the game's own load of that field).
static t3_hook_t g_t3_hooks_b3[] = {
    { "AILogic::OnDamaged",                 T3_RVA_ONDMG,      0xF81C0FFDu, 1, (void *)h_dmg,     (void *)&o_dmg,     0, 0, 0 },
    { "WeaponShoot::TriggerSpecialSound",   T3_RVA_SPSND,      0xF81E0FFEu, 0, (void *)h_spsnd,   (void *)&o_spsnd,   0, 0, 0 },
    { "WeaponShoot::TriggerSound",          T3_RVA_SND,        0xA9BE57FEu, 0, (void *)h_snd,     (void *)&o_snd,     0, 0, 0 },
};
static const t3_sentinel_t g_t3_sent_b3[] = {
    { 0x3230B5Cu,         0xB94006B4u, 1, "OnDamaged: ldr w20,[x21,#4] (DamageEventArgs.Id)" },
    { 0x3230C38u,         0xB9400AAAu, 1, "OnDamaged: ldr w10,[x21,#8] (DamageEventArgs.Damage)" },
    { 0x32A7470u,         0xB940CE74u, 1, "GetHP: ldr w20,[x19,#0xcc] (NetworkCharacter.playerId)" },
    { 0x32318BCu,         0xF9401A60u, 1, "CheckEnemy: ldr x0,[x19,#0x30] (AILogic.mEnemyNetworkCharacter)" },
    { 0x3878850u,         0xF9400E68u, 0, "TriggerSpecialSound: ldr x8,[x19,#0x18] (WeaponShoot.mHandheldPropCtrl)" },
    { 0x3879934u,         0xF9403114u, 0, "GetBulletTeam: ldr x20,[x8,#0x60] (HandheldPropControl.mNetworkCharacter)" },
    { 0x387F0FCu,         0xF9402260u, 0, "RemoteMachineGunOneShot: ldr x0,[x19,#0x40] (WeaponShoot.firePoint)" },
    { 0x387F1B8u,         0x39426268u, 0, "RemoteMachineGunOneShot: ldrb w8,[x19,#0x98] (WeaponShoot.isAIPlayer)" },
    { 0x4140BE8u,         0x2D428688u, 0, "SearchState::Execute: ldp s8,s1,[x20,#0x14] (nextTime, delay)" },
};
// ---- group "b5": no hooks; tactics inside pk_pre. Installed only after b3 (its runtime flag also needs b3 live).
static const t3_sentinel_t g_t3_sent_b5[] = {
    { T3_RVA_GETHP,       0x6DBD23E9u, 1, "NetworkCharacter::GetHP" },
    { T3_RVA_GETMAXHP,    0xFC1E0FE8u, 1, "NetworkCharacter::GetMaxHP" },
    { 0x32A5444u,         0xF9402E60u, 1, "UpdatePlayerInfo_Local: ldr x0,[x19,#0x58] (NetworkCharacter.mPlayerStateManager)" },
    { 0x326EF3Cu,         0xB9402A60u, 1, "PlayerStateManager.get_mFireStatus: ldr w0,[x19,#0x28]" },
    { 0x3836770u,         0x52800061u, 0, "<MachineGunReload>d__47::MoveNext: mov w1,#3 (FireStatus reload)" },
    { 0x322F808u,         0x3941A668u, 1, "SetAttackState: ldrb w8,[x19,#0x69] (AILogic.isReloading)" },
};

// ---- group "hns": hide and seek W1 + W2 (hns_bots.c). W2 adds H_FAR (PatrolState's goal; H_CLOSE in core answers the
// same goal for SearchState). Needs core, b2 (H_CHK targeting) and b3 (H_DMG); files/cnr_no_hns
// turns it off (together with W0). H_ROLE replaced W0's entry trace on the same first word (trace_targets.h has no row
// for 0x331FB3C any more, or this expect word would never match). Every site is HTProtect-encrypted at rest: the expect
// words are the decoded ones (dg6 + chk/w.py), and the install waits until they read back decoded.
static t3_hook_t g_t3_hooks_hns[] = {
    { "NetworkLogic::SendHideNSeekModeAllocRoleRPC", (uint32_t)HNS_ROLE_RVA, HNS_ROLE_W0, 1, (void *)h_role, (void *)&o_role, 0, 0, 1 },
    { "NetworkCharacter::GetHideNSeekState",         0x32AABECu, 0xF81E0FFEu, 1, (void *)h_gst,  (void *)&o_gst,  0, 0, 0 },
    { "NetworkCharacter::GetHideNSeekBlockPosition", 0x32AACC0u, 0xF81E0FFEu, 1, (void *)h_gpos, (void *)&o_gpos, 0, 0, 0 },
    { "NetworkCharacter::GetHideNSeekBlockID",       0x32AADACu, 0xF81E0FFEu, 1, (void *)h_gid,  (void *)&o_gid,  0, 0, 0 },
    { "NetworkCharacter::GetHideNSeekHideTime",      0x32AAE80u, 0xF81E0FFEu, 1, (void *)h_ght,  (void *)&o_ght,  0, 0, 0 },
    { "HitBox_Player::TakeDamage",                   (uint32_t)HNS_HBX_RVA, HNS_HBX_W0, 1, (void *)h_hbx, (void *)&o_hbx, 0, 0, 0 },
    { "AILogic::FindFarTarget",                      (uint32_t)HNS_RVA_FARTARGET, HNS_FAR_W0, 1, (void *)h_far, (void *)&o_far, 0, 0, 0 },
};
static const t3_sentinel_t g_t3_sent_hns[] = {
    { HNS_RVA_SETTEAM,      0xA9BE57FEu, 1, "NetworkCharacter::set_team" },
    { 0x32A1ED4u,           0x39432288u, 1, "set_team: ldrb w8,[x20,#0xc8] (NetworkCharacter._team)" },
    { HNS_RVA_BECOMEBLOCK,  0xA9BE57FEu, 1, "MapInterface::HiderBecomeBlock" },
    { HNS_RVA_BECOMEPLAYER, 0xA9BE57FEu, 1, "MapInterface::HiderBecomePlayer" },
    { HNS_RVA_CANHIDE,      0xD101C3FFu, 1, "MapInterface::CanHide" },
    { HNS_RVA_OFFX0Z,       0xF81F0FFEu, 1, "MapInterface::get_NewMapEngineOffsetX0Z" },
    { HNS_RVA_BLOCKIDS,     0xD102C3FFu, 1, "MapInterface::GetHideNSeekBlockId" },
    { 0x322DFC0u,           0xF9455D08u, 1, "GetSpawnPosition: ldr x8,[x8,#0xab8] (SpawnPositionManager klass .got)" },
    { 0x320D910u,           0xF9402295u, 1, "HitBox_Player::TakeDamage: ldr x21,[x20,#0x40] (NetworkCharacter)" },
    { 0x3230DD8u,           0xF9401E60u, 1, "OnDamaged: ldr x0,[x19,#0x38] (AILogic.mNavMeshAgent)" },
    { HNS_RVA_GETTEAM,      HNS_W_GETTEAM, 1, "NetworkCharacter::GetTeam" },
    { HNS_RVA_GETPLAYER,    HNS_W_GETPLAYER, 1, "PhotonNetwork::get_player" },
    // W2: a seeker in PatrolState enters AttackState as SearchState does (hns_patrol_look)
    { (uint32_t)HNS_RVA_CHANGESTATE, HNS_W_CHANGESTATE, 1, "AILogic::ChangeState" },
    { 0x4140E58u,           0xF9457108u, 0, "SearchState::Execute: ldr x8,[x8,#0xae0] (the AttackState klass slot)" },
    { 0x4140E74u,           0xB9001808u, 0, "SearchState::Execute: str w8,[x0,#0x18] (AttackState.delay = 0.2)" },
    { (uint32_t)HNS_RVA_OBJNEW, HNS_W_OBJNEW, 0, "il2cpp codegen object_new thunk" },
    // plain helpers and il2cpp exports: a mismatch means a different build (never ready; logged on timeout)
    { HNS_RVA_SETENABLED,   0xA9BE57FEu, 0, "Behaviour.set_enabled" },
    { HNS_RVA_SETPOS,       0xD100C3FFu, 0, "Transform.set_position" },
    { HNS_RVA_ARRNEW,       0x1400C5CDu, 0, "il2cpp_array_new" },
    { HNS_RVA_GCHNEW,       0x12000021u, 0, "il2cpp_gchandle_new" },
    { HNS_RVA_CORLIB,       0x14002F44u, 0, "il2cpp_get_corlib" },
    { HNS_RVA_CLSNAME,      0x14007DABu, 0, "il2cpp_class_from_name" },
};

typedef struct {
    const char *name, *marker;       // marker: per-group off switch (install + runtime); NULL for core (global marker)
    t3_hook_t *hooks; int nhooks;
    const t3_sentinel_t *sent; int nsent;
    volatile int *live;              // set to 1 once every site of the group is flipped (NULL: core)
    int state;                       // 0 pending, 1 installed, -1 refused
    int dep;                         // index of the group that must be installed first (0 = core)
    int dep2;                        // a second group it needs (0 = none beyond dep)
} t3_group_t;
#define T3_N(a) ((int)(sizeof(a) / sizeof((a)[0])))
enum { T3G_CORE, T3G_B1, T3G_B2, T3G_B3, T3G_B5, T3G_HNS, T3G_N };   // index = position in g_t3_groups
static t3_group_t g_t3_groups[] = {  // [0] must be core: the others are installed only after it
    { "core", 0,            g_t3_hooks_core, T3_N(g_t3_hooks_core), g_t3_sent_core, T3_N(g_t3_sent_core), 0,       0, 0,      0 },
    { "b1",   0,            0,               0,                     g_t3_sent_b1,   T3_N(g_t3_sent_b1),   &g_t3_b1, 0, 0,      0 },
    { "b2",   T3_MARKER_B2, g_t3_hooks_b2,   T3_N(g_t3_hooks_b2),   g_t3_sent_b2,   T3_N(g_t3_sent_b2),   &g_t3_b2, 0, 0,      0 },
    { "b3",   T3_MARKER_B3, g_t3_hooks_b3,   T3_N(g_t3_hooks_b3),   g_t3_sent_b3,   T3_N(g_t3_sent_b3),   &g_t3_b3, 0, 0,      0 },
    { "b5",   T3_MARKER_B5, 0,               0,                     g_t3_sent_b5,   T3_N(g_t3_sent_b5),   &g_t3_b5, 0, T3G_B3, 0 },
    { "hns",  T3_MARKER_HNS, g_t3_hooks_hns, T3_N(g_t3_hooks_hns),  g_t3_sent_hns,  T3_N(g_t3_sent_hns),  &g_hns_w1, 0, T3G_B3, T3G_B2 },
};
_Static_assert(T3_N(g_t3_groups) == T3G_N, "group index enum out of date");
#define T3_NGROUPS T3_N(g_t3_groups)
static void t3_groups_runtime_markers(void) {    // from t3_frame_begin every 300 frames (main thread)
    for (int i = 1; i < T3_NGROUPS; i++) {
        t3_group_t *g = &g_t3_groups[i];
        if (!g->marker || !g->live || !*g->live) continue;
        if (access(g->marker, F_OK) == 0) { *g->live = 0; LOGW("t3: group %s disabled by marker %s; its hooks forward to stock", g->name, g->marker); }
    }
}

static int g_t3_install_state;                   // 0 pending, 1 all groups terminal with core installed, -1 core refused

static int t3_group_ready(const t3_group_t *g, uintptr_t base) {
    uint32_t w = 0;
    for (int i = 0; i < g->nhooks; i++)
        if (read_word(base + g->hooks[i].rva, &w) != 0 || w != g->hooks[i].expect) return 0;
    for (int i = 0; i < g->nsent; i++)
        if (read_word(base + g->sent[i].rva, &w) != 0 || w != g->sent[i].expect) return 0;
    return 1;
}
// Refusal text: core keeps the embMATCH6 wording ("...; group refused"); other groups say "t3: group X NOT installed".
#define T3_GREFUSE(g, fmt, ...) do { if ((g) == &g_t3_groups[0]) LOGW("t3: " fmt "; group refused", __VA_ARGS__); \
                                     else LOGW("t3: group %s NOT installed: " fmt, (g)->name, __VA_ARGS__); } while (0)

// Two-phase install of one group: 1 installed, 0 not ready (retry next tick), -1 refused (terminal).
static int t3_group_install(t3_group_t *g, uintptr_t base) {
    if (!t3_group_ready(g, base)) return 0;
    // ---- Phase A: build every slot; touch no site.
    for (int i = 0; i < g->nhooks; i++) {
        t3_hook_t *h = &g->hooks[i];
        uintptr_t site = base + h->rva;
        if (read_word(site, &h->w0) != 0 || h->w0 != h->expect) return 0;   // raced: retry next tick
        if (trace_word_pc_relative(h->w0)) { T3_GREFUSE(g, "%s first word %08x is PC-relative", h->name, h->w0); return -1; }
        uint32_t *s = slab_alloc(site, h->shape == 1 ? HNS_ROLE_SLOT_WORDS * 4 : 0x28);
        if (!s) { T3_GREFUSE(g, "%s no slot within branch range", h->name); return -1; }
        uintptr_t fn = (uintptr_t)h->repl, back = site + 4, orig = (uintptr_t)&s[4];
        if (h->shape == 1) {                                                             // mov x4,sp ; ldr/br fn ; orig
            hns_encode_role_slot(s, fn, h->w0, back);
            orig = (uintptr_t)&s[HNS_ROLE_ORIG_WORD];
            __builtin___clear_cache((char *)s, (char *)&s[HNS_ROLE_SLOT_WORDS]);
        } else {
            s[0] = 0x58000050u; s[1] = 0xD61F0200u; memcpy(&s[2], &fn, 8);             // ldr x16,#8 ; br x16 ; .quad fn
            s[4] = h->w0; s[5] = 0x58000070u; s[6] = 0xD61F0200u; s[7] = 0xD503201Fu;  // orig: w0 ; ldr x16,#0xC ; br ; nop
            memcpy(&s[8], &back, 8);                                                     // .quad site+4
            __builtin___clear_cache((char *)s, (char *)&s[10]);
        }
        memcpy(h->orig, &orig, sizeof(orig));    // publish the trampoline before any site goes live
        h->slot = s;
    }
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
    // ---- Phase B0: make every site page writable by rewriting its own word (no behaviour change).
    for (int i = 0; i < g->nhooks; i++) {
        int rc = write_word(base + g->hooks[i].rva, g->hooks[i].w0);
        if (rc != 0) { T3_GREFUSE(g, "%s mprotect failed (errno=%d), nothing changed", g->hooks[i].name, -rc); return -1; }
    }
    // ---- Phase B: flip the sites; roll back this group on a (should-be-impossible) failure.
    for (int i = 0; i < g->nhooks; i++) {
        t3_hook_t *h = &g->hooks[i];
        uintptr_t site = base + h->rva;
        int rc = write_word(site, cnr_encode_branch(site, (uintptr_t)h->slot));
        if (rc != 0) {
            LOGW("t3: %s site write failed (errno=%d); rolling back %d hook(s) of group %s", h->name, -rc, i, g->name);
            for (int j = 0; j < i; j++) write_word(base + g->hooks[j].rva, g->hooks[j].w0);
            return -1;
        }
    }
    for (int i = 0; i < g->nhooks; i++) {
        uint32_t w = 0; t3_hook_t *h = &g->hooks[i];
        read_word(base + h->rva, &w);
        LOGI("t3: hooked %s @%p rva=%#x was %08x now %08x slot %p orig %p", h->name, (void *)(base + h->rva), h->rva,
             h->w0, w, (void *)h->slot, (void *)&h->slot[h->shape == 1 ? HNS_ROLE_ORIG_WORD : 4]);
    }
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
    if (g->live) *g->live = 1;                   // the group's hooks forward to stock until this point
    return 1;
}

static int install_ai_hooks(uintptr_t base) {
    if (g_t3_install_state) return g_t3_install_state;
    t3_group_t *core = &g_t3_groups[0];
    if (core->state == 0) {
        if (access(T3_MARKER, F_OK) == 0) { LOGW("t3: disabled by marker %s; nothing installed", T3_MARKER); core->state = -1; }
        else {
            if (!t3_group_ready(core, base)) return 0;
            {   // klass learning and every alive/table check read through process_vm_readv; without it, refuse
                uint64_t probe = 0x5A5A5A5A5A5A5A5AULL, got = 0;   // (review F4: read_word has a maps fallback, we do not)
                if (safe_read((uintptr_t)&probe, &got, 8) != 0 || got != probe) {
                    LOGW("t3: process_vm_readv unavailable; group refused"); core->state = -1;
                }
            }
            if (core->state == 0) {
                g_t3_base = base;
                g_t3_rng ^= (uint32_t)base ^ (uint32_t)getpid();
                core->state = t3_group_install(core, base);
                if (core->state == 0) return 0;
                if (core->state > 0)
                    LOGI("t3: %d hooks installed (hop=%d); kill marker %s", core->nhooks, T3_ENABLE_HOP, T3_MARKER);
            }
        }
        if (core->state < 0) {
            for (int i = 1; i < T3_NGROUPS; i++) {
                g_t3_groups[i].state = -1;
                LOGW("t3: group %s NOT installed: core group not installed", g_t3_groups[i].name);
            }
            return g_t3_install_state = -1;
        }
    }
    int pending = 0;
    for (int i = 1; i < T3_NGROUPS; i++) {
        t3_group_t *g = &g_t3_groups[i];
        if (g->state) continue;
        if (g->marker && access(g->marker, F_OK) == 0) {
            LOGW("t3: group %s NOT installed: disabled by marker %s", g->name, g->marker); g->state = -1; continue;
        }
        int wait = 0, refused = 0;
        for (int k = 0; k < 2; k++) {            // groups are listed after the groups they depend on
            int di = k ? g->dep2 : g->dep;
            if (di <= 0 || di >= i) continue;
            const t3_group_t *d = &g_t3_groups[di];
            if (d->state < 0) { LOGW("t3: group %s NOT installed: group %s not installed", g->name, d->name); refused = 1; break; }
            if (d->state == 0) wait = 1;
        }
        if (refused) { g->state = -1; continue; }
        if (wait) { pending++; continue; }
        g->state = t3_group_install(g, base);
        if (g->state > 0) LOGI("t3: group %s installed (%d hooks, %d sentinels)", g->name, g->nhooks, g->nsent);
        else if (g->state == 0) pending++;
    }
    if (pending) return 0;
    return g_t3_install_state = 1;
}
static void t3_log_pending(uintptr_t base) {     // gate_thread timeout: say which words never matched, per group
    uint32_t w = 0;
    for (int gi = 0; gi < T3_NGROUPS; gi++) {
        const t3_group_t *g = &g_t3_groups[gi];
        if (g->state) continue;
        char pre[48];
        if (gi == 0) snprintf(pre, sizeof pre, "t3: NOT installed:");
        else snprintf(pre, sizeof pre, "t3: group %s NOT installed:", g->name);
        if (g->dep > 0 && g_t3_groups[g->dep].state == 0) { LOGW("%s waiting for group %s", pre, g_t3_groups[g->dep].name); continue; }
        if (g->dep2 > 0 && g_t3_groups[g->dep2].state == 0) { LOGW("%s waiting for group %s", pre, g_t3_groups[g->dep2].name); continue; }
        for (int i = 0; i < g->nhooks; i++) {
            int r = read_word(base + g->hooks[i].rva, &w);
            if (r != 0 || w != g->hooks[i].expect)
                LOGW("%s %s rva=%#x word %08x expected %08x%s", pre, g->hooks[i].name, g->hooks[i].rva, r ? 0 : w,
                     g->hooks[i].expect, r ? " (unreadable)" : "");
        }
        for (int i = 0; i < g->nsent; i++) {
            int r = read_word(base + g->sent[i].rva, &w);
            if (r != 0 || w != g->sent[i].expect)
                LOGW("%s sentinel %s rva=%#x word %08x expected %08x enc=%d", pre, g->sent[i].what, g->sent[i].rva,
                     r ? 0 : w, g->sent[i].expect, g->sent[i].enc);
        }
        if (gi == 0) break;                      // core pending: the other groups never started
    }
}

// ================================================================================================
// Tier 1 + 2 word patches (corrected): verifier-dropped 0x4140FA0 and 0x32307D4 are NOT here.
// Independent of the Tier 3 groups (each word is expect-checked and applied on its own), except 0x322E150, which waits
// for the core group (H_TICK) and is skipped if core is refused (t3_word_gate in ai_pure.h).
// embMATCH7 B1 "hard but fair" retune: spread 1.75, turn min 7 (max row deleted = stock 12), bursts 4/3, reload 40%,
// radius 12, plus the Search/Warning FOV rows (50 -> 70; with group b2 these are the fallback for untracked bots).
// ================================================================================================
typedef struct { const char *name; uint32_t rva, expect, word; uint8_t enc; } t3_word_t;
static const t3_word_t AI_WORD_PATCHES[] = {
    // Tier 1
    { "AI spread 0.8 -> 1.75 deg",                    0x387F1D4u, 0xBD431503u, 0x1E2F9003u, 0 },   // fmov s3,#1.75
    { "RotateToTarget min 6 -> 7 (max stock 12)",     0x4140FC4u, 0x1E231000u, 0x1E239000u, 0 },   // fmov s0,#7
    { "CheckEnemy <15 m needs LOS",                   0x3231A14u, 0x5400148Du, 0xD503201Fu, 1 },
    { "CheckEnemy 15-40 m needs LOS",                 0x3231C7Cu, 0x54FFECECu, 0x17FFFF67u, 1 },
    { "CheckEnemy 360 radius 15 -> 12 m",             0x32319F4u, 0x1E25D001u, 0x1E251001u, 1 },   // fmov s1,#12
    { "Search CheckEnemy FOV 50 -> 70",               0x4140E3Cu, 0x52A84908u, 0x52A85188u, 0 },   // mov w8,#70.0
    { "Warning CheckEnemy FOV 50 -> 70",              0x4141214u, 0x52A84908u, 0x52A85188u, 0 },   // mov w8,#70.0
    { "FindClosetTarget chase +7 -> +3",              0x322E700u, 0x11001E88u, 0x11000E88u, 1 },
    { "reload pause 30% -> 40%",                      0x322F940u, 0x7100081Fu, 0x71000C1Fu, 1 },   // cmp w0,#3
    { "burst first 4 bots 5.0 -> 4.0",                0x322C060u, 0x1E229000u, 0x1E221000u, 1 },   // fmov s0,#4
    { "burst bots 5+ 4.0 -> 3.0",                     0x322C064u, 0x1E221001u, 0x1E211001u, 1 },   // fmov s1,#3
    // only with H_TICK installed (t3_word_gate): its guard keeps the forced stock RandomJump off a null controller
    { "isOptimize 1/5 Update (RandomJump = T3 tick)", T3_RVA_T1_TICKGATE, 0x39420668u, 0x52800028u, 1 },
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
        int gate = t3_word_gate(p->rva, g_t3_groups[0].state);
        if (gate == 0) { left++; continue; }     // core (H_TICK) still pending: decide later
        if (gate < 0) {
            LOGW("ai: %s @rva %#x NOT applied: H_TICK not installed (Tier 3 off or refused); Update gate stays stock",
                 p->name, p->rva);
            g_t3_word_done[i] = 1; continue;
        }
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
        LOGW("ai: NOT applied: %s rva=%#x word %08x expected %08x enc=%d%s", AI_WORD_PATCHES[i].name,
             AI_WORD_PATCHES[i].rva, r ? 0 : w, AI_WORD_PATCHES[i].expect, AI_WORD_PATCHES[i].enc,
             t3_word_gate(AI_WORD_PATCHES[i].rva, g_t3_groups[0].state) == 0 ? " (waiting for H_TICK: core pending)" : "");
    }
}
