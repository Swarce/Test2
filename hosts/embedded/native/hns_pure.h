// Hide and seek (GameMode 7), platform-free part. Wave W0 (design DESIGN_browser_hns_polish.md Part C, checker K3; user
// decision of 2026-12-10: the wait label shows the countdown). boot.c / hns.c use it on the device; hns_selftest.c (run by
// build-boot.sh) checks it on the build host. No game code: only RVAs, expected instruction words and our own rules.
//
// What W0 does (the master client offline is the local game, so the client already runs the whole round: timers 30/45/300 s,
// the role draw, the left counts, the win check and the result):
//   1. the wait label (HNS_WORD_PATCHES): MutiplayHideNSeekWindow::RefreshWaitStartLabel shows "waiting for players:
//      {Room.PlayerCount}/10" while WAITSTARTTIME > 19; offline PlayerCount is 1, so the HUD read "1/10" for the first 10 s
//      (both device runs in mode 7 ended there). One clear word turns the `b.le` after `cmp w20,#0x13` into `b`, so the
//      countdown label shows from 30 (checker K3.3, option b).
//   2. spawn fallbacks (HNS_SPAWN_CASES): SpawnPositionManager::OnlinePlayerSpawn cases 4 (seeker), 5 (hider), 6 (wait)
//      fall back to all_Spawn (list 3) when the map has no such birth blocks (map 33 has none), as list 2 already does
//      (embMATCH5). Before, the human started in the map corner (0,3,0) and a human seeker was moved back there.
//   3. log lines (hns.c, two TF_HNS entries of trace_targets.h): phase changes with the character list, the draw and the
//      round end. They answer the W1 questions: is the human in the character list, how many seekers are drawn, does the
//      round end at the seek phase.
// Switch: files/cnr_no_hns (CNR_MARKER_NO_HNS, read once at the loader's start) turns all three off.
#ifndef CNR_HNS_PURE_H
#define CNR_HNS_PURE_H
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include "stub.h"

// 1 when boot.c's gate thread installs the W0 words (the wait label and the spawn fallbacks 4/5/6); the log hooks follow
// the same switch through cnr_trace_wanted (trace_targets.h).
static inline int hns_w0_wanted(int no_hns) { return !no_hns; }

// ---- 1. the wait label --------------------------------------------------------------------------------------------
// 0x44C7D30 cmp w20,#0x13 ; 0x44C7D34 b.le 0x44C7D94 (the countdown label "InGame_WaittingStart: {n}") ; the fall-through
// builds "Survival_WaitJoin: {PlayerCount}/10". Clear at rest (disk word = memory word, chk/w.py), so it lands at tick 0.
#define HNS_LABEL_RVA       0x44C7D34ULL
#define HNS_LABEL_TARGET    0x44C7D94ULL
static const cnr_word_patch_t HNS_WORD_PATCHES[] = {
    { "MutiplayHideNSeekWindow::RefreshWaitStartLabel: countdown from 30 (b.le -> b, no 'waiting for players 1/10')",
      HNS_LABEL_RVA, 0x5400030Du, 0x14000018u },
};
#define N_HNS_WORD_PATCHES ((int)(sizeof(HNS_WORD_PATCHES) / sizeof(HNS_WORD_PATCHES[0])))

// ---- 2. spawn fallbacks -------------------------------------------------------------------------------------------
// OnlinePlayerSpawn(int) switch cases (HTProtect-encrypted at rest; decoded words): `ldr x1,[x19,#list] ; cbnz x1,0x32FCC88
// ; b <NRE>`. SpawnPositionManager fields: seeker_Spawn +0x78, hider_Spawn +0x80, wait_Spawn +0x88, all_Spawn +0xA0.
// Player_HideNSeek::GetSpawnPoint maps team 0/1 -> 6, team 4 -> 4, team 5 -> 5. The common path (0x32FCC88, `ldr w8,[x1,#0x18]`)
// and case 3 (0x32FCCD4, `ldr x1,[x19,#0xa0]`) are the ones list 2's fallback already uses (boot.c SPAWN_COMMON_RVA /
// SPAWN_CASE3_RVA, which must equal these).
#define HNS_SPAWN_COMMON_RVA   0x32FCC88ULL
#define HNS_SPAWN_COMMON_WORD  0xB9401828u
#define HNS_SPAWN_CASE3_RVA    0x32FCCD4ULL
#define HNS_SPAWN_CASE3_WORD   0xF9405261u
typedef struct { int list; uint64_t rva; uint32_t expect; const char *what; } hns_spawn_case_t;
static const hns_spawn_case_t HNS_SPAWN_CASES[] = {
    { 4, 0x32FCCE0ULL, 0xF9403E61u, "seeker_Spawn" },   // ldr x1,[x19,#0x78]
    { 5, 0x32FCCECULL, 0xF9404261u, "hider_Spawn" },    // ldr x1,[x19,#0x80]
    { 6, 0x32FCCF8ULL, 0xF9404661u, "wait_Spawn" },     // ldr x1,[x19,#0x88]
};
#define N_HNS_SPAWN_CASES ((int)(sizeof(HNS_SPAWN_CASES) / sizeof(HNS_SPAWN_CASES[0])))
// The list field a case word loads (`ldr x1,[x19,#imm12*8]`), or -1.
static inline int hns_ldr_list_offset(uint32_t w) {
    return (w & 0xFFC003FFu) == 0xF9400261u ? (int)(((w >> 10) & 0xFFFu) * 8u) : -1;
}

// ---- 3. phase changes ---------------------------------------------------------------------------------------------
// HideNSeekGamePhase: 0 WaitingPlayer, 1 Countdown, 2 WaitingHiding (hide phase: the draw ran at WAITSTARTTIME == 0),
// 3 InGame (seek phase), 4 Finished.
#define HNS_PHASES 5
static inline const char *hns_phase_name(int p) {
    static const char *const n[HNS_PHASES] = { "waiting", "countdown", "hiding", "seeking", "finished" };
    return p >= 0 && p < HNS_PHASES ? n[p] : "?";
}
// set_CurPhase is called every frame with the current phase; the stock setter returns early when the static already holds
// it. hns_h_phase first compares `np` with the value it saw last (one atomic exchange, no reads; the battle start resets
// it to -1, so a new match never inherits the last phase of the previous one); only on a new value does it read the
// static and log, if this says the static differs (a real change; -1 = not readable counts as a change).
static inline int hns_phase_is_change(int cur_static, int np) { return cur_static != np; }

// One character of NetworkCharacter.GetAllCharacters(): isAIplayer (+0x88), playerId (+0xCC; a bot's is its viewID),
// GetTeam() (bots: +0xC8; the local human: PlayerLogic.team). Teams: 0/1 none, 4 seeker, 5 hider.
typedef struct { uint8_t is_ai; int32_t pid; int32_t team; } hns_char_t;
typedef struct {
    int n;               // characters in the list (GetAllCharactersNum: the draw needs exactly 12 for 3 seekers)
    int bots, humans;
    int seek, hide, noteam, other;
    int human_present;   // a non-AI character with the local actor id is in the list
    int human_team;      // its team (-1 if absent)
    int collide;         // bots whose playerId equals the local actor id (the dictionary drops the human: K3.6)
} hns_sum_t;
static inline void hns_summarize(const hns_char_t *c, int n, int32_t local_id, hns_sum_t *s) {
    s->n = n; s->bots = s->humans = s->seek = s->hide = s->noteam = s->other = 0;
    s->human_present = 0; s->human_team = -1; s->collide = 0;
    for (int i = 0; i < n; i++) {
        if (c[i].is_ai) { s->bots++; if (local_id >= 0 && c[i].pid == local_id) s->collide++; }
        else {
            s->humans++;
            if (local_id >= 0 && c[i].pid == local_id && !s->human_present) { s->human_present = 1; s->human_team = c[i].team; }
        }
        if (c[i].team == 4) s->seek++;
        else if (c[i].team == 5) s->hide++;
        else if (c[i].team == 0 || c[i].team == 1) s->noteam++;
        else s->other++;
    }
}
// Seekers the stock draw gives N characters (HideNSeekMode::Check: N <= 5 aborts with phase 4, 6..11 -> 2, exactly 12 -> 3,
// more than 12 -> no roles). The thresholds here and in hns_end_reading assume HideNSeekMode.isTest (+0x11) == false, as in
// normal play: with isTest the stock code aborts only at N <= 1 (Check 0x3353484 csinc 5/1) and leaves phase 0 at N >= 2
// instead of 10 (Update 0x33544A4 csel 10/2). The static set_CurPhase hook has no `this`, so only the log wording is
// affected; the game's own decisions are untouched.
static inline int hns_draw_seekers(int n) { return n <= 5 ? 0 : n < 12 ? 2 : n == 12 ? 3 : 0; }

// Our reading of the counts at the edge into phase 4 (the result screen is what counts). The game ends the round once the
// hide phase is over: HIDERLEFTNUM == 0 with time left -> seekers win; ROUND == 0 or SEEKERLEFTNUM == 0 -> hiders win.
static inline const char *hns_end_reading(const hns_sum_t *s, int reached_seek_phase) {
    if (s->n >= 0 && s->n <= 5 && !reached_seek_phase) return "aborted at the draw (5 or fewer characters)";
    if (s->seek == 0 && s->hide == 0) return "no seeker and no hider left (no roles reached a character)";
    if (s->hide == 0) return "no hider left: seekers win";
    if (s->seek == 0) return "no seeker left: hiders win";
    return "seekers and hiders left: time up, hiders win";
}

