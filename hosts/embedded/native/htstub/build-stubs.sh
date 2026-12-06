#!/usr/bin/env bash
# Build the inert replacement .so stubs for the NetEase detector libs (offline preservation).
# Usage: CNR_NDK=/path/to/android-ndk-r27c ./build-stubs.sh <outdir>
set -euo pipefail
ndk="${CNR_NDK:?set CNR_NDK to the Android NDK path}"
out="${1:?usage: build-stubs.sh <outdir>}"
mkdir -p "$out"
CC=$(find "$ndk" -path '*/linux-x86_64/bin/aarch64-linux-android21-clang' | head -1)
here=$(cd "$(dirname "$0")" && pwd)
for n in libNetHTProtect libhtpcrash libnms; do
  "$CC" -shared -fPIC -O2 -s -Wl,-soname,"$n.so" -o "$out/$n.so" "$here/${n}_stub.c"
  echo "built $out/$n.so"
done
