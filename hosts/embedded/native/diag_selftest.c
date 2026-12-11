// Host self-test for trace_targets.h (polish tier 1, A5/A13/A14; checker K1.1, K7.1). Run by build-boot.sh.
// Checks the entry-trace table the loader really uses: every entry is tagged functional or diagnostic, the tag matches
// what the entry does, the counts match the build's own expected counts (kept next to the table, so no total is
// hard-coded here), the install / per-hit logging rules with and without files/cnr_diag, the two Unity logger words,
// and the WarehouseWindow pair rule.
#include <stdint.h>
#include <stdio.h>
#include <string.h>

// Dummy handlers: the table only needs their addresses (the real ones live in mapsel.c / boot.c).
static uintptr_t ms_h_join(uintptr_t a, uintptr_t b, uintptr_t c, uintptr_t d, uintptr_t e) { return a + b + c + d + e; }
static uintptr_t ms_h_press(uintptr_t a, uintptr_t b, uintptr_t c, uintptr_t d, uintptr_t e) { return a + b + c + d + e + 1; }
static uintptr_t ms_h_navload(uintptr_t a, uintptr_t b, uintptr_t c, uintptr_t d, uintptr_t e) { return a + b + c + d + e + 2; }
static uintptr_t ms_h_initai(uintptr_t a, uintptr_t b, uintptr_t c, uintptr_t d, uintptr_t e) { return a + b + c + d + e + 3; }
static uintptr_t ms_h_createroom(uintptr_t a, uintptr_t b, uintptr_t c, uintptr_t d, uintptr_t e) { return a + b + c + d + e + 4; }
static uintptr_t gs_h_state(uintptr_t a, uintptr_t b, uintptr_t c, uintptr_t d, uintptr_t e) { return a + b + c + d + e + 5; }
static uintptr_t gs_h_pause(uintptr_t a, uintptr_t b, uintptr_t c, uintptr_t d, uintptr_t e) { return a + b + c + d + e + 6; }

#include "trace_targets.h"

static int g_bad;
#define CHECK(cond, ...) do { if (!(cond)) { printf("FAIL %s:%d: ", __FILE__, __LINE__); printf(__VA_ARGS__); printf("\n"); g_bad = 1; } } while (0)

static int find(const char *name) {
    for (int i = 0; i < N_TRACE_TARGETS; i++) if (strcmp(TRACE_TARGETS[i].name, name) == 0) return i;
    return -1;
}

static void table_tags(void) {
    int nf = 0, nd = 0;
    for (int i = 0; i < N_TRACE_TARGETS; i++) {
        const cnr_trace_target_t *t = &TRACE_TARGETS[i];
        CHECK(cnr_trace_tag_ok(t), "entry %d (%s) flags %#x: not tagged exactly once, or the tag does not match its handler",
              i, t->name, t->flags);
        if (t->flags & TF_FUNC) nf++;
        if (t->flags & TF_DIAG) nd++;
        for (int j = 0; j < i; j++)
            CHECK(TRACE_TARGETS[j].rva != t->rva, "rva %#llx hooked twice (%s, %s)", (unsigned long long)t->rva,
                  TRACE_TARGETS[j].name, t->name);
        for (int k = 0; k < N_DIAG_WORD_PATCHES; k++)
            CHECK(DIAG_WORD_PATCHES[k].rva != t->rva, "%s shares its rva with a logger word", t->name);
    }
    CHECK(nf == CNR_TRACE_FUNC_EXPECTED, "%d functional entries, the build expects %d", nf, CNR_TRACE_FUNC_EXPECTED);
    CHECK(nd == CNR_TRACE_DIAG_EXPECTED, "%d diagnostic entries, the build expects %d", nd, CNR_TRACE_DIAG_EXPECTED);
    CHECK(nf + nd == N_TRACE_TARGETS, "%d tagged of %d", nf + nd, N_TRACE_TARGETS);
    // NetworkLogic::Start must stay functional: its TF_ARMER path calls mapsel_battle_start() (clears the bot-less flag)
    int s = find("NetworkLogic::Start");
    CHECK(s >= 0 && (TRACE_TARGETS[s].flags & (TF_FUNC | TF_ARMER)) == (TF_FUNC | TF_ARMER), "NetworkLogic::Start is not a functional armer");
    // the resume target of the offline bot match stays diagnostic (its hook is only a trace; checker K1.1)
    int m = find("BattleBtnControl::MatchingAIBattle");
    CHECK(m >= 0 && (TRACE_TARGETS[m].flags & TF_DIAG), "MatchingAIBattle should be diagnostic");
    printf("ok   table: %d entries = %d functional + %d diagnostic, every one tagged to match its handler\n",
           N_TRACE_TARGETS, nf, nd);
}

