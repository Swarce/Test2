// Host self-test for hns_pure.h (hide and seek W0; design C.3 step 2, checker K3.3/K3.4). Run by build-boot.sh.
// Checks the wait-label word against the branch encoder, the three spawn-fallback trampolines (cases 4/5/6) and their
// list fields, the phase-change rule, the character-list summary (human present / missing, the id collision of K3.6),
// the draw's seeker count, the round-end reading, the role-RPC counters and the character-list line.
#include <stdint.h>
#include <stdlib.h>
#include <math.h>
#include <stdio.h>
#include <string.h>
#include "hns_pure.h"

static int g_bad;
#define CHECK(cond, ...) do { if (!(cond)) { printf("FAIL %s:%d: ", __FILE__, __LINE__); printf(__VA_ARGS__); printf("\n"); g_bad = 1; } } while (0)

// RefreshWaitStartLabel 0x44C7D30 cmp w20,#0x13 ; 0x44C7D34 b.le 0x44C7D94 (dg6). The new word is `b` to the same target.
static void label_word(void) {
    CHECK(N_HNS_WORD_PATCHES == 1, "%d label words", N_HNS_WORD_PATCHES);
    const cnr_word_patch_t *p = &HNS_WORD_PATCHES[0];
    CHECK(p->rva == 0x44C7D34ULL && p->expect == 0x5400030Du && p->word == 0x14000018u, "label word %#llx %08x -> %08x",
          (unsigned long long)p->rva, p->expect, p->word);
    // the stock word is b.le (cond 0xD) with imm19 pointing at the countdown block
    uint32_t imm19 = (p->expect >> 5) & 0x7FFFFu;
    CHECK((p->expect & 0xFF00001Fu) == 0x5400000Du && p->rva + imm19 * 4 == HNS_LABEL_TARGET, "expect is not b.le 0x44C7D94");
    CHECK(p->word == cnr_encode_branch(p->rva, HNS_LABEL_TARGET), "new word is not b 0x44C7D94");
    // outside the HTProtect range 0x2CC6000..0x36C6000: clear at rest, applied at tick 0
    CHECK(p->rva >= 0x36C6000ULL, "label site inside the encrypted range");
    printf("ok   label: b.le -> b 0x44C7D94 (countdown from 30), clear site\n");
}

static void spawn_cases(void) {
    static const struct { int list, off; } want[] = { { 4, 0x78 }, { 5, 0x80 }, { 6, 0x88 } };
    CHECK(N_HNS_SPAWN_CASES == 3, "%d spawn cases", N_HNS_SPAWN_CASES);
    CHECK(hns_ldr_list_offset(HNS_SPAWN_CASE3_WORD) == 0xA0, "case 3 is not all_Spawn (+0xA0)");
    CHECK(hns_ldr_list_offset(0xF9403A61u) == 0x70, "list 2 is NoTeam_Spawn (+0x70)");
    const uint64_t base = 0x6e2d400000ULL;
    for (int i = 0; i < N_HNS_SPAWN_CASES && i < 3; i++) {
        const hns_spawn_case_t *c = &HNS_SPAWN_CASES[i];
        CHECK(c->list == want[i].list && hns_ldr_list_offset(c->expect) == want[i].off, "case %d: list %d off %#x", i, c->list,
              hns_ldr_list_offset(c->expect));
        CHECK(c->rva == 0x32FCCC8ULL + 0x0C * (uint64_t)(c->list - 2), "case %d at %#llx (the switch cases are 12 bytes apart)",
              c->list, (unsigned long long)c->rva);
        CHECK(c->rva >= 0x2CC6000ULL && c->rva < 0x36C6000ULL, "case %d outside the encrypted range (expect = decoded word)", c->list);
        uint64_t slot = base - 0x1000 + (uint64_t)i * 0x20, common = base + HNS_SPAWN_COMMON_RVA, case3 = base + HNS_SPAWN_CASE3_RVA;
        uint32_t t[CNR_SPAWNFB_WORDS] = { 0 };
        CHECK(cnr_encode_spawn_fallback(t, slot, common, case3, c->expect), "case %d refused", c->list);
        CHECK(t[0] == c->expect, "case %d: displaced word %08x", c->list, t[0]);
        // cbz x1 and b.lt both land on t6 = b case3; t5 = b common; t6 = b case3
        CHECK(t[1] == 0xB40000A1u && t[2] == 0xB9401828u && t[3] == 0x7100051Fu && t[4] == 0x5400004Bu, "case %d body", c->list);
        CHECK(t[5] == cnr_encode_branch(slot + 20, common) && t[6] == cnr_encode_branch(slot + 24, case3), "case %d exits", c->list);
        CHECK(1 + ((t[1] >> 5) & 0x7FFFFu) == 6 && 4 + ((t[4] >> 5) & 0x7FFFFu) == 6, "case %d: null/empty do not reach t6", c->list);
        CHECK(cnr_encode_branch(base + c->rva, slot) != 0, "case %d: b site->slot not encodable", c->list);
    }
    printf("ok   spawn: cases 4/5/6 (seeker +0x78, hider +0x80, wait +0x88) -> all_Spawn when null or empty\n");
}

