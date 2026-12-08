#!/usr/bin/env bash
# Build libcnrboot.so (the in-APK loader + client-patch engine) and run the stub self-test.
#
#   CNR_NDK=/path/to/android-ndk-r27c ./build-boot.sh [out_dir]
#
# The host self-tests always run (no NDK needed) and fail the build if the stub encoding or the platform-free AI
# helpers (ai_pure.h: profile assignment, quaternion math) are wrong.
# With CNR_NDK set, cross-compiles boot.c to an arm64 libcnrboot.so into out_dir (default ./out).
# No game files are involved; the output .so is our own code and is delivered to the player privately.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
out="${1:-$here/out}"
mkdir -p "$out"

echo "== host self-test (stub encoding) =="
cc "$here/boot_selftest.c" -o "$out/boot_selftest"
"$out/boot_selftest"

echo "== host self-test (ai_pure.h: profiles, angles, quaternions) =="
cc -O2 -Wall -Wextra -Werror "$here/ai_selftest.c" -o "$out/ai_selftest" -lm
"$out/ai_selftest"

if [[ -z "${CNR_NDK:-}" ]]; then
  echo "CNR_NDK not set; skipping arm64 libcnrboot.so (self-test only)."
  exit 0
fi

bin="$CNR_NDK/toolchains/llvm/prebuilt/linux-x86_64/bin"
cc_arm="$bin/aarch64-linux-android24-clang"
echo "== cross-compile libcnrboot.so (arm64) =="
"$cc_arm" -shared -fPIC -O2 -Wall -Wextra -Werror \
  -o "$out/libcnrboot.so" "$here/boot.c" -llog
"$bin/llvm-objdump" -T "$out/libcnrboot.so" >/dev/null
echo "built: $out/libcnrboot.so"
