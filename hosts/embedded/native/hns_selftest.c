// Host self-test for hns_pure.h (hide and seek W0/W1/W2; design C.3 steps 2, 5 and 9, checker K3). Run by build-boot.sh.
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

// ---- W2 ---------------------------------------------------------------------------------------------------------------
// Hiding spots: away from the seekers, spread from the other hiders' spots, reachable, cover and hider births count.
static void w2_spots(void) {
    const float sk[1][3] = { { 0, 0, 0 } }, gl[1][3] = { { 30, 0, 30 } }, me[3] = { 20, 0, 20 };
    const float c[5][3] = { { 4, 0, 4 }, { 31, 0, 31 }, { 25, 0, -20 }, { 15, 0, 25 }, { 80, 0, 80 } };
    const uint8_t birth[5] = { 0, 0, 1, 0, 0 };
    hns_spot_ctx_t x = { sk, 1, gl, 1, HNS_SPOT_REACH_M, 0.f };
    CHECK(hns_spot_score(&x, c[0], me, 0, 0, 1) < 0.f, "a spot 5.7 m from a seeker");
    CHECK(hns_spot_score(&x, c[1], me, 0, 0, 1) < 0.f && hns_spot_score(&x, c[1], me, 0, 0, 0) > 0.f, "spread is strict only");
    CHECK(hns_spot_score(&x, c[4], me, 0, 0, 1) < 0.f && hns_spot_score(&x, c[4], me, 0, 0, 0) > 0.f, "reach is strict only");
    float sC = hns_spot_score(&x, c[2], me, 1, 0, 1), sD = hns_spot_score(&x, c[3], me, 0, 0, 1);
    CHECK(sD > sC && sC > 27.9f && sC < 28.0f && sD > 28.0f && sD < 28.2f, "scores C %.2f D %.2f", sC, sD);
    int idx[HNS_SPOT_TOPK], strict = -1;
    int m = hns_spot_rank(&x, c, birth, 5, me, idx, HNS_SPOT_TOPK, &strict);
    CHECK(m == 2 && idx[0] == 3 && idx[1] == 2 && strict == 1, "rank m=%d %d %d strict %d", m, idx[0], idx[1], strict);
    const uint8_t cov_none[2] = { 0, 0 }, cov_c[2] = { 0, 1 };
    CHECK(hns_spot_final(&x, c, birth, idx, cov_none, m, me, strict) == 3, "no cover: the best ranked");
    CHECK(hns_spot_final(&x, c, birth, idx, cov_c, m, me, strict) == 2, "cover (+10) wins");
    CHECK(hns_spot_final(&x, c, birth, idx, 0, 0, me, strict) == -1, "nothing tested, nothing ranked");
    // only spots that break the strict limits: the relaxed pass still yields one
    const float c2[2][3] = { { 31, 0, 31 }, { 80, 0, 80 } };
    m = hns_spot_rank(&x, c2, 0, 2, me, idx, HNS_SPOT_TOPK, &strict);
    CHECK(m == 2 && strict == 0 && idx[0] == 0, "relaxed: m=%d strict=%d first=%d", m, strict, idx[0]);
    // every candidate next to a seeker: none at all
    const float c3[2][3] = { { 1, 0, 1 }, { -3, 0, 2 } };
    CHECK(hns_spot_rank(&x, c3, 0, 2, me, idx, HNS_SPOT_TOPK, &strict) == 0, "all by a seeker");
    // a flight: at least HNS_FLEE_MIN_M from the hider
    hns_spot_ctx_t f = { sk, 1, 0, 0, HNS_FLEE_REACH_M, HNS_FLEE_MIN_M };
    const float near_me[3] = { 22, 0, 21 };
    CHECK(hns_spot_score(&f, near_me, me, 0, 0, 1) < 0.f && hns_spot_score(&f, c[3], me, 0, 0, 1) > 0.f, "flee minimum move");
    // no seeker known: distance term capped, still a score
    hns_spot_ctx_t z = { 0, 0, 0, 0, HNS_SPOT_REACH_M, 0.f };
    CHECK(hns_spot_score(&z, c[0], me, 0, 0, 1) > 0.f, "no seekers");
    // top-k is capped and sorted best first
    float many[12][3]; for (int i = 0; i < 12; i++) { many[i][0] = 10.f + (float)i; many[i][1] = 0; many[i][2] = 20.f; }
    m = hns_spot_rank(&z, many, 0, 12, me, idx, 9, &strict);
    CHECK(m == HNS_SPOT_TOPK, "top-k cap %d", m);
    for (int j = 1; j < m; j++) CHECK(hns_spot_score(&z, many[idx[j - 1]], me, 0, 0, 1) >= hns_spot_score(&z, many[idx[j]], me, 0, 0, 1), "sorted");
    printf("ok   W2 spots: >= 8 m from seekers, 6 m spread and 45 m reach (relaxed when nothing else), cover +10, births +4, "
           "flee >= 5 m, top-%d sorted\n", HNS_SPOT_TOPK);
}

