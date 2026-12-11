# 06 Integrity and protection

## Findings

- **NetEase HTProtect** (`libNetHTProtect.so` and helpers) is initialised from C#
  (`NetEase.NetSecProtect::init`). No direct native callers were found. `Dun163Service` talks to the
  `dun-163` API service (HeartBeat, Forward, Forward3, GetConfig, OnlineCheck). The server answers those
  with empty successes, so reports should go nowhere (expected; to be confirmed on a device).
- Whether HTProtect reacts locally to a re-signed APK (kill or warning) is **unknown**. It is the first thing
  the device test checks. If it does, b02 neutralises the init call or the library.
- **IFix** hot patches: the framework is **Tencent InjectFix** (`IFix.Core`, `PatchManager`, `VirtualMachine`
  in the dump). `Riovox.Client.Game.Tool.CodeUpdate` fetches a version/config file and then, per that config,
  `CodePatch/Android/v18.6.0/Assembly-CSharp.patch.bytes` from RESOURCE (`storage-proxy/patches/prod`),
  `ReplaceLocalRes` caches it, and `LoadPatch` feeds it to `PatchManager.VirtualMachine`. The base server
  answers these GETs with 404, so the game keeps whatever patch it has (none on a fresh install) and runs the
  shipped code (expected; to be confirmed on a device). See the IFix section below for what is and is not
  buildable.
- **ACTk** (CodeStage Anti-Cheat Toolkit) is in the game, including its code-hash ("genuine") checks in the
  example classes. Whether the game itself uses hashing or detectors, and what they do on a re-signed APK,
  is to survey in b02 with the device log.

## Native protection stack (from the split APK)

The arm64 split ships a full NetEase protection stack as native libraries:

- `libNetHTProtect.so` (5.7 MB), `libhtpseek.so`, `libhtp2cppdecode.so`, `libhtpcrash*.so`, `libpglarmor.so`.
- `libil2cpp.so`'s **first** `DT_NEEDED` is `libhtp2cppdecode.so`. So IL2CPP method bodies are decoded at
  runtime by HTProtect: this is why whole assemblies (`AddressablesExtends.Runtime`, `ACTk.Runtime`,
  `Assembly-CSharp-firstpass`) disassemble as garbage at rest — their code is encrypted until the decode
  library unpacks it on demand. Static reading of those method bodies is therefore not possible from the
  file alone.

Behavioural strings in `libNetHTProtect.so` show what it watches:

- `/proc/self/maps` — scans its own memory map (spots injected libraries, Frida/substrate mappings).
- `__dl__Z8__dlopenPKciPKv`, `do_dlopen`, `dlopen_ext`, `__loader_dlopen`, `dlsym` — hooks/monitors the
  dynamic linker (sees libraries being loaded and resolves symbols without the public API).
- `ptrace` — anti-debug.
- `Crc64GenerateTable`, `CrcGenerateTable`, `header crc mismatch` — CRC integrity checks over mapped
  segments/headers.

## What the device logs tell us (2026-12-05)

Two runs of a re-signed, metadata-edited b01 build **started, reached the game's own `clientapp:Start()`,
and were not tamper-killed** in the ~20 s each ran (the user left; the app did not close itself). So the
re-sign and the metadata edit are not hard-gated, at least not early. No conclusion yet about what happens
to an **injected native library**, which is the open question that gates the embedded server (M2) and the
ff_late hook: a `/proc/self/maps` or dlopen scan can notice an extra library, so this needs a device
experiment (load a benign lib; observe) and, ideally, a Frida/rooted run on the S22 to watch the checks.

ACTk (managed, in `ACTk.Runtime`) can include an Injection/Signature detector and memory-tamper detectors;
its method bodies are HTProtect-encrypted, so its exact configuration is only observable at runtime. b01's
survival suggests any signature detector is not killing early, but this is unconfirmed.

## Injection probe (2026-12-05): an injected library is tolerated

A diagnostic build added a 5 KB do-nothing native library (`libcnrprobe.so`, a constructor that logs one
line) and injected it with `patchelf --add-needed` into `libmain.so` in the arm64 split, re-signed with the
dev key. On the S22 (stock, not rooted):

- `CNRPROBE: cnr probe library loaded; pid=… tid=…` appears **before** Unity starts — our code runs early,
  in-process.