// Role RPCs sent by the draw (SendHideNSeekModeAllocRoleRPC: target = PhotonPlayer.Find(playerId), null for a bot whose
// viewID matches no player). Reset at the battle start.
typedef struct { int n, seek, hide, to_none, to_local; } hns_rpc_t;
static inline void hns_rpc_add(hns_rpc_t *r, int has_target, int32_t target_id, int32_t local_id, int hider) {
    r->n++;
    if (hider) r->hide++; else r->seek++;
    if (!has_target) r->to_none++;
    else if (local_id >= 0 && target_id == local_id) r->to_local++;
}

// "pid:team<a|H>" per character, '!' after a bot whose id equals the local actor id; truncated with "..." to fit `cap`.
static inline void hns_format_chars(const hns_char_t *c, int n, int32_t local_id, char *buf, size_t cap) {
    if (!cap) return;
    size_t o = 0;
    buf[0] = 0;
    for (int i = 0; i < n; i++) {
        char one[40];
        int k = snprintf(one, sizeof one, "%s%d:%d%s%s", i ? " " : "", (int)c[i].pid, (int)c[i].team, c[i].is_ai ? "a" : "H",
                         c[i].is_ai && local_id >= 0 && c[i].pid == local_id ? "!" : "");
        if (k < 0) break;
        if (o + (size_t)k + 4 >= cap) { if (o + 4 <= cap) { memcpy(buf + o, " ...", 4); o += 4; } break; }
        memcpy(buf + o, one, (size_t)k);
        o += (size_t)k;
    }
    buf[o < cap ? o : cap - 1] = 0;
}

// =====================================================================================================================
// W1: bot roles, disguise, death rule, cleanup (hns_bots.c, group "hns" of ai_hooks.c; design Part C W1 with the checker's
// K3.1/K3.2/K3.5 and the user decision of 2026-12-10: the stock random draw stays). Platform-free; every rule hns_bots.c
// applies on the device is here and host-tested by hns_selftest.c. No game code: RVAs, expected words, our own rules.
// =====================================================================================================================
#include <math.h>

// ---- the role hook (H_ROLE): NetworkLogic::SendHideNSeekModeAllocRoleRPC(PhotonPlayer target, bool roleIsHider) ------
// Static, encrypted at rest (decoded first word `sub sp,sp,#0x40`). The draw (HideNSeekMode::Check) calls it from four
// sites inside a foreach over GetAllCharacters(); at each call the foreach's current NetworkCharacter sits at the CALLER's
// sp+0x30 (`str x8,[sp,#0x30]` before `ldr w0,[x8,#0xcc]` ... bl), which is the callee's entry sp+0x30. Target is
// PhotonPlayer.Find(nc.playerId): null for a bot (no PhotonPlayer), so the stock RPC reaches nobody and bots kept team 1.
// The trace-handler API passes only x0..x4, so the hook is an ai_hooks-style no-link slot with one extra instruction,
// `mov x4, sp`, before the branch (checker K3.1): C gets (target, hider, mi, x3, entry sp) and lr = the draw's return
// address (__builtin_return_address(0)). x4..x7 are free (the method has 3 argument registers).
#define HNS_ROLE_RVA     0x331FB3CULL
#define HNS_ROLE_W0      0xD10103FFu     // sub sp,sp,#0x40 (PC-independent: runs from the trampoline)
#define HNS_ROLE_NC_SP   0x30
// The draw's return addresses (BL+4) and the role each passes in w1 (dg6: 0x3353668 / 0x3353C3C `mov w1,#1`,
// 0x3353CC0 / 0x3353DD8 `mov w1,wzr`).
static const struct { uint64_t ra; int hider; } HNS_ROLE_CALLERS[] = {
    { 0x335366CULL, 1 }, { 0x3353C40ULL, 1 }, { 0x3353CC4ULL, 0 }, { 0x3353DDCULL, 0 },
};
#define N_HNS_ROLE_CALLERS ((int)(sizeof(HNS_ROLE_CALLERS) / sizeof(HNS_ROLE_CALLERS[0])))
// The role a draw call site passes (1 hider, 0 seeker), or -1 when `ra_rva` is not one of the draw's four calls.
// The BL words at those sites (ra - 4), read with dg6 from the decrypted dump: each is `bl 0x331FB3C`.
static const uint32_t HNS_ROLE_CALLER_BL[] = { 0x97FF3135u, 0x97FF2FC0u, 0x97FF2F9Fu, 0x97FF2F59u };
static inline int hns_role_caller(uint64_t ra_rva) {
    for (int i = 0; i < N_HNS_ROLE_CALLERS; i++) if (HNS_ROLE_CALLERS[i].ra == ra_rva) return HNS_ROLE_CALLERS[i].hider;
    return -1;
}
// What H_ROLE does with one call. FORWARD: run the stock RPC (the human, or anything we cannot vouch for). BOT: give the
// bot its role ourselves and skip the RPC (it would reach nobody). BOT_AND_FORWARD: a bot whose viewID equals the local
// actor id (checker K3.6): the dictionary then lost the human, and Find() returned the local player, so the stock RPC is
// the human's only role; the bot gets the same role too (the human fallback without a second managed call).
enum { HNS_RA_FORWARD = 0, HNS_RA_BOT, HNS_RA_BOT_AND_FORWARD };
static inline int hns_role_action(int caller_role, int hider_arg, int nc_ok, int is_ai, int target_is_local) {
    if (caller_role < 0 || caller_role != (hider_arg & 1) || !nc_ok || !is_ai) return HNS_RA_FORWARD;
    return target_is_local ? HNS_RA_BOT_AND_FORWARD : HNS_RA_BOT;
}
// The slot: 12 words (0x30 bytes, 16-byte aligned) of the shared hook slab.
//   +00 mov x4,sp ; +04 ldr x16,#0xC ; +08 br x16 ; +0C nop ; +10 .quad fn
//   +18 <displaced first word> ; +1C ldr x16,#0xC ; +20 br x16 ; +24 nop ; +28 .quad site+4      (= the original)
#define HNS_ROLE_SLOT_WORDS 12
#define HNS_ROLE_ORIG_WORD  6
static inline void hns_encode_role_slot(uint32_t s[HNS_ROLE_SLOT_WORDS], uint64_t fn, uint32_t w0, uint64_t back) {
    s[0] = 0x910003E4u;                          // mov x4, sp   (add x4, sp, #0)
    s[1] = 0x58000070u; s[2] = 0xD61F0200u; s[3] = 0xD503201Fu;
    s[4] = (uint32_t)fn; s[5] = (uint32_t)(fn >> 32);
    s[6] = w0;
    s[7] = 0x58000070u; s[8] = 0xD61F0200u; s[9] = 0xD503201Fu;
    s[10] = (uint32_t)back; s[11] = (uint32_t)(back >> 32);
}

// ---- the per-character getters (H_GST / H_GPOS / H_GID / H_GHT) ------------------------------------------------------
// NetworkCharacter::GetHideNSeekState / GetHideNSeekBlockPosition / GetHideNSeekBlockID / GetHideNSeekHideTime read the
// character's PhotonPlayer properties "s" / "sp" / "t" / "u" and return 0 (null) for a bot. Bots draw through
// NetPlayerController::UpdateNetPlayerModeInfo (mode-7 branch 0x32BEB2C), which applies state (set__hideNSeekState ->
// SwitchToHideState, only with team 5) and then the block id (set__hiderItemId -> CreateHiderBlock, only with team 5 and a
// non-zero id); SwitchToHideState(1) reads the block position byte[3] (length >= 3). So the getters ARE the bots'
// disguise interface. All four are encrypted at rest; first word `str x30,[sp,#-0x20]!` each.
#define HNS_GETTERS 4
static const struct { const char *name; uint64_t rva; uint32_t expect; } HNS_GETTER_SITES[HNS_GETTERS] = {
    { "NetworkCharacter::GetHideNSeekState",         0x32AABECULL, 0xF81E0FFEu },
    { "NetworkCharacter::GetHideNSeekBlockPosition", 0x32AACC0ULL, 0xF81E0FFEu },
    { "NetworkCharacter::GetHideNSeekBlockID",       0x32AADACULL, 0xF81E0FFEu },
    { "NetworkCharacter::GetHideNSeekHideTime",      0x32AAE80ULL, 0xF81E0FFEu },
};
// HitBox_Player::TakeDamage(DamageEventArgs) 0x320D840 (encrypted; `sub sp,sp,#0x1b0`), the T4 safety net (H_HBX). A bot's
// disguise (the "HiderItem" child made by NetPlayerController::CreateHiderBlock, non-trigger collider) carries the
// remote-player hitbox, whose TakeDamage calls only NetworkCharacter::OnDamaged (hit effects, a damage RPC to the owner,
// which a bot does not have). A bot's own HitBox_AIPlayer::TakeDamage (0x320D508) calls NetworkCharacter::OnDamaged AND
// AILogic::OnDamaged. H_HBX runs the stock method and then, when the hitbox belongs to a tracked mode-7 bot, the
// missing AILogic::OnDamaged, so shooting a bot's disguise damages it either way (risk T4a; HitBox_AIPlayer overrides
// TakeDamage, so a disguise that already carries the AI hitbox never reaches this hook and nothing is doubled).
#define HNS_HBX_RVA      0x320D840ULL
#define HNS_HBX_W0       0xD106C3FFu
#define HNS_HBX_NC       0x40            // HitBox_Player -> NetworkCharacter (TakeDamage 0x320D910 `ldr x21,[x20,#0x40]`)

