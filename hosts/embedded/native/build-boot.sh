#!/usr/bin/env bash
# Build libcnrboot.so (the in-APK loader + client-patch engine) and run its host self-tests.
#
#   CNR_NDK=/path/to/android-ndk-r27c ./build-boot.sh [out_dir]
#
# The host self-tests always run (no NDK needed) and fail the build if the stub / branch encoding or the shared
# hook-slot slab (stub.h), the entry-trace table and its diagnostics switch (trace_targets.h: tags, counts, the
# cnr_diag gate, the logger words, the warehouse pair), the platform-free AI helpers (ai_pure.h: profile assignment,
# quaternion math), the hide-and-seek W0 rules (hns_pure.h: the wait-label word, the spawn fallbacks 4/5/6, the phase /
# draw / round-end log rules; hns.c's handlers on fake il2cpp objects), the map selection rules (mapsel_pure.h: pools, picker, guard, nav-ready marker,
# the room-list rows, recent rooms and code words, the nav-mesh swap rules of navswap_pure.h; mapsel_apk.h: the APK reader;
# mapsel_nav.c's swap handler on fake engine functions; browser.c's room-list handlers on fake il2cpp objects) or the HTTPS bridge rules (https_pure.h: URL / header / body rules, clamps, caps, error table, the
# request driver over a fake transport) are wrong. CNR_MAPSEL_APK=<a patched base.apk of your own copy> additionally reports what the loader
# would read from it (read only).
# With CNR_NDK set, also runs the JNI glue of the HTTPS bridge (https_bridge.c) against a fake JNIEnv built with the
# NDK's jni.h, then cross-compiles boot.c + https_bridge.c to an arm64 libcnrboot.so into out_dir (default ./out) and
# checks its three bridge exports.
# No game files are involved; the output .so is our own code and is delivered to the player privately.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
out="${1:-$here/out}"
mkdir -p "$out"

echo "== host self-test (stub.h: stub encoding, branch encoding, hook-slot slab) =="
cc -O2 -Wall -Wextra -Werror "$here/boot_selftest.c" -o "$out/boot_selftest"
"$out/boot_selftest"

echo "== host self-test (trace_targets.h: entry-trace tags and counts, cnr_diag gate, logger words, warehouse pair) =="
cc -O2 -Wall -Wextra -Werror "$here/diag_selftest.c" -o "$out/diag_selftest" -lm
"$out/diag_selftest"
# the logger words and the trace table live only in trace_targets.h (one place, host-tested)
if grep -qE '0x6CC9708ULL|0x6CC971CULL|cnr_trace_target_t TRACE_TARGETS' "$here/boot.c"; then
  echo "boot.c must not carry its own logger words or trace table (trace_targets.h has them)"; exit 1
fi

echo "== host self-test (ai_pure.h: profiles, angles, quaternions) =="
cc -O2 -Wall -Wextra -Werror "$here/ai_selftest.c" -o "$out/ai_selftest" -lm
"$out/ai_selftest"

echo "== host self-test (hns_pure.h: hide-and-seek W0 label word, spawn fallbacks 4/5/6, log rules) =="
cc -O2 -Wall -Wextra -Werror "$here/hns_selftest.c" -o "$out/hns_selftest" -lm
"$out/hns_selftest"
if [[ "$(uname -s)" == Linux ]]; then   # the handlers read through process_vm_readv, which is Linux-only
  echo "== host test (hns.c handlers on fake il2cpp objects) =="
  cc -O2 -Wall -Wextra -Werror "$here/hns_hosttest.c" -o "$out/hns_hosttest" -lm
  "$out/hns_hosttest" >"$out/hns_hosttest.log" || { cat "$out/hns_hosttest.log"; exit 1; }
  tail -n 1 "$out/hns_hosttest.log"
fi

