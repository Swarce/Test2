// Host self-test for trace_targets.h (polish tier 1, A5/A13/A14; checker K1.1, K7.1). Run by build-boot.sh.
// Checks the entry-trace table the loader really uses: every entry is tagged functional or diagnostic, the tag matches
// what the entry does, the counts match the build's own expected counts (kept next to the table, so no total is
// hard-coded here), the install / per-hit logging rules with and without files/cnr_diag, the two Unity logger words,
// the WarehouseWindow pair rule, the hide-and-seek switch (TF_HNS entries: functional, never behind cnr_diag, off only
// with files/cnr_no_hns) and the room-list switch (TF_ROOM entries: the same rules with files/cnr_no_rooms).
#include <stdint.h>
#include <stdio.h>
#include <string.h>

// Dummy handlers: the table only needs their addresses (the real ones live in mapsel.c / boot.c).
static uintptr_t ms_h_join(uintptr_t a, uintptr_t b, uintptr_t c, uintptr_t d, uintptr_t e) { return a + b + c + d + e; }
static uintptr_t ms_h_press(uintptr_t a, uintptr_t b, uintptr_t c, uintptr_t d, uintptr_t e) { return a + b + c + d + e + 1; }
static uintptr_t ms_h_navload(uintptr_t a, uintptr_t b, uintptr_t c, uintptr_t d, uintptr_t e) { return a + b + c + d + e + 2; }
static uintptr_t ms_h_initai(uintptr_t a, uintptr_t b, uintptr_t c, uintptr_t d, uintptr_t e) { return a + b + c + d + e + 3; }
static uintptr_t ms_h_createroom(uintptr_t a, uintptr_t b, uintptr_t c, uintptr_t d, uintptr_t e) { return a + b + c + d + e + 4; }
static uintptr_t ms_h_addnav(uintptr_t a, uintptr_t b, uintptr_t c, uintptr_t d, uintptr_t e) { return a + b + c + d + e + 11; }
static uintptr_t gs_h_state(uintptr_t a, uintptr_t b, uintptr_t c, uintptr_t d, uintptr_t e) { return a + b + c + d + e + 5; }
static uintptr_t gs_h_pause(uintptr_t a, uintptr_t b, uintptr_t c, uintptr_t d, uintptr_t e) { return a + b + c + d + e + 6; }
static uintptr_t hns_h_phase(uintptr_t a, uintptr_t b, uintptr_t c, uintptr_t d, uintptr_t e) { return a + b + c + d + e + 7; }
static uintptr_t br_h_fill(uintptr_t a, uintptr_t b, uintptr_t c, uintptr_t d, uintptr_t e) { return a + b + c + d + e + 9; }
static uintptr_t br_h_join(uintptr_t a, uintptr_t b, uintptr_t c, uintptr_t d, uintptr_t e) { return a + b + c + d + e + 10; }

#include "trace_targets.h"
#include "hns_pure.h"   // hns_w0_wanted: the W0 words follow the same switch as the TF_HNS hooks
#include "mapsel_pure.h" // ms_rooms_wanted / MS_ROOM_WORD_PATCHES: the room-list words follow the TF_ROOM hooks

static int g_bad;
#define CHECK(cond, ...) do { if (!(cond)) { printf("FAIL %s:%d: ", __FILE__, __LINE__); printf(__VA_ARGS__); printf("\n"); g_bad = 1; } } while (0)

static int find(const char *name) {
    for (int i = 0; i < N_TRACE_TARGETS; i++) if (strcmp(TRACE_TARGETS[i].name, name) == 0) return i;
    return -1;
}

