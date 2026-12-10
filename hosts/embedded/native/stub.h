// Pure arm64 code-stub encoding, shared by the loader (boot.c) and its host self-test (boot_selftest.c).
// No platform headers, so it compiles and runs on the build host for verification.
#ifndef CNR_STUB_H
#define CNR_STUB_H
#include <stdint.h>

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