static void phases(void) {
    CHECK(hns_phase_is_change(1, 2) && hns_phase_is_change(-1, 1) && !hns_phase_is_change(3, 3), "phase change rule");
    CHECK(!strcmp(hns_phase_name(0), "waiting") && !strcmp(hns_phase_name(4), "finished") && !strcmp(hns_phase_name(5), "?") &&
          !strcmp(hns_phase_name(-1), "?"), "phase names");
    printf("ok   phases: change rule and names\n");
}

static void summary(void) {
    hns_char_t c[12];
    for (int i = 0; i < 11; i++) { c[i].is_ai = 1; c[i].pid = 1001 + i; c[i].team = 1; }
    c[11].is_ai = 0; c[11].pid = 1; c[11].team = 4;
    hns_sum_t s;
    hns_summarize(c, 12, 1, &s);
    CHECK(s.n == 12 && s.bots == 11 && s.humans == 1 && s.seek == 1 && s.hide == 0 && s.noteam == 11 && s.other == 0,
          "12 chars: n=%d bots=%d humans=%d seek=%d hide=%d noteam=%d", s.n, s.bots, s.humans, s.seek, s.hide, s.noteam);
    CHECK(s.human_present && s.human_team == 4 && s.collide == 0, "human present as seeker");
    CHECK(hns_draw_seekers(s.n) == 3, "12 characters -> 3 seekers");
    // K3.6: a bot's viewID equals the local actor id: the dictionary overwrite drops the human, N = 11, 2 seekers
    c[0].pid = 1;
    hns_summarize(c, 11, 1, &s);
    CHECK(s.n == 11 && !s.human_present && s.human_team == -1 && s.collide == 1 && hns_draw_seekers(11) == 2, "collision case");
    // unknown local id: no presence claim, no collision claim
    hns_summarize(c, 12, -1, &s);
    CHECK(!s.human_present && s.collide == 0 && s.humans == 1, "unknown local id");
    CHECK(hns_draw_seekers(5) == 0 && hns_draw_seekers(6) == 2 && hns_draw_seekers(13) == 0, "draw table");
    hns_summarize(c, 0, 1, &s);
    CHECK(s.n == 0 && s.bots == 0 && !s.human_present, "empty list");
    printf("ok   summary: 12 chars with the human, the id collision (human missing, 11 chars), unknown local id\n");
}

static void end_reading(void) {
    hns_sum_t s = { 12, 11, 1, 1, 0, 11, 0, 1, 4, 0 };
    CHECK(strstr(hns_end_reading(&s, 1), "seekers win") != 0, "human seeker alone: seekers win");
    s.seek = 0; s.hide = 1; s.human_team = 5;
    CHECK(strstr(hns_end_reading(&s, 1), "hiders win") != 0, "human hider alone: hiders win");
    s.hide = 0;
    CHECK(strstr(hns_end_reading(&s, 1), "no seeker and no hider") != 0, "no roles");
    s.n = 3;
    CHECK(strstr(hns_end_reading(&s, 0), "aborted") != 0, "too few characters");
    s.n = 12; s.seek = 2; s.hide = 3;
    CHECK(strstr(hns_end_reading(&s, 1), "time up") != 0, "time up");
    printf("ok   round end: seekers / hiders / no roles / aborted / time up\n");
}