// ---- the bot table ---------------------------------------------------------------------------------------------------
// One entry per character the draw handed a role through H_ROLE (bots; the human's NetworkCharacter is remembered apart
// for the seekers' targeting). Pointers are compared only; the device glue validates them (m_CachedPtr unchanged) before
// any dereference. Frames are Time.frameCount; staged values only ever take effect LATER than asked, never earlier.
#define HNS_MAX_BOTS 16
#define HNS_TEAM_SEEKER 4
#define HNS_TEAM_HIDER  5
typedef struct {
    uintptr_t nc, nc_native, ai;     // ai: the bot's AILogic (found through the Tier 3 table), 0 = not known yet
    int32_t pid;
    uint8_t used, role;              // role: the team the draw gave (4/5)
    uint8_t dead;                    // a hider that died: now a seeker (team 4 staged), hide time frozen
    uint8_t state;                   // wanted getter state: 1 hidden (from frame state_frame), 0 visible
    uint8_t placed;                  // a voxel of ours stands at cell (HiderBecomeBlock): on the cleanup list
    uint8_t frozen;                  // its NavMeshAgent was disabled by us (seeker in the hide phase, hidden hider)
    uint8_t warped;                  // placed at the draw (or tried): a seeker on its birth, a hider off a seeker birth
    uint8_t flushed;                 // hider: found while hidden and flushed out (W1 detection)
    uint16_t block;                  // disguise block id (0 = none)
    int32_t id_frame;                // block id visible from this frame on (0 = never)
    int32_t state_frame;             // state 1 visible from this frame on
    int32_t team4_frame;             // death: team 4 is set at this frame (0 = none pending)
    int32_t cell[3];
    float hide_t0, hide_acc; uint8_t hide_run;   // seconds survived as a hider in the seek phase (prop "u")
    float next_try;                  // hider: next hide attempt (Time.time)
    float unhide_t;                  // hider: when it was flushed out
    float next_detect;               // seeker: next detection check
    float next_onmesh;               // seeker: next "still on the nav mesh" check (K4 mitigation on map 32)
    uint8_t offmesh_n;               // seeker: off-mesh moves this match (K4 mitigation; at most HNS_OFFMESH_MAX)
    uintptr_t pos_arr; uint32_t pos_gch;   // the bot's byte[3] for GetHideNSeekBlockPosition (strong GC handle)
    // W2 (hns_pure.h "W2" below): the walking goal (a hiding spot, a flee point or a sweep point), its progress, the
    // seeker's sector and visited points, the hider's flee triggers.
    float goal[3];                   // where the bot walks (answered by FindClosetTarget / FindFarTarget, set with SetDestination)
    uint8_t goal_kind;               // HNS_GOAL_* (0 = none)
    uint8_t arrived;                 // reached the goal (it stays the answer, so stock does not walk the bot away)
    uint8_t spot_tries;              // hiding spots chosen this match (the first + re-picks after a stuck walk)
    uint8_t flee_req;                // hider: flee at the next tick (damaged, found, nervous)
    uint8_t flee_why;                // HNS_FLEE_* of the pending / last flee
    uint8_t rolled;                  // hider: the nervous roll of the current "seeker close" episode was made
    int16_t sector;                  // seeker: its sweep sector (-1 = not assigned yet)
    int16_t goal_ix;                 // seeker: the point index of the current sweep goal (-1 = none)
    float chk_t, chk_d;              // goal progress: last check time and distance (hns_goal_step)
    float next_dest;                 // next SetDestination refresh
    float near_t0;                   // hider: when the current "seeker within HNS_NEAR_M" episode began (0 = none)
    float chase_until;               // seeker: no sweep goal until then (it is fighting / searching a target)
    float pause_until;               // seeker: looks around at a reached sweep point until then
    float next_look;                 // seeker: next acquisition check while the stock machine has it in PatrolState
    float letgo_next;                // seeker: N3 let-go retry after a refused switch (Time.time)
    float human_hurt_t;              // seeker: N3 review, when the human hider last damaged it (any weapon; 0 = never)
    uint8_t letgo_refused;           // seeker: N3 review, counted in the current lapse: 1 = let-go refused, 2 = held (hurt)
    uint64_t vis[4];                 // seeker: visited sweep points (bit i = point i, HNS_PTS_MAX = 256)
    float bad_goal[3]; uint8_t has_bad;   // hider: the last spot it got stuck walking to (avoided like another hider's spot)
    uint8_t hide_fails;              // hider: refused hides at the reached spot (HNS_SPOT_HIDE_FAILS drops the spot)
} hns_bot_t;
typedef struct { hns_bot_t b[HNS_MAX_BOTS]; int n; } hns_tab_t;

static inline int hns_tab_find(const hns_tab_t *t, uintptr_t nc) {
    if (!nc) return -1;
    for (int i = 0; i < HNS_MAX_BOTS; i++) if (t->b[i].used && t->b[i].nc == nc) return i;
    return -1;
}
// Adds (or re-roles) a character; returns its index or -1 when the table is full. `frame` is the current frame: a hider's
// block id becomes visible one frame later (the bot view applies the team first: staged transition, design C.2).
static inline int hns_tab_role(hns_tab_t *t, uintptr_t nc, uintptr_t native, int32_t pid, int role, uint16_t block, int32_t frame) {
    int i = hns_tab_find(t, nc);
    if (i < 0) {
        for (int k = 0; k < HNS_MAX_BOTS; k++) if (!t->b[k].used) { i = k; break; }
        if (i < 0) return -1;
        memset(&t->b[i], 0, sizeof t->b[i]);
        t->b[i].used = 1; t->n++;
        t->b[i].sector = -1; t->b[i].goal_ix = -1;
    }
    hns_bot_t *b = &t->b[i];
    b->nc = nc; b->nc_native = native; b->pid = pid; b->role = (uint8_t)role;
    b->dead = 0; b->state = 0; b->state_frame = 0; b->team4_frame = 0;
    b->block = role == HNS_TEAM_HIDER ? block : 0;
    b->id_frame = b->block ? frame + 1 : 0;
    return i;
}
// The team the bot should have now (4/5), as the left counts see it.
static inline int hns_team(const hns_bot_t *b) { return b->role == HNS_TEAM_HIDER && !b->dead ? HNS_TEAM_HIDER : HNS_TEAM_SEEKER; }
static inline int hns_is_hider(const hns_bot_t *b) { return b->used && b->role == HNS_TEAM_HIDER && !b->dead; }

// Getter values for a tracked bot at frame `f` (the stock getter answers for everything else).
static inline int32_t hns_get_state(const hns_bot_t *b, int32_t f) {
    return hns_is_hider(b) && b->state == 1 && b->placed && b->state_frame && f >= b->state_frame ? 1 : 0;
}
static inline int32_t hns_get_block(const hns_bot_t *b, int32_t f) {
    return hns_is_hider(b) && b->block && b->id_frame && f >= b->id_frame ? (int32_t)b->block : 0;
}
static inline int32_t hns_get_hidetime(const hns_bot_t *b, float now) {
    if (b->role != HNS_TEAM_HIDER) return 0;
    float s = b->hide_acc + (b->hide_run && now >= b->hide_t0 ? now - b->hide_t0 : 0.f);
    return s > 0.f && s < 100000.f ? (int32_t)s : 0;
}
static inline void hns_hidetime_start(hns_bot_t *b, float now) { if (hns_is_hider(b) && !b->hide_run) { b->hide_t0 = now; b->hide_run = 1; } }
static inline void hns_hidetime_stop(hns_bot_t *b, float now) {
    if (b->hide_run) { if (now >= b->hide_t0) b->hide_acc += now - b->hide_t0; b->hide_run = 0; }
}