- The game then behaved exactly like the clean b01 build (reached `clientapp:Start()`, same ff_late loop),
  and the log has **no** tamper/HTProtect/signature/abort/fatal line anywhere. No reaction.

So the injection mechanism (a `DT_NEEDED` into `libmain.so`) works and HTProtect does not object to an extra
loaded library. This greenlights carrying the embedded server and the ff_late hook in an injected library.

## Why HTProtect cannot simply be removed

The ff_late resolution methods (`PlayAssetDeliveryRuntimeData::ArePackBundlesReady`,
`RegisterExistingCustomPackPaths`, `ResolveBundleFilePath`) are in `AddressablesExtends.Runtime`, one of the
HTProtect-**encrypted** assemblies; `ACTk.Runtime` and `Assembly-CSharp-firstpass` are encrypted too, while
most of `Assembly-CSharp` is cleartext. Their bodies are decrypted at runtime by `libhtp2cppdecode.so`. So
HTProtect's decryptor is load-bearing: remove it and the game's own code (including the code we need to
change) will not run. "Removing the integrity check" therefore means neutralising its **detection /
enforcement** while leaving decryption intact — not deleting HTProtect.

The achievable, root-free way to do that is from our own injected library, which runs first (proven above):
intercept the enforcement primitives in-process (anti-debug `ptrace`, the process-kill/abort path, and the
`/proc/self/maps` read) and disable ACTk's managed detectors. A precise, surgical removal inside
`libNetHTProtect.so` would instead want dynamic analysis (Frida) on a rooted device; the S22 is stock, so
the in-process guard in our library is the plan. `NetEase.HTProtectConfig` (in cleartext `Assembly-CSharp`)
exposes the init/config surface and is a managed lever worth mapping.

## Confidence

- High: HTProtect decodes IL2CPP methods at runtime (load-bearing); its watch surface is
  maps/dlopen/ptrace/CRC; an injected library is tolerated (device-confirmed).
- Open: whether a check fires later in gameplay or when our server is active; ACTk detector configuration.
  Both are only observable with more play time or a rooted/Frida run.

## IFix hot patch: transport built, authoring blocked (2026-12-05)

The game's patch channel is Tencent **InjectFix**. An InjectFix `.patch.bytes` is produced by the InjectFix
editor toolchain post-processing the build's real `Assembly-CSharp.dll`; it encodes the methods it replaces as
indices/tokens into **that** assembly, and the `VirtualMachine` interprets the replacement bodies at runtime.

What this means for us:

- **Transport is built and tested** (`server/Services/Patch/PatchService.cs`). When the client GETs a
  `CodePatch/...` / `*.patch.bytes` / `.../patches/...` URL, the server serves the matching file from
  `<DataDir>/patches/` (path-anchored on the `CodePatch/`/`patches/` segment, traversal-rejected) and otherwise
  returns 404 exactly as before — so behaviour is unchanged until a real patch file is dropped in. This is how
  a patch would reach the player with no PC. It never invents a patch or a manifest.
- **Authoring the actual patch is blocked** on one of: (a) the InjectFix toolchain run against the game's own
  `Assembly-CSharp.dll` at this exact version — which we do not have as a buildable assembly; or (b)
  runtime-decoded method bodies — the methods most worth patching (the `ff_late` PAD resolution) are in
  HTProtect-**encrypted** `AddressablesExtends.Runtime`, unreadable at rest. Hand-authoring a patch against a
  stripped IL2CPP dump would be guesswork, so we do not ship one.
- The exact `CodeUpdate` version/config **manifest format** (what makes the game ask for the patch) is not yet
  known; method bodies are empty in the dump. The in-APK server logs every such GET, so the next device run
  reveals the real request path and response shape, which is what a correct manifest handler needs.

**Recommendation for `ff_late`:** the native in-process hook carried by our already-injected library (hook the
Play Core JNI / PAD methods so the pack reports ready and resolves to the in-APK bundle path) is the more
tractable lever — it needs neither the InjectFix toolchain nor decoded bodies, and runs first in-process
(injection is device-confirmed above). IFix remains the "work *with* the game" alternative, kept ready by the
transport above, for when a patch can be authored.

## Native enforcement is the last gate (2026-12-06, emb16/emb17)