// Walking: arrival, stuck, and the hiding time with a goal.
static void w2_walk(void) {
    float t = 0.f, d = 10.f;
    CHECK(hns_goal_step(1.4f, 0.5f, 1.f, &t, &d, HNS_ARRIVE_M) == HNS_ARRIVED, "arrived");
    CHECK(hns_goal_step(1.4f, 3.0f, 1.f, &t, &d, HNS_ARRIVE_M) == HNS_WALK, "a floor above is not arrived");
    CHECK(hns_goal_step(9.6f, 0.f, 3.9f, &t, &d, HNS_ARRIVE_M) == HNS_WALK && t == 0.f, "no check before %.0f s", HNS_STUCK_S);
    CHECK(hns_goal_step(9.5f, 0.f, 4.0f, &t, &d, HNS_ARRIVE_M) == HNS_STUCK && t == 4.f && d == 9.5f, "0.5 m in 4 s: stuck");
    CHECK(hns_goal_step(8.0f, 0.f, 8.0f, &t, &d, HNS_ARRIVE_M) == HNS_WALK && d == 8.f, "1.5 m in 4 s: walking");
    float t2 = 100.f;
    CHECK(!hns_hide_due_w2(2, 101.f, t2, 0.f, 1, 0, 0) && hns_hide_due_w2(2, 101.f, t2, 0.f, 1, 1, 0), "hide on arrival");
    CHECK(!hns_hide_due_w2(2, 109.f, t2, 0.f, 0, 0, 0) && hns_hide_due_w2(2, 110.f, t2, 0.f, 0, 0, 0), "no goal: W1's 10 s rule");
    CHECK(!hns_hide_due_w2(2, 129.f, t2, 0.f, 1, 0, 0) && hns_hide_due_w2(2, 130.f, t2, 0.f, 1, 0, 0), "deadline 30 s in");
    CHECK(!hns_hide_due_w2(2, 101.f, t2, 102.f, 1, 1, 0) && !hns_hide_due_w2(2, 140.f, 0.f, 0.f, 1, 1, 0), "retry wait; no t2");
    CHECK(hns_hide_due_w2(3, 150.f, t2, 0.f, 1, 1, 0) && hns_hide_due_w2(3, 150.f, t2, 0.f, 0, 0, 0) &&
          !hns_hide_due_w2(3, 150.f, t2, 0.f, 1, 0, 0) && !hns_hide_due_w2(3, 150.f, t2, 0.f, 0, 0, 1) &&
          !hns_hide_due_w2(1, 150.f, t2, 0.f, 0, 0, 0), "seek phase: a hider that never hid, on arrival or without a goal");
    hns_bot_t b; memset(&b, 0, sizeof b);
    b.used = 1; b.role = HNS_TEAM_HIDER; b.warped = 1;
    CHECK(!hns_spot_due(2, 100.9f, t2, &b) && hns_spot_due(2, 101.f, t2, &b) && !hns_spot_due(2, 130.f, t2, &b) &&
          !hns_spot_due(3, 110.f, t2, &b) && !hns_spot_due(2, 110.f, 0.f, &b), "spot due 1 s .. 30 s into the hide phase");
    b.warped = 0; CHECK(!hns_spot_due(2, 110.f, t2, &b), "after the draw placement"); b.warped = 1;
    b.goal_kind = HNS_GOAL_SPOT; CHECK(!hns_spot_due(2, 110.f, t2, &b), "not with a goal"); b.goal_kind = 0;
    b.placed = 1; CHECK(!hns_spot_due(2, 110.f, t2, &b), "not hidden"); b.placed = 0;
    b.spot_tries = HNS_SPOT_REPICKS; CHECK(hns_spot_due(2, 110.f, t2, &b), "re-picks left");
    b.spot_tries = HNS_SPOT_REPICKS + 1; CHECK(!hns_spot_due(2, 110.f, t2, &b), "at most %d spots", HNS_SPOT_REPICKS + 1);
    // The controller's order (review S5-R1): a walk stuck after the 10 s mark drops its goal; with a pick left the hider
    // picks again instead of hiding where it stands.
    b.spot_tries = 1;                                 // one spot chosen at t2+1, its walk stuck at t2+5 / t2+13 / t2+17
    CHECK(!hns_hider_hide_due(2, 105.f, t2, &b, 1) && hns_spot_due(2, 105.f, t2, &b), "stuck at t2+5: re-pick");
    CHECK(!hns_hider_hide_due(2, 113.f, t2, &b, 1) && hns_spot_due(2, 113.f, t2, &b), "stuck at t2+13: re-pick, not hide");
    CHECK(!hns_hider_hide_due(2, 117.f, t2, &b, 1), "stuck at t2+17: re-pick");
    CHECK(hns_hider_hide_due(2, 113.f, t2, &b, 0), "no AILogic: W1's 10 s rule");
    CHECK(hns_hider_hide_due(2, 130.f, t2, &b, 1), "deadline 30 s in");
    b.spot_tries = HNS_SPOT_REPICKS + 1;
    CHECK(hns_hider_hide_due(2, 113.f, t2, &b, 1) && !hns_hider_hide_due(2, 109.f, t2, &b, 1), "no pick left: W1's 10 s rule");
    b.spot_tries = 1; b.goal_kind = HNS_GOAL_SPOT;
    CHECK(!hns_hider_hide_due(2, 113.f, t2, &b, 1), "walking: not before arrival");
    b.arrived = 1; CHECK(hns_hider_hide_due(2, 113.f, t2, &b, 1), "arrived: hide");
    b.next_try = 115.f; CHECK(!hns_hider_hide_due(2, 113.f, t2, &b, 1), "retry wait");
    b.goal_kind = 0; b.arrived = 0; b.next_try = 0.f; b.spot_tries = 0;
    printf("ok   W2 walk: arrival 1.5 m (same floor), stuck after 4 s with < 1 m gain, hide on arrival / W1 rule / 30 s deadline, "
           "spot due 1..30 s, %d spots at most, a stuck walk after 10 s re-picks\n", HNS_SPOT_REPICKS + 1);
}