// Hide (staged): the block id must have been visible for at least one frame before the state turns 1. 1 = may hide now.
static inline int hns_can_hide(const hns_bot_t *b, int32_t f) {
    return hns_is_hider(b) && !b->placed && b->block && b->id_frame && f >= b->id_frame + 1;
}
// After HiderBecomeBlock(block, cell) succeeded at frame f: the cell joins the cleanup list; state 1 from the next frame
// (the position bytes are written before, SwitchToHideState(1) reads them).
static inline void hns_did_hide(hns_bot_t *b, const int32_t cell[3], int32_t f) {
    b->placed = 1; memcpy(b->cell, cell, sizeof b->cell);
    b->state = 1; b->state_frame = f + 1; b->flushed = 0;
}
// Unhide at frame f (flushed out, death, cleanup): the state is 0 at once; returns 1 when the caller must remove the
// voxel at b->cell (HiderBecomePlayer), which this call takes off the cleanup list. A death also stages team 4 for the
// next frame (design C.2: state 0 -> next frame team 4) and freezes the hide time.
enum { HNS_UNHIDE_FLUSH = 0, HNS_UNHIDE_DEATH, HNS_UNHIDE_CLEANUP };
static inline int hns_unhide(hns_bot_t *b, int why, int32_t f, float now) {
    int had = b->placed;
    b->placed = 0; b->state = 0; b->state_frame = 0;
    if (why == HNS_UNHIDE_DEATH && b->role == HNS_TEAM_HIDER && !b->dead) {
        b->dead = 1; b->team4_frame = f + 1; hns_hidetime_stop(b, now);
    } else if (why == HNS_UNHIDE_FLUSH) { b->flushed = 1; b->unhide_t = now; }
    return had;
}
static inline const char *hns_unhide_name(int why) {
    return why == HNS_UNHIDE_DEATH ? "death" : why == HNS_UNHIDE_CLEANUP ? "cleanup" : "found";
}
// 1 once when the staged team 4 is due (clears it).
static inline int hns_team4_due(hns_bot_t *b, int32_t f) {
    if (!b->team4_frame || f < b->team4_frame) return 0;
    b->team4_frame = 0; return 1;
}
// The cleanup list: every cell of ours still standing, each exactly once (the unhide clears it). Returns the count.
static inline int hns_cleanup_list(hns_tab_t *t, int32_t (*cells)[3], int cap, int32_t f, float now) {
    int n = 0;
    for (int i = 0; i < HNS_MAX_BOTS; i++) {
        hns_bot_t *b = &t->b[i];
        if (!b->used || !b->placed) continue;
        if (n < cap) memcpy(cells[n], b->cell, sizeof b->cell);
        n++;
        hns_unhide(b, HNS_UNHIDE_CLEANUP, f, now);
    }
    return n < cap ? n : cap;
}
static inline int hns_placed_count(const hns_tab_t *t) {
    int n = 0;
    for (int i = 0; i < HNS_MAX_BOTS; i++) if (t->b[i].used && t->b[i].placed) n++;
    return n;
}
static inline int hns_frozen_count(const hns_tab_t *t) {
    int n = 0;
    for (int i = 0; i < HNS_MAX_BOTS; i++) if (t->b[i].used && t->b[i].frozen) n++;
    return n;
}
// W1 switched off during a match (the kill switch, or files/cnr_no_hns at run time): one restore pass, which removes every
// voxel of ours AND gives every agent we disabled back (seekers frozen at the draw, hidden hiders), also when no hider has
// hidden yet (the first 10 s of the hide phase, or every hide refused). `done`: the pass already ran this match.
static inline int hns_off_restore_due(const hns_tab_t *t, int done) {
    return !done && (hns_placed_count(t) > 0 || hns_frozen_count(t) > 0);
}

// ---- hiding: where and when -------------------------------------------------------------------------------------------
// The cell the human's hiding uses (HideNSeekModeHidingCtrl::HideNSeekCheckCanHide, 0x355A6F0..0x355A980): each axis
// subtracts MapInterface.NewMapEngineOffsetX0Z in SINGLE precision (0x355A720 `fsub s13,s12,s13`, likewise 0x355A808 /
// 0x355A8BC), widens to double (0x355A730 `fcvt d12,s13`) and rounds with Math.Round, ties to even; then CanHide(ref cell).
static inline int32_t hns_round_even(double v) {
    double r = floor(v), d = v - r;
    if (d > 0.5 || (d == 0.5 && fmod(r, 2.0) != 0.0)) r += 1.0;
    return (int32_t)r;
}
static inline void hns_cell(const float pos[3], const float off[3], int32_t cell[3]) {
    for (int k = 0; k < 3; k++) cell[k] = hns_round_even((double)(float)(pos[k] - off[k]));   // the cast drops any excess precision
}
// Cells tried around the bot when CanHide refuses its own cell: here, then the four neighbours, then one up.
#define HNS_HIDE_TRIES 6
static inline void hns_hide_try_cell(const int32_t base[3], int k, int32_t out[3]) {
    static const int8_t d[HNS_HIDE_TRIES][3] = { { 0, 0, 0 }, { 1, 0, 0 }, { -1, 0, 0 }, { 0, 0, 1 }, { 0, 0, -1 }, { 0, 1, 0 } };
    int j = k >= 0 && k < HNS_HIDE_TRIES ? k : 0;
    for (int a = 0; a < 3; a++) out[a] = base[a] + d[j][a];
}
// GetHideNSeekBlockPosition's byte[3]: SwitchToHideState converts each byte with ucvtf, so only cells 0..255 fit.
static inline int hns_cell_fits_bytes(const int32_t c[3]) {
    for (int k = 0; k < 3; k++) if (c[k] < 0 || c[k] > 255) return 0;
    return 1;
}
// W1 hiders hide where they stand 10 s into the hide phase (35 s left of 45; design C.3 step 6), retrying every second
// until the seek phase. A hider that was flushed out re-hides once no seeker is within 6 m and 8 s have passed.
#define HNS_HIDE_AFTER_S   10.0f
#define HNS_HIDE_RETRY_S   1.0f
#define HNS_REHIDE_AFTER_S 8.0f
#define HNS_REHIDE_CLEAR_M 6.0f
static inline int hns_hide_due(int phase, float now, float t2, float next_try) {
    return phase == 2 && t2 > 0.f && now >= t2 + HNS_HIDE_AFTER_S && now >= next_try;
}
static inline int hns_rehide_due(int phase, float now, float unhide_t, float nearest_seeker_m, float next_try) {
    return phase == 3 && now >= unhide_t + HNS_REHIDE_AFTER_S && nearest_seeker_m >= HNS_REHIDE_CLEAR_M && now >= next_try;
}

// ---- seekers ----------------------------------------------------------------------------------------------------------
// Master-client duty the draw leaves out (checker K3.2): a bot that gets team 4 from H_ROLE is not moved, so bot seekers
// would stand among the hiders for the whole hide phase. In phase 2 each bot seeker is placed once and frozen (its
// NavMeshAgent disabled, as AILogic::Respawn does around its own transform move; AILogic::SetDestination checks
// agent.enabled first, so the stock state machine's moves are no-ops), and unfrozen at the seek phase. Where: a seeker
// birth (SpawnPositionManager.seeker_Spawn, list 4) when the map has them (map 32), else the nav point farthest from the
// hiders (map 33 has no seeker births and no cage).
// Index of the point whose nearest "avoid" point (x/z distance) is farthest, -1 without points; with nothing to avoid, 0.
static inline int hns_pick_far(const float (*pts)[3], int n, const float (*avoid)[3], int m) {
    int best = -1; float bd = -1.f;
    for (int i = 0; i < n; i++) {
        float dmin = 1e30f;
        for (int j = 0; j < m; j++) {
            float dx = pts[i][0] - avoid[j][0], dz = pts[i][2] - avoid[j][2], d = dx * dx + dz * dz;
            if (d < dmin) dmin = d;
        }
        if (dmin > bd) { bd = dmin; best = i; }
    }
    return best;
}
// Hiders at the draw: the bots spawn on all_Spawn, which holds the seeker births too (map 32: 12 seeker + 14 hider
// births), so about half of the bot hiders would start, and hide, right next to the bot seekers placed on those births.
// In phase 2 each bot hider that stands within HNS_HIDER_CLEAR_M (x/z) of a seeker birth is moved once to a hider birth
// (SpawnPositionManager.hider_Spawn, list 5) that is itself clear of every seeker birth, taken in turn; on maps without
// hider births (33) nothing moves.
#define HNS_HIDER_CLEAR_M 6.0f
// Index of the first point within r (x/z) of p, or -1.
static inline int hns_near_any(const float p[3], const float (*pts)[3], int n, float r) {
    for (int i = 0; i < n; i++) {
        float dx = pts[i][0] - p[0], dz = pts[i][2] - p[2];
        if (dx * dx + dz * dz < r * r) return i;
    }
    return -1;
}
// The hider birth for the k-th moved hider: the clear hider births (none within HNS_HIDER_CLEAR_M of a seeker birth) in
// turn, -1 when there is none.
static inline int hns_pick_hider_birth(const float (*hb)[3], int nh, const float (*sb)[3], int ns, int k) {
    int clear = 0;
    for (int i = 0; i < nh; i++) if (hns_near_any(hb[i], sb, ns, HNS_HIDER_CLEAR_M) < 0) clear++;
    if (!clear) return -1;
    int want = (k < 0 ? 0 : k) % clear;
    for (int i = 0; i < nh; i++)
        if (hns_near_any(hb[i], sb, ns, HNS_HIDER_CLEAR_M) < 0 && want-- == 0) return i;
    return -1;
}
// Targeting (H_CHK in mode 7): hiders never acquire anyone; seekers, in the seek phase only, acquire the nearest hider that
// is NOT hidden, within HNS_SEE_M, inside the bot's view cone (full angle, as CheckEnemy's argument: the stock code halves
// it) and with a clear eye line. Hidden hiders are found only through detection (below), never by the stock acquisition.
#define HNS_SEE_M 25.0f
static inline int hns_in_cone(float fx, float fz, float dx, float dz, float full_deg) {
    float lf = sqrtf(fx * fx + fz * fz), ld = sqrtf(dx * dx + dz * dz);
    if (ld < 0.5f) return 1;                    // standing on it
    if (lf < 1e-4f || !(full_deg > 0.f)) return 0;
    float c = (fx * dx + fz * dz) / (lf * ld);
    return c >= cosf(full_deg * 0.5f * 3.14159265f / 180.f);
}
// Detection of a hidden hider (design C.2): a seeker within 5 m with a clear line to a point in front of the cell finds
// it with chance 0.15 + 0.35 * (1 - d/5) per check (every 0.5 s); at most HNS_DETECT_LC Linecasts per frame in total.
// A found bot hider is flushed out (unhidden; its agent back on) and becomes a normal target.
#define HNS_DETECT_M      5.0f
#define HNS_DETECT_EVERY  0.5f
#define HNS_DETECT_LC     4
static inline float hns_detect_chance(float d) {
    if (!(d >= 0.f) || d >= HNS_DETECT_M) return 0.f;
    return 0.15f + 0.35f * (1.f - d / HNS_DETECT_M);
}
// The per-frame Linecast budget (detection and the seekers' targeting share it): HNS_DETECT_LC per frame. 1 = may cast.
typedef struct { int32_t frame; int left; } hns_lc_t;
static inline int hns_lc_take(hns_lc_t *lc, int32_t frame) {
    if (lc->frame != frame) { lc->frame = frame; lc->left = HNS_DETECT_LC; }
    if (lc->left <= 0) return 0;
    lc->left--; return 1;
}
// K4 mitigation (a seeker off the nav mesh is moved to the nearest nav point): at most HNS_OFFMESH_MAX moves per seeker
// per match (a point that does not register as on the mesh would otherwise move it every check), and at most
// HNS_OFFMESH_LINES log lines per match.
#define HNS_OFFMESH_MAX   3
#define HNS_OFFMESH_LINES 8
static inline int hns_offmesh_may_move(const hns_bot_t *b) { return b->offmesh_n < HNS_OFFMESH_MAX; }

