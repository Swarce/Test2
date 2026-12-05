# 06 Integrity and protection

## Findings

- **NetEase HTProtect** (`libNetHTProtect.so` and helpers) is initialised from C#
  (`NetEase.NetSecProtect::init`). No direct native callers were found. `Dun163Service` talks to the
  `dun-163` API service (HeartBeat, Forward, Forward3, GetConfig, OnlineCheck). The server answers those
  with empty successes, so reports should go nowhere (expected; to be confirmed on a device).
- Whether HTProtect reacts locally to a re-signed APK (kill or warning) is **unknown**. It is the first thing
  the device test checks. If it does, b02 neutralises the init call or the library.
- **IFix** hot patches: `CodePatch/Android/v18.6.0/Assembly-CSharp.patch.bytes` is downloaded from RESOURCE
  (`storage-proxy/patches/prod`). The server answers 404; the game should then keep whatever patch it
  already has (none on a fresh install) and run the shipped code (expected; to be confirmed on a device).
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