// Flight triggers: the nervous roll, once per episode.
static void w2_flee(void) {
    float t0 = 0.f; uint8_t rolled = 0;
    CHECK(!hns_nervous_step(1, 10.f, &t0, &rolled, 0.f) && t0 == 10.f, "episode starts");
    CHECK(!hns_nervous_step(1, 11.4f, &t0, &rolled, 0.f) && !rolled, "before %.1f s", HNS_NEAR_S);
    CHECK(hns_nervous_step(1, 11.5f, &t0, &rolled, 0.39f) && rolled, "roll below %.1f: flee", HNS_NERVOUS_CHANCE);
    CHECK(!hns_nervous_step(1, 20.f, &t0, &rolled, 0.f), "one roll per episode");
    CHECK(!hns_nervous_step(0, 21.f, &t0, &rolled, 0.f) && t0 == 0.f && !rolled, "the seeker steps away: episode over");
    hns_nervous_step(1, 30.f, &t0, &rolled, 0.f);
    CHECK(!hns_nervous_step(1, 31.6f, &t0, &rolled, 0.41f) && rolled, "roll above: stays");
    t0 = 0.f; rolled = 0;
    CHECK(!hns_nervous_step(1, 0.f, &t0, &rolled, 0.f) && t0 > 0.f, "an episode starting at time 0 still counts");
    CHECK(!strcmp(hns_flee_name(HNS_FLEE_DAMAGED), "damaged") && !strcmp(hns_flee_name(HNS_FLEE_FOUND), "found") &&
          !strcmp(hns_flee_name(HNS_FLEE_NERVOUS), "nervous"), "flee names");
    printf("ok   W2 flee: a seeker within %.0f m for %.1f s -> one %.0f %% roll per episode\n", HNS_NEAR_M, HNS_NEAR_S, HNS_NERVOUS_CHANCE * 100.f);
}

// The sweep: balanced sectors (every point once), nearest-unvisited order, restart, fallbacks.
static void w2_sweep(void) {
    static float p[37][3];
    for (int i = 0; i < 37; i++) {   // a ring of 30 plus 7 inner points, unevenly spaced
        float a = (float)i * 0.37f + (i % 3) * 0.05f, r = i < 30 ? 40.f : 8.f;
        p[i][0] = 100.f + r * cosf(a); p[i][1] = 3.f; p[i][2] = -50.f + r * sinf(a);
    }
    int16_t sec[37];
    for (int k = 1; k <= 5; k++) {
        int got = hns_sectors(p, 37, k, sec);
        int cnt[8] = { 0 };
        for (int i = 0; i < 37; i++) { CHECK(sec[i] >= 0 && sec[i] < got, "point %d sector %d of %d", i, sec[i], got); if (sec[i] >= 0 && sec[i] < 8) cnt[sec[i]]++; }
        int lo = 99, hi = 0, sum = 0;
        for (int j = 0; j < got; j++) { lo = cnt[j] < lo ? cnt[j] : lo; hi = cnt[j] > hi ? cnt[j] : hi; sum += cnt[j]; }
        CHECK(got == k && sum == 37 && hi - lo <= 1, "k=%d: %d sectors, sizes %d..%d, sum %d", k, got, lo, hi, sum);
        // contiguous in angle: sorted by angle, the sector never goes down
        float cx = 0, cz = 0; for (int i = 0; i < 37; i++) { cx += p[i][0]; cz += p[i][2]; } cx /= 37.f; cz /= 37.f;
        for (int i = 0; i < 37; i++) for (int j = 0; j < 37; j++)
            if (atan2f(p[i][2] - cz, p[i][0] - cx) < atan2f(p[j][2] - cz, p[j][0] - cx)) CHECK(sec[i] <= sec[j], "k=%d: sectors not contiguous", k);
    }
    CHECK(hns_sectors(p, 3, 9, sec) == 3 && hns_sectors(p, 37, 0, sec) == 1 && hns_sectors(p, 0, 3, sec) == 0, "k clamps");
    CHECK(hns_sectors(p, 37, 20, sec) == 8, "at most 8 sectors");
    // nearest unvisited within the sector, then start over
    static const float line[5][3] = { { 3, 0, 0 }, { 6, 0, 0 }, { 9, 0, 0 }, { 12, 0, 0 }, { -50, 0, 0 } };
    const int16_t ls[5] = { 0, 0, 0, 0, 1 };
    uint64_t vis[4] = { 0, 0, 0, 0 };
    float me[3] = { 0, 0, 0 };
    int order[4];
    for (int s = 0; s < 4; s++) {
        int i = hns_patrol_next(line, 5, ls, 0, vis, me);
        order[s] = i;
        if (i < 0) break;
        hns_vis_set(vis, i); memcpy(me, line[i], sizeof me);
    }
    CHECK(order[0] == 0 && order[1] == 1 && order[2] == 2 && order[3] == 3, "sweep order %d %d %d %d", order[0], order[1], order[2], order[3]);
    int again = hns_patrol_next(line, 5, ls, 0, vis, me);
    CHECK(again == 2 && !hns_vis_get(vis, 0) && !hns_vis_get(vis, 3), "sector done: starts over at the nearest other point (%d)", again);
    // a sector whose only point is where the seeker stands: any other point
    uint64_t v2[4] = { 0, 0, 0, 0 };
    float at50[3] = { -50, 0, 0 };
    CHECK(hns_patrol_next(line, 5, ls, 1, v2, at50) == 0, "lone sector falls back to the nearest point elsewhere");
    float on[3] = { 3, 0, 0 };
    CHECK(hns_patrol_next(line, 1, ls, 0, v2, on) == -1, "nothing farther than %.0f m", HNS_PATROL_ARRIVE_M);
    CHECK(!hns_vis_get(vis, -1) && !hns_vis_get(vis, HNS_PTS_MAX), "visited bits: range");
    hns_vis_set(vis, -1); hns_vis_set(vis, HNS_PTS_MAX); hns_vis_set(vis, 255);
    CHECK(hns_vis_get(vis, 255), "bit 255");
    printf("ok   W2 sweep: balanced contiguous sectors (1..8), nearest unvisited, start over, lone-sector fallback\n");
}