// ---- what the Tier 3 hooks do for a tracked mode-7 bot -----------------------------------------------------------------
// AttackState::Execute (H_EXEC): skipped for a hider (hiders never shoot; a hider that stock OnDamaged retargeted stays
// still) and for a seeker frozen in the hide phase. CheckEnemy (H_CHK): -1 = not ours (stock), else the hns answer.
static inline int hns_exec_skip(const hns_bot_t *b) { return b && b->used && (hns_is_hider(b) || b->frozen); }

// =====================================================================================================================
// W2: hider and seeker behaviour, basic (design Part C W2 / C.3 step 9; research hide_and_seek.md 6.2 / 6.3). The device
// glue is in hns_bots.c; every decision rule is here and host-tested by hns_selftest.c.
//
// Walking: the stock state machine walks a bot to whatever AILogic::FindClosetTarget (SearchState) or FindFarTarget
// (PatrolState) answers, re-asking every 1-5 s (SearchState::Execute 0x4140C9C / PatrolState::Execute 0x4141418, then
// SetDestination). For a tracked mode-7 bot with a goal both answer the goal (H_CLOSE in core, H_FAR new in group hns),
// and the controller also calls SetDestination itself when the goal changes and every HNS_GOAL_REFRESH_S (a hider whose
// stock OnDamaged switched it to AttackState never runs SearchState again: H_EXEC skips AttackState for hiders).
//   hider, hide phase: 1 s in (the seekers are placed by then) it picks a hiding spot (nav points and, on real maps,
//          hider births; reachable within the hide phase, >= 8 m from every seeker, >= 6 m from other hiders' spots,
//          far from the seekers, covered from the nearest seeker by one Linecast for the best HNS_SPOT_TOPK), walks there
//          and hides on arrival; a walk that makes no progress for HNS_STUCK_S re-picks once or twice, then the bot
//          hides where it stands; at the latest HNS_HIDE_DEADLINE_S into the hide phase it hides where it stands.
//   hider, seek phase: stays still (agent off). It flees when damaged, when found by a seeker (W1 detection) or, with
//          chance HNS_NERVOUS_CHANCE once per episode, when a seeker stays within HNS_NEAR_M for HNS_NEAR_S: unhide, run
//          to a point away from the seekers, re-hide there once no seeker is within 6 m (W1's re-hide rule).
//   seeker, seek phase: the sweep points (nav points + hider births) are split into one balanced angular sector per bot
//          seeker at the edge into phase 3; each seeker walks to the nearest unvisited point of its sector, looks around
//          HNS_PAUSE_S there, and starts over when the sector is done. Acquisition (H_CHK) and detection (W1, now also
//          the hidden human: risk T4b) interrupt the sweep for HNS_CHASE_S; the stock AttackState does the shooting.
// =====================================================================================================================
#define HNS_RVA_FARTARGET  0x322EA68ULL   // AILogic::FindFarTarget(Int32) : Vector3 (PatrolState's goal), enc
#define HNS_FAR_W0         0xD102C3FFu    // sub sp,sp,#0xb0 (decoded; same shape as FindClosetTarget 0x322E5A8)
#define HNS_PTS_MAX        256            // sweep / spot candidates (nav points + hider births)
#define HNS_SPOT_AFTER_S   1.0f           // the spot is chosen 1 s into the hide phase (the seekers are placed first)
#define HNS_HIDE_DEADLINE_S 30.0f         // hide where it stands at the latest 30 s into the 45 s hide phase
#define HNS_SPOT_SEEKER_MIN_M 8.0f        // a spot is never this close to a seeker
#define HNS_SPOT_SPREAD_M  6.0f           // ... nor this close to another hider's spot (relaxed when nothing else is left)
#define HNS_SPOT_REACH_M   45.0f          // ... nor farther than this from the hider (relaxed likewise)
#define HNS_SPOT_TOPK      4              // the best candidates whose cover is tested (one Linecast each)
#define HNS_SPOT_REPICKS   2              // re-picks after a stuck walk or a refused spot (3 spots in all)
#define HNS_SPOT_HIDE_FAILS 3             // refused hides at a reached spot before it is dropped like a stuck one
#define HNS_NEAR_EVERY     0.25f          // a hidden hider checks for a close seeker this often
#define HNS_FLEE_REACH_M   40.0f
#define HNS_FLEE_MIN_M     5.0f           // a flee point is at least this far from the hider
#define HNS_ARRIVE_M       1.5f           // x/z distance that counts as arrived (and |dy| < HNS_ARRIVE_DY)
#define HNS_ARRIVE_DY      2.5f
#define HNS_PATROL_ARRIVE_M 2.0f
#define HNS_STUCK_S        4.0f           // progress check period of a walk
#define HNS_STUCK_GAIN_M   1.0f           // less gain than this over one period = stuck
#define HNS_GOAL_REFRESH_S 2.0f
#define HNS_NEAR_M         3.0f
#define HNS_NEAR_S         1.5f
#define HNS_NERVOUS_CHANCE 0.4f
#define HNS_CHASE_S        8.0f
#define HNS_PAUSE_S        1.5f
#define HNS_T4B_WAIT_S     6.0f           // a hidden human a bot seeker targets: damage within this, or "no damage"
#define HNS_T4B_COOLDOWN_S 15.0f          // after "no damage": the human is not detected again for this long
// Only SearchState (0x4140E4C) and WarnningState (0x4141224) call CheckEnemy (xref), so a seeker the stock machine put in
// PatrolState walks its sweep blind (it switches state with chance 2/10 per 3-5 s tick). W2 looks for it: every
// HNS_LOOK_EVERY a seeker in PatrolState runs the mode-7 acquisition (hns_chk) and, on a hit, enters AttackState exactly as
// SearchState does (0x4140E54..0x4140E9C): new AttackState (klass from the slot SearchState loads), delay +0x18,
// AILogic::ChangeState. The cone angle and the delay are read from SearchState's live words (hns_movw8_f32), so the look
// follows the loader's Tier 1/2 rows when they are applied (FOV 50 -> 70 at 0x4140E3C, delay 0.2 -> 0.6125 at
// 0x4140E68) and the stock values otherwise (review S5-2).
#define HNS_LOOK_EVERY     0.25f
#define HNS_CHK_ANGLE      50.0f          // stock SearchState CheckEnemy argument (0x4140E3C `mov w8,#0x42480000` 52A84908);
                                          // only the fallback when the live word does not decode
#define HNS_ATTACK_DELAY_STOCK 0.2f       // stock delay (0x4140E64/68 `mov w8,#0xcccd` 529999A8 + `movk w8,#0x3e4c,lsl#16`
                                          // 72A7C988 = 0x3E4CCCCD); the fallback the same way
