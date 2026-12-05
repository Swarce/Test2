# 06 Integrity and protection

## Findings

- **NetEase HTProtect** (`libNetHTProtect.so` and helpers) is initialised from C#
  (`NetEase.NetSecProtect::init`). No direct native callers were found. `Dun163Service` talks to the
  `dun-163` API service (HeartBeat, Forward, Forward3, GetConfig, OnlineCheck); with the server answering
  those with empty successes, reports go nowhere.
- Whether HTProtect reacts locally to a re-signed APK (kill or warning) is **unknown**. It is the first thing
  the device test checks. If it does, b02 neutralises the init call or the library.
- **IFix** hot patches: `CodePatch/Android/v18.6.0/Assembly-CSharp.patch.bytes` is downloaded from RESOURCE
  (`storage-proxy/patches/prod`). The server answers 404, so the game keeps whatever patch it already has
  (none on a fresh install) and runs the shipped code.
- ACTk / memory-protection style checks: to survey in b02 with the device log.

## Confidence

Low for HTProtect behaviour until the device test.