// The rule tag_ok enforces, on synthetic entries (untagged, both tags, a handler marked diagnostic, ...).
static void tag_rule(void) {
    const cnr_trace_target_t ok_f = { "f", 1, 0, TF_FUNC, ms_h_join }, ok_a = { "a", 2, 0, TF_FUNC | TF_ARMER, 0 },
        ok_d = { "d", 3, 0, TF_DIAG | TF_ARM | TF_EXC, 0 }, untagged = { "u", 4, 0, TF_ARM, 0 },
        both = { "b", 5, 0, TF_FUNC | TF_DIAG, ms_h_join }, diag_handler = { "dh", 6, 0, TF_DIAG, gs_h_state },
        func_idle = { "fi", 7, 0, TF_FUNC, 0 }, diag_armer = { "da", 8, 0, TF_DIAG | TF_ARMER, 0 };
    CHECK(cnr_trace_tag_ok(&ok_f) && cnr_trace_tag_ok(&ok_a) && cnr_trace_tag_ok(&ok_d), "valid entries refused");
    CHECK(!cnr_trace_tag_ok(&untagged), "untagged entry accepted");
    CHECK(!cnr_trace_tag_ok(&both), "doubly tagged entry accepted");
    CHECK(!cnr_trace_tag_ok(&diag_handler), "a handler tagged diagnostic accepted (it would be lost without cnr_diag)");
    CHECK(!cnr_trace_tag_ok(&diag_armer), "the armer tagged diagnostic accepted");
    CHECK(!cnr_trace_tag_ok(&func_idle), "a functional entry without work accepted");
    CHECK(!cnr_trace_wanted(TF_ARM, 0) && !cnr_trace_wanted(TF_ARM, 1), "an untagged entry would be installed");
    printf("ok   tag rule: untagged, doubly tagged, handler-as-diagnostic and idle-functional entries refused\n");
}

// What the gate thread installs and what logs per hit, with and without the marker.
static void install_rules(void) {
    for (int diag = 0; diag <= 1; diag++) {
        int installed = 0, func = 0, hits_logged = 0;
        for (int i = 0; i < N_TRACE_TARGETS; i++) {
            uint32_t f = TRACE_TARGETS[i].flags;
            if (!cnr_trace_wanted(f, diag)) continue;
            installed++;
            if (f & TF_FUNC) func++;
            if (cnr_trace_logs_hits(f, diag)) hits_logged++;
        }
        // every entry with a handler or the armer is installed in BOTH modes
        for (int i = 0; i < N_TRACE_TARGETS; i++)
            if (TRACE_TARGETS[i].handler || (TRACE_TARGETS[i].flags & TF_ARMER))
                CHECK(cnr_trace_wanted(TRACE_TARGETS[i].flags, diag), "%s not installed with diag=%d", TRACE_TARGETS[i].name, diag);
        if (!diag) {
            CHECK(installed == CNR_TRACE_FUNC_EXPECTED && func == installed, "quiet: %d installed (%d functional)", installed, func);
            CHECK(hits_logged == 0, "quiet: %d hooks would log per hit", hits_logged);
        } else {
            CHECK(installed == N_TRACE_TARGETS, "diag: %d of %d installed", installed, N_TRACE_TARGETS);
            CHECK(hits_logged == N_TRACE_TARGETS, "diag: %d of %d log per hit", hits_logged, N_TRACE_TARGETS);
        }
    }
    printf("ok   install: quiet = %d functional hooks, silent per hit; cnr_diag = all %d, per-hit lines on\n",
           CNR_TRACE_FUNC_EXPECTED, N_TRACE_TARGETS);
}

// The Unity logger words (checked with dg6 / chk/w.py: clear at rest, memory word = disk word).
static void logger_words(void) {
    CHECK(N_DIAG_WORD_PATCHES == 2, "%d diagnostic words", N_DIAG_WORD_PATCHES);
    static const struct { uint64_t rva; uint32_t expect, word; } want[] = {
        { 0x6CC9708ULL, 0x12000028u, 0x52800028u },   // Logger::set_logEnabled: and w8,w1,#1 -> mov w8,#1
        { 0x6CC971CULL, 0xB9001C01u, 0xB9001C1Fu },   // Logger::set_filterLogType: str w1,[x0,#0x1c] -> str wzr,[x0,#0x1c]
    };
    for (int i = 0; i < 2 && i < N_DIAG_WORD_PATCHES; i++)
        CHECK(DIAG_WORD_PATCHES[i].rva == want[i].rva && DIAG_WORD_PATCHES[i].expect == want[i].expect &&
              DIAG_WORD_PATCHES[i].word == want[i].word, "logger word %d: %#llx %08x -> %08x", i,
              (unsigned long long)DIAG_WORD_PATCHES[i].rva, DIAG_WORD_PATCHES[i].expect, DIAG_WORD_PATCHES[i].word);
    printf("ok   logger words: set_logEnabled + set_filterLogType only under cnr_diag\n");
}

static void wh_pair(void) {
    CHECK(!cnr_wh_unlisten_wanted(0) && !cnr_wh_forcehook_wanted(0, 0) && !cnr_wh_forcehook_wanted(0, 1),
          "the pair is installed without its marker");
    CHECK(cnr_wh_unlisten_wanted(1) && cnr_wh_forcehook_wanted(1, 1), "the marker does not bring the pair back");
    CHECK(!cnr_wh_forcehook_wanted(1, 0), "forcehook without its unlisten (the embMATCH8 NRE)");
    printf("ok   warehouse pair: off by default; with the marker the forcehook needs its unlisten\n");
}

int main(void) {
    table_tags();
    tag_rule();
    install_rules();
    logger_words();
    wh_pair();
    if (g_bad) { printf("diag self-test FAILED\n"); return 1; }
    printf("diag self-test passed\n");
    return 0;
}