static void table_tags(void) {
    int nf = 0, nd = 0, nh = 0, nr = 0;
    for (int i = 0; i < N_TRACE_TARGETS; i++) {
        const cnr_trace_target_t *t = &TRACE_TARGETS[i];
        CHECK(cnr_trace_tag_ok(t), "entry %d (%s) flags %#x: not tagged exactly once, or the tag does not match its handler",
              i, t->name, t->flags);
        if (t->flags & TF_FUNC) nf++;
        if (t->flags & TF_DIAG) nd++;
        if (t->flags & TF_HNS) nh++;
        if (t->flags & TF_ROOM) nr++;
        for (int j = 0; j < i; j++)
            CHECK(TRACE_TARGETS[j].rva != t->rva, "rva %#llx hooked twice (%s, %s)", (unsigned long long)t->rva,
                  TRACE_TARGETS[j].name, t->name);
        for (int k = 0; k < N_DIAG_WORD_PATCHES; k++)
            CHECK(DIAG_WORD_PATCHES[k].rva != t->rva, "%s shares its rva with a logger word", t->name);
        for (int k = 0; k < MS_N_ROOM_WORD_PATCHES; k++)
            CHECK(MS_ROOM_WORD_PATCHES[k].rva != t->rva, "%s shares its rva with a room-list word", t->name);
        for (int k = 0; k < N_CNR_TRACE_FORBIDDEN; k++)
            CHECK(CNR_TRACE_FORBIDDEN_RVAS[k] != t->rva, "%s hooks a first word a Tier 3 group owns (hns W1)", t->name);
    }
    // the forbidden list is exactly the hns group's hook sites (hns_pure.h): W1's H_ROLE, H_HBX, W2's H_FAR, the getters
    CHECK(N_CNR_TRACE_FORBIDDEN == 3 + HNS_GETTERS && CNR_TRACE_FORBIDDEN_RVAS[0] == HNS_ROLE_RVA &&
          CNR_TRACE_FORBIDDEN_RVAS[1] == HNS_HBX_RVA && CNR_TRACE_FORBIDDEN_RVAS[2] == HNS_RVA_FARTARGET,
          "forbidden rvas are not H_ROLE / H_HBX / H_FAR first");
    for (int k = 0; k < HNS_GETTERS; k++)
        CHECK(CNR_TRACE_FORBIDDEN_RVAS[3 + k] == HNS_GETTER_SITES[k].rva, "forbidden rva %d is not getter %s", 3 + k, HNS_GETTER_SITES[k].name);
    CHECK(nf == CNR_TRACE_FUNC_EXPECTED, "%d functional entries, the build expects %d", nf, CNR_TRACE_FUNC_EXPECTED);
    CHECK(nd == CNR_TRACE_DIAG_EXPECTED, "%d diagnostic entries, the build expects %d", nd, CNR_TRACE_DIAG_EXPECTED);
    CHECK(nf + nd == N_TRACE_TARGETS, "%d tagged of %d", nf + nd, N_TRACE_TARGETS);
    CHECK(nh == CNR_TRACE_HNS_EXPECTED, "%d hide-and-seek entries, the build expects %d", nh, CNR_TRACE_HNS_EXPECTED);
    CHECK(nr == CNR_TRACE_ROOM_EXPECTED, "%d room-list entries, the build expects %d", nr, CNR_TRACE_ROOM_EXPECTED);
    // room list (embROOM1; clear at rest, dg6 + chk/w.py)
    int fe = find("LobbyRoomWindow::OnEnable"), jr = find("LobbyRoomCtrl::JoinRoomAndStart");
    CHECK(fe >= 0 && TRACE_TARGETS[fe].rva == 0x4402BA0ULL && TRACE_TARGETS[fe].expect == 0xF81E0FFEu &&
          TRACE_TARGETS[fe].flags == (TF_FUNC | TF_ROOM) && TRACE_TARGETS[fe].handler == br_h_fill, "LobbyRoomWindow::OnEnable row");
    CHECK(jr >= 0 && TRACE_TARGETS[jr].rva == 0x3FADC80ULL && TRACE_TARGETS[jr].expect == 0xD10143FFu &&
          TRACE_TARGETS[jr].flags == (TF_FUNC | TF_ROOM) && TRACE_TARGETS[jr].handler == br_h_join, "JoinRoomAndStart row");
    // hide-and-seek W0 (checked with dg6 + chk/w.py: decoded first words, both position-independent frame pushes)
    int p = find("HideNSeekMode::set_CurPhase"), r = find("NetworkLogic::SendHideNSeekModeAllocRoleRPC");
    CHECK(r < 0, "W0's role trace row is still in the table (W1's H_ROLE owns that first word)");
    CHECK(p >= 0 && TRACE_TARGETS[p].rva == 0x33528CCULL && TRACE_TARGETS[p].expect == 0xA9BE57FEu &&
          TRACE_TARGETS[p].flags == (TF_FUNC | TF_HNS | TF_NOHITLOG) && TRACE_TARGETS[p].handler == hns_h_phase,
          "set_CurPhase row");
    // embNAV2: the nav swap row is functional (never behind cnr_diag), one row on that site, armed like LoadNavMeshScenes;
    // TF_ARM only gates per-hit lines (the handler runs on every hit: cnr_trace_logs_hits is the only gate it passes)
    int an = find("NavMesh::AddNavMeshData"), nl = find("NetworkLogic::LoadNavMeshScenes");
    CHECK(an >= 0 && TRACE_TARGETS[an].rva == 0x6C68CECULL && TRACE_TARGETS[an].expect == 0xA9BE57FEu &&
          TRACE_TARGETS[an].flags == (TF_FUNC | TF_ARM) && TRACE_TARGETS[an].handler == ms_h_addnav, "AddNavMeshData row");
    CHECK(nl >= 0 && TRACE_TARGETS[nl].flags == TRACE_TARGETS[an].flags, "AddNavMeshData not flagged like LoadNavMeshScenes");
    CHECK(cnr_trace_wanted(TRACE_TARGETS[an].flags, 0, 1, 1), "the nav swap hook must install in a quiet log");
    for (int i = 0; i < N_TRACE_TARGETS; i++) CHECK(i == an || TRACE_TARGETS[i].rva != 0x6C68CECULL, "AddNavMeshData hooked twice");
    // NetworkLogic::Start must stay functional: its TF_ARMER path calls mapsel_battle_start() (clears the bot-less flag)
    int s = find("NetworkLogic::Start");
    CHECK(s >= 0 && (TRACE_TARGETS[s].flags & (TF_FUNC | TF_ARMER)) == (TF_FUNC | TF_ARMER), "NetworkLogic::Start is not a functional armer");
    // the resume target of the offline bot match stays diagnostic (its hook is only a trace; checker K1.1)
    int m = find("BattleBtnControl::MatchingAIBattle");
    CHECK(m >= 0 && (TRACE_TARGETS[m].flags & TF_DIAG), "MatchingAIBattle should be diagnostic");
    printf("ok   table: %d entries = %d functional (%d hide-and-seek, %d room list) + %d diagnostic, every one tagged to match its handler\n",
           N_TRACE_TARGETS, nf, nh, nr, nd);
}

