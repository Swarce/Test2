# CNR offline

Keeps **Cops N Robbers: Pixel Craft Gun** (Android, `com.joydo.minestrikenew`, version 18.6.0) playable after
its servers shut down on **16 January 2027**, with no network, for as long as the phone runs it.

The project ships **tools and a server, never the game**:

- **`cnr-patch`** turns *your own copy* of the game into a patched, re-signed APK that talks to a local server
  instead of the official one.
- **The server** runs on the phone inside the APK (`libcnrsrv.so`, started in the game's own process by the loader
  `libcnrboot.so`), so a patched phone needs no computer. The same server as a standalone program, **`cnr-server`**,
  is the dev loop: it runs on a computer and reaches the phone over USB (`adb reverse`).

Multiplayer is out of scope. Single-player content, progression, saves, the store (purchases are granted
or disabled, never charged) and scheduled events are the goal.

## Status

The server runs **inside the app**: `libcnrsrv.so` (NativeAOT) is loaded by the loader `libcnrboot.so`, so a patched
phone needs no computer. The current delivered build is embLIVE3 (a config split on top of an unchanged base).
Device-confirmed, each with a device-result entry in [docs/STATUS.md](docs/STATUS.md#current-state): offline sign-in
into the hall, the store (everything buyable with the offline currency, never charged), the inventory, story mode,
matches against bots, the online/avatar wave features (embONL1 / embONL1b, including workshop save and load) and the
live read-only official workshop (embLIVE2 / embLIVE3). The generated nav meshes with map and mode selection and the
run-time game config reader are delivered but have no device-result entry of their own yet. Everything else is
expected; to be confirmed on a device. Per-build results and device checklists: [docs/STATUS.md](docs/STATUS.md);
plan: [docs/ROADMAP.md](docs/ROADMAP.md).

## Quick start (developers)

```bash
scripts/build.sh all                     # build + tests
scripts/build.sh server                  # local server on 127.0.0.1:15030
CNR_XAPK=~/game.xapk CNR_FF_LATE=~/ff_late scripts/build.sh patch
scripts/build.sh install                 # adb install-multiple + adb reverse
```

`server` and `install` (with `adb reverse`) are the PC dev loop; the phone build carries the server itself (see
[docs/DEV-LOOP.md](docs/DEV-LOOP.md#embedded-build)). Players: see [docs/PLAYER-SETUP.md](docs/PLAYER-SETUP.md). The
PC workshop probe ([docs/workshop-archive.md](docs/workshop-archive.md)) has already given its answer and is no longer
needed.

## Documentation

| Document | Contents |
| --- | --- |
| [docs/BRIEF.md](docs/BRIEF.md) | goals, ground rules, game facts |
| [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) | how the pieces fit |
| [docs/PROTOCOL.md](docs/PROTOCOL.md) | what the game sends and what the server answers |
| [docs/MODULES.md](docs/MODULES.md) | code layout and coding rules |
| [docs/DEV-LOOP.md](docs/DEV-LOOP.md) | build, run, patch, test on a phone, collect logs |
| [docs/STATUS.md](docs/STATUS.md) | per-build results and device checklists |
| [docs/design/](docs/design/) | design notes per feature (embedded server, store, matches, nav meshes, online wave, live workshop, ...) |
| [docs/research/](docs/research/) | research notes 01–08 with evidence and confidence |

## Legal and ethics

No game files are in this repository or its releases: no APK, libraries, assemblies, decompiled code, data,
textures, audio or keys. The patcher only works on a copy the player already has. There is no payment and no
tracking: calls that reach the server for analytics, ads or crash reports are accepted and dropped. Third-party
SDKs that use their own hosts are not redirected; offline they simply fail (that none of them blocks the game
is expected; to be confirmed on a device).