// T4b verdict, H_FAR site.
static void w2_t4b_far(void) {
    CHECK(hns_t4b_verdict(100, 100, 10.f, 15.9f) == HNS_T4B_WAIT && hns_t4b_verdict(100, 100, 10.f, 16.f) == HNS_T4B_NONE &&
          hns_t4b_verdict(100, 80, 10.f, 11.f) == HNS_T4B_HIT && hns_t4b_verdict(100, 0, 10.f, 11.f) == HNS_T4B_HIT &&
          hns_t4b_verdict(-1, 50, 10.f, 11.f) == HNS_T4B_WAIT && hns_t4b_verdict(100, -1, 10.f, 17.f) == HNS_T4B_NONE,
          "T4b verdicts");
    // FindFarTarget: HTProtect-encrypted at rest, decoded `sub sp,sp,#0xb0` (dg6 + chk/w.py), the same first word as
    // FindClosetTarget (core's H_CLOSE), PC-independent, so the generic slot runs it from the trampoline.
    CHECK(HNS_RVA_FARTARGET == 0x322EA68ULL && HNS_FAR_W0 == 0xD102C3FFu, "H_FAR site");
    CHECK(HNS_RVA_FARTARGET >= 0x2CC6000ULL && HNS_RVA_FARTARGET < 0x36C6000ULL, "H_FAR is in the encrypted range");
    CHECK((HNS_FAR_W0 & 0xFF8003FFu) == 0xD10003FFu, "sub sp, sp, #imm");
    // PatrolState look: SearchState's own constants (dg6): CheckEnemy(50.0) at 0x4140E3C (`mov w8,#0x42480000`), the new
    // AttackState's delay 0.2f (0x4140E64/68 movz/movk 0x3E4CCCCD) stored at +0x18; ChangeState encrypted, object_new clear
    float fifty = HNS_CHK_ANGLE, two = 0.2f; uint32_t wf, wd;
    memcpy(&wf, &fifty, 4); memcpy(&wd, &two, 4);
    CHECK(wf == 0x42480000u && wd == 0x3E4CCCCDu && HNS_ATTACK_DELAY == 0x18 && HNS_LOOK_EVERY == 0.25f, "PatrolState look constants");
    two = HNS_ATTACK_DELAY_STOCK; memcpy(&wd, &two, 4);
    CHECK(wd == 0x3E4CCCCDu && HNS_RVA_SEARCH_FOV == 0x4140E3CULL && HNS_RVA_SEARCH_DELAY == 0x4140E64ULL, "stock fallbacks");
    // The live words (review S5-2): stock and with the loader's rows (ai_hooks.c: 0x4140E3C 52A84908 -> 52A85188,
    // 0x4140E68 72A7C988 -> 72A7E388); dg6: 0x4140E64 529999A8 `mov w8,#0xcccd`
    {
        float f = 0.f;
        uint32_t fov0[1] = { 0x52A84908u }, fov1[1] = { 0x52A85188u };
        uint32_t d0[2] = { 0x529999A8u, 0x72A7C988u }, d1[2] = { 0x529999A8u, 0x72A7E388u };
        CHECK(hns_movw8_f32(fov0, 1, &f) == 0 && f == 50.f, "stock FOV word -> 50");
        CHECK(hns_movw8_f32(fov1, 1, &f) == 0 && f == 70.f, "retuned FOV word -> 70");
        CHECK(hns_movw8_f32(d0, 2, &f) == 0 && f == 0.2f, "stock delay words -> 0.2");
        CHECK(hns_movw8_f32(d1, 2, &f) == 0 && fabsf(f - 0.6125f) < 1e-6f, "retuned delay words -> 0.6125");
        uint32_t bad0[1] = { 0x14000000u }, bad1[2] = { 0x529999A8u, 0x52A7C988u }, bad2[1] = { 0x52A84909u };
        uint32_t bad3[1] = { 0xD2A84908u };
        CHECK(hns_movw8_f32(bad0, 1, &f) && hns_movw8_f32(bad1, 2, &f) && hns_movw8_f32(bad2, 1, &f) &&
              hns_movw8_f32(bad3, 1, &f) && hns_movw8_f32(d0, 0, &f), "a branch / a second movz / w9 / x8 / no words: refused");
        CHECK(HNS_ANGLE_SPD == 200.f, "walk turning speed: the stock PatrolState / SearchState 200 (0x4141570 52A86908)");
        uint32_t ang[1] = { 0x52A86908u };
        CHECK(hns_movw8_f32(ang, 1, &f) == 0 && f == HNS_ANGLE_SPD, "0x4141570 word -> 200");
    }
    CHECK(HNS_RVA_CHANGESTATE >= 0x2CC6000ULL && HNS_RVA_CHANGESTATE < 0x36C6000ULL && HNS_RVA_OBJNEW < 0x2CC6000ULL &&
          (HNS_W_OBJNEW >> 26) == 0x05, "ChangeState encrypted, object_new a plain `b` thunk");
    printf("ok   W2 T4b verdict (damage / %.0f s without), H_FAR site 0x322EA68 D102C3FF, PatrolState look constants\n", HNS_T4B_WAIT_S);
}