static void rpcs(void) {
    hns_rpc_t r; memset(&r, 0, sizeof r);
    for (int i = 0; i < 11; i++) hns_rpc_add(&r, 0, -1, 1, i >= 2);   // 11 bots: 2 seekers, 9 hiders, no player
    hns_rpc_add(&r, 1, 1, 1, 0);                                        // the human, seeker
    CHECK(r.n == 12 && r.seek == 3 && r.hide == 9 && r.to_none == 11 && r.to_local == 1, "rpc counters %d %d %d %d %d", r.n,
          r.seek, r.hide, r.to_none, r.to_local);
    hns_rpc_add(&r, 1, 7, -1, 1);                                       // unknown local id: never counted as local
    CHECK(r.to_local == 1 && r.n == 13, "unknown local id counted as local");
    printf("ok   role rpcs: 3 seekers + 9 hiders, 11 to nobody, 1 to the local player\n");
}

static void chars_line(void) {
    hns_char_t c[3] = { { 1, 1001, 1 }, { 1, 1, 4 }, { 0, 1, 5 } };
    char b[64];
    hns_format_chars(c, 3, 1, b, sizeof b);
    CHECK(!strcmp(b, "1001:1a 1:4a! 1:5H"), "line '%s'", b);
    char small[16];
    hns_format_chars(c, 3, 1, small, sizeof small);
    CHECK(strlen(small) < sizeof small && strstr(small, "...") != 0, "truncation '%s'", small);
    hns_char_t many[32];
    for (int i = 0; i < 32; i++) { many[i].is_ai = 1; many[i].pid = 100000 + i; many[i].team = 1; }
    char line[400];
    hns_format_chars(many, 32, 1, line, sizeof line);
    CHECK(strlen(line) < sizeof line, "overflow");
    hns_format_chars(c, 0, 1, b, sizeof b);
    CHECK(b[0] == 0, "empty list");
    printf("ok   chars line: pid:team<a|H>, '!' on a bot with the local id, truncation\n");
}

// The W0 switch (files/cnr_no_hns): boot.c's gate thread asks hns_w0_wanted for the label word and the spawn fallbacks,
// trace_targets.h's cnr_trace_wanted for the two log hooks (diag_selftest.c checks that the two agree).
static void w0_switch(void) {
    CHECK(hns_w0_wanted(0) && !hns_w0_wanted(1), "hns_w0_wanted(no_hns)");
    printf("ok   switch: files/cnr_no_hns drops the label word and the spawn fallbacks\n");
}