// The rule tag_ok enforces, on synthetic entries (untagged, both tags, a handler marked diagnostic, ...).
static void tag_rule(void) {
    const cnr_trace_target_t ok_f = { "f", 1, 0, TF_FUNC, ms_h_join }, ok_a = { "a", 2, 0, TF_FUNC | TF_ARMER, 0 },
        ok_d = { "d", 3, 0, TF_DIAG | TF_ARM | TF_EXC, 0 }, untagged = { "u", 4, 0, TF_ARM, 0 },
        both = { "b", 5, 0, TF_FUNC | TF_DIAG, ms_h_join }, diag_handler = { "dh", 6, 0, TF_DIAG, gs_h_state },
        func_idle = { "fi", 7, 0, TF_FUNC, 0 }, diag_armer = { "da", 8, 0, TF_DIAG | TF_ARMER, 0 },
        ok_h = { "h", 9, 0, TF_FUNC | TF_HNS, hns_h_phase }, hns_diag = { "hd", 10, 0, TF_DIAG | TF_HNS, 0 },
        hns_armer = { "ha", 11, 0, TF_FUNC | TF_HNS | TF_ARMER, 0 },
        ok_quiet = { "q", 12, 0, TF_FUNC | TF_NOHITLOG, hns_h_phase }, diag_quiet = { "dq", 13, 0, TF_DIAG | TF_NOHITLOG, 0 },
        ok_r = { "r", 14, 0, TF_FUNC | TF_ROOM, br_h_fill }, room_diag = { "rd", 15, 0, TF_DIAG | TF_ROOM, 0 },
        room_idle = { "ri", 16, 0, TF_FUNC | TF_ROOM | TF_ARMER, 0 }, room_hns = { "rh", 17, 0, TF_FUNC | TF_ROOM | TF_HNS, br_h_join };
    CHECK(cnr_trace_tag_ok(&ok_f) && cnr_trace_tag_ok(&ok_a) && cnr_trace_tag_ok(&ok_d), "valid entries refused");
    CHECK(!cnr_trace_tag_ok(&untagged), "untagged entry accepted");
    CHECK(!cnr_trace_tag_ok(&both), "doubly tagged entry accepted");
    CHECK(!cnr_trace_tag_ok(&diag_handler), "a handler tagged diagnostic accepted (it would be lost without cnr_diag)");
    CHECK(!cnr_trace_tag_ok(&diag_armer), "the armer tagged diagnostic accepted");
    CHECK(!cnr_trace_tag_ok(&func_idle), "a functional entry without work accepted");
    CHECK(cnr_trace_tag_ok(&ok_h), "a hide-and-seek handler refused");
    CHECK(!cnr_trace_tag_ok(&hns_diag), "a hide-and-seek entry behind cnr_diag accepted");
    CHECK(!cnr_trace_tag_ok(&hns_armer), "a hide-and-seek entry without a handler accepted");
    CHECK(cnr_trace_tag_ok(&ok_quiet) && !cnr_trace_tag_ok(&diag_quiet), "TF_NOHITLOG rule (functional handler entries only)");
    CHECK(cnr_trace_tag_ok(&ok_r) && !cnr_trace_tag_ok(&room_diag) && !cnr_trace_tag_ok(&room_idle) && !cnr_trace_tag_ok(&room_hns),
          "TF_ROOM rule (functional handler entries only, never in two switch groups)");
    CHECK(!cnr_trace_logs_hits(TF_FUNC | TF_NOHITLOG, 1) && !cnr_trace_logs_hits(TF_FUNC | TF_NOHITLOG, 0) &&
          cnr_trace_logs_hits(TF_FUNC, 1) && !cnr_trace_logs_hits(TF_FUNC, 0), "per-hit lines: TF_NOHITLOG still logs with cnr_diag");
    for (int nh = 0; nh <= 1; nh++)
        for (int nr = 0; nr <= 1; nr++)
            CHECK(!cnr_trace_wanted(TF_ARM, 0, nh, nr) && !cnr_trace_wanted(TF_ARM, 1, nh, nr), "an untagged entry would be installed");
    CHECK(cnr_trace_wanted(TF_FUNC | TF_HNS, 0, 0, 1) && !cnr_trace_wanted(TF_FUNC | TF_HNS, 1, 1, 0) &&
          cnr_trace_wanted(TF_FUNC, 0, 1, 1) && cnr_trace_wanted(TF_DIAG, 1, 1, 1), "cnr_no_hns rule");
    CHECK(cnr_trace_wanted(TF_FUNC | TF_ROOM, 0, 1, 0) && !cnr_trace_wanted(TF_FUNC | TF_ROOM, 1, 0, 1) &&
          !cnr_trace_wanted(TF_FUNC | TF_ROOM, 0, 0, 1), "cnr_no_rooms rule");
    printf("ok   tag rule: untagged, doubly tagged, handler-as-diagnostic, idle-functional and gated hns / room entries refused\n");
}