// N2: fair bot seekers against a disguised human hider (hns_pure.h "N2").
static void n2_fair_human(void) {
    // disguise levels from the stock getters
    CHECK(hns_disguise_level(0, 0) == HNS_HD_NONE && hns_disguise_level(0, 1537) == HNS_HD_DISGUISED &&
          hns_disguise_level(1, 0) == HNS_HD_HIDDEN && hns_disguise_level(1, 24) == HNS_HD_HIDDEN, "disguise levels");
    CHECK(!strcmp(hns_hd_name(HNS_HD_NONE), "undisguised") && !strcmp(hns_hd_name(HNS_HD_HIDDEN), "hidden") &&
          !strcmp(hns_hd_name(-1), "?"), "level names");
    CHECK(!strcmp(hns_hwhy_name(HNS_HWHY_CLOSE), "close") && !strcmp(hns_hwhy_name(HNS_HWHY_MOVED), "moved") &&
          !strcmp(hns_hwhy_name(HNS_HWHY_SHOT), "shot") && !strcmp(hns_hwhy_name(0), "-"), "reason names");
    // the values: the close range is the bot hiders' detection range; small move, few seconds, found window
    CHECK(HNS_DETECT_M == 5.0f && HNS_HMOVE_M == 1.0f && HNS_HTELL_S == 3.0f && HNS_HFOUND_S == 10.0f && HNS_HUMAN_EVERY == 0.1f,
          "N2 constants");
    CHECK(HNS_HMOVE_M > 0.8661f, "a grid snap (half a cell per axis, sqrt(3)/2 m) is not a move");
    hns_human_t h; memset(&h, 0, sizeof h);
    // motion: the first sample anchors; small drift is not a move; > 1 m is; a teleport re-anchors without a tell
    float p0[3] = { 50.f, 5.f, 50.f }, p1[3] = { 50.5f, 5.f, 50.5f }, p2[3] = { 50.7f, 5.f, 50.6f }, p3[3] = { 51.0f, 5.f, 50.6f };
    CHECK(!hns_human_sample(&h, p0, 100.f) && h.has_anchor && h.moved_t == 0.f, "first sample anchors");
    CHECK(!hns_human_sample(&h, p1, 100.1f) && !hns_human_sample(&h, p2, 100.2f), "0.71 / 0.92 m from the anchor: no move");
    CHECK(hns_human_sample(&h, p3, 100.3f) && h.moved_t == 100.3f && h.anchor[0] == 51.0f, "1.17 m: a move, re-anchored");
    CHECK(!hns_human_sample(&h, p3, 100.4f), "standing still after the move");
    float tp[3] = { 80.f, 5.f, 80.f };
    CHECK(!hns_human_sample(&h, tp, 100.5f) && h.moved_t == 100.3f && h.anchor[0] == 80.f, "a teleport: re-anchored, no tell");
    float nanp[3] = { NAN, 0.f, 0.f };
    CHECK(!hns_human_sample(&h, nanp, 100.6f) && h.anchor[0] == 80.f, "a non-finite sample is ignored");
    float up[3] = { 80.f, 6.5f, 80.f };
    CHECK(hns_human_sample(&h, up, 100.7f), "a 1.5 m jump up counts (3D)");
    // tells: within 3 s; a shot is preferred over a move
    CHECK(hns_human_tell(&h, 103.6f) == HNS_HWHY_MOVED && hns_human_tell(&h, 103.7f) == HNS_HWHY_NONE, "moved tell lasts 3 s");
    hns_human_fired(&h, 103.0f);
    CHECK(hns_human_tell(&h, 103.5f) == HNS_HWHY_SHOT && hns_human_tell(&h, 105.99f) == HNS_HWHY_SHOT &&
          hns_human_tell(&h, 106.0f) == HNS_HWHY_NONE, "shot tell lasts 3 s and wins over a move");
    CHECK(hns_human_tell(&h, 102.0f) == HNS_HWHY_MOVED, "a shot in the future (clock went back) is ignored");
    // acquisition in view
    memset(&h, 0, sizeof h);
    CHECK(hns_human_acq(&h, -1, 10.f) == HNS_HACQ_NO, "not a hider: never");
    CHECK(hns_human_acq(&h, HNS_HD_NONE, 10.f) == HNS_HACQ_NORMAL, "undisguised: a normal target");
    CHECK(hns_human_acq(&h, HNS_HD_DISGUISED, 10.f) == HNS_HACQ_NO && hns_human_acq(&h, HNS_HD_HIDDEN, 10.f) == HNS_HACQ_NO,
          "disguised or hidden, still, not found: not acquired in view (the embROOM1 case)");
    h.moved_t = 9.f;
    CHECK(hns_human_acq(&h, HNS_HD_DISGUISED, 10.f) == HNS_HACQ_MOVED && hns_human_acq(&h, HNS_HD_DISGUISED, 12.5f) == HNS_HACQ_NO,
          "a move within 3 s: acquired (moved)");
    hns_human_fired(&h, 11.f);
    CHECK(hns_human_acq(&h, HNS_HD_HIDDEN, 11.5f) == HNS_HACQ_SHOT, "fired: acquired (shot)");
    CHECK(hns_hacq_detect_why(HNS_HACQ_SHOT) == HNS_HWHY_SHOT && hns_hacq_detect_why(HNS_HACQ_MOVED) == HNS_HWHY_MOVED &&
          hns_hacq_detect_why(HNS_HACQ_FOUND) == HNS_HWHY_NONE && hns_hacq_detect_why(HNS_HACQ_NORMAL) == HNS_HWHY_NONE,
          "only a tell counts as a detection");
    // found: normal combat for 10 s after the last detection / sighting / hit
    hns_human_found(&h, HNS_HWHY_CLOSE, 20.f);
    CHECK(h.why == HNS_HWHY_CLOSE && hns_human_is_found(&h, 29.9f) && !hns_human_is_found(&h, 30.f), "found for 10 s");
    CHECK(hns_human_acq(&h, HNS_HD_HIDDEN, 25.f) == HNS_HACQ_FOUND, "found: acquired whatever the disguise");
    hns_human_found(&h, 0, 28.f);
    CHECK(h.why == HNS_HWHY_CLOSE && hns_human_is_found(&h, 37.f), "a refresh keeps the reason and extends the window");
    CHECK(hns_human_acq(&h, HNS_HD_DISGUISED, 38.1f) == HNS_HACQ_NO, "after the window: disguised again");
    // close-range detection: a disguise, not found, no episode, not in the cooldown
    memset(&h, 0, sizeof h);
    CHECK(hns_human_close_due(&h, HNS_HD_DISGUISED, 0, 0.f, 5.f) && hns_human_close_due(&h, HNS_HD_HIDDEN, 0, 0.f, 5.f),
          "disguised (not only hidden) human: close detection runs (the old rule needed state 1)");
    CHECK(!hns_human_close_due(&h, HNS_HD_NONE, 0, 0.f, 5.f) && !hns_human_close_due(&h, -1, 0, 0.f, 5.f), "undisguised / no hider: no");
    CHECK(!hns_human_close_due(&h, HNS_HD_DISGUISED, 1, 0.f, 5.f) && !hns_human_close_due(&h, HNS_HD_DISGUISED, 0, 6.f, 5.f),
          "episode running / cooldown: no");
    hns_human_found(&h, HNS_HWHY_MOVED, 4.f);
    CHECK(!hns_human_close_due(&h, HNS_HD_DISGUISED, 0, 0.f, 5.f), "already found: no");
    CHECK(hns_detect_chance(0.7f) > 0.f && hns_detect_chance(4.0f) > 0.f && hns_detect_chance(5.0f) == 0.f &&
          hns_detect_chance(25.f) == 0.f, "the close range is the bot hiders' 5 m (device: d=0.7..4.0)");
    // T4b damage events
    CHECK(hns_human_hit(100, 76, HNS_HD_DISGUISED) && hns_human_hit(24, 0, HNS_HD_HIDDEN) && hns_human_hit(100, 80, HNS_HD_NONE),
          "a drop while a hider");
    CHECK(!hns_human_hit(100, 100, HNS_HD_DISGUISED) && !hns_human_hit(80, 100, HNS_HD_DISGUISED) && !hns_human_hit(-1, 50, 1) &&
          !hns_human_hit(100, -1, 1) && !hns_human_hit(100, 50, -1) && !hns_human_hit(0, 0, 1), "no drop / unknown / not a hider");
    // what a damage event counts as: disguised hits only in "T4b hit" (episode seeker too), undisguised apart
    CHECK(hns_hit_class(HNS_HD_DISGUISED, 1, 0) == HNS_HC_T4B && hns_hit_class(HNS_HD_HIDDEN, 1, 1) == HNS_HC_T4B,
          "disguised / hidden, a seeker targets it: T4b hit");
    CHECK(hns_hit_class(HNS_HD_HIDDEN, 0, 1) == HNS_HC_T4B_EPISODE && hns_hit_class(HNS_HD_DISGUISED, 0, 0) == HNS_HC_OTHER,
          "no targeter at the sample: the running episode's seeker, else other damage");
    CHECK(hns_hit_class(HNS_HD_NONE, 1, 1) == HNS_HC_UNDISGUISED && hns_hit_class(HNS_HD_NONE, 0, 1) == HNS_HC_OTHER &&
          hns_hit_class(-1, 1, 1) == HNS_HC_OTHER, "undisguised: counted apart (never T4b); not a hider: other");
    // the T4b verdict reads the watcher's sampled HP, so a HIT verdict always follows a damage event in the same tick
    CHECK(hns_t4b_verdict(100, 76, 10.f, 10.1f) == HNS_T4B_HIT && hns_human_hit(100, 76, HNS_HD_DISGUISED),
          "the drop the verdict sees is the drop the watcher counts");
    printf("ok   N2 fair seekers: disguised human only close (%.0f m), moved > %.0f m / fired within %.0f s, or found (%.0f s); "
           "undisguised normal; T4b hits\n", HNS_DETECT_M, HNS_HMOVE_M, HNS_HTELL_S, HNS_HFOUND_S);
}