// ---- W1 ---------------------------------------------------------------------------------------------------------------
// H_ROLE: the four draw call sites and their role, the slot (mov x4,sp first; checker K3.1), the role decision.
static void w1_role(void) {
    CHECK(N_HNS_ROLE_CALLERS == 4, "%d draw callers", N_HNS_ROLE_CALLERS);
    CHECK(hns_role_caller(0x335366CULL) == 1 && hns_role_caller(0x3353C40ULL) == 1 && hns_role_caller(0x3353CC4ULL) == 0 &&
          hns_role_caller(0x3353DDCULL) == 0 && hns_role_caller(0x3353668ULL) == -1 && hns_role_caller(0) == -1, "draw callers");
    // every caller is the BL+4 of a bl to the hooked method: the words dg6 read at ra-4 decode to `bl 0x331FB3C`
    CHECK((int)(sizeof HNS_ROLE_CALLER_BL / sizeof HNS_ROLE_CALLER_BL[0]) == N_HNS_ROLE_CALLERS, "one BL word per caller");
    for (int i = 0; i < N_HNS_ROLE_CALLERS; i++) {
        uint64_t bl_at = HNS_ROLE_CALLERS[i].ra - 4;
        uint32_t w = HNS_ROLE_CALLER_BL[i];
        int64_t imm = (int64_t)((w & 0x03FFFFFFu) ^ 0x02000000u) - 0x02000000;   // signed imm26
        CHECK((w & 0xFC000000u) == 0x94000000u && bl_at + (uint64_t)(imm * 4) == HNS_ROLE_RVA, "caller %d: %08x is not bl 0x331FB3C", i, w);
        CHECK(cnr_encode_branch(bl_at, HNS_ROLE_RVA) == (w & ~0x80000000u), "caller %d: the encoder's b differs from the bl's offset", i);
    }
    CHECK(HNS_ROLE_RVA >= 0x2CC6000ULL && HNS_ROLE_RVA < 0x36C6000ULL && HNS_ROLE_W0 == 0xD10103FFu, "role site: decoded word of an encrypted site");
    CHECK(HNS_ROLE_NC_SP == 0x30, "nc at the caller's sp+0x30");
    // the decision
    CHECK(hns_role_action(1, 1, 1, 1, 0) == HNS_RA_BOT, "a bot hider -> ours");
    CHECK(hns_role_action(0, 0, 1, 1, 0) == HNS_RA_BOT, "a bot seeker -> ours");
    CHECK(hns_role_action(1, 1, 1, 0, 1) == HNS_RA_FORWARD, "the human -> stock");
    CHECK(hns_role_action(-1, 1, 1, 1, 0) == HNS_RA_FORWARD, "an unknown caller -> stock");
    CHECK(hns_role_action(1, 0, 1, 1, 0) == HNS_RA_FORWARD, "a caller whose role disagrees with w1 -> stock");
    CHECK(hns_role_action(0, 0, 0, 1, 0) == HNS_RA_FORWARD, "an unreadable nc -> stock");
    CHECK(hns_role_action(0, 0, 1, 1, 1) == HNS_RA_BOT_AND_FORWARD, "K3.6 id collision: the bot and the human both get the role");
    // the slot
    uint32_t sl[HNS_ROLE_SLOT_WORDS];
    uint64_t fn = 0x00007f1234567890ULL, back = 0x6e2d400000ULL + HNS_ROLE_RVA + 4;
    hns_encode_role_slot(sl, fn, HNS_ROLE_W0, back);
    CHECK(sl[0] == 0x910003E4u, "slot +00 is not mov x4,sp");
    CHECK(sl[1] == 0x58000070u && 4 + ((sl[1] >> 5) & 0x7FFFF) * 4 == 0x10, "slot +04 ldr x16 does not load +0x10");
    CHECK(sl[2] == 0xD61F0200u && sl[3] == 0xD503201Fu, "slot br x16 ; nop");
    CHECK(((uint64_t)sl[5] << 32 | sl[4]) == fn, "slot fn literal");
    CHECK(HNS_ROLE_ORIG_WORD == 6 && sl[6] == HNS_ROLE_W0, "displaced word at the original's entry");
    CHECK(sl[7] == 0x58000070u && 0x1C + ((sl[7] >> 5) & 0x7FFFF) * 4 == 0x28 && sl[8] == 0xD61F0200u, "trampoline ldr/br site+4");
    CHECK(((uint64_t)sl[11] << 32 | sl[10]) == back, "slot back literal");
    CHECK((HNS_ROLE_SLOT_WORDS * 4) % 16 == 0 && (4 * 4) % 8 == 0 && (10 * 4) % 8 == 0, "slot alignment (literals 8-aligned)");
    // getters, hitbox: decoded words of encrypted sites
    for (int i = 0; i < HNS_GETTERS; i++)
        CHECK(HNS_GETTER_SITES[i].expect == 0xF81E0FFEu && HNS_GETTER_SITES[i].rva >= 0x2CC6000ULL && HNS_GETTER_SITES[i].rva < 0x36C6000ULL,
              "getter %s", HNS_GETTER_SITES[i].name);
    CHECK(HNS_GETTER_SITES[0].rva == 0x32AABECULL && HNS_GETTER_SITES[3].rva == 0x32AAE80ULL, "getter rvas");
    CHECK(HNS_HBX_RVA == 0x320D840ULL && HNS_HBX_W0 == 0xD106C3FFu && HNS_HBX_NC == 0x40, "HitBox_Player::TakeDamage");
    printf("ok   W1 role: 4 draw callers, mov x4,sp slot, bot/human/collision decisions; getter and hitbox sites\n");
}

static uintptr_t NC(int i) { return 0x7000000000ULL + (uintptr_t)i * 0x100; }

