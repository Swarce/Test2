# NetEase detector hollow-stubs (anti-tamper physical removal, offline preservation)

Inert replacements for the three NetEase anti-tamper / detector native libraries, so the re-signed
offline build physically carries no detector code. For the player's own offline/local use only.

- `libNetHTProtect_stub.c` → replaces `libNetHTProtect.so` (CRC integrity, ptrace anti-debug, /proc/self/maps
  watch, dlopen/dlsym hooks, the native kill). Exports the 13 `com.netease.htprotect.factory.JNIFactory`
  native methods (dex-verified names) as no-ops returning benign values (empty `byte[]` / `""` / `0` / void).
- `libhtpcrash_stub.c` → replaces `libhtpcrash.so` (NIS crash reporter), 3 `NativeHandler` natives.
- `libnms_stub.c` → replaces `libnms.so` (mobsec WatchMan input monitor), 3 `com.netease.mobsec.xt.a` natives.

Binding: each native binds via JNI by-name lookup (`Java_<class>_<method>`), the standard ART fallback when a
method is not `RegisterNatives`-registered (the real libs register in `JNI_OnLoad`; the stubs do not, so ART
resolves our exported symbols by name). A trivial `JNI_OnLoad` returns `JNI_VERSION_1_6` to keep
`System.loadLibrary` happy. Instance vs static only changes the ignored 2nd arg.

Safe for offline because the game does not consume these results there: the local-save chain is dead code, the
HTProtect config `ioctl` only fires on an (offline-empty) dun-163 config response, and the Photon/matchmaking
token path (`getTokenAsync`) is intentionally unused (modes are bots / LAN / P2P). The load-bearing IL2CPP
decode chain (`libhtp2cppdecode` → `libhtpseek`) is NOT a stub and is left byte-for-byte.

Build: `CNR_NDK=<ndk> ./build-stubs.sh <outdir>`. Repack: `mkapk_multi.py <base.apk> <out.apk>
lib/arm64-v8a/libX.so=<stub> ...` then zipalign + apksigner. Never commit the game-derived `.so`/APK outputs.
