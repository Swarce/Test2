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
#endif
