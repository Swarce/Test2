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

## Confidence

- High: HTProtect decodes IL2CPP methods at runtime; the protection stack and its watch surface
  (maps/dlopen/ptrace/CRC) are as above.
- Medium: re-sign and metadata edit do not trigger an early kill (two short device runs).
- Open: reaction to an injected library; ACTk detector configuration. Needs a device experiment / Frida.
