# Project brief: CNR offline preservation

## Goal

Cops N Robbers: Pixel Craft Gun is fully playable with **no network, forever**. A game server bundled inside
the app (a `.so` in the APK, started in the game's own process) answers every request: login, saves,
progression, economy, store, inbox, and timed events / live ops on a schedule. Multiplayer is out of scope:
PvP and co-op entry points are hidden or get local stand-ins.

The official servers shut down on **16 January 2027**. Notices about the shutdown appear only inside the game.

## Deliverables

1. A **patcher** that turns the player's own APK into a patched, re-signed APK.
2. The **embedded server**.
3. A **standalone build of the same server** for the development loop.
4. Docs and tests.

## Ground rules

- **No game files in the repo, ever.** No APK, assemblies or native libraries, decompiled code, data,
  textures, audio or keys. Tests that need the real game read the local copy through environment variables
  (`CNR_XAPK`, `CNR_FF_LATE`, `CNR_PROTOS`) and skip without them. The project never hosts, links or
  attaches game data packs.
- **The player patches their own copy.** We ship the tools and the server, never a pre-patched game.
- **The signing key** lives outside the repo (`~/.config/CNR/cnr-signing.p12`) and output goes to a
  git-ignored `deliver/`. Every build uses the same key, so a new APK installs over the old one and keeps
  the save.
- **No real payments and no tracking.** IAP is either granted or disabled. Analytics, ads and
  crash-reporting endpoints are accepted and dropped by the server. They must never block the game.
- **Never claim something is fixed before a device log shows it.** The docs say "expected; to be confirmed
  on a device".
- Real user data only from logs the user sends. Synthetic data everywhere else.
- Data derived from the game (rebuilt protobuf schemas, endpoint tables, dumps) is a local build artifact and
  is never committed.

## The game

| Fact | Value |
| --- | --- |
| Package | `com.joydo.minestrikenew` |
| Version | 18.6.0, versionCode 1362 |
| Engine | Unity 2022.3.62f2c1, IL2CPP, arm64-v8a, metadata v31 |
| Delivery | base APK + `config.arm64_v8a` split + fast-follow asset pack `ff_late` (53 bundles) |
| Backend | Riovox platform (router, HTTP API "frontend", NetworkV2 gateway) + KBEngine for player state |
| Protection | NetEase HTProtect (`libNetHTProtect.so`), IFix hot patches |
| Test device | Samsung Galaxy S22 (arm64, 4 KB pages) |

## Way of working

- One build at a time: `BuildInfo.Build`, branch `wip/bNN`, a "Build NN" section in
  [STATUS.md](STATUS.md), one PR following `.github/pull_request_template.md`.
- Research, design, implement, then two independent reviews (correctness and equivalence with what the
  client expects; behaviour and risk on a player's phone), then fix the findings.
- Explain results in plain language.
- `scripts/build.sh` is the single entry point.

## Milestones

See [ROADMAP.md](ROADMAP.md): M0 (tools + skeleton) to M6, then 1.0.
