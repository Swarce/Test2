# Roadmap

Official shutdown: **16 January 2027**. Everything that only the live service can give (nothing, by design:
we reimplement from the client) is out of the critical path; the client and the player's own files are the
only inputs.

| Milestone | Goal | Builds |
| --- | --- | --- |
| **M0** Foundations | research, patcher, standalone server skeleton, tests, docs; first device run records traffic | b01 |
| **M1** Into the lobby | KBEngine emulator: loginapp/baseapp handshake, Avatar entity with saved properties; the game reaches the lobby with the standalone server | b02–b03 |
| **M2** Embedded server | the server as a NativeAOT `linux-bionic-arm64` `.so` in the APK, started from `CustomApplication.onCreate`; no computer needed; saves in app storage | b04 |
| **M3** Progression and economy | avatar level/XP, inventory, currencies, rewards after matches, the store with purchases granted or disabled, saves with backups | b05–b06 |
| **M4** Live content | tasks, battle pass, inbox/messages, local ranks, events and live ops on a calendar driven by the device clock | b07–b08 |
| **M5** Modes | every single-player / bot mode playable; PvP and co-op entry points hidden or given local stand-ins | b09 |
| **M6** Hardening | integrity checks neutralised where needed, install-over updates keep saves, save export/import, long-run tests (clock far in the future) | b10 |
| **1.0** | player guide tested end to end on a clean phone; tools published for Linux, Windows, macOS | |