Chain of elimination on the S22: the store patches do not trip a check (diagnostic build with them off still
closed); the ff_late `IsPackInBuild` stub does not stop the download and the `-15` loop is tolerated; and with
`Application.Quit` + the ACTk/`HackDectectingManager`/`ProcessProtecter`/ThinkingAnalytics C# paths all stubbed
(device-confirmed `ret=0`), the app **still** vanished instantly to home, mid-interaction, with zero logcat
trace (no `onDestroy`, no signal, no tombstone; user-confirmed instant vanish while browsing the store). That
rules out the managed layer and a normal crash and leaves a **native silent kill** from the protection stack.

emb17 neutralises it the root-free way the "Why HTProtect cannot simply be removed" section anticipated:
GOT-hook each protection library's imported kill primitives (`kill`/`tgkill`/`pthread_kill`/`raise`/`abort`/
`exit`/`_exit`/`_Exit`/`ptrace`) from our injected `libcnrboot`, which loads first. Decryption
(`libhtp2cppdecode.so`) is left working; only the enforcement calls are swallowed, and only for those libs.
Open risk: raw-`svc` syscalls bypass GOT hooking; the fallback is a seccomp SIGSYS filter installed from the
same thread.


## HTProtect protects the PAD/licensing methods (device-proven, 2026-12-06)

Native byte-patching the ff_late/PAD gate methods is detected by HTProtect and — with the late anti-kill
seccomp filter in place — deadlocks the pre-login "file checking" screen (the tamper response's termination
syscall returns EPERM, so the detecting thread hangs instead of the process dying). Three device builds, three
different single-method return-stubs, all wedged identically; the byte-identical emb22 loader without them
boots fine:
- `PadDownloadService::QueryAndroidPackState` @0x2FF8580 -> 0   (emb23)
- `HomeState::ShouldWaitLateBeforeLeave`        @0x3EAAEC4 -> 0  (emb23b)
- `PadDownloadService::GetState`                @0x2FF84C8 -> 0  (emb24)
GetState has no file-check-path caller at all (its callers are the mode buttons via PadModuleGate.EnsureLateThen,
the reconnect managers via WaitLateAsync, BeginModQuickMatch, and ResumeLateFetchIfNeeded<-OnRetryClick), so the
stub is behaviourally inert during the file-check — proving the detection is of the code bytes, not a side
effect. In contrast the store-visibility methods (NewUserDataPrefs/ActivityConfigManager, 0x340xxxx/0x30Cxxxx),
the sign-in gate branch (ResourceCheckManager 0x345FA34), Application.Quit (0x6C8Fxxxx) and the ACTk/
HackDectectingManager anti-cheat methods all patch cleanly and stay stable — they are outside HTProtect's
protected set. So HTProtect's integrity coverage is targeted at the anti-piracy-relevant code (asset-pack/
licensing state + scene-flow), not the whole image. Implication: anything that must change Game.Pad.* or
HomeState behaviour has to go through a non-patch route (install-time pack provisioning so GetAssetPackPath
returns a real path, or an IFix hot-patch, which HTProtect sanctions), never a byte-patch in libcnrboot.

## Anti-tamper removal plan (next focus, scoped 2026-12-06)

Directive: after the shop, solely focus on stubbing/no-op'ing everything needed to REMOVE the anti-tamper
protections (not just work around them with seccomp/GOT-shims/timing). Payoff: once HTProtect's CRC/integrity
is dead, the ff_late PAD methods (research/05) become directly patchable and the late-seccomp anti-kill can be
dropped.

Protection libraries shipped in the config split (all arm64), loaded via JNI System.loadLibrary (NOT DT_NEEDED
on libmain; libmain only needs libcnrboot + libc/m/dl/log):
- libhtp2cppdecode.so (10 KB, export JNI_OnLoad only): the IL2CPP code decryptor. **LOAD-BEARING — keep.**
- libNetHTProtect.so (5.7 MB): core NetEase anti-tamper — CRC (Crc64GenerateTable), ptrace anti-debug,
  /proc/self/maps watch, dlopen/dlsym hooks, the raw-syscall kill. Primary target.
- libpglarmor.so + libbuffer_pgl.so + libfile_lock_pgl.so: PGL armor layer.
- libhtpseek.so, libhtpcrash.so, libhtpcrash_dumper.so: HTProtect crash/seek stack.
- libnms.so: NetEase security (NMS).
- libapminsighta.so / libapminsightb.so: APM telemetry (phone-home; already dropped at network).

Approach (to execute after shop):
1. Determine whether libNetHTProtect is required for decode or only for detection (decode is libhtp2cppdecode's
   JNI_OnLoad; confirm the dependency so we keep decode working).