#define HNS_RVA_SEARCH_FOV   0x4140E3CULL // clear code (not in the encrypted range): read at run time
#define HNS_RVA_SEARCH_DELAY 0x4140E64ULL // two words: movz w8 (low half) + movk w8 (high half)
// Turning speed for a W2 walk (hns_go): the value the stock walking states give AILogic::SetAngleSpeed (PatrolState
// 0x4141570 `mov w8,#0x43480000` 52A86908; SearchState 0x4140DEC the same, 240 in one branch at 0x4140E08).
#define HNS_ANGLE_SPD      200.0f
#define HNS_RVA_CHANGESTATE 0x322CB68ULL  // AILogic::ChangeState(AIState), enc, decoded `str x30,[sp,#-0x20]!`
#define HNS_W_CHANGESTATE  0xF81E0FFEu
#define HNS_RVA_OBJNEW     0x2BC1CDCULL   // the codegen object_new thunk generated code calls (`b` Object::New), clear
#define HNS_W_OBJNEW       0x1401912Cu
#define HNS_RVA_GOT_ATTACK 0x7304AE0ULL   // the AttackState klass slot (SearchState 0x4140E58 `ldr x8,[x8,#0xae0]`)
#define HNS_ATTACK_DELAY   0x18           // AttackState.delay (0x4140E74 `str w8,[x0,#0x18]`, w8 = 0.2f)
// N3 let-go: the stock dead-target branch of AttackState::Execute (0x4140F18..0x4140F74): GetTargetState() == 3 ->
// SetAttackState(false) (0x4140F34), a SearchState from this slot (0x4140F3C `ldr x8,[x8,#0xa68]`; slot verified as
// SearchState, typedef 384, through the metadata type table) with delay 2.0 (0x4140F48 `mov w8,#0x40000000`, stored at
// +0x18 by 0x4140F54), AILogic::ChangeState (0x4140F74). AttackState must be left before SetTarget(null): with a null
// target GetTargetState returns 1 (0x322F56C op_Inequality false -> 0x322F590), so AttackState would go on to
// RotateToTarget; SearchState / WarnningState read the target only behind op_Inequality(mTarget, null) (FindClosetTarget
// 0x322E9D8, AILogic::Warnning 0x323063C), as at match start before the first acquisition.
#define HNS_RVA_GOT_SEARCH 0x7304A68ULL
#define HNS_LOST_SEARCH_DELAY 2.0f
#define HNS_SPD_WALK       5.0f           // SetSpeed values (stock SearchState / PatrolState use 3 .. 6.5)
#define HNS_SPD_FLEE       6.5f
#define HNS_SPD_SWEEP      4.5f
enum { HNS_GOAL_NONE = 0, HNS_GOAL_SPOT, HNS_GOAL_FLEE, HNS_GOAL_SWEEP };
// The float a run of `mov w8,#imm16{,lsl #16}` (movz) / `movk w8,...` words builds: the first must be a 32-bit movz into
// w8, the rest 32-bit movk into w8. 0 = *out set, -1 = some word is not of that form (a hook or another patch there).
static inline int hns_movw8_f32(const uint32_t *w, int n, float *out) {
    uint32_t v = 0;
    if (n < 1) return -1;
    for (int i = 0; i < n; i++) {
        uint32_t op = w[i] & 0xFF80001Fu;            // sf=0, opc, 100101, hw<2 checked below, Rd
        if (op != (i == 0 ? 0x52800008u : 0x72800008u)) return -1;
        uint32_t hw = (w[i] >> 21) & 3u, imm = (w[i] >> 5) & 0xFFFFu;
        if (hw > 1) return -1;
        if (i == 0) v = imm << (16 * hw);
        else v = (v & ~(0xFFFFu << (16 * hw))) | (imm << (16 * hw));
    }
    memcpy(out, &v, 4);
    return 0;
}
enum { HNS_FLEE_DAMAGED = 1, HNS_FLEE_FOUND, HNS_FLEE_NERVOUS };
static inline const char *hns_flee_name(int w) {
    return w == HNS_FLEE_DAMAGED ? "damaged" : w == HNS_FLEE_FOUND ? "found" : w == HNS_FLEE_NERVOUS ? "nervous" : "?";
}
static inline float hns_dxz(const float a[3], const float b[3]) {
    float dx = a[0] - b[0], dz = a[2] - b[2];
    return sqrtf(dx * dx + dz * dz);
}

// ---- hiding spots and flee points ---------------------------------------------------------------------------------------
// Score of candidate p for a hider at `me`; < 0 = rejected. Threats are the seekers (bots and the human seeker), `goals`
// the other hiders' spots. strict: also the spread and reach limits (the second pass drops them, so a crowded or small
// map still yields a spot). The score prefers far from the seekers (capped at 30 m), covered (+10), hider births (+4)
// and close to the hider (-0.15 per m).
typedef struct {
    const float (*sk)[3]; int ns;        // threats
    const float (*goals)[3]; int ng;     // other hiders' spots
    float reach, min_move;               // max / min x/z distance from the hider
} hns_spot_ctx_t;
static inline float hns_spot_score(const hns_spot_ctx_t *x, const float p[3], const float me[3], int birth, int covered, int strict) {
    float dseek = 60.f;
    for (int i = 0; i < x->ns; i++) { float d = hns_dxz(p, x->sk[i]); if (d < dseek) dseek = d; }
    if (x->ns > 0 && dseek < HNS_SPOT_SEEKER_MIN_M) return -1.f;
    float dme = hns_dxz(p, me);
    if (dme < x->min_move) return -1.f;
    if (strict) {
        if (dme > x->reach) return -1.f;
        for (int i = 0; i < x->ng; i++) if (hns_dxz(p, x->goals[i]) < HNS_SPOT_SPREAD_M) return -1.f;
    }
    float s = (dseek < 30.f ? dseek : 30.f) + (covered ? 10.f : 0.f) + (birth ? 4.f : 0.f) - 0.15f * dme;
    return s > 0.001f ? s : 0.001f;
}
// The best k candidates by score without cover (best first) into out; returns how many. *strict_out: 1 when the strict
// pass found any, 0 when they come from the relaxed pass.
static inline int hns_spot_rank(const hns_spot_ctx_t *x, const float (*c)[3], const uint8_t *birth, int n, const float me[3],
                                int *out, int k, int *strict_out) {
    if (k > HNS_SPOT_TOPK) k = HNS_SPOT_TOPK;
    for (int pass = 1; pass >= 0; pass--) {
        float sc[HNS_SPOT_TOPK]; int m = 0;
        for (int i = 0; i < n; i++) {
            float s = hns_spot_score(x, c[i], me, birth ? birth[i] : 0, 0, pass);
            if (s < 0.f) continue;
            int j = m < k ? m++ : k;                 // insertion into the sorted top-k
            if (j == k) { if (s <= sc[k - 1]) continue; j = k - 1; }
            while (j > 0 && sc[j - 1] < s) { sc[j] = sc[j - 1]; out[j] = out[j - 1]; j--; }
            sc[j] = s; out[j] = i;
        }
        if (m > 0) { if (strict_out) *strict_out = pass; return m; }
    }
    if (strict_out) *strict_out = 0;
    return 0;
}
// After the device tested cover for the ranked candidates: the index (into c) with the best score including cover, -1
// when m is 0. Ties keep the earlier (better ranked) one.
static inline int hns_spot_final(const hns_spot_ctx_t *x, const float (*c)[3], const uint8_t *birth, const int *idx,
                                 const uint8_t *covered, int m, const float me[3], int strict) {
    int best = -1; float bs = -1.f;
    for (int j = 0; j < m; j++) {
        float s = hns_spot_score(x, c[idx[j]], me, birth ? birth[idx[j]] : 0, covered ? covered[j] : 0, strict);
        if (s > bs) { bs = s; best = idx[j]; }
    }
    return best;
}

// ---- walking: arrival and stuck --------------------------------------------------------------------------------------
enum { HNS_WALK = 0, HNS_ARRIVED, HNS_STUCK };
// One progress step: arrived within arrive_m (x/z) and |dy| < HNS_ARRIVE_DY; stuck when one HNS_STUCK_S period gained
// less than HNS_STUCK_GAIN_M. *chk_t / *chk_d: the last check (set them to now / the start distance at the goal).
static inline int hns_goal_step(float dxz, float dy, float now, float *chk_t, float *chk_d, float arrive_m) {
    if (dxz <= arrive_m && fabsf(dy) < HNS_ARRIVE_DY) return HNS_ARRIVED;
    if (now - *chk_t >= HNS_STUCK_S) {
        int stuck = *chk_d - dxz < HNS_STUCK_GAIN_M;
        *chk_t = now; *chk_d = dxz;
        if (stuck) return HNS_STUCK;
    }
    return HNS_WALK;
}
// W2's hiding time: in the hide phase on arrival, without a goal from HNS_HIDE_AFTER_S on (no spot found: W1's rule),
// and at the latest HNS_HIDE_DEADLINE_S in; in the seek phase a hider that never hid (not flushed) hides on arrival or
// without a goal. Retries wait for next_try.
static inline int hns_hide_due_w2(int phase, float now, float t2, float next_try, int has_goal, int arrived, int flushed) {
    if (now < next_try) return 0;
    if (phase == 2)
        return t2 > 0.f && (arrived || (!has_goal && now >= t2 + HNS_HIDE_AFTER_S) || now >= t2 + HNS_HIDE_DEADLINE_S);
    if (phase == 3) return !flushed && (arrived || !has_goal);
    return 0;
}
// The spot choice is due in the hide phase from HNS_SPOT_AFTER_S on (placed at the draw already, not hidden, no goal), at
// most 1 + HNS_SPOT_REPICKS times per match (a stuck walk drops its goal and the next tick picks again).
static inline int hns_spot_due(int phase, float now, float t2, const hns_bot_t *b) {
    return phase == 2 && t2 > 0.f && now >= t2 + HNS_SPOT_AFTER_S && now < t2 + HNS_HIDE_DEADLINE_S && b->warped && !b->placed &&
           b->goal_kind == HNS_GOAL_NONE && b->spot_tries <= HNS_SPOT_REPICKS;
}
// The controller's hide test for a hider (W2): hns_hide_due_w2 where "no goal" counts as "goal pending" while a spot
// pick is still due (has_ai: the AILogic is known, so the pick can run). A walk that got stuck after the 10 s mark thus
// picks a new spot (3 at most) instead of hiding where the bot stands; with no pick left, no AILogic or at the 30 s
// deadline the W1 rule applies as before (review S5-R1).
static inline int hns_hider_hide_due(int phase, float now, float t2, const hns_bot_t *b, int has_ai) {
    int pick_left = has_ai && hns_spot_due(phase, now, t2, b);
    return hns_hide_due_w2(phase, now, t2, b->next_try, b->goal_kind != HNS_GOAL_NONE || pick_left, b->arrived, b->flushed);
}