// N3: a found disguised human is lost again without a new tell or hit (hns_pure.h "N3").
static void n3_found_lapse(void) {
    hns_human_t h; memset(&h, 0, sizeof h);
    float p0[3] = { 10.f, 5.f, 10.f }, p1[3] = { 12.f, 5.f, 10.f };
    hns_human_sample(&h, p0, 1.f);
    // what extends the window: a pick on a tell (also a FOUND pick while a tell is current) and a T4b hit; sight does not
    CHECK(hns_pick_extends_found(HNS_HACQ_MOVED, HNS_HWHY_MOVED) && hns_pick_extends_found(HNS_HACQ_SHOT, HNS_HWHY_SHOT),
          "a pick on a tell extends found");
    CHECK(!hns_pick_extends_found(HNS_HACQ_FOUND, HNS_HWHY_NONE) && !hns_pick_extends_found(HNS_HACQ_NORMAL, HNS_HWHY_NONE) &&
          !hns_pick_extends_found(HNS_HACQ_NO, HNS_HWHY_MOVED), "a FOUND pick on sight alone / NORMAL / no pick: no");
    CHECK(hns_pick_extends_found(HNS_HACQ_FOUND, HNS_HWHY_MOVED) && hns_pick_extends_found(HNS_HACQ_FOUND, HNS_HWHY_SHOT),
          "a FOUND pick while a tell is current extends it");
    CHECK(hns_hit_extends_found(HNS_HC_T4B) && hns_hit_extends_found(HNS_HC_T4B_EPISODE) &&
          !hns_hit_extends_found(HNS_HC_UNDISGUISED) && !hns_hit_extends_found(HNS_HC_OTHER), "only a T4b hit extends it");
    // a close detection at t=100; a seeker keeps the still, hidden block in view and picks it every frame (60 fps) for 15 s:
    // N2 refreshed the window on each pick (device: found=5200, never lapsed); N3 does not
    hns_human_found(&h, HNS_HWHY_CLOSE, 100.f);
    CHECK(h.found_t0 == 100.f && !h.lost && hns_human_lapse(&h, HNS_HD_HIDDEN, 105.f) == HNS_LAPSE_NONE, "found, running");
    int picks = 0, lost_at = -1;
    for (int f = 0; f < 15 * 60; f++) {
        float now = 100.f + f / 60.f;
        int acq = hns_human_acq(&h, HNS_HD_HIDDEN, now);
        if (acq == HNS_HACQ_FOUND) picks++;
        if (hns_pick_extends_found(acq, hns_human_tell(&h, now))) hns_human_found(&h, 0, now);
        if (lost_at < 0 && hns_human_lapse(&h, HNS_HD_HIDDEN, now) == HNS_LAPSE_LOST) { h.lost = 1; lost_at = f; }
    }
    CHECK(picks >= 590 && picks <= 601, "FOUND picks while the window runs: %d", picks);
    CHECK(lost_at >= 599 && lost_at <= 601, "lapse 10 s after the detection while in view (frame %d)", lost_at);
    CHECK(h.lost && hns_human_acq(&h, HNS_HD_HIDDEN, 115.f) == HNS_HACQ_NO, "lost: not acquired in view any more");
    CHECK(hns_human_letgo(&h, HNS_HD_HIDDEN, 115.f) && hns_human_letgo(&h, HNS_HD_DISGUISED, 115.f), "lost: seekers let go");
    CHECK(hns_human_lapse(&h, HNS_HD_HIDDEN, 116.f) == HNS_LAPSE_NONE, "the lapse is reported once");
    // the let-go decision: never for an undisguised human, never for a hider, only for a seeker targeting the human
    CHECK(!hns_human_letgo(&h, HNS_HD_NONE, 115.f) && !hns_human_letgo(&h, -1, 115.f), "undisguised / not a hider: no let-go");
    CHECK(hns_seeker_letgo(1, 0, 1, 0) && !hns_seeker_letgo(1, 1, 1, 0) && !hns_seeker_letgo(1, 0, 0, 0) &&
          !hns_seeker_letgo(0, 0, 1, 0), "a seeker targeting the human lets go; hiders / other targets / no decision: no");
    // review N3-R2: a seeker the human hurt (knife / grenade: no tell) keeps the stock retaliation for HNS_HURT_KEEP_S
    CHECK(!hns_seeker_letgo(1, 0, 1, hns_hurt_recent(110.f, 115.f)) && hns_hurt_recent(110.f, 110.f + HNS_HURT_KEEP_S - 0.1f) &&
          !hns_hurt_recent(110.f, 110.f + HNS_HURT_KEEP_S) && !hns_hurt_recent(0.f, 115.f) && !hns_hurt_recent(120.f, 115.f) &&
          hns_seeker_letgo(1, 0, 1, hns_hurt_recent(100.f, 115.f)), "hurt by the human: kept 10 s, then let go");
    // a tell while lost: no let-go during the tell (a seeker in view picks it again: a detection), found again
    CHECK(hns_human_sample(&h, p1, 116.f) && !hns_human_letgo(&h, HNS_HD_DISGUISED, 117.f), "a move: no let-go while the tell runs");
    CHECK(hns_human_acq(&h, HNS_HD_DISGUISED, 117.f) == HNS_HACQ_MOVED, "the move is a tell to pick");
    hns_human_found(&h, HNS_HWHY_MOVED, 117.f);
    CHECK(!h.lost && h.found_t0 == 117.f && !hns_human_letgo(&h, HNS_HD_DISGUISED, 125.f), "the tell pick: found again");
    // a T4b hit extends: hits at 125 and 133 keep it found until 143
    hns_human_found(&h, 0, 125.f); hns_human_found(&h, 0, 133.f);
    CHECK(h.found_t0 == 117.f && h.why == HNS_HWHY_MOVED && hns_human_is_found(&h, 142.9f), "hits extend the window");
    CHECK(hns_human_lapse(&h, HNS_HD_DISGUISED, 143.f) == HNS_LAPSE_LOST, "no new tell or hit: lapse at 143 (after %.0f s)",
          143.f - h.found_t0);
    // the lost line's times (review N3-R2 nit): 10 s after the last hit, the window ran 26 s in all
    CHECK(fabsf(hns_lapse_since_last(&h, 143.f) - 10.f) < 1e-3f && fabsf(hns_found_span(&h) - 26.f) < 1e-3f,
          "lost line: %.1f s after the last hit, found for %.1f s", hns_lapse_since_last(&h, 143.f), hns_found_span(&h));
    // a lapse while a tell is current or while undisguised waits (normal target / a seeker in view picks the tell)
    memset(&h, 0, sizeof h);
    hns_human_sample(&h, p0, 1.f);
    hns_human_found(&h, HNS_HWHY_CLOSE, 200.f);
    hns_human_sample(&h, p1, 209.f);
    CHECK(hns_human_lapse(&h, HNS_HD_DISGUISED, 210.5f) == HNS_LAPSE_WAIT, "ran out with a tell: wait");
    CHECK(hns_human_lapse(&h, HNS_HD_NONE, 213.f) == HNS_LAPSE_WAIT && hns_human_lapse(&h, -1, 213.f) == HNS_LAPSE_WAIT,
          "ran out undisguised / not a hider: wait (unchanged)");
    CHECK(hns_human_lapse(&h, HNS_HD_DISGUISED, 212.f) == HNS_LAPSE_LOST, "the tell ended: lost");
    // review N3-R1: found at 100, undisguised from 105 to 200 (the window runs out at 110 while undisguised), re-disguised
    // at 200 without moving: closed while undisguised, so the re-disguise is a never-found player (no lapse, no let-go)
    memset(&h, 0, sizeof h);
    hns_human_sample(&h, p0, 1.f);
    hns_human_found(&h, HNS_HWHY_CLOSE, 100.f);
    CHECK(!hns_human_unfind(&h, HNS_HD_NONE, 105.f) && hns_human_is_found(&h, 105.f), "undisguised, window running: kept");
    CHECK(!hns_human_unfind(&h, -1, 150.f) && h.found_until > 0.f, "not a hider (-1): left alone");
    CHECK(hns_human_unfind(&h, HNS_HD_NONE, 150.f) && h.found_until == 0.f && !h.lost, "ran out while undisguised: closed");
    CHECK(hns_human_lapse(&h, HNS_HD_DISGUISED, 200.f) == HNS_LAPSE_NONE && !hns_human_letgo(&h, HNS_HD_DISGUISED, 200.f),
          "re-disguised later: no instant lapse, no let-go (as a never-found player)");
    CHECK(hns_human_acq(&h, HNS_HD_DISGUISED, 200.f) == HNS_HACQ_NO, "re-disguised later: out of reach on sight (N2)");
    // a quick re-disguise inside the window stays found and lapses normally
    hns_human_found(&h, HNS_HWHY_CLOSE, 300.f);
    CHECK(!hns_human_unfind(&h, HNS_HD_NONE, 305.f) && hns_human_lapse(&h, HNS_HD_DISGUISED, 310.f) == HNS_LAPSE_LOST,
          "re-disguised inside the window: lapses at its end");
    // review N3-R3: lost, then undisguised: the lost flag is cleared, a re-disguise does not let go at once
    h.lost = 1;
    CHECK(hns_human_letgo(&h, HNS_HD_DISGUISED, 311.f), "lost: let-go");
    CHECK(hns_human_unfind(&h, HNS_HD_NONE, 312.f) && !h.lost && !hns_human_letgo(&h, HNS_HD_DISGUISED, 315.f),
          "lost, then undisguised: cleared, no let-go on the re-disguise");
    CHECK(!hns_human_unfind(&h, HNS_HD_DISGUISED, 316.f) && !hns_human_unfind(&h, HNS_HD_HIDDEN, 316.f), "disguised: never closes");
    memset(&h, 0, sizeof h);
    CHECK(hns_human_lapse(&h, HNS_HD_HIDDEN, 50.f) == HNS_LAPSE_NONE && !hns_human_letgo(&h, HNS_HD_HIDDEN, 50.f),
          "never found: nothing lapses, nobody lets go (N2's rule keeps it out of reach)");
    printf("ok   N3 found lapse: sight does not extend found (%d picks, lost after %.0f s in view); tell / close / hit do; "
           "let-go for seekers only, disguised only, not a seeker the human hurt; undisguised closes a run-out window\n", picks,
           HNS_HFOUND_S);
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
    w2_spots();
    w2_walk();
    w2_flee();
    w2_sweep();
    w2_t4b_far();
    n2_fair_human();
    n3_found_lapse();
    if (g_bad) { printf("hns self-test FAILED\n"); return 1; }
    printf("hns self-test passed\n");
    return 0;
}