2. Neutralize each non-decode lib's JNI_OnLoad / init / detection / CRC / kill — via libcnrboot: intercept the
   JNI loadLibrary path or each lib's init, and stub the detection/CRC/kill entry points, leaving decode intact.
3. Critical gate: after neutralization, il2cpp must still decrypt and the game must run. If decode breaks, back
   off that lib.
4. Once HTProtect CRC is confirmed dead on-device: make the ff_late PAD methods patchable again and remove the
   late-seccomp workaround.
This is a multi-build effort; libhtp2cppdecode stays, everything else is a removal candidate.

## Native load graph + decode isolation (RESOLVED, static, 2026-12-06)

Full `readelf -d` / dyn-sym / strings survey of every arm64 `.so` in the config split settles step 1 (does
removing the detector break decode?) **statically, with high confidence: it does not.**

Load graph:
- OS auto-loads (DT_NEEDED): `libmain.so` -> libc/m/dl/log (+ our injected `libcnrboot.so`); `libunity.so` ->
  libmain; `libil2cpp.so` -> **`libhtp2cppdecode.so`** (first NEEDED) + system libs.
- Decode chain (LOAD-BEARING, KEEP): `libil2cpp.so` --DT_NEEDED--> `libhtp2cppdecode.so` --dlopen-->
  `libhtpseek.so`. The decoder's own strings prove the chain: it opens `/proc/self/maps`, parses module
  bases (`%zx-%zx %*4s %*x %*x:%*x %*d%n`), `strstr`-matches names, resolves `il2cpp_image_get_name`,
  `mprotect`s, and dlopens `libhtpseek.so`. **Revision to the inventory above: `libhtpseek.so` is part of the
  decode path, NOT a detector — KEEP it too. The keep-set is two libs, not one.**
- Detectors (all loaded explicitly; NONE is a DT_NEEDED of any load-bearing lib, and no load-bearing lib names
  any of them by string): `libNetHTProtect.so`, `libpglarmor.so`+`libbuffer_pgl.so`+`libfile_lock_pgl.so`
  (PGL armor), `libhtpcrash.so`+`libhtpcrash_dumper.so`, `libnms.so`, `libapminsighta/b.so`.

Isolation proof: none of `libil2cpp.so`, `libhtp2cppdecode.so`, `libhtpseek.so` contains the string
`NetHTProtect` (0 hits each); `libhtpseek`/`libhtp2cppdecode` DT_NEEDED is only libc/m/dl/log/(android,stdc++).
So the decryptor pulls in `libhtpseek` and nothing else — removing or neutralizing `libNetHTProtect` and the
other detectors cannot sever the decode path by construction. JNI_OnLoad present on libNetHTProtect, libnms,
libhtpcrash, libapminsighta (=> `System.loadLibrary`); absent on the pgl trio + dumper + apminsightb (dlopened
or constructor-run, likely spawned by a sibling via runtime-built strings — libNetHTProtect references
`/libart.so` and `liblzma.so` and hooks ART).

## The enforcement is managed-configurable (KEY lever, 2026-12-06)

HTProtect is booted from ONE cleartext managed entry: `NetEase.NetSecProtect::init(String, HTPCallback,
HTProtectConfig)` @0x3D7995C (real, large native-init method). It reads `getAndroidConfig(HTProtectConfig)`
@0x3D79494 and hands the flags to native. The kill/crash behaviour is gated by config flags, all in cleartext
Assembly-CSharp (0x3D77xxx/0x3D78xxx = the proven-patchable region, same class as the store patches):
- `HTProtectConfig::getInitThreadExit()` @0x3D78008 = `ldrb w0,[x0,#0x49]; ret`  (thread EXITS on detection)
- `HTProtectConfig::getInitThreadCrash()` @0x3D7801C = `ldrb w0,[x0,#0x4a]; ret` (thread CRASHES on detection)
- `HTProtectConfig::get_ie()` @0x3D77A00, `get_ic()` @0x3D77A98 (static init-exit/init-crash flags)
- `NetEase.AndroidCallback::onReceive(Int32,String)` @0x3D784CC = native->managed detection callback.
A second SDK layer exists: `NTESHTPSec.NTESRiskSecProtect::init(String,InitCallback)` @0x3D77440 (+ getToken/
safeComm*/getDataSign — risk-token + "safe comm" to the dun-163 service we already drop at the network).

