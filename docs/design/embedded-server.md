# Design: embedded server (milestone M2)

Goal: the server runs **inside the app**, so a patched phone needs no PC and no `adb reverse`. The player
patches once, installs, and plays offline.

Status: **built and device-confirmed** since emb7/emb8 (the server starts in the game process, the store patches
apply, the game reaches the lobby; docs/STATUS.md has every device result, the current build at its top).
`libcnrsrv.so` exports four functions: `cnr_start`, `cnr_stop`, `cnr_set_native_transport` (the HTTPS bridge table)
and `cnr_game_state` (the scene-change and app-pause signal). `libcnrboot.so` starts three threads (server, gate,
patch); its patch tables are in `boot.c`, the bot hooks in `ai_hooks.c` and the map selection in `mapsel.c`
("Loader + client-patch engine in the repo" below). The build steps are in [DEV-LOOP.md](../DEV-LOOP.md#embedded-build).
The integrity question is resolved: the HTProtect detector libraries are hollow stubs (research/06, STATUS emb-htA /
emb-htB). The "Pieces" and "integrity" sections below are the original plan, kept as history.

## Pieces (original plan, history)

1. **The server as a native library — `libcnrsrv.so` (arm64).**
   `hosts/embedded` compiles the existing server Core/Services into a shared library with NativeAOT. It
   exports `cnr_start(const char* dataDir, int httpPort, int kbePort)` and `cnr_stop()` (today also
   `cnr_set_native_transport` and `cnr_game_state`; `hosts/embedded/NativeEntry.cs`). `cnr_start` binds loopback exactly like the standalone host and
   returns once the listeners are up; the server runs on background threads. It is idempotent.
   - Build (once the toolchain is present):
     `dotnet publish hosts/embedded -c Release -r linux-bionic-arm64 -p:PublishAot=true`.
   - Needs: the **Android NDK** and the **NativeAOT ILCompiler + `linux-bionic-arm64` runtime pack**. Neither
     is in the current environment (`clang`/`lld`/`llvm-objcopy` are). Setting these up is the first task of
     the build that implements M2.
   - Data dir: the loader passes the app's writable files dir (`/data/data/<pkg>/files`), so saves and logs
     land somewhere the app may write. The player can pull logs with `adb` (the app is debuggable in a dev
     build) or we mirror them to external files.

2. **The loader — getting `libcnrsrv.so` loaded and `cnr_start` called at app start.**
   Nothing in the game calls our code, so the patcher must arrange both the load and the first call.
   - **Load.** Add `libcnrsrv.so` to the arm64 split (where the other `.so` live) and add a `DT_NEEDED`
     entry for it to an early-loaded library so the dynamic linker brings it in. Candidate target:
     `libmain.so` (6.7 KB, the standard Unity entry, loaded first; least likely to be self-checked).
     `libil2cpp.so` already carries a `DT_NEEDED` for `libhtp2cppdecode.so`, which proves the mechanism, but
     it is the protected binary and the riskier target.
   - **First call.** A `.so` pulled in by `DT_NEEDED` does not run managed code on load. So `libcnrsrv.so`
     (or a tiny C shim linked into it) uses an ELF init/constructor (`DT_INIT_ARRAY`) that spawns a thread
     which calls `cnr_start` with the app files dir. NativeAOT lets us link a small C object carrying
     `__attribute__((constructor))` into the library, keeping it to one file.
   - The patcher gains an ELF step to (a) add the library to the split and (b) inject the `DT_NEEDED`
     string + entry. This is pure byte editing (no NDK) and will be built with unit tests against a copy of
     the real `libmain.so`. (Outcome: the libraries are added and the `DT_NEEDED` entry made by hand, outside the
     patcher; the loader is `libcnrboot.so`, a separate C library, not a shim inside `libcnrsrv.so`.)

3. **The ff_late hook (task #11), carried by the same library.**
   The game's custom Play-Asset-Delivery runtime gates `ff_late` on Play Core `GetAssetPackPath`, which is
   empty when sideloaded, so it loops on `startDownload` (research/05). The bundles are in the APK but go
   unused. The fix is to make the runtime resolve those bundles locally. Options, to decide with the device:
   - a native hook (installed by `libcnrsrv.so`) on the handful of PAD methods, or on the Play Core JNI
     calls, so the pack reports ready and resolves to the in-APK path; or
   - the game's own **IFix** hot-patch mechanism (it already loads `Assembly-CSharp.patch.bytes`), authored
     to override the PAD check — this works *with* the game rather than against its protection.
   Both need the methods' runtime behaviour, which is only observable once HTProtect has decoded them.

## The dependency that gated M2: integrity (history; resolved in research/06 and STATUS emb-htA / emb-htB)

HTProtect watches `/proc/self/maps`, monitors `dlopen`/`dlsym`, uses `ptrace` anti-debug, and runs CRC
integrity checks. An injected library and a `DT_NEEDED` edit are exactly the kind of change those checks can
notice. What we know: two b01 runs (edited metadata + re-signed APK) started and were **not** tamper-killed
in ~20 s, so the signature/metadata are not hard-gated early. What we do not know: whether an **extra loaded
library** is detected.

Decisive, cheap experiment (needs the NDK to produce one tiny arm64 `.so`): inject a do-nothing library via
`DT_NEEDED` into `libmain.so`, install, and see whether the game still starts. Outcomes:

- **Survives** → the injection path is viable; build `libcnrsrv.so`, the loader, and the ff_late hook on it.
- **Tamper-killed** → characterise and neutralise the specific check first (best done with a Frida/rooted
  run on the S22), then re-try. The user has authorised neutralising client-side checks for this offline,
  single-player, own-copy preservation; we do it only where it blocks the game, never to touch multiplayer
  (out of scope) and never shipped as a patched binary — the patcher applies it to the player's own copy.

## Why loopback and ports are unchanged

The patched client still calls `http://127.0.0.1:15030` and KBE `20013`; the embedded server binds the same
loopback ports in-process, so no client change beyond b01's router rewrite is needed. If another app holds a
port the game cannot be told a new one, so a bind clash is a hard error, as in the standalone host.

## Device run 1 (2026-12-05): server starts in-process, then an OpenSSL abort — fixed

The injected loader worked end to end on the S22 (stock): `libcnrboot.so`'s constructor spawned a thread,
`dlopen("libcnrsrv.so")` succeeded, and **`cnr_start` returned 0** — the NativeAOT server bound its loopback
ports inside the game process, with no PC and no `adb reverse`. HTProtect (`libNetHTProtect.so`,
`libpglarmor.so`) loaded alongside it and did **not** tamper-kill the extra libraries.

About 12 s later the process took `SIGABRT` on a `.NET TP Worker` thread, entirely inside `libcnrsrv.so`.
Symbolicating the backtrace against the build's `.dbg` (BuildId matched) gave the cause:

```
abort
InitializeOpenSSLShim
CryptoNative_EnsureOpenSslInitialized
<crypto .cctor>
RandomNumberGenerator.GetBytes
AccountStore.LoginOrCreate   (server/Services/Account/AccountStore.cs)
... Account login dispatch
```

`System.Security.Cryptography`'s RNG binds to OpenSSL (`libssl`/`libcrypto`), which the `linux-bionic-arm64`
runtime pack expects to `dlopen` — but Android/bionic does not ship it where the shim looks, so the shim
calls `abort()` the first time the login path asks for random bytes. The standalone desktop host never hits
this (OpenSSL is present on Linux); only the in-APK build does.

Fix: `AccountStore` now mints the session token from `Guid.NewGuid()` (crypto-strong on .NET, backed by
`getrandom` via `libSystem.Native` on every target we ship) and no longer references
`System.Security.Cryptography`. The token is a local session id for an offline single-player server, so
Guid-grade randomness is more than enough. Rebuilt `libcnrsrv.so`, re-injected, re-signed
(`deliver/cnr-b01emb2-config.arm64_v8a.apk`). Expected to clear the abort; **to be confirmed on a device.**

## Reproducible NativeAOT build (arm64 `libcnrsrv.so`)

The in-APK server cross-compiles from linux-x64 to `linux-bionic-arm64` with the Android NDK (r27c) as the
linker. The regular .NET 10 SDK does not auto-resolve the bionic ILCompiler packs, so three things must be
supplied by hand: the **host** ILCompiler runtime (`runtime.linux-x64.Microsoft.DotNet.ILCompiler`, injected
as a `PackageReference` for the restore via a transient early-imported props, so the repo csproj stays
host-agnostic), the **target** framework/native paths (the `Microsoft.NETCore.App.Runtime.NativeAOT.linux-bionic-arm64`
pack), and the NDK clang/objcopy. `PublishAot=true` must be set **at restore time** or the SDK never injects
the ILCompiler reference.

```bash
NDK=<ndk>/android-ndk-r27c; BIN=$NDK/toolchains/llvm/prebuilt/linux-x86_64/bin
BIONIC=~/.nuget/packages/microsoft.netcore.app.runtime.nativeaot.linux-bionic-arm64/10.0.15/runtimes/linux-bionic-arm64
HOSTILC=~/.nuget/packages/runtime.linux-x64.microsoft.dotnet.ilcompiler/10.0.15
# restore with PublishAot=true + a props that adds the host ilc PackageReference
dotnet restore hosts/embedded/Cnr.Embedded.csproj -r linux-bionic-arm64 -p:PublishAot=true \
  -p:CustomBeforeMicrosoftCommonProps=<ilchost.props> --configfile <nuget.aot.config>   # contents: DEV-LOOP.md
dotnet publish hosts/embedded/Cnr.Embedded.csproj -c Release -r linux-bionic-arm64 -p:PublishAot=true \
  --no-restore -p:CustomBeforeMicrosoftCommonProps=<ilchost.props> --configfile <nuget.aot.config> \
  -p:IlcHostPackagePath=$HOSTILC -p:IlcFrameworkPath=$BIONIC/lib/ -p:IlcFrameworkNativePath=$BIONIC/native/ \
  -p:SysRoot=$NDK/.../sysroot -p:CppCompilerAndLinker=$BIN/aarch64-linux-android24-clang \
  -p:ObjCopyName=$BIN/llvm-objcopy -p:LinkerFlavor=lld
```

The two files `<ilchost.props>` and `<nuget.aot.config>` are given in full in
[DEV-LOOP.md](../DEV-LOOP.md#embedded-build), with the complete commands.

Output is `.../publish/Cnr.Embedded.so` (a stripped aarch64 ELF exporting `cnr_start`, `cnr_stop`,
`cnr_set_native_transport` and `cnr_game_state`,
NEEDED `libdl/libm/libc`; `liblog.so` is resolved lazily by the logcat `DllImport`). Package: `patchelf
--set-soname libcnrsrv.so`, swap it into the arm64 config split (stored DEFLATE, next to `libmain.so`/
`libcnrboot.so`), `zipalign -f -p 4`, then `apksigner` v1/v2/v3 with the dev key. The signer cert must stay
`bfa12fc0…c43928` (the dev key in `~/.config/CNR/cnr-signing.p12`) so the build installs over the player's
copy and keeps their save. None of these artifacts
(NDK, packs, `.so`, `.apk`, key) live in the repo; `deliver/` is git-ignored and patched APKs go to the player
privately.

## Loader + client-patch engine in the repo (`hosts/embedded/native`)

The loader is source-controlled: `boot.c` (our own C, no game files) with the fragments it `#include`s
(`mapsel.c` map selection, `ai_hooks.c` bot behaviour, `hns.c` hide-and-seek log lines), `https_bridge.c` (the HTTPS
bridge below), the pure headers (`stub.h` stub/branch encoding, the spawn-fallback trampoline and the shared hook-slot
slab, `trace_targets.h` the entry-trace table and the diagnostics switch, `ai_pure.h`, `mapsel_pure.h`, `mapsel_apk.h`,
`hns_pure.h`, `https_pure.h`) and their host tests. `build-boot.sh` always runs the host tests (`boot_selftest`,
`diag_selftest`, `ai_selftest`, `hns_selftest`, `hns_hosttest`, `mapsel_selftest`, `mapsel_hosttest`, `https_selftest`;
with `CNR_NDK` also `https_jni_hosttest`) and then builds
`libcnrboot.so`; `scripts/build.sh build` runs the same host tests except the JNI one, so none of the rules can
silently drift.

`boot.c`'s ELF constructor installs a crash reporter (logs fatal signals to `CNRBOOT`, then chains to the previous
handler) and spawns three threads:

1. **server** — `dlopen("libcnrsrv.so")`, hands over the HTTPS bridge and the scene-change signal, then
   `cnr_start(...)` (device-confirmed in "Device run 1").
2. **gate** — polls every 10 ms from the moment `libil2cpp.so` is mapped and applies each patch as soon as its target
   word reads back decoded: the sign-in gate branch, the early return-stubs (self-quit, anti-cheat, ff_late
   availability, ads and analytics), the early word patches (watchdog defang, offline bot match, Photon fixes), the
   spawn and warehouse-tips trampolines, the AI hooks, the functional entry-trace hooks with the map-selection
   and scene-change handlers, and hide-and-seek W0 (the countdown wait label, spawn fallbacks for lists 4/5/6, the
   phase / role log hooks; [hide-and-seek.md](hide-and-seek.md); off with `files/cnr_no_hns`), and the room list (four
   LobbyRoomWindow words, the two create-room redirects, the fill / join hooks; [server-browser.md](server-browser.md);
   off with `files/cnr_no_rooms`). Every hook stub and trampoline is a slot of a few shared RWX pages near `libil2cpp.so`.
   **Diagnostics switch (polish tier 1):** the constructor reads `files/cnr_diag` once. Absent (the default for
   players): only the 12 functional entry-trace hooks (8 + the nav-mesh swap + the hide-and-seek phase hook + the 2 room-list hooks; 54 rows in all with the 42 diagnostic ones) go in, each logs one line at install and nothing per hit, and the
   Unity logger stays off after boot. Present: also the 42 diagnostic entry traces, their per-hit lines and the two
   logger words (`Logger::set_logEnabled` 0x6CC9708, `set_filterLogType` 0x6CC971C) that keep `LogError` lines and
   managed exception stacks in the log. Each `TRACE_TARGETS` row is tagged `TF_FUNC` or `TF_DIAG`; `diag_selftest`
   checks the tags against the handlers and the counts the build expects (kept next to the table). The player has no
   adb, so the status page (`/cnr/status`, "Switch diagnostics on/off") writes or deletes the marker
   (`server/Services/LoaderSwitches.cs`); it counts from the next start of the game.
3. **patch** — about 8 s after `libil2cpp.so` is mapped: the **store** patches. The store-visibility methods get a
   two-instruction stub (`movz w0,#v ; ret`: `IsHideWeaponInStore` → false, the `ActivityConfigManager`
   `IsWeaponShow/IsItemShow…InStore` gates → true), the list builders and buy buttons get expect-checked word patches,
   and the skin confirm gets its body. The embINV warehouse listener pair (forcehook on `WarehouseWindow::OnEnable`
   0x4550978 + whunlisten on `OnDisable` 0x45510C0) is off since polish tier 1: the stock lifecycle registers the 26
   listeners itself, and the pair made every handler run twice (device logs embLIVE1/2: `mDetailToggle` pairs ~36 ms
   apart). The dev marker `files/cnr_wh_forcehook` brings both back together (the forcehook only if its whunlisten is
   in place); whguard (0x4550EF4) and the null-check words stay.

Every write keeps the page executable the whole time: `mprotect(page, RWX)` → write → `__clear_cache`; it does
**not** drop and restore `EXEC` (see the emb7 crash below). Every patch is logged to logcat `CNRBOOT` with its address
and the word it replaced, or the reason it was skipped.

Effect: the store lists every item (including hidden/unreleased); the player buys with the effectively infinite
currency; the embedded KBE server answers each buy with success so the item is granted (device-confirmed). The method
RVAs are specific to this build (18.6.0, arm64) and are addresses, not game code. The HTProtect detector libraries are
hollow stubs in the patched APK (emb-htC), so no integrity check reacts to the in-memory edits.

### HTTPS bridge for the live read-only workshop (2026-12-10; device-confirmed in embLIVE1-3)

.NET HTTPS cannot run in the game process (`SslStream` on linux-bionic goes through the OpenSSL shim that aborted in
device run 1), so libcnrboot carries a small HTTPS pipe over JNI (`https_bridge.h` ABI 1, `https_pure.h` rules and
request driver, `https_bridge.c` JNI glue):

* **JavaVM:** libcnrboot is a DT_NEEDED dependency of libmain, so its own `JNI_OnLoad` never runs. On the first
  request (never in the constructor) it does `dlopen("libnativehelper.so")` + `JNI_GetCreatedJavaVMs` (an NDK system
  library from API 31; not a link dependency, so API 24 loading is unchanged), exactly one VM, else the bridge is
  unavailable for the process and the gallery stays local.
* **Per request:** attach (`cnr-https`) and detach per call, `PushLocalFrame`/`PopLocalFrame`, `ExceptionCheck` after
  every JNI call (only the exception class is logged, never its message), `HttpsURLConnection` only (plain http only for
  the loopback self-check URL), no redirects followed, no caches, `CookieHandler.getDefault()` must be null, exactly
  the fixed header set (User-Agent overrides Android's Dalvik/model string) plus `Accept-Encoding: identity` (Data stays
  gzip), POST with fixed-length streaming, timeouts clamped to 0.5-20 s, response cap (at most 32 MiB, cap + 1 fails),
  at most 4 in flight (the fifth gets E_BUSY at once), and the kill-switch marker `files/cnr_no_live_workshop` (or
  `Android/data/<pkg>/files/cnr_no_live_workshop`) checked before anything else.
* **Hand-over (checker C1):** `server_thread` calls `cnr_set_native_transport(table)` in libcnrsrv before `cnr_start`.
  libcnrsrv never DllImports libcnrboot (no soname before; now linked with `-soname libcnrboot.so`, but a second dlopen
  could still load a second copy whose constructor would start every thread again). An older libcnrsrv without the
  export simply has no live feature.
* **Managed side:** `hosts/embedded/Live/NativeHttpsSender` (an `IHttpSender` over blittable structs and
  `delegate* unmanaged`, on the dedicated `LiveIo` threads; the worker frees every answer exactly once, also when its
  caller already gave up) exists only inside a `GatedTransport`, so the `SendGate` stays the authority.
* **Self-check (checker C2):** targetSdk 36 and no network-security config mean cleartext is refused, so the status-page
  check (`BridgeEchoCheckAsync`, wired in part c) is expected to come back `E_IO` with `java.net.UnknownServiceException`
  in logcat: that proves VM discovery, attach/detach, the JNI sequence and the exception mapping without any network.
* **Tests:** `build-boot.sh` runs `https_selftest.c` (rules, buffer, error table, the driver over a scripted fake
  transport) always, and with `CNR_NDK` set `https_jni_hosttest.c` (the JNI glue against a fake `JNIEnv`, the NDK's
  `jni.h` copied into the output dir only), then checks the three exports and that libnativehelper is not linked.
  `NativeHttpsSenderTests` drive the managed sender through a fake table of `[UnmanagedCallersOnly]` functions.
* **Delivery:** the DT_NEEDED injection into libmain and the split packaging are not in the repo's patcher; a new
  libcnrboot reaches the player by the same out-of-repo swap into the arm64 split as before.

### Device run (emb7, 2026-12-05): store patch crashed on W^X; fixed in emb8

emb7 reached login-complete with no re-login loop and all four store patches logged as applied (CNRBOOT
showed real prologues as the "was" words, so HTProtect had decoded the segment and the RVA→runtime math is
exact). The server loaded and bound in-process as before. But ~17 s in — as the game executed code on the
patched page — it took `SIGSEGV / SEGV_ACCERR` ("trying to execute non-executable memory", Instruction Abort)
with `pc` at libil2cpp.so offset **`0x3401000`**, the 4 KB page base of `IsHideWeaponInStore` (`0x3401ADC`).

Cause: `write_stub` used the classic `mprotect(RW)` → write → `mprotect(RX)` sequence. On Android
(W^X / SELinux in an app domain) a page that has been made writable cannot regain `PROT_EXEC`, so the
restore to R+X was silently refused (the code ignored its return) and the page was left **non-executable**.
The first 13 s capture looked clean only because the game had not yet called into that page; the crash came
the moment it did. This was a loader bug, **not** an HTProtect tamper response (a CRC kill looks nothing like
an instruction-abort on a permissions-wrong page).

Fix (emb8): `write_stub` now takes `mprotect(page, PROT_READ|PROT_WRITE|PROT_EXEC)` in one call and leaves the
page executable — `EXEC` is never dropped, so no thread can fault on a non-exec page and there is no denied
RW→RX transition. HTProtect itself decrypts IL2CPP code into these pages at runtime, so this process's domain
already permits write+execute here; the single RWX request is expected to succeed. If it is ever refused,
`write_stub` writes nothing (no half-patch) and logs the errno, so the worst case is "store stays filtered",
never a crash. Confirmed in the shipped loader by disassembly (`mov w2, #0x7` immediately before the lone
`bl <mprotect@plt>`). **Expected to reveal all store items without crashing; to be confirmed on a device.**

### Device run (emb8, 2026-12-05): no crash, reached lobby — then a client-side heartbeat self-close

emb8 was device-confirmed: no `SIGSEGV`, all patches applied, and the game reached the lobby load. It then
showed a "generic network error" and looped. Cause (from the client's own `KBEngine.cs::sendTick`, recovered
from the dump): after login, if no server heartbeat callback `Client_onAppActiveTickCB` refreshes
`_lastTickCBTime` within `serverHeartbeatTick`, `sendTick()` itself calls `_networkInterface.close()`. Our
offline server never sends that callback, and its wire id is baked at runtime and not statically recoverable
(research/04) — and the player has no PC to read it with Frida.

### emb10 (2026-12-05): no-PC stopgap — stub the client's sendTick

Before the callback id was known, emb10 added one patch-table entry: stub `KBEngineApp::sendTick()` (RVA
`0x2DD69BC`, a `void` method verified as real decrypted code, `sub sp,sp,#0x50; str x30,…`) to `ret`, so the
client sent no ticks and never reached the self-close. Correct but heavy-handed; superseded by emb11 once the
id was read.

### emb11 (2026-12-05): the server answers the heartbeat (id 47)

A one-shot Frida read of the live baked message map (`scratchpad/frida/entitydef/dump-messages.ts`) gave
`Client_onAppActiveTickCB = id 47, msglen 0` — a bare 2-byte message (id only, no length, no body). The
embedded server now replies to each client tick (`Loginapp_onClientActiveTick` 10 / `Baseapp_onClientActiveTick`
206) with that bare id via a new `KbeListener.SendBare` helper, so `_lastTickCBTime` stays fresh and the
client never self-closes — KBEngine's heartbeat runs as designed. The framing is exact: a msglen-0 message
must be the id alone, because the client dispatches it the instant it reads the id; a trailing length would be
parsed as the next id and throw. Unit-tested end to end (`KbeHandshakeTests.Heartbeat_tick_is_answered_with_a_
bare_onAppActiveTickCB`): bare tick in → bare id 47 out → stream still in frame. The emb10 `sendTick` stub is
removed, so `libcnrboot.so` is back to the four store patches (and is byte-identical to the emb8 loader).
Config split re-cut and re-signed (same cert `bfa12fc0…3928`, base unchanged, installs over emb8/emb10);
`libcnrsrv.so` (the heartbeat reply) and `libcnrboot.so` (stub removed) changed, every other split entry is
byte-identical to emb8. **Expected to clear the lobby network error and finish loading; to be confirmed on a
device.**

### Device run (emb11, 2026-12-06): heartbeat holds, but a client watchdog still fires

The heartbeat fix worked: the KBE link stays up for the whole session (no self-close, no re-login), login
completes and the hall loads fully. **But the "Network error" popup still appears ~30 s after the hall
loads.** A read-only, client-side Frida trace (`scratchpad/frida/entitydef/trace-login.ts`) captured the same
login online (GOOD) and against our server (OFFLINE) and diffed them. The connection never disconnects
offline, so the popup is a **client watchdog**, not a dropped socket. The one categorical difference: the real
server pushes server→client entity calls after enter-world that ours did not — guild-init
(`onEnterGuildResult(-105)` → `set_CurGuildInitState`), the task list, and `OnServerNotify` /
`OnConfigChangeNotified`. Offline, the lobby registers a `GuildInitStateChanged` callback and waits forever
for `set_CurGuildInitState`. Full analysis and the recovered wire facts are in `docs/research/04-kbengine.md`.

### emb12 (2026-12-06): push the guild-init release

~1.5 s after the login-complete burst — after the client has registered its callback
(`RegisterGuildInitStateChangedCallback` only hooks future changes; it does not read the current state, so an
earlier push would be missed) and well before the ~30 s watchdog — the embedded server pushes
`Avatar.onEnterGuildResult(-105, {}, 0)` via `onRemoteMethodCall(506)`, client-method alias 29. The client's
handler (disassembled from the decrypted `libil2cpp.so`: `cmp result,#0xc8; b.ne`) treats any non-200 result
as "not in a guild", clears guild data and sets `CurGuildInitState = Inited(2)`, which fires the callback the
lobby waits on. The `GUILD_INFOS` FIXED_DICT is encoded byte-exactly from the client's own `addToStreamEx`
serializer (18 fields, every string a KBEngine `UNICODE`); it is read off the wire for alignment even though a
non-200 result ignores its values. All connection sends now take a per-connection `SendLock`, so the delayed
push can never interleave with a buy reply or a tick callback. Unit-tested
(`KbeHandshakeTests.Guild_init_is_pushed_after_login_to_release_the_lobby`; full suite 73 pass / 2 skip).
Config split re-cut and re-signed (same cert `bfa12fc0…3928`, base unchanged, installs over emb11); only
`libcnrsrv.so` changed — `libcnrboot.so` and every other split entry are byte-identical to emb11. **Expected to
clear the lobby "network error"; to be confirmed on a device.** If it persists, the task-list and
server-notify pushes are next (their payloads are game content and need a one-off capture of the real
server's `onRemoteMethodCall(506)` bytes to replay).

### Device run (emb12, 2026-12-05): guild-init works; the tap-through loop is a separate sign-in gate

The guild-init push is **correct and accepted on device.** The server log shows
`-> onEnterGuildResult(result=-105 no-guild) eid=1 — guild-init released`, and the client-side Frida trace
shows it dispatch cleanly: `Avatar::onEnterGuildResult(-105, 0)` → `SocialService::OnEnterGuildResult(-105)`
→ `set_CurGuildInitState`. The GOOD (real-server) trace fires the **identical** call, so the mechanism, the
alias and the `-105` result code are all right.

**The tap-through loop is not caused by guild-init.** About a second after baseapp login, the client puts up a
screen the player taps, then a second one; the second tap logs in again (`ViewPostIme pointer 0/1` in logcat,
then `account/ReqLogin` 60 ms later). The emb11 device log (no guild push) shows **the same loop with the same
timing**, so it was there before; emb12 only made it the first thing seen. Nothing fails on the wire: login
succeeds every cycle (`LoginCallBack` state `1` = success), all post-login HTTP calls get `200`, and the client
makes no KBE base call in that window.

**What it is (static analysis, both device logs agree).** The sign-in pipeline (`SignInLoadingWindow`) runs
`ResouceDownload` → `ResourceCheckManager.ReqDownloadFiles` → `ExtraFileInitialize` →
`BytesStorageService.TryInitialize` (the player's cloud-saved UGC content). Offline that init reports failure
without any request reaching our server, and its callback goes to `ResourceCheckManager.OnExtraFileInitializeError`:

```
OnExtraFileInitializeError:
  DataReport.LoginProgress(0x18); DataReport.LoginProgress(0x1a)   <- the two login_progress events 1 ms apart
  Broadcast(eGameEvent_MessageEnter, MessageInfo{..., ok = BackToSignInTypeWindow})   <- tap 1
BackToSignInTypeWindow:
  SignInLoadingCtrl.Exit(); SignInTypeCtrl.Enter()                  <- sign-in screen, tap 2 = log in again
```

The device logs show exactly that signature: a pair of `login_progress` events in the same millisecond
(emb11 973.290/973.290, emb12 570.631/570.632, and again after each re-login), then the two taps. The success
path, which has nothing to download for an offline player, ends in
`ResourceCheckManager.OnDownloadSelfShareFilesCompleted` → `Broadcast(eGameEvent_LoginResouceDownloadCompelete)`.
`SignInLoadingWindow` listens for that event and goes on to `ResouceDownloadCompelete` → `CheckTempUGCFile` → … →
`SignInCompelete` → home.

The real server also streams `UgcService::OnServerNotify`, `BattlePassService::OnConfigChangeNotified` and
`TaskService::OnTasksNotified` during enter-world, which ours does not. They are game content and stay a
separate, later question; the sign-in gate above stops the player before any of it would matter.

### emb13 (2026-12-06): client-side sign-in gate stub (player's choice)

`libcnrboot.so` overwrites the first instruction of `ResourceCheckManager.OnExtraFileInitializeError`
(RVA `0x345FA34`) with `b OnDownloadSelfShareFilesCompleted` (RVA `0x3460B78`, encoded `14000451`). Both are
static and take no arguments, so the tail call needs no register setup. "Error, back to sign-in" becomes
"nothing to download, continue". The error fires about 6 s after launch, before the store patches' 8 s settle,
so it gets its own thread. That thread polls (5 ms, up to 30 s) until both methods' first words read back as
their decoded prologues (`d10143ff` / `a9bf4ffe`, from the runtime dump, which matches the "was" words the
device logged for the store patches), then writes the word with the same single RWX `mprotect`. Reads never
fault: `process_vm_readv` on our own pid (EFAULT, not SIGSEGV, on an unreadable page), falling back to a direct
read only when `/proc/self/maps` lists the page readable. Logcat tag
`CNRBOOT` logs `gate: … b=14000451 (was d10143ff) after N ms`, or `NOT applied` with the words it saw.

Config split re-cut from emb12, with only `lib/arm64-v8a/libcnrboot.so` replaced, and re-signed (same cert
`bfa12fc0…3928`). **Expected: the sign-in finishes and reaches the hall without the tap-through loop. To be
confirmed on a device.** If the player's (empty) cloud storage is needed later, for example by UGC screens,
those screens may show their own error; the lobby itself does not depend on it.

**Device run (emb13, 2026-12-06): gate patch skipped.** The first emb13 read the code words through
`/proc/self/mem`, and the device refused the open: `gate: open /proc/self/mem failed errno=13; sign-in gate
patch skipped`. The loop was unchanged: the error pair at 481.485/481.888, then two taps. The store patches still
applied at +8 s. Most likely the protector marks the process non-dumpable, which makes `/proc/self/mem`
root-owned. **emb13b** reads with `process_vm_readv` instead; same-process access is always allowed there, and
the syscall is in Android's app seccomp allowlist. Only `libcnrboot.so` changed. **Expected: `gate: … b=14000451`
in logcat within the first seconds, and no tap-through loop; to be confirmed on a device.**