// Staged transitions across frames (design C.2): hide = team 5 -> block id (>= 1 frame earlier) -> state 1;
// unhide / death = state 0 at once -> next frame team 4.
static void w1_stages(void) {
    hns_tab_t t; memset(&t, 0, sizeof t);
    int h = hns_tab_role(&t, NC(1), 11, 1001, HNS_TEAM_HIDER, 77, 100);
    int s = hns_tab_role(&t, NC(2), 12, 1002, HNS_TEAM_SEEKER, 77, 100);
    CHECK(h >= 0 && s >= 0 && t.n == 2 && hns_tab_find(&t, NC(1)) == h && hns_tab_find(&t, NC(3)) < 0 && hns_tab_find(&t, 0) < 0, "table");
    hns_bot_t *b = &t.b[h], *k = &t.b[s];
    CHECK(hns_team(b) == 5 && hns_team(k) == 4 && k->block == 0, "teams at the role (team first)");
    CHECK(hns_get_block(b, 100) == 0 && hns_get_block(b, 101) == 77, "block id visible one frame after the team");
    CHECK(!hns_can_hide(b, 101) && hns_can_hide(b, 102), "hide only once the id was visible for a frame");
    int32_t cell[3] = { 10, 4, 20 };
    hns_did_hide(b, cell, 102);
    CHECK(hns_get_state(b, 102) == 0 && hns_get_state(b, 103) == 1 && b->placed, "state 1 the frame after the voxel");
    CHECK(hns_get_state(k, 200) == 0 && hns_get_block(k, 200) == 0, "a seeker has no disguise");
    // death: state 0 at once, team 4 next frame, the cell must be removed, block id gone
    CHECK(hns_unhide(b, HNS_UNHIDE_DEATH, 150, 60.f) == 1, "death: the cell must be removed");
    CHECK(hns_get_state(b, 150) == 0 && hns_get_block(b, 150) == 0 && hns_team(b) == 4 && b->dead, "death: state 0, no disguise");
    CHECK(!hns_team4_due(b, 150) && hns_team4_due(b, 151) && !hns_team4_due(b, 152), "team 4 exactly once, the next frame");
    CHECK(hns_unhide(b, HNS_UNHIDE_DEATH, 160, 61.f) == 0 && b->team4_frame == 0, "a second death does nothing");
    CHECK(!hns_can_hide(b, 200), "a dead hider never hides again");
    // a re-role of the same nc (never in one draw, but the table is keyed by nc) resets the staging
    int h2 = hns_tab_role(&t, NC(1), 11, 1001, HNS_TEAM_HIDER, 5, 300);
    CHECK(h2 == h && t.n == 2 && !b->dead && hns_get_block(b, 300) == 0 && hns_get_block(b, 301) == 5, "re-role");
    // a full table
    hns_tab_t f; memset(&f, 0, sizeof f);
    for (int i = 0; i < HNS_MAX_BOTS; i++) CHECK(hns_tab_role(&f, NC(10 + i), 1, i, 4, 0, 1) == i, "slot %d", i);
    CHECK(hns_tab_role(&f, NC(99), 1, 99, 4, 0, 1) == -1, "a full table refuses");
    printf("ok   W1 stages: team -> id (+1 frame) -> state 1 (+1 frame); death: state 0 now, team 4 next frame, once\n");
}

// The cleanup list holds every placed cell exactly once, also after a flush-out and a re-hide.
static void w1_cleanup(void) {
    hns_tab_t t; memset(&t, 0, sizeof t);
    for (int i = 0; i < 4; i++) hns_tab_role(&t, NC(i), 1, 100 + i, HNS_TEAM_HIDER, 3, 10);
    int32_t c0[3] = { 1, 2, 3 }, c1[3] = { 4, 5, 6 }, c2[3] = { 7, 8, 9 }, c1b[3] = { 4, 5, 7 };
    hns_did_hide(&t.b[0], c0, 20); hns_did_hide(&t.b[1], c1, 20); hns_did_hide(&t.b[2], c2, 20);
    CHECK(hns_unhide(&t.b[1], HNS_UNHIDE_FLUSH, 30, 40.f) == 1 && t.b[1].flushed && t.b[1].unhide_t == 40.f, "flush-out");
    CHECK(!t.b[1].dead && hns_team(&t.b[1]) == 5 && hns_can_hide(&t.b[1], 31), "a flushed hider stays a hider and may re-hide");
    hns_did_hide(&t.b[1], c1b, 40);
    CHECK(!t.b[1].flushed, "re-hidden");
    hns_unhide(&t.b[2], HNS_UNHIDE_DEATH, 41, 50.f);     // its cell was removed at the death
    CHECK(hns_placed_count(&t) == 2, "%d placed", hns_placed_count(&t));
    int32_t cells[8][3];
    int n = hns_cleanup_list(&t, cells, 8, 50, 60.f);
    CHECK(n == 2 && !memcmp(cells[0], c0, sizeof c0) && !memcmp(cells[1], c1b, sizeof c1b), "cleanup list: n=%d", n);
    CHECK(hns_placed_count(&t) == 0 && hns_get_state(&t.b[0], 51) == 0 && hns_cleanup_list(&t, cells, 8, 52, 61.f) == 0,
          "cleanup twice removes nothing twice");
    printf("ok   W1 cleanup: every placed cell exactly once (after a flush-out, a re-hide and a death)\n");
}