echo "== host self-test (mapsel_pure.h / mapsel_apk.h: map pools, picker, guard, nav-ready marker, room-list rows) =="
cc -O2 -Wall -Wextra -Werror "$here/mapsel_selftest.c" -o "$out/mapsel_selftest"
"$out/mapsel_selftest" "$out" ${CNR_MAPSEL_APK:+"$CNR_MAPSEL_APK"}
if [[ "$(uname -s)" == Linux ]]; then   # the handlers read through process_vm_readv, which is Linux-only
  echo "== host test (mapsel.c handlers on fake il2cpp objects; the nav swap on fake engine functions) =="
  cc -O2 -Wall -Wextra -Werror "$here/mapsel_hosttest.c" -o "$out/mapsel_hosttest"
  "$out/mapsel_hosttest" "$out" >"$out/mapsel_hosttest.log" || { cat "$out/mapsel_hosttest.log"; exit 1; }
  tail -n 1 "$out/mapsel_hosttest.log"
  echo "== host test (browser.c room-list handlers on fake il2cpp objects and a fake il2cpp API) =="
  cc -O2 -Wall -Wextra -Werror "$here/browser_hosttest.c" -o "$out/browser_hosttest"
  "$out/browser_hosttest" "$out" >"$out/browser_hosttest.log" || { cat "$out/browser_hosttest.log"; exit 1; }
  tail -n 1 "$out/browser_hosttest.log"
fi

echo "== host self-test (https_pure.h: HTTPS bridge rules, buffer, error table, driver over a fake transport) =="
cc -O2 -Wall -Wextra -Werror "$here/https_selftest.c" -o "$out/https_selftest"
"$out/https_selftest"

if [[ -z "${CNR_NDK:-}" ]]; then
  echo "CNR_NDK not set; skipping the JNI host test and arm64 libcnrboot.so (self-tests only)."
  exit 0
fi

bin="$CNR_NDK/toolchains/llvm/prebuilt/linux-x86_64/bin"
sysinc="$CNR_NDK/toolchains/llvm/prebuilt/linux-x86_64/sysroot/usr/include"
echo "== host test (https_bridge.c JNI glue on a fake JNIEnv; jni.h from the NDK, copied into the output dir only) =="
mkdir -p "$out/jni-include"
cp "$sysinc/jni.h" "$out/jni-include/jni.h"
cc -O2 -Wall -Wextra -Werror -I"$out/jni-include" "$here/https_jni_hosttest.c" -o "$out/https_jni_hosttest" -ldl -lpthread
"$out/https_jni_hosttest" "$out" >"$out/https_jni_hosttest.log" || { cat "$out/https_jni_hosttest.log"; exit 1; }
tail -n 1 "$out/https_jni_hosttest.log"

cc_arm="$bin/aarch64-linux-android24-clang"
echo "== cross-compile libcnrboot.so (arm64) =="
# https_bridge.c is its own translation unit (boot.c only calls its two internal entry points). Still only -llog:
# libnativehelper is reached with dlopen at the first bridge request. The soname matches the DT_NEEDED string that is
# added to libmain.so when the embedded split is packaged, outside the patcher (docs/DEV-LOOP.md, Embedded build;
# checker C1 hardening: the linker recognises the loaded copy by name).
"$cc_arm" -shared -fPIC -O2 -Wall -Wextra -Werror -Wl,-soname,libcnrboot.so \
  -o "$out/libcnrboot.so" "$here/boot.c" "$here/https_bridge.c" -llog
"$bin/llvm-objdump" -T "$out/libcnrboot.so" >"$out/libcnrboot.dynsym.txt"
for sym in cnrboot_https_request cnrboot_https_free cnrboot_https_state; do
  grep -q " $sym\$" "$out/libcnrboot.dynsym.txt" || { echo "missing export: $sym"; exit 1; }
done
if "$bin/llvm-readelf" -d "$out/libcnrboot.so" | grep -q 'NEEDED.*libnativehelper'; then
  echo "libcnrboot.so must not link libnativehelper (API 31+); it is dlopen'ed"; exit 1
fi
echo "exports ok: cnrboot_https_request cnrboot_https_free cnrboot_https_state"
echo "built: $out/libcnrboot.so"
