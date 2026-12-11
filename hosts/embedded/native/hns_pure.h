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
#endif