// Mode != 7, or a character the draw never handed to H_ROLE: every getter answers stock (no entry).
static void w1_stock(void) {
    hns_tab_t t; memset(&t, 0, sizeof t);
    CHECK(hns_tab_find(&t, NC(1)) < 0, "an empty table (every non-HnS match) has no entry: all getters stock");
    hns_tab_role(&t, NC(1), 1, 5, HNS_TEAM_HIDER, 9, 1);
    CHECK(hns_tab_find(&t, NC(2)) < 0, "another character: stock");
    CHECK(!hns_exec_skip(0) && hns_exec_skip(&t.b[0]), "AttackState skipped for a hider, stock without an entry");
    hns_tab_role(&t, NC(2), 1, 6, HNS_TEAM_SEEKER, 0, 1);
    CHECK(!hns_exec_skip(&t.b[1]), "a seeker that is not frozen runs AttackState");
    t.b[1].frozen = 1;
    CHECK(hns_exec_skip(&t.b[1]), "a frozen seeker does not");
    CHECK(hns_w1_wanted(0, 1, 1, 1) && !hns_w1_wanted(1, 1, 1, 1) && !hns_w1_wanted(0, 0, 1, 1) && !hns_w1_wanted(0, 1, 0, 1) &&
          !hns_w1_wanted(0, 1, 1, 0), "W1 needs core, b2, b3 and no cnr_no_hns");
    printf("ok   W1 stock: no entry -> stock getters and AttackState; the W1 switch\n");
}

// Hide time ("u", the score's hide bonus and the result panel): runs in the seek phase, frozen at the death.
static void w1_hidetime(void) {
    hns_tab_t t; memset(&t, 0, sizeof t);
    hns_bot_t *b = &t.b[hns_tab_role(&t, NC(1), 1, 5, HNS_TEAM_HIDER, 9, 1)];
    CHECK(hns_get_hidetime(b, 100.f) == 0, "before the seek phase");
    hns_hidetime_start(b, 100.f); hns_hidetime_start(b, 101.f);
    CHECK(hns_get_hidetime(b, 130.5f) == 30, "30 s into the seek phase");
    hns_unhide(b, HNS_UNHIDE_DEATH, 5, 145.f);
    CHECK(hns_get_hidetime(b, 200.f) == 45, "frozen at the death: %d", hns_get_hidetime(b, 200.f));
    hns_bot_t *k = &t.b[hns_tab_role(&t, NC(2), 1, 6, HNS_TEAM_SEEKER, 0, 1)];
    hns_hidetime_start(k, 100.f);
    CHECK(hns_get_hidetime(k, 200.f) == 0, "a seeker has no hide time");
    printf("ok   W1 hide time: seek phase only, frozen at the death\n");
}

