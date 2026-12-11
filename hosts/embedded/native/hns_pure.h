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

// ---- switches -------------------------------------------------------------------------------------------------------
// files/cnr_no_hns turns W1 off together with W0 (the "hns" group is not installed; at run time its hooks forward to stock
// and the next phase tick removes every voxel of ours). W1 needs the Tier 3 groups core, b2 and b3 installed.
static inline int hns_w1_wanted(int no_hns, int core_ok, int b2_ok, int b3_ok) { return !no_hns && core_ok && b2_ok && b3_ok; }
#endif
