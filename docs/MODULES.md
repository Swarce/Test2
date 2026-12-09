# Modules and code rules

## Layout

| Path | Project | What it is |
| --- | --- | --- |
| `server/Core` | `Cnr.Core` | logging, clock, settings, counters, HTTP/1.1 server, protobuf wire helpers |
| `server/Services` | `Cnr.Services` | game services: router, frontend API, account, KBE, storage, `GameServer` |
| `hosts/standalone` | `cnr-server` | the server as a computer process (dev loop) |
| `hosts/embedded` | (M2) | the server as a native library inside the APK |
| `patcher` | `cnr-patch` | APK patcher: zip I/O, metadata rewrite, asset pack merge, signing |
| `tests/Cnr.Tests` | xunit v3 | unit tests on synthetic data, plus real-game tests behind `CNR_*` |
| `tools/research` | Python + `rvamap` | facts derived from the player's copy; output in `build/research` |
| `tools/navgen` | `Cnr.NavGen`, `cnr-navgen` | bot navmesh generator used by the patcher (patch time, from the player's copy; outputs never committed) and its dev CLI |
| `scripts/build.sh` | | single entry point |

## Rules

- **.NET 10, C# latest, nullable on, warnings are errors.**
- **Server code must stay trim- and NativeAOT-safe** (`IsAotCompatible`): it will be compiled for
  `linux-bionic-arm64` and loaded into the game's process. That means:
  - no reflection-based serialization: JSON uses source-generated `JsonSerializerContext`s;
  - protobuf is written and read with the wire helpers in `Cnr.Core.Wire` (field numbers from the
    research notes), not with generated classes, so no game schema has to live in the repo;
  - no `dynamic`, no runtime code generation, no assembly scanning.
- **Never block the game.** Unknown calls get a well-formed empty answer and a log line, not an error.
- **Saves are written atomically** (`AtomicFile`: temp file, flush, rotate five backups, rename) and a file
  that cannot be read is never overwritten.
- **Deterministic and offline.** No network calls from the server or the patcher. Time comes from `IClock`
  so tests (and later the events calendar) can move it.
- **Logs**: one file per start in `<data>/logs`, ten kept. Every request is logged with sizes, status and
  duration; unhandled endpoints are logged as `FALLBACK` / `UNHANDLED` once so they are easy to find.
- **Patcher refuses rather than guesses**: exact byte matches, verification of every output entry, and a
  report of every change.