// ---- flee triggers -----------------------------------------------------------------------------------------------------
// A hidden hider with a seeker within HNS_NEAR_M: the episode starts at the first such tick; after HNS_NEAR_S one roll
// against HNS_NERVOUS_CHANCE decides (once per episode); a seeker that steps away ends the episode. 1 = flee now.
static inline int hns_nervous_step(int near, float now, float *t0, uint8_t *rolled, float roll) {
    if (!near) { *t0 = 0.f; *rolled = 0; return 0; }
    if (*t0 <= 0.f) { *t0 = now > 0.f ? now : 1e-3f; return 0; }
    if (*rolled || now - *t0 < HNS_NEAR_S) return 0;
    *rolled = 1;
    return roll < HNS_NERVOUS_CHANCE;
}

// ---- the seekers' sweep ------------------------------------------------------------------------------------------------
// Balanced angular sectors around the points' centroid: the points sorted by angle are cut into k runs whose sizes
// differ by at most one; every point gets exactly one sector in 0..k-1 (k is clamped to 1..min(n, 8)).
static inline int hns_sectors(const float (*p)[3], int n, int k, int16_t *sec) {
    if (n <= 0) return 0;
    if (n > HNS_PTS_MAX) n = HNS_PTS_MAX;
    if (k < 1) k = 1;
    if (k > 8) k = 8;
    if (k > n) k = n;
    float cx = 0.f, cz = 0.f;
    for (int i = 0; i < n; i++) { cx += p[i][0]; cz += p[i][2]; }
    cx /= (float)n; cz /= (float)n;
    float ang[HNS_PTS_MAX]; int ord[HNS_PTS_MAX];
    for (int i = 0; i < n; i++) {
        ang[i] = atan2f(p[i][2] - cz, p[i][0] - cx);
        int j = i;
        while (j > 0 && ang[ord[j - 1]] > ang[i]) { ord[j] = ord[j - 1]; j--; }
        ord[j] = i;
    }
    for (int r = 0; r < n; r++) sec[ord[r]] = (int16_t)(r * k / n);
    return k;
}
static inline int hns_vis_get(const uint64_t v[4], int i) { return i >= 0 && i < HNS_PTS_MAX && ((v[i >> 6] >> (i & 63)) & 1u); }
static inline void hns_vis_set(uint64_t v[4], int i) { if (i >= 0 && i < HNS_PTS_MAX) v[i >> 6] |= (uint64_t)1 << (i & 63); }
// The next sweep point for a seeker at `me` in sector `my`: the nearest unvisited point of the sector farther than
// HNS_PATROL_ARRIVE_M; when the sector is done its visited bits are cleared and it starts over; a sector with no other
// point (the seeker stands on its only one) falls back to the nearest point of any sector (all bits cleared). -1 when
// there is no point farther than HNS_PATROL_ARRIVE_M at all.
static inline int hns_patrol_next(const float (*p)[3], int n, const int16_t *sec, int my, uint64_t vis[4], const float me[3]) {
    if (n > HNS_PTS_MAX) n = HNS_PTS_MAX;
    for (int round = 0; round < 3; round++) {
        int best = -1; float bd = 1e30f;
        for (int i = 0; i < n; i++) {
            if (round < 2 && sec[i] != my) continue;
            if (hns_vis_get(vis, i)) continue;
            float d = hns_dxz(p[i], me);
            if (d <= HNS_PATROL_ARRIVE_M || d >= bd) continue;
            bd = d; best = i;
        }
        if (best >= 0) return best;
        if (round == 0) for (int i = 0; i < n; i++) if (sec[i] == my) vis[i >> 6] &= ~((uint64_t)1 << (i & 63));
        if (round == 1) memset(vis, 0, 4 * sizeof vis[0]);
    }
    return -1;
}

// ---- T4b: does a bot seeker's shot damage the hidden human? -------------------------------------------------------------
enum { HNS_T4B_WAIT = 0, HNS_T4B_HIT, HNS_T4B_NONE };
static inline int hns_t4b_verdict(int32_t hp0, int32_t hp, float t0, float now) {
    if (hp >= 0 && hp0 > 0 && hp < hp0) return HNS_T4B_HIT;
    return now - t0 >= HNS_T4B_WAIT_S ? HNS_T4B_NONE : HNS_T4B_WAIT;
}

// ---- N2 (embNAV2): fair bot seekers against a disguised human hider ---------------------------------------------------
// Device fact (embROOM1, log 11_12-00-59): the human hid as a block and a bot seeker shot them while `human detections=0`
// and `T4b hit=0`. Path: SearchState / WarnningState -> CheckEnemy -> H_CHK -> hns_chk, whose human branch took the human
// hider as a normal target whenever the stock GetHideNSeekState read 0 (no OnDamaged call, no hearing, no patrol look in
// that window: dmg / heard / patrol counters unchanged); why it read 0 is open (disguised but not snapped into the grid,
// or the getters read 0 for the local human: the "human hider state=.. block=.." line decides), and the
// W1 acquisition counter is the only one it moved. Detection (the only path that counted the human) covered state 1 only.
// The rule now: a human hider with a disguise (a block id, or hidden in the grid) is acquired by a bot seeker only
//   - when found by the close-range detection bot hiders get (HNS_DETECT_M with a clear line, hns_detect_chance per check);
//   - or, in view (HNS_SEE_M, cone, clear line), when it moved more than HNS_HMOVE_M or fired within HNS_HTELL_S;
//   - or while found (HNS_HFOUND_S after the last detection or seeker hit; N3: sighting alone no longer extends it).
// A human hider without a disguise (block id 0, state 0) is a normal target. Team modes never reach this (mode 7 only).
#define HNS_HMOVE_M       1.0f            // more than this (3D) from where the human last stood = it moved (a grid snap
                                          // moves it at most sqrt(3)/2 m: half a cell per axis)
#define HNS_HMOVE_JUMP_M  15.0f           // a jump this large between two samples (0.1 s) is a teleport: re-anchor, no tell
#define HNS_HTELL_S       3.0f            // moved or fired within this long: seen as a moving / firing block
#define HNS_HFOUND_S      10.0f           // a found human stays a normal target this long after the last detection,
                                          // in-view pick on a tell or T4b hit (N3: not after a pick on sight alone)
