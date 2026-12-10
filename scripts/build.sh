#!/usr/bin/env bash
# Single entry point for building, testing, running and patching. Run "scripts/build.sh help".
# With more than one phone attached, set ANDROID_SERIAL to pick one (adb reads it).
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"
CONFIG="${CONFIG:-Release}"
PY="${PYTHON:-python3}"

usage() {
  cat <<'USAGE'
usage: scripts/build.sh <command>

  build       build the server, patcher and tests (default); with CNR_BAKED set, first generate the
              client-baked online tables from that extractor-output folder (tools/gen_baked_tables.py);
              with CNR_XAPK set, the armor-type fallback snapshot (tools/gen_armor_types.py)
  test        run the tests; real-game tests run when CNR_XAPK / CNR_FF_LATE / CNR_PROTOS are set
  server      run the standalone server on 127.0.0.1:15030 (data in ./cnr-data)
  patch       patch your game: needs CNR_XAPK and CNR_FF_LATE; writes ./deliver
  install     adb install-multiple ./deliver/*.apk, then forward the server ports (adb reverse)
  reverse     only forward the server ports to a connected phone (adb reverse)
  research    run tools/research end to end (needs CNR_XAPK, CNR_CPP2IL, Python deps)
  navgen      dev CLI of the bot navmesh generator: navgen report|assets|tiles [options] (needs CNR_XAPK;
              writes only under build/nav; see docs/design/navmesh.md)
  content     copy build/research/endpoints.json next to the server
  workshop-archive probe [--dry-run] [options]
              the read-only official workshop probe tool (docs/workshop-archive.md): one router check and one
              list page with no login and no token (the tool has no login; the guest is the phone's)
  publish     self-contained cnr-server and cnr-patch for linux-x64, win-x64, osx-arm64 and cnr-workshop-archive for linux-x64, win-x64 in build/publish
  publish-workshop-archive
              only cnr-workshop-archive, one single-file program per system in build/publish/workshop-archive/<rid>,
              zipped with docs/workshop-archive.md as build/publish/workshop-archive-<rid>.zip (for players without
              .NET); never embeds endpoints.json, no .pdb, no local paths
  all         build + test
USAGE
}

build() {
  # Client-baked online tables (battle-pass tiers, newbie, weekly retain, basic chest) from the research extractors'
  # output of your own copy: git-ignored *.g.cs partials. Without CNR_BAKED the tables stay empty and the features use
  # their fallbacks. A stale CocGacha.g.cs (the removed Halloween light event's table) no longer compiles: drop it.
  rm -f server/Services/Online/Config/Baked/CocGacha.g.cs
  if [[ -n "${CNR_BAKED:-}" ]]; then
    "$PY" -I tools/gen_baked_tables.py "$CNR_BAKED" server/Services/Online/Config/Baked
  fi
  # Armor-type snapshot (system_armor id -> type) from your own copy: the server's fallback when the run-time config
  # read fails on a device (git-ignored SystemArmorTypes.g.cs; needs UnityPy, skipped cleanly without it).
  if [[ -n "${CNR_XAPK:-}" && -f "${CNR_XAPK}" ]]; then
    "$PY" -I tools/gen_armor_types.py "$CNR_XAPK" server/Services/Online/Config/Baked/SystemArmorTypes.g.cs
  fi
  dotnet build Cnr.slnx -c "$CONFIG" -nologo -v:q
  # Verify the native loader's pure rules (host self-tests; no NDK needed): stub encoding and hook-slot slab, AI
  # helpers, map selection, HTTPS bridge. The arm64 libcnrboot.so itself (and the JNI glue test, which needs the NDK's
  # jni.h) is built by hosts/embedded/native/build-boot.sh with CNR_NDK set. Each compile is its own command, so a
  # self-test that fails to compile fails the build (set -e does not stop at the left side of `a && b`).
  if command -v cc >/dev/null 2>&1; then
    local t n="hosts/embedded/native"; t="$(mktemp -d)"
    cc -O2 -Wall -Wextra -Werror "$n/boot_selftest.c" -o "$t/boot_selftest"
    "$t/boot_selftest"
    cc -O2 -Wall -Wextra -Werror "$n/ai_selftest.c" -o "$t/ai_selftest" -lm
    "$t/ai_selftest"
    # offline-match map selection: pools, picker, guard, nav-ready marker (mapsel_pure.h / mapsel_apk.h), and on
    # Linux the device handlers of mapsel.c against fake il2cpp objects (process_vm_readv is Linux-only)
    cc -O2 -Wall -Wextra -Werror "$n/mapsel_selftest.c" -o "$t/mapsel_selftest"
    "$t/mapsel_selftest" "$t"
    # the libcnrboot HTTPS bridge rules and request driver over a fake transport (https_pure.h)
    cc -O2 -Wall -Wextra -Werror "$n/https_selftest.c" -o "$t/https_selftest"
    "$t/https_selftest"
    if [[ "$(uname -s)" == Linux ]]; then
      cc -O2 -Wall -Wextra -Werror "$n/mapsel_hosttest.c" -o "$t/mapsel_hosttest"
      "$t/mapsel_hosttest" >"$t/mapsel_hosttest.log" || { cat "$t/mapsel_hosttest.log"; exit 1; }
      tail -n 1 "$t/mapsel_hosttest.log"
    fi
    rm -rf "$t"
  fi
}

run_tests() { dotnet test --project tests/Cnr.Tests -c "$CONFIG" --no-build; }

content() {
  local src="build/research/endpoints.json"
  [[ -f "$src" ]] || { echo "no $src: run 'scripts/build.sh research' first" >&2; exit 1; }
  local dest="hosts/standalone/bin/$CONFIG/net10.0/content"
  mkdir -p "$dest" cnr-data/content
  cp "$src" "$dest/" && cp "$src" cnr-data/content/
  echo "endpoint table copied to $dest and cnr-data/content"
}

server() {
  build
  dotnet "hosts/standalone/bin/$CONFIG/net10.0/cnr-server.dll" --data "${CNR_DATA:-$ROOT/cnr-data}" "$@"
}

patch() {
  : "${CNR_XAPK:?set CNR_XAPK to your copy of the game (.xapk or a folder with base.apk + split_config.arm64_v8a.apk)}"
  : "${CNR_FF_LATE:?set CNR_FF_LATE to the ff_late asset pack copied from your phone (folder or zip)}"
  build
  dotnet "patcher/bin/$CONFIG/net10.0/cnr-patch.dll" --input "$CNR_XAPK" --ff-late "$CNR_FF_LATE" --out "$ROOT/deliver" "$@"
}

reverse() {
  adb reverse tcp:15030 tcp:15030
  adb reverse tcp:20013 tcp:20013
  echo "phone 127.0.0.1:15030 and :20013 now reach this computer"
}

current_build() { sed -n 's/.*const int Build = \([0-9]*\);.*/\1/p' server/Core/BuildInfo.cs; }

install() {
  shopt -s nullglob
  local b; b=$(printf '%02d' "$(current_build)")
  local apks=()
  for f in deliver/cnr-b"$b"-*.apk; do [[ "$f" == *-unsigned.apk ]] || apks+=("$f"); done
  [[ ${#apks[@]} -gt 0 ]] || { echo "no signed build $b APKs in ./deliver: run 'scripts/build.sh patch' first" >&2; exit 1; }
  # -r replaces an install signed with the same key and keeps its data. If adb reports
  # INSTALL_FAILED_UPDATE_INCOMPATIBLE, the key differs: restore ~/.config/CNR, do NOT uninstall.
  adb install-multiple -r "${apks[@]}"
  reverse
}

research() { "$PY" tools/research/cnr-research all; }

navgen() {
  : "${CNR_XAPK:?set CNR_XAPK to your copy of the game}"
  build
  dotnet "tools/navgen/Cnr.NavGen.Cli/bin/$CONFIG/net10.0/cnr-navgen.dll" "$@"
}

workshop_archive() {
  dotnet build tools/workshop-archive/Cnr.WorkshopArchive -c "$CONFIG" -nologo -v:q >/dev/null
  dotnet "tools/workshop-archive/Cnr.WorkshopArchive/bin/$CONFIG/net10.0/cnr-workshop-archive.dll" "$@"
}

# The workshop archive program is handed to players, so it must carry no game-derived data: the endpoint table that
# Cnr.Services embeds when build/research/endpoints.json exists is switched off, and no .pdb or build path goes in.
publish_archive_tool() {
  local rid="$1" out="$2"
  dotnet publish tools/workshop-archive/Cnr.WorkshopArchive/Cnr.WorkshopArchive.csproj -c Release -r "$rid" \
    --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
    -p:CnrEndpointsJson="$ROOT/build/no-endpoints-for-the-archive-tool.json" -p:DebugType=none \
    -p:PathMap="$ROOT=/_" -o "$out" -nologo -v:q
}

publish() {
  for rid in linux-x64 win-x64 osx-arm64; do
    for proj in hosts/standalone/Cnr.Standalone.csproj patcher/Cnr.Patcher.csproj; do
      dotnet publish "$proj" -c Release -r "$rid" --self-contained -p:PublishSingleFile=true \
        -p:IncludeNativeLibrariesForSelfExtract=true -o "build/publish/$rid" -nologo -v:q
    done
    [[ "$rid" == osx-arm64 ]] || publish_archive_tool "$rid" "build/publish/$rid"   # archive tool: Windows and Linux only
  done
  ls -la build/publish/*
}

publish_workshop_archive() {
  local base="$ROOT/build/publish/workshop-archive"
  for rid in win-x64 linux-x64; do   # PC tool: Windows and Linux only
    rm -rf "${base:?}/$rid" "$base-$rid.zip"
    publish_archive_tool "$rid" "$base/$rid"
    cp docs/workshop-archive.md "$base/$rid/"
    (cd "$base/$rid" && zip -q -X "$base-$rid.zip" ./*)
  done
  ls -la "$base"-*.zip
}

cmd="${1:-build}"
shift || true
case "$cmd" in
  build) build ;;
  test) build && run_tests ;;
  server) server "$@" ;;
  patch) patch "$@" ;;
  install) install ;;
  reverse) reverse ;;
  research) research ;;
  navgen) navgen "$@" ;;
  content) content ;;
  workshop-archive) workshop_archive "$@" ;;
  publish) publish ;;
  publish-workshop-archive) publish_workshop_archive ;;
  all) build && run_tests ;;
  help|-h|--help) usage ;;
  *) usage; exit 2 ;;
esac
