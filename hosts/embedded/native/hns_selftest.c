// Host self-test for hns_pure.h (hide and seek W0; design C.3 step 2, checker K3.3/K3.4). Run by build-boot.sh.
// Checks the wait-label word against the branch encoder, the three spawn-fallback trampolines (cases 4/5/6) and their
// list fields, the phase-change rule, the character-list summary (human present / missing, the id collision of K3.6),
// the draw's seeker count, the round-end reading, the role-RPC counters and the character-list line.
#include <stdint.h>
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

int main(void) {
    w0_switch();
    label_word();
    spawn_cases();
    phases();
    summary();
    end_reading();
    rpcs();
    chars_line();
    if (g_bad) { printf("hns self-test FAILED\n"); return 1; }
    printf("hns self-test passed\n");
    return 0;
}