#define HNS_HUMAN_EVERY   0.1f            // the controller samples the human's position and HP this often
#define HNS_HDET_LINES    40              // log lines per match: human detections
#define HNS_T4B_LINES     24              // ... and seeker hits on the human hider
enum { HNS_HD_NONE = 0, HNS_HD_DISGUISED, HNS_HD_HIDDEN };
// The human hider's disguise from the stock getters: state 1 = hidden in the grid; a block id = disguised (the HiderItem
// shape, standing or moving); neither = no disguise.
static inline int hns_disguise_level(int32_t state, int32_t block) {
    return state == 1 ? HNS_HD_HIDDEN : block != 0 ? HNS_HD_DISGUISED : HNS_HD_NONE;
}
static inline const char *hns_hd_name(int lvl) {
    return lvl == HNS_HD_HIDDEN ? "hidden" : lvl == HNS_HD_DISGUISED ? "disguised" : lvl == HNS_HD_NONE ? "undisguised" : "?";
}
enum { HNS_HWHY_NONE = 0, HNS_HWHY_CLOSE, HNS_HWHY_MOVED, HNS_HWHY_SHOT };
static inline const char *hns_hwhy_name(int w) {
    return w == HNS_HWHY_CLOSE ? "close" : w == HNS_HWHY_MOVED ? "moved" : w == HNS_HWHY_SHOT ? "shot" : "-";
}
typedef struct {
    float anchor[3]; uint8_t has_anchor, why;   // where it last stood still; the reason of the current "found"
    float moved_t, shot_t, found_until;         // last move, last own shot, found until (Time.time; 0 = never)
    float found_t0;                             // N3: when the current found window started (no refresh in between)
    uint8_t lost;                               // N3: the window lapsed while disguised without a tell: lost again
} hns_human_t;
// One position sample (seek phase, every HNS_HUMAN_EVERY): 1 when this sample counts as a move (re-anchored there).
static inline int hns_human_sample(hns_human_t *h, const float p[3], float now) {
    if (!isfinite(p[0] + p[1] + p[2])) return 0;
    if (!h->has_anchor) { memcpy(h->anchor, p, sizeof h->anchor); h->has_anchor = 1; return 0; }
    float dx = p[0] - h->anchor[0], dy = p[1] - h->anchor[1], dz = p[2] - h->anchor[2];
    float d = sqrtf(dx * dx + dy * dy + dz * dz);
    if (d <= HNS_HMOVE_M) return 0;
    memcpy(h->anchor, p, sizeof h->anchor);
    if (d >= HNS_HMOVE_JUMP_M) return 0;     // teleport / respawn: no tell
    h->moved_t = now > 0.f ? now : 1e-3f;
    return 1;
}
static inline void hns_human_fired(hns_human_t *h, float now) { h->shot_t = now > 0.f ? now : 1e-3f; }
// The tell a seeker in view may act on: SHOT (fired within HNS_HTELL_S; preferred), MOVED, or NONE.
static inline int hns_human_tell(const hns_human_t *h, float now) {
    if (h->shot_t > 0.f && now >= h->shot_t && now - h->shot_t < HNS_HTELL_S) return HNS_HWHY_SHOT;
    if (h->moved_t > 0.f && now >= h->moved_t && now - h->moved_t < HNS_HTELL_S) return HNS_HWHY_MOVED;
    return HNS_HWHY_NONE;
}
static inline int hns_human_is_found(const hns_human_t *h, float now) { return h->found_until > 0.f && now < h->found_until; }
// Starts or extends the found window. N3: callers only for a close detection, an in-view pick on a tell and a T4b hit
// (hns_pick_extends_found / hns_hit_extends_found); sight alone never calls it.
static inline void hns_human_found(hns_human_t *h, int why, float now) {
    if (why) h->why = (uint8_t)why;
    if (!hns_human_is_found(h, now)) h->found_t0 = now;
    h->found_until = now + HNS_HFOUND_S;
    h->lost = 0;
}
// What lets a seeker that sees the human hider (in view, in range, clear line) acquire it. lvl < 0: not a hider (never).
enum { HNS_HACQ_NO = 0, HNS_HACQ_NORMAL, HNS_HACQ_FOUND, HNS_HACQ_MOVED, HNS_HACQ_SHOT };
static inline int hns_human_acq(const hns_human_t *h, int lvl, float now) {
    if (lvl < 0) return HNS_HACQ_NO;
    if (lvl == HNS_HD_NONE) return HNS_HACQ_NORMAL;
    if (hns_human_is_found(h, now)) return HNS_HACQ_FOUND;
    int t = hns_human_tell(h, now);
    return t == HNS_HWHY_SHOT ? HNS_HACQ_SHOT : t == HNS_HWHY_MOVED ? HNS_HACQ_MOVED : HNS_HACQ_NO;
}
// An in-view acquisition on a tell is a human detection (reason moved / shot); FOUND and NORMAL are not.
static inline int hns_hacq_detect_why(int acq) {
    return acq == HNS_HACQ_SHOT ? HNS_HWHY_SHOT : acq == HNS_HACQ_MOVED ? HNS_HWHY_MOVED : HNS_HWHY_NONE;
}
// The close-range detection may run for the human: a disguise, not found already, no T4b episode, not in the cooldown.
static inline int hns_human_close_due(const hns_human_t *h, int lvl, int t4b_on, float cool_until, float now) {
    return lvl >= HNS_HD_DISGUISED && !t4b_on && now >= cool_until && !hns_human_is_found(h, now);
}
// A drop of the human's HP between two samples while it was a hider (prev_lvl >= 0): one T4b damage event.
static inline int hns_human_hit(int32_t prev, int32_t hp, int prev_lvl) { return prev_lvl >= 0 && prev > 0 && hp >= 0 && hp < prev; }
// What one such damage event counts as (review N2-R2 / N2-R3): T4B = a disguised or hidden human hit while a bot seeker
// targets it; T4B_EPISODE = the same with no seeker targeting it at that sample but a T4b episode running (the episode's
// seeker dropped the target in the frame of its last bullet: still its hit); UNDISGUISED = a seeker hit on a human hider
// without a disguise (a normal target, counted apart so "T4b hit" means a disguised player only); OTHER = anything else.
enum { HNS_HC_OTHER = 0, HNS_HC_T4B, HNS_HC_T4B_EPISODE, HNS_HC_UNDISGUISED };
static inline int hns_hit_class(int prev_lvl, int targeter, int episode_seeker) {
    if (prev_lvl == HNS_HD_NONE) return targeter ? HNS_HC_UNDISGUISED : HNS_HC_OTHER;
    if (prev_lvl < HNS_HD_DISGUISED) return HNS_HC_OTHER;
    return targeter ? HNS_HC_T4B : episode_seeker ? HNS_HC_T4B_EPISODE : HNS_HC_OTHER;
}
#define HNS_HSTATE_LINES  16              // log lines per match: the human hider's raw state / block id on change

// ---- N3 (embNAV3): a found disguised human is lost again without a new tell or hit -----------------------------------
// Device fact (embNAV2, log 11_12-03-50): the human was first picked fairly (two "human detection ... reason=moved"
// lines), but the found window never lapsed: N2 refreshed it on every in-view pick while found (hns_chk and hns_t3_took),
// so a seeker that kept the hidden block in its cone refreshed it every frame ("N2 round end: ... found=5200"); the player
// sat hidden about 100 s and the last hits still read "found (moved)" with no new detection line.
// The rule now:
//   - only a close detection, an in-view pick on a tell (moved / shot; also a FOUND pick while a tell is current) and a
//     T4b hit (a seeker hitting the disguised human) start or extend the window; a FOUND pick on sight alone acquires
//     while the window runs but does not extend it;
//   - when the window has run out and the human is disguised or hidden with no current tell, it is lost again (one log
//     line) and every bot seeker that holds it as its target lets go (the stock dead-target path: SetAttackState(false),
//     a fresh SearchState, then SetTarget(null)); it stays lost until the next detection / tell pick / T4b hit.
// An undisguised human, bot hiders and the team modes are unchanged (mode 7 human hider only).
#define HNS_LOST_LINES    16              // log lines per match: "human hider lost"
#define HNS_LETGO_RETRY_S 1.0f            // a seeker whose let-go was refused tries again this much later
// What one in-view pick of the human does to the found window: 1 = extends / starts it (a pick on a tell), 0 = not
// (a FOUND pick on sight alone, an undisguised NORMAL pick, no pick).
static inline int hns_pick_extends_found(int acq, int tell) {
    if (acq == HNS_HACQ_MOVED || acq == HNS_HACQ_SHOT) return 1;
    return acq == HNS_HACQ_FOUND && tell != HNS_HWHY_NONE;
}
// What one damage event does to it: a T4b hit (a seeker hitting the disguised / hidden human) extends it.
static inline int hns_hit_extends_found(int hc) { return hc == HNS_HC_T4B || hc == HNS_HC_T4B_EPISODE; }
// The end of a found window: NONE = still found, never found, or already lost; WAIT = ran out, but the human is not
// disguised / not a hider or shows a tell (a seeker in view picks it again); LOST = ran out while disguised or hidden
// without a tell: lost again now (the caller sets h->lost and logs once).
enum { HNS_LAPSE_NONE = 0, HNS_LAPSE_WAIT, HNS_LAPSE_LOST };
static inline int hns_human_lapse(const hns_human_t *h, int lvl, float now) {
    if (h->found_until <= 0.f || h->lost || now < h->found_until) return HNS_LAPSE_NONE;
    if (lvl < HNS_HD_DISGUISED || hns_human_tell(h, now) != HNS_HWHY_NONE) return HNS_LAPSE_WAIT;
    return HNS_LAPSE_LOST;
}
// The let-go decision: bot seekers must not hold the human as their target (lost, disguised or hidden, not found again,
// no current tell). Undisguised: never (a normal target).
static inline int hns_human_letgo(const hns_human_t *h, int lvl, float now) {
    return h->lost && lvl >= HNS_HD_DISGUISED && !hns_human_is_found(h, now) && hns_human_tell(h, now) == HNS_HWHY_NONE;
}
// Review N3-R2: stock OnDamaged (0x3230D24..0x3230D60) makes the attacker the target of a hurt bot whose mTarget is null
// (Random(0,10) <= 7), and a knife or grenade of the human is no tell (hns_note_shot). A seeker the human hurt (any weapon)
// keeps that retaliation this long instead of letting go; if its attack lands, the T4b hit finds the human again.
#define HNS_HURT_KEEP_S   HNS_HFOUND_S
static inline int hns_hurt_recent(float hurt_t, float now) { return hurt_t > 0.f && now >= hurt_t && now - hurt_t < HNS_HURT_KEEP_S; }
// Per bot: a seeker (never a hider) that targets the human lets go when the decision says so, unless the human hurt it
// within HNS_HURT_KEEP_S (hurt = hns_hurt_recent).
static inline int hns_seeker_letgo(int letgo, int is_hider, int targets_human, int hurt) {
    return letgo && !is_hider && targets_human && !hurt;
}
// Review N3-R1 / N3-R3: a window that ran out, or a lapse, while the human hider is undisguised is closed (1 = closed now):
// a later disguise then starts like a never-found player (N2's rule: an attacker keeps its target until a T4b hit or a
// tell starts a new window), never as an instant lapse or let-go. A window still running is kept (a quick re-disguise
// stays found). Only an undisguised hider closes it (lvl -1, not a hider, is left alone).
static inline int hns_human_unfind(hns_human_t *h, int lvl, float now) {
    if (lvl != HNS_HD_NONE || !(h->lost || (h->found_until > 0.f && now >= h->found_until))) return 0;
    h->found_until = 0.f; h->found_t0 = 0.f; h->lost = 0;
    return 1;
}
// The lost line's two times (review N3-R2 nit): since the last detection, tell pick or hit (the window's last extension;
// HNS_HFOUND_S or more when a tell made it wait), and how long the window ran in all (its start to its end).
static inline float hns_lapse_since_last(const hns_human_t *h, float now) { return now - (h->found_until - HNS_HFOUND_S); }
static inline float hns_found_span(const hns_human_t *h) { return h->found_until - h->found_t0; }

// ---- switches -------------------------------------------------------------------------------------------------------
// files/cnr_no_hns turns W1 off together with W0 (the "hns" group is not installed; at run time its hooks forward to stock
// and the next phase tick removes every voxel of ours). W1 needs the Tier 3 groups core, b2 and b3 installed.
static inline int hns_w1_wanted(int no_hns, int core_ok, int b2_ok, int b3_ok) { return !no_hns && core_ok && b2_ok && b3_ok; }
#endif
