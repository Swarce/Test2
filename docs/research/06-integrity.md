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

## Confidence

Low for HTProtect behaviour until the device test.
