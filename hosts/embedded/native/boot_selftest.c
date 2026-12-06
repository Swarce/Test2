// Host self-test for the stub encoder. Compiled and run on the build host (any arch) by build-boot.sh.
// Asserts the exact little-endian bytes for `movz w0,#0;ret` and `movz w0,#1;ret` (checked vs llvm-mc).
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

int main(void) {
    int bad = 0;
    bad |= check(0, 0x52800000u, 0xD65F03C0u); // movz w0,#0 ; ret
    bad |= check(1, 0x52800020u, 0xD65F03C0u); // movz w0,#1 ; ret
    // The sign-in gate patch in boot.c (forward), a backward branch, and the out-of-range/misaligned guards.
    bad |= check_b(0x345FA34u, 0x3460B78u, 0x14000451u); // b +0x1144
    bad |= check_b(0x1000u, 0x0FFCu, 0x17FFFFFFu);       // b -4
    bad |= check_b(0x0u, 0x8000000u, 0u);                // +128 MiB: not encodable
    bad |= check_b(0x2u, 0x100u, 0u);                    // misaligned
    if (bad) { printf("stub self-test FAILED\n"); return 1; }
    printf("stub self-test passed\n");
    return 0;
}
