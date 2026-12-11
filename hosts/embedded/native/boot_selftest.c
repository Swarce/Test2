// Host self-test for stub.h. Compiled and run on the build host (any arch) by build-boot.sh and scripts/build.sh.
// Asserts the exact little-endian bytes for `movz w0,#0;ret` and `movz w0,#1;ret` (checked vs llvm-mc), the B
// encoder, and the shared executable slab the loader carves its hook stubs from.
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include "stub.h"

static int check(int ret_val, uint32_t w0, uint32_t w1) {
    uint32_t out[2];
    cnr_encode_return_stub(out, ret_val);
    if (out[0] != w0 || out[1] != w1) {
        printf("FAIL ret=%d: got %08x %08x want %08x %08x\n", ret_val, out[0], out[1], w0, w1);
        return 1;
    }
    printf("ok   ret=%d: %08x %08x\n", ret_val, out[0], out[1]);
    return 0;
}

static int check_b(uint64_t from, uint64_t to, uint32_t want) {
    uint32_t got = cnr_encode_branch(from, to);
    if (got != want) {
        printf("FAIL b %#llx->%#llx: got %08x want %08x\n",
               (unsigned long long)from, (unsigned long long)to, got, want);
        return 1;
    }
    printf("ok   b %#llx->%#llx: %08x\n", (unsigned long long)from, (unsigned long long)to, got);
    return 0;
}

static int g_slab_bad;
#define SLAB_CHECK(cond, ...) do { if (!(cond)) { printf("FAIL slab: " __VA_ARGS__); printf("\n"); g_slab_bad = 1; } } while (0)

// The device launch of 10_12-08-12 had 12 free pages just below libil2cpp; with one page per stub they ran out after
// 9 trace stubs and 39 hooks were refused (the mapsel guard, the battle-start reset and the scene-change signal among
// them). Every hook the gate thread installs must fit in that window, sharing pages.
static void slab_device_window(void) {
    const uint64_t base = 0x6e2d400000ULL, ps = 4096;
    const uint64_t gap_lo = base - 12 * ps;          // [gap_lo, base): the free window of that launch
    uint64_t next = base;                            // alloc_exec_b_range takes the end of the gap nearest the site
    cnr_slab_page_t pages[16]; int n = 0, hooks = 0;
    // entry-trace sites (lowest and highest RVA of TRACE_TARGETS and the refused ones of that launch), then the
    // spawn / warehouse trampolines and the Tier 3 slots
    static const uint64_t trace_rvas[] = {
        0x2BC1BB8, 0x2BC1CEC, 0x2BC1CF4, 0x2C3E0A0, 0x2EEBCB8, 0x2EEF11C, 0x2EF0DEC, 0x2EF2894, 0x2EF2B34, 0x2EF2BA4,
        0x2EF3C8C, 0x2EF52E8, 0x2EF58B8, 0x3022E78, 0x30E6A0C, 0x315CD74, 0x315E234, 0x315E608, 0x315FA98, 0x3160364,
        0x3161254, 0x326BC8C, 0x33096E0, 0x3309AE4, 0x330A644, 0x330A77C, 0x330AED8, 0x330B204, 0x330B2E8, 0x330C7F4,
        0x333F830, 0x3338AF8, 0x34AFA7C, 0x350EB0C, 0x35F71E0, 0x37A3254, 0x3E985DC, 0x3EA9AF4, 0x3F3C2B4, 0x3F427AC,
        0x3FAB9D8, 0x3FAEA54, 0x3FAEDE0, 0x3FB5E90, 0x43F8504, 0x43FE914, 0x48DB7F4, 0x6C68CEC, 0x6C983B8,
        0x33528CC,              // hide-and-seek W0: set_CurPhase
    };
    static const struct { uint64_t rva; uint32_t size; } other[] = {
        { 0x32FCCC8, 0x1C }, { 0x4550EF4, 0x14 }, { 0x45510C0, 0x5C },
        { 0x32FCCE0, 0x1C }, { 0x32FCCEC, 0x1C }, { 0x32FCCF8, 0x1C },   // hide-and-seek W0: spawn fallbacks 4/5/6
        { 0x4140ECC, 0x28 }, { 0x322F070, 0x28 }, { 0x322E5A8, 0x28 }, { 0x32A7240, 0x28 }, { 0x322E270, 0x28 },
        { 0x3231318, 0x28 }, { 0x32317F4, 0x28 }, { 0x3230A58, 0x28 }, { 0x38787F0, 0x28 }, { 0x3878904, 0x28 },
        // hide-and-seek W1 (group hns): H_ROLE's role slot (0x30, `mov x4, sp` first), the four getters and H_HBX (0x28)
        { 0x331FB3C, 0x30 }, { 0x32AABEC, 0x28 }, { 0x32AACC0, 0x28 }, { 0x32AADAC, 0x28 }, { 0x32AAE80, 0x28 }, { 0x320D840, 0x28 },
        { 0x322EA68, 0x28 },    // hide-and-seek W2 (group hns): H_FAR on AILogic::FindFarTarget
    };
    for (int i = 0; i < (int)(sizeof(trace_rvas) / sizeof(trace_rvas[0])) + (int)(sizeof(other) / sizeof(other[0])); i++) {
        int is_trace = i < (int)(sizeof(trace_rvas) / sizeof(trace_rvas[0]));
        uint64_t site = base + (is_trace ? trace_rvas[i] : other[i - (int)(sizeof(trace_rvas) / sizeof(trace_rvas[0]))].rva);
        uint32_t size = is_trace ? 0x38 : other[i - (int)(sizeof(trace_rvas) / sizeof(trace_rvas[0]))].size;
        uint64_t s = cnr_slab_take(pages, n, (uint32_t)ps, site, size);
        if (!s && next > gap_lo && n < 16) {         // map one more page from the window
            next -= ps;
            pages[n].base = next; pages[n].used = 0; n++;
            s = cnr_slab_take(pages, n, (uint32_t)ps, site, size);
        }
        SLAB_CHECK(s != 0, "hook %d (site rva %#llx) got no slot", i, (unsigned long long)(site - base));
        if (!s) continue;
        SLAB_CHECK((s & (CNR_SLAB_ALIGN - 1)) == 0, "slot %#llx not 16-byte aligned", (unsigned long long)s);
        SLAB_CHECK(cnr_encode_branch(site, s) != 0, "b site->slot not encodable for rva %#llx", (unsigned long long)(site - base));
        SLAB_CHECK(cnr_encode_branch(s + size - 4, site + 4) != 0, "b slot->site+4 not encodable");
        hooks++;
    }
    SLAB_CHECK(n <= 2, "%d pages used for %d hooks (want at most 2)", n, hooks);
    printf("ok   slab: %d hooks in %d page(s) of the 12-page window\n", hooks, n);
}

