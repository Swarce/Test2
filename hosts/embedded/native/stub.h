// Pure arm64 code-stub encoding, shared by the loader (boot.c) and its host self-test (boot_selftest.c).
// No platform headers, so it compiles and runs on the build host for verification.
#ifndef CNR_STUB_H
#define CNR_STUB_H
#include <stdint.h>

// One expect-checked word patch: the loader writes `word` at libil2cpp+rva only while the word there reads `expect`
// (the decoded word for HTProtect-encrypted sites). Used by boot.c's store / early tables, trace_targets.h's logger words
// and hns_pure.h's hide-and-seek words.
typedef struct { const char *name; uint64_t rva; uint32_t expect; uint32_t word; } cnr_word_patch_t;

// Emit `movz w0, #ret_val ; ret` — a function body that takes no args-of-interest and returns the constant
// (0 = false, 1 = true). Little-endian aarch64; verified against llvm-mc in boot_selftest.c.
static inline void cnr_encode_return_stub(uint32_t out[2], int ret_val) {
    out[0] = 0x52800000u | ((uint32_t)(ret_val & 0xffff) << 5); // movz w0, #imm16
    out[1] = 0xD65F03C0u;                                       // ret
}

// Emit an unconditional `b to` placed at address `from` (a tail call: no frame, registers untouched).
// Both addresses must be 4-byte aligned and within ±128 MiB. Returns 0 (never a valid B) if not encodable.
static inline uint32_t cnr_encode_branch(uint64_t from, uint64_t to) {
    if ((from & 3u) || (to & 3u)) return 0;
    int64_t delta = (int64_t)(to - from);
    if (delta < -(int64_t)(1 << 27) || delta >= (int64_t)(1 << 27)) return 0;
    return 0x14000000u | ((uint32_t)(delta >> 2) & 0x03FFFFFFu);
}

// SpawnPositionManager::OnlinePlayerSpawn(int) fallback trampoline (boot.c install_spawn_case; embMATCH5 for list 2,
// hide-and-seek W0 for lists 4/5/6). Each switch case of OnlinePlayerSpawn is `ldr x1,[x19,#list] ; cbnz x1,common ;
// b <NRE>`; the case's first word becomes `b slot`, and the slot holds
//   t0 ldr x1,[x19,#list]   (the displaced case word)   t4 b.lt t6        (empty list)
//   t1 cbz x1,t6            (null list)                  t5 b common       (the stock path with this list)
//   t2 ldr w8,[x1,#0x18]    (List.Count)                 t6 b case3        (all_Spawn, list 3)
//   t3 cmp w8,#1
// so a null or empty list falls back to all_Spawn and a filled one keeps the stock path. Writes the 7 words for a slot
// at `slot`; returns 0 (nothing usable) if `ldr_list` is not an `ldr x1,[x19,#imm]` or a branch is out of range.
#define CNR_SPAWNFB_WORDS 7
static inline int cnr_encode_spawn_fallback(uint32_t t[CNR_SPAWNFB_WORDS], uint64_t slot, uint64_t common, uint64_t case3,
                                            uint32_t ldr_list) {
    if ((ldr_list & 0xFFC003FFu) != 0xF9400261u) return 0;   // ldr x1, [x19, #imm12*8]
    uint32_t bc = cnr_encode_branch(slot + 5 * 4, common), b3 = cnr_encode_branch(slot + 6 * 4, case3);
    if (!bc || !b3) return 0;
    t[0] = ldr_list;
    t[1] = 0xB40000A1u; // cbz x1,+0x14
    t[2] = 0xB9401828u; // ldr w8,[x1,#0x18]
    t[3] = 0x7100051Fu; // cmp w8,#1
    t[4] = 0x5400004Bu; // b.lt +8
    t[5] = bc;          // b common
    t[6] = b3;          // b case3
    return 1;
}

// Shared executable slab (boot.c slab_alloc): the hook stubs and trampolines (0x14..0x60 bytes each) are carved from a
// few shared RWX pages instead of one page each. A slot is 16-byte aligned and both of its ends lie within
// CNR_SLAB_REACH of the hooked site (the margin alloc_exec_b_range keeps for a fresh page), so `b slot` at the site and
// a `b` from inside the slot back to a word near the site are encodable.
#define CNR_SLAB_ALIGN 16u
#define CNR_SLAB_REACH (120LL << 20)
typedef struct { uint64_t base; uint32_t used; } cnr_slab_page_t;

static inline int cnr_slab_near(uint64_t site, uint64_t a) {
    int64_t d = (int64_t)(a - site);
    return d > -CNR_SLAB_REACH && d < CNR_SLAB_REACH;
}

// Take a `size`-byte slot from the first of the n pages (each page_size bytes, page-aligned base) that has room within
// reach of `site`, and advance that page. Returns the slot address, or 0 if no page fits (the caller maps a new page
// near the site, appends it with used = 0 and asks again).
static inline uint64_t cnr_slab_take(cnr_slab_page_t *pages, int n, uint32_t page_size, uint64_t site, uint32_t size) {
    uint32_t need = (size + CNR_SLAB_ALIGN - 1) & ~(CNR_SLAB_ALIGN - 1);
    if (size == 0 || need > page_size) return 0;
    for (int i = 0; i < n; i++) {
        if (pages[i].used > page_size || page_size - pages[i].used < need) continue;
        uint64_t s = pages[i].base + pages[i].used;
        if (!cnr_slab_near(site, s) || !cnr_slab_near(site, s + need)) continue;
        pages[i].used += need;
        return s;
    }
    return 0;
}
#endif