// Hiding cells (HideNSeekCheckCanHide: Math.Round ties to even of pos - offset), the tries, the byte range; timing.
static void w1_hiding(void) {
    CHECK(hns_round_even(2.5) == 2 && hns_round_even(3.5) == 4 && hns_round_even(-2.5) == -2 && hns_round_even(-0.5) == 0 &&
          hns_round_even(2.4999) == 2 && hns_round_even(2.5001) == 3 && hns_round_even(-1.6) == -2, "Math.Round ties to even");
    float pos[3] = { 130.5f, 12.2f, 64.49f }, off[3] = { 64.f, 0.f, 0.f };
    int32_t c[3]; hns_cell(pos, off, c);
    CHECK(c[0] == 66 && c[1] == 12 && c[2] == 64, "cell %d,%d,%d", c[0], c[1], c[2]);
    // the subtraction is single precision, as the game's fsub (S4 review BIN-2): 101.6f - 0.1f is exactly 101.5f (ties to
    // even: 102; in double it would be 101.4999.. -> 101), 100.8f - 0.3f is exactly 100.5f (-> 100; in double 101)
    float tp[3] = { 101.6f, 100.8f, 2.5f }, to[3] = { 0.1f, 0.3f, 0.f };
    int32_t tc[3]; hns_cell(tp, to, tc);
    CHECK(tc[0] == 102 && tc[1] == 100 && tc[2] == 2, "single-precision ties: %d,%d,%d", tc[0], tc[1], tc[2]);
    int32_t o[3], seen[HNS_HIDE_TRIES][3];
    for (int k = 0; k < HNS_HIDE_TRIES; k++) {
        hns_hide_try_cell(c, k, o);
        memcpy(seen[k], o, sizeof o);
        int dist = abs(o[0] - c[0]) + abs(o[1] - c[1]) + abs(o[2] - c[2]);
        CHECK(k == 0 ? dist == 0 : dist == 1, "try %d is not the cell or a neighbour", k);
        for (int j = 0; j < k; j++) CHECK(memcmp(seen[j], o, sizeof o), "try %d repeats try %d", k, j);
    }
    int32_t lo[3] = { -1, 0, 0 }, hi[3] = { 0, 256, 0 }, okc[3] = { 0, 255, 17 };
    CHECK(!hns_cell_fits_bytes(lo) && !hns_cell_fits_bytes(hi) && hns_cell_fits_bytes(okc), "byte[3] range");
    CHECK(!hns_hide_due(2, 109.9f, 100.f, 0.f) && hns_hide_due(2, 110.f, 100.f, 0.f) && !hns_hide_due(3, 120.f, 100.f, 0.f) &&
          !hns_hide_due(2, 120.f, 0.f, 0.f) && !hns_hide_due(2, 120.f, 100.f, 121.f), "hide 10 s into the hide phase, retries");
    CHECK(!hns_rehide_due(3, 107.f, 100.f, 10.f, 0.f) && hns_rehide_due(3, 108.f, 100.f, 6.f, 0.f) &&
          !hns_rehide_due(3, 120.f, 100.f, 5.9f, 0.f) && !hns_rehide_due(2, 120.f, 100.f, 10.f, 0.f), "re-hide rule");
    printf("ok   W1 hiding: ties-to-even cell, 6 distinct tries, byte range, hide at 35 s left, re-hide rule\n");
}

// Seekers: the far point, the view cone, the detection chance.
static void w1_seekers(void) {
    const float pts[4][3] = { { 0, 0, 0 }, { 10, 0, 0 }, { 30, 0, 30 }, { 5, 9, 5 } }, avoid[2][3] = { { 1, 0, 1 }, { 9, 0, 0 } };
    CHECK(hns_pick_far(pts, 4, avoid, 2) == 2, "far point %d", hns_pick_far(pts, 4, avoid, 2));
    CHECK(hns_pick_far(pts, 0, avoid, 2) == -1 && hns_pick_far(pts, 4, avoid, 0) == 0, "far point edge cases");
    CHECK(hns_in_cone(0, 1, 0, 10, 70) && hns_in_cone(0, 1, 6, 10, 70) && !hns_in_cone(0, 1, 10, 10, 70) && !hns_in_cone(0, 1, 0, -10, 70),
          "70 deg cone (35 each side)");
    CHECK(hns_in_cone(0, 1, 0.1f, -0.1f, 70) && !hns_in_cone(0, 0, 0, 10, 70) && hns_in_cone(1, 0, -1, 0.5f, 360), "cone edge cases");
    float c0 = hns_detect_chance(0.f), c25 = hns_detect_chance(2.5f), c5 = hns_detect_chance(5.f);
    CHECK(c0 > 0.499f && c0 < 0.501f && c25 > 0.324f && c25 < 0.326f && c5 == 0.f && hns_detect_chance(-1.f) == 0.f &&
          hns_detect_chance(NAN) == 0.f, "detection chance %.3f %.3f %.3f", c0, c25, c5);
    CHECK(HNS_DETECT_EVERY == 0.5f && HNS_SEE_M == 25.f, "ranges");
    // the Linecast budget: 4 per frame, shared, refilled on a new frame only
    hns_lc_t lc = { INT32_MIN, 0 };
    int got = 0;
    for (int i = 0; i < 10; i++) got += hns_lc_take(&lc, 7);
    CHECK(got == 4, "frame 7: %d Linecasts", got);
    CHECK(!hns_lc_take(&lc, 7) && hns_lc_take(&lc, 8) && lc.left == 3, "refill on the next frame");
    hns_lc_t lz = { 0, 0 };
    CHECK(!hns_lc_take(&lz, 0) && hns_lc_take(&lz, 1), "a zeroed budget waits for the first new frame");
    // the off-mesh move cap
    hns_bot_t sk; memset(&sk, 0, sizeof sk);
    int moves = 0;
    for (int i = 0; i < 150; i++) if (hns_offmesh_may_move(&sk)) { sk.offmesh_n++; moves++; }
    CHECK(moves == HNS_OFFMESH_MAX && HNS_OFFMESH_MAX == 3 && HNS_OFFMESH_LINES == 8, "off-mesh moves per seeker: %d", moves);
    printf("ok   W1 seekers: far point from the hiders, view cone, detection 0.50 / 0.325 / 0 at 0 / 2.5 / 5 m, 4 Linecasts per frame, "
           "3 off-mesh moves per seeker\n");
}