// What the gate thread installs and what logs per hit, with and without the marker.
static void install_rules(void) {
    for (int no_rooms = 0; no_rooms <= 1; no_rooms++)
    for (int no_hns = 0; no_hns <= 1; no_hns++)
    for (int diag = 0; diag <= 1; diag++) {
        int installed = 0, func = 0, hits_logged = 0, hns = 0, rooms = 0, nohit = 0;
        for (int i = 0; i < N_TRACE_TARGETS; i++) {
            uint32_t f = TRACE_TARGETS[i].flags;
            if (!cnr_trace_wanted(f, diag, no_hns, no_rooms)) continue;
            if (f & TF_HNS) hns++;
            if (f & TF_ROOM) rooms++;
            installed++;
            if (f & TF_FUNC) func++;
            if (cnr_trace_logs_hits(f, diag)) hits_logged++;
            if (f & TF_NOHITLOG) nohit++;
        }
        // every entry with a handler or the armer is installed in BOTH diagnostics modes (hns ones unless cnr_no_hns)
        for (int i = 0; i < N_TRACE_TARGETS; i++)
            if ((TRACE_TARGETS[i].handler || (TRACE_TARGETS[i].flags & TF_ARMER)) && !(no_hns && (TRACE_TARGETS[i].flags & TF_HNS)) &&
                !(no_rooms && (TRACE_TARGETS[i].flags & TF_ROOM)))
                CHECK(cnr_trace_wanted(TRACE_TARGETS[i].flags, diag, no_hns, no_rooms), "%s not installed with diag=%d no_hns=%d no_rooms=%d",
                      TRACE_TARGETS[i].name, diag, no_hns, no_rooms);
        int skipped = (no_hns ? CNR_TRACE_HNS_EXPECTED : 0) + (no_rooms ? CNR_TRACE_ROOM_EXPECTED : 0);
        CHECK(hns == (no_hns ? 0 : CNR_TRACE_HNS_EXPECTED), "diag=%d no_hns=%d: %d hns hooks installed", diag, no_hns, hns);
        CHECK(rooms == (no_rooms ? 0 : CNR_TRACE_ROOM_EXPECTED), "diag=%d no_rooms=%d: %d room hooks installed", diag, no_rooms, rooms);
        if (!diag) {
            CHECK(installed == CNR_TRACE_FUNC_EXPECTED - skipped && func == installed, "quiet: %d installed (%d functional)",
                  installed, func);
            CHECK(hits_logged == 0, "quiet: %d hooks would log per hit", hits_logged);
        } else {
            CHECK(installed == N_TRACE_TARGETS - skipped, "diag: %d of %d installed", installed, N_TRACE_TARGETS);
            CHECK(hits_logged == installed - nohit, "diag: %d of %d log per hit (%d TF_NOHITLOG)", hits_logged, installed, nohit);
            CHECK(nohit == (no_hns ? 0 : 1), "diag: %d TF_NOHITLOG entries installed (set_CurPhase only)", nohit);
        }
    }
    // files/cnr_no_hns drops the W0 words (boot.c gate thread: hns_w0_wanted) exactly when it drops the TF_HNS hooks
    for (int no_hns = 0; no_hns <= 1; no_hns++)
        for (int diag = 0; diag <= 1; diag++)
            for (int no_rooms = 0; no_rooms <= 1; no_rooms++) {
                CHECK(hns_w0_wanted(no_hns) == cnr_trace_wanted(TF_FUNC | TF_HNS, diag, no_hns, no_rooms),
                      "W0 words and hns hooks disagree (diag=%d no_hns=%d)", diag, no_hns);
                // files/cnr_no_rooms drops the room-list words exactly when it drops the TF_ROOM hooks
                CHECK(ms_rooms_wanted(no_rooms) == cnr_trace_wanted(TF_FUNC | TF_ROOM, diag, no_hns, no_rooms),
                      "room words and room hooks disagree (diag=%d no_rooms=%d)", diag, no_rooms);
            }
    printf("ok   install: quiet = %d functional hooks (%d hide-and-seek, %d room list), silent per hit; cnr_diag = all %d, per-hit lines on "
           "(not set_CurPhase: TF_NOHITLOG); cnr_no_hns / cnr_no_rooms drop their groups in both modes\n",
           CNR_TRACE_FUNC_EXPECTED, CNR_TRACE_HNS_EXPECTED, CNR_TRACE_ROOM_EXPECTED, N_TRACE_TARGETS);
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