// The list-2 fallback (embMATCH5) as boot.c wrote it by hand before the encoder was shared with the hide-and-seek lists:
// the encoder must reproduce it word for word, and refuse a word that is not `ldr x1,[x19,#imm]` or an unreachable target.
static int spawn_fallback_case2(void) {
    const uint64_t base = 0x6e2d400000ULL, slot = base - 0x3000, common = base + 0x32FCC88, case3 = base + 0x32FCCD4;
    uint32_t t[CNR_SPAWNFB_WORDS];
    if (!cnr_encode_spawn_fallback(t, slot, common, case3, 0xF9403A61u)) { printf("FAIL spawnfb: case 2 refused\n"); return 1; }
    const uint32_t want[CNR_SPAWNFB_WORDS] = { 0xF9403A61u, 0xB40000A1u, 0xB9401828u, 0x7100051Fu, 0x5400004Bu,
        cnr_encode_branch(slot + 20, common), cnr_encode_branch(slot + 24, case3) };
    for (int i = 0; i < CNR_SPAWNFB_WORDS; i++)
        if (t[i] != want[i]) { printf("FAIL spawnfb: case 2 word %d %08x != %08x\n", i, t[i], want[i]); return 1; }
    if (cnr_encode_spawn_fallback(t, slot, common, case3, 0xB9401828u) ||        // not an ldr x1,[x19,#imm]
        cnr_encode_spawn_fallback(t, base + (200ULL << 20), common, case3, 0xF9403A61u)) {   // out of B range
        printf("FAIL spawnfb: a bad case word or an unreachable slot accepted\n");
        return 1;
    }
    printf("ok   spawnfb: the shared encoder reproduces the list-2 trampoline; bad words and far slots refused\n");
    return 0;
}

static void slab_rules(void) {
    const uint32_t ps = 4096;
    const uint64_t site = 0x7000000000ULL;
    cnr_slab_page_t p[2] = { { site - 0x100000, 0 }, { 0, 0 } };
    // a full page: 64 slots of 0x38 (rounded to 0x40), then nothing
    for (int i = 0; i < 64; i++) {
        uint64_t s = cnr_slab_take(p, 1, ps, site, 0x38);
        SLAB_CHECK(s == p[0].base + (uint64_t)i * 0x40, "slot %d at %#llx", i, (unsigned long long)s);
    }
    SLAB_CHECK(cnr_slab_take(p, 1, ps, site, 0x38) == 0, "a full page still gave a slot");
    SLAB_CHECK(cnr_slab_take(p, 1, ps, site, 0) == 0 && cnr_slab_take(p, 1, ps, site, ps + 1) == 0, "bad sizes accepted");
    // a page out of reach of this site is skipped; the next one in reach is used
    p[0].base = site + (200ULL << 20); p[0].used = 0;
    p[1].base = site - 0x2000; p[1].used = 0x10;
    uint64_t s = cnr_slab_take(p, 2, ps, site, 0x14);
    SLAB_CHECK(s == site - 0x2000 + 0x10 && p[0].used == 0 && p[1].used == 0x30, "out-of-reach page not skipped");
    // the slot's end must be in reach too
    p[0].base = site + (uint64_t)CNR_SLAB_REACH - 0x20; p[0].used = 0;
    SLAB_CHECK(cnr_slab_take(p, 1, ps, site, 0x40) == 0, "slot with its end out of reach accepted");
    SLAB_CHECK(cnr_slab_take(p, 1, ps, site, 0x10) == p[0].base, "slot fully in reach refused");
    printf("ok   slab: alignment, full page, reach of both ends\n");
}

int main(void) {
    int bad = 0;
    bad |= check(0, 0x52800000u, 0xD65F03C0u); // movz w0,#0 ; ret
    bad |= check(1, 0x52800020u, 0xD65F03C0u); // movz w0,#1 ; ret
    // The sign-in gate patch in boot.c (forward), a backward branch, and the out-of-range/misaligned guards.
    bad |= check_b(0x345FA34u, 0x3460B78u, 0x14000451u); // b +0x1144
    bad |= check_b(0x1000u, 0x0FFCu, 0x17FFFFFFu);       // b -4
    bad |= check_b(0x0u, 0x8000000u, 0u);                // +128 MiB: not encodable
    bad |= check_b(0x2u, 0x100u, 0u);                    // misaligned
    bad |= spawn_fallback_case2();
    slab_rules();
    slab_device_window();
    bad |= g_slab_bad;
    if (bad) { printf("stub self-test FAILED\n"); return 1; }
    printf("stub self-test passed\n");
    return 0;
}