// Hiders at the draw: one standing by a seeker birth goes to a clear hider birth, in turn (S4 review R2).
static void w1_hider_births(void) {
    const float sb[2][3] = { { 0, 0, 0 }, { 20, 0, 0 } };
    const float hb[4][3] = { { 3, 0, 0 }, { 40, 0, 0 }, { 21, 5, 2 }, { 0, 0, 30 } };   // 0 and 2 are by a seeker birth
    float by[3] = { 1.f, 9.f, 2.f }, away[3] = { 10.f, 0.f, 10.f }, edge[3] = { 26.f, 0.f, 0.f };
    CHECK(hns_near_any(by, sb, 2, HNS_HIDER_CLEAR_M) == 0 && hns_near_any(away, sb, 2, HNS_HIDER_CLEAR_M) < 0 &&
          hns_near_any(edge, sb, 2, HNS_HIDER_CLEAR_M) < 0 && hns_near_any(by, sb, 0, HNS_HIDER_CLEAR_M) < 0, "near a seeker birth (x/z)");
    CHECK(hns_pick_hider_birth(hb, 4, sb, 2, 0) == 1 && hns_pick_hider_birth(hb, 4, sb, 2, 1) == 3 &&
          hns_pick_hider_birth(hb, 4, sb, 2, 2) == 1 && hns_pick_hider_birth(hb, 4, sb, 2, -1) == 1, "clear hider births in turn");
    const float bad[1][3] = { { 1, 0, 1 } };
    CHECK(hns_pick_hider_birth(bad, 1, sb, 2, 0) == -1 && hns_pick_hider_birth(hb, 0, sb, 2, 0) == -1, "no clear hider birth");
    CHECK(hns_pick_hider_birth(hb, 4, sb, 0, 1) == 1, "no seeker births: every hider birth is clear");
    printf("ok   W1 hiders at the draw: by a seeker birth (< 6 m) -> a clear hider birth, in turn\n");
}

// W1 switched off at run time: one restore pass, also with no voxel placed (S4 review BIN-1 / R3).
static void w1_off_restore(void) {
    hns_tab_t t; memset(&t, 0, sizeof t);
    CHECK(!hns_off_restore_due(&t, 0), "an empty table: nothing to restore");
    hns_tab_role(&t, NC(1), 1, 1, HNS_TEAM_SEEKER, 0, 10);
    hns_tab_role(&t, NC(2), 1, 2, HNS_TEAM_HIDER, 4, 10);
    CHECK(!hns_off_restore_due(&t, 0), "roles only, nothing frozen or placed");
    t.b[0].frozen = 1;                               // the seeker frozen at the draw; no hider hid yet
    CHECK(hns_placed_count(&t) == 0 && hns_frozen_count(&t) == 1 && hns_off_restore_due(&t, 0), "kill in the hide phase before any hide");
    CHECK(!hns_off_restore_due(&t, 1), "once per match");
    t.b[0].frozen = 0;
    int32_t c[3] = { 1, 2, 3 };
    hns_did_hide(&t.b[1], c, 12);
    CHECK(hns_off_restore_due(&t, 0), "a voxel placed");
    printf("ok   W1 off at run time: restore when an agent is frozen or a voxel placed, once\n");
}

int main(void) {
    w0_switch();
    label_word();
    spawn_cases();
    phases();
    summary();
    end_reading();
    rpcs();
    chars_line();
    w1_role();
    w1_stages();
    w1_cleanup();
    w1_stock();
    w1_hidetime();
    w1_hiding();
    w1_seekers();
    w1_hider_births();
    w1_off_restore();
    if (g_bad) { printf("hns self-test FAILED\n"); return 1; }
    printf("hns self-test passed\n");
    return 0;
}
