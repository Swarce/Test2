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

int main(void) {
    int bad = 0;
    bad |= check(0, 0x52800000u, 0xD65F03C0u); // movz w0,#0 ; ret
    bad |= check(1, 0x52800020u, 0xD65F03C0u); // movz w0,#1 ; ret
    if (bad) { printf("stub self-test FAILED\n"); return 1; }
    printf("stub self-test passed\n");
    return 0;
}