`libNetHTProtect`'s `JNI_OnLoad` @0x388490 is OLLVM-obfuscated (control-flow flattening via `br x0` dispatch,
XOR-computed constants, junk SP slides), so surgical patching INSIDE the native lib is impractical. The two
realistic removal levers are therefore (a) the cleartext managed flags/entry above, and (b) wholesale physical
replacement of the detector `.so` with a symbol-complete inert stub (System.loadLibrary still succeeds; no
detector bytes map). Both leave the (isolated) decode chain untouched.

## Staged removal plan (recon complete; build after emb28 shop is device-confirmed)

**Stage A — managed defang (first build, lowest risk, highest immediate payoff).** Add return-stubs in
libcnrboot's PATCHES[] (same mechanism as the store patches, cleartext region, device-proven stable):
`getInitThreadExit -> 0`, `getInitThreadCrash -> 0`, `get_ie -> 0`, `get_ic -> 0`; optionally neuter
`NetSecProtect::init`/`NTESRiskSecProtect::init` bodies if the flag stubs prove insufficient. This disables the
tamper RESPONSE (exit/crash) at its managed source while the detector still loads and (harmlessly) reports to
onReceive. Pre-check in design/review: confirm `getAndroidConfig` consumes the property getters (not direct
field `ldrb`), else stub the field-read sites instead. **Acceptance test on device (the real success
criterion):** re-introduce a previously-FATAL PAD-method byte-patch (e.g. `PadDownloadService::QueryAndroidPackState`
@0x2FF8580 -> 0, which wedged file-check in emb23) alongside the defang. If file-check now SURVIVES, HTProtect
integrity enforcement is effectively removed -> ff_late PAD methods become patchable and the late-seccomp
anti-kill (and GOT kill-swallow) can be dropped. If it still wedges, the CRC-kill is a separate hardcoded path
and we escalate to Stage B.

**Stage B — physical removal (later builds).** Replace `libNetHTProtect.so` (5.7 MB) with a tiny inert stub
that exports `JNI_OnLoad` (return JNI_VERSION_1_6) + the 25 obfuscated P/Invoke symbols (`O0O0...`, return 0)
+ the two `ndk1_basic_string_thread_c_num_x_/y_` data syms, so `System.loadLibrary("NetHTProtect")` succeeds
and no detector maps; pair with the Stage-A managed init stub so the C# side never P/Invokes into the hollow
lib. Removing the root likely cascades to the pgl trio (spawned by libNetHTProtect). Then give libnms /
libhtpcrash(_dumper) / libapminsighta/b the same inert-stub treatment (telemetry/crash reporters, already
network-dropped, lowest coupling). Acceptance each step: boot + decode intact + the Stage-A PAD-patch test
still passes. KEEP `libhtp2cppdecode.so` and `libhtpseek.so` byte-for-byte.

Sequencing note: builds are serialized (one at a time). Stage A is cut as the next build only after the emb28
shop fix is confirmed on-device, so an unverified shop change is not stacked under the anti-tamper work.

## Outcome (2026-12-06; recorded in docs/STATUS.md)

- **Stage A worked** (STATUS, "emb-htA RESULT"): the managed watchdog defang stopped the HTProtect tamper response;
  the previously fatal PAD byte-patch survived the file check.
- **Stage B worked** (STATUS, "emb-htB RESULT"): `libNetHTProtect.so`, `libhtpcrash.so` and `libnms.so` are hollow
  JNI stubs in the patched APK; the game boots clean with no UnsatisfiedLinkError. `libhtp2cppdecode.so` and
  `libhtpseek.so` stay byte-for-byte (they decode the code).
- **emb-htC** (STATUS, embINV3) dropped the seccomp anti-kill thread and the GOT guard, which the hollow stubs made
  unnecessary; the `QueryAndroidPackState -> 0` word it also dropped was restored in embINV4, because it is the ff_late
  mode-availability lever (research/05), not a canary.
- **Correction of the library classification above**: `libpglarmor.so`, `libbuffer_pgl.so`, `libfile_lock_pgl.so`
  and `libapminsighta/b.so` are ByteDance SDK libraries (geckox, APM, xz decompression), not NetEase detectors, and are
  left alone (STATUS, emb-htA notes). The real detector stack was `libNetHTProtect.so`, `libnms.so` and
  `libhtpcrash(_dumper).so`. The sections above that list them as part of the protection stack are kept as written.
