# Status

<a id="current-state"></a>
## Current state (2026-12-11)

A short summary; the full record is below (Build 01, then the M2 history, oldest first).

**Current delivered build: embNAV3** ([delivery entry](#embnav3-delivered), [build content and device checklist](#embnav3-build)):
the embNAV2 config split ([embNAV2](#embnav2-delivered), [device result](#embnav2-device)) with libcnrboot.so replaced
(`aebbc815…`; libcnrsrv.so stays `b70684a5…`), installed with the unchanged no-PAD base
`cnr-b01embONL1b-base.apk` (embNAV1 base with the Play-Asset-Delivery runtime off); signer `bfa12fc0…c43928`
(v1/v2/v3). The server runs inside the app: `libcnrsrv.so` (NativeAOT) loaded by `libcnrboot.so`, which `libmain.so`
loads through `DT_NEEDED`; no PC is needed. `build-srv13.sh` / `build-srv.sh`, named in the history, are local scripts for the steps in
[DEV-LOOP.md](DEV-LOOP.md#embedded-build); packaging into a config split is manual and outside the repo.

**Device-confirmed** (each with its device-result entry):

- Offline sign-in into the hall with the server inside the app, connection held:
  [emb13b](#emb13b-device), [emb14](#emb14-device); stable process with the anti-tamper libraries hollowed:
  [emb22](#emb22-device), [emb-htB](#emb-htb-device).
- Inventory shows the owned weapons: [embEQ](#embeq-device). Story (single) mode: [story mode](#story-device).
- Store: everything buyable with the offline currency, nothing charged: [embMATCH8](#embmatch8-device).
- Matches against bots: bots spawn and play [embMATCH4](#embmatch4-device), result screen
  [embMATCH5](#embmatch5-device), player-like bots (Tier 3) [embMATCH6](#embmatch6-device).
- The online/avatar wave: [embONL1](#embonl1-device); workshop opens and saves, homeland, chests, cosmetics, newbie
  rewards: [embONL1b](#embonl1b-device).
- The live read-only official workshop with the held guest session: [embLIVE2](#emblive2-device),
  [embLIVE3](#emblive3-device).
- The room list (local bot rooms, Join from a recent row, create-room Match) and a Hide and Seek round on map 32 with
  bot roles, disguise, hiding and seeking; shooting a bot's disguise damages it: [embROOM1](#embroom1-device).

**Built and delivered, without a device-result entry of their own yet** (record one at the next device run): the
generated nav meshes with map and mode selection ([embNAV1](#embnav1), in the base since embNAV1), the run-time game
config reader (embONL1), and the embONL1c fixes (coupon prices, armor reforge, fish weight, RandomJump guard).
Expected; to be confirmed on a device.

**Open:**

- Live workshop: device checklist items 24-30 in [design/workshop-live.md](design/workshop-live.md) (the 30 min scene
  cap and the 60 s settle window are estimates); embLIVE3 leftovers: one official suit preview took 8 s to come back
  404, and the own creator icon 10000001 was requested three times (404 each). The official servers close on
  16 January 2027; the live workshop sends nothing after 1 February 2027.
- **embROOM1** (delivered; [build content](#embroom1-build), [checklist](#embroom1-checklist), [device
  result](#embroom1-device)): the items of its checklist not seen in log 11_12-00-59 (polish tier 1: official suits,
  recharge tiers, crafting-VIP daily reward, version history, the inventory double run; the diagnostics switch) are
  still to be confirmed on a device. The device run showed the accepted caveat four times: after a Hide and Seek match on
  map 32 every other mode in the same run played on map 33 without bots (`botless=hns-session`), and a bot seeker shot
  the disguised player. Peace and Parkour rooms start, but their bots may be idle or missing.
- **embNAV3** is delivered ([delivery entry](#embnav3-delivered), [build content](#embnav3-build)): fair seekers N3, a found
  disguised player is lost again 10 s after the last tell, close detection or hit, and seekers let go. Expected; to be
  confirmed on a device.
- **embNAV2** is delivered ([delivery entry](#embnav2-delivered), [build content and device checklist](#embnav2-build);
  libcnrboot.so `42a15676…`, libcnrsrv.so `b70684a5…`): the per-battle nav-mesh swap removes the previous match's bot
  map before the next loads, so any map order keeps its bots when the swap works (the embROOM1 caveat above goes away
  while the status page says "Bot map swap: active"), with a status-page switch to turn it off and an automatic switch-off
  after a run that stopped inside the swap; and fair bot seekers in Hide and Seek (a still, disguised player is found
  only up close or after moving / firing). Expected; to be confirmed on a device.
- Matchmaking-only mode buttons still have no offline route and are left as they are (user default 2026-12-10) until
  the modes wave routes each one to bots: Abyss single start, Boss, SpecialBoss, NutsWars, MatchBattle and GuildWar.
- PLAYER-SETUP step 3 (copying `ff_late` from the phone) still has no tested method; adding the embedded split to a
  patched build is manual.

## Build 01 (b01, milestone M0)

### What is in it

- **Patcher** (`cnr-patch`): reads an `.xapk`, a folder from `adb pull`, or APK files; rewrites the three
  router URLs in the IL2CPP metadata to `http://127.0.0.1:15030`; writes a new `unity_app_guid` so Unity
  re-extracts the patched metadata; merges the 53 `ff_late` bundles into the APK and relabels the pack from
  FastFollow to InstallTime in `CustomAssetPacksData.json` (keeping its bundle list) so the runtime loads
  them from the APK instead of asking Play; strips the old signatures; aligns stored entries; signs base and split with
  the player's key (created on first use in `~/.config/CNR/`); verifies every entry and the signature;
  writes `deliver/patch-report-b01.txt`.
- **Server** (`cnr-server`, standalone): router, frontend API with visitor login and an exact-type empty
  answer for every other call, empty answers for gateway calls, 404 for missing files, a record-only
  KBEngine listener, a status page at `/cnr/status`, one log file per start.
- **Research tools** (`tools/research`), **tests** (52), **docs**, `scripts/build.sh`.

### Results on the computer

- `scripts/build.sh all`: build clean (warnings are errors), **52 of 52 tests pass** with the real game
  (`CNR_XAPK`, `CNR_FF_LATE`, `CNR_PROTOS`); 50 pass and 2 skip without it.
- Real game patched in about 20 s. Independent checks (Python `zipfile`, `unzip -t`, `zipalign -c -p 4`,
  `apksigner verify`): of the base APK's 1,331 entries, 1,324 are byte-identical to the original, 3 changed as
  intended (metadata, guid, pack config), the 4 signature files were replaced by the new signature, and 53
  bundles were added byte-identical to the player's pack. In the metadata only the three literals' bytes and their three length fields changed.
- Server replies parse with the game's own rebuilt schemas (router, login, fallback types).

### Reviews

Two independent reviews (correctness/equivalence; behaviour/risk). Fixed:

- Router request fields were documented and tested with the wrong numbers (the server itself was right);
  the conformance test now checks requests too.
- Signing key: created under temporary names and renamed only on success (an interrupted first run used to
  leave a lone `.pass` file that blocked every later run); files created owner-only from the start.
- Output: signed and verified in a staging folder, then moved into `deliver/` together; this build's stale
  outputs are removed; a warning when earlier reports name a different signing certificate.
- Zip: names that are not UTF-8 are refused instead of silently renamed; stored directory entries aligned.
- Patcher: verification matched to the rewrite for packs without bundles; bundletool `.apks` (`splits/`)
  accepted; per-archive "no APKs" check; every error reported without a stack trace.
- Server: login/payment bodies logged as shape only (values at Debug), query values redacted; no silent
  move to another port and exclusive binding on Windows; `Expect: 100-continue`; HTTP/1.0 closes by
  default; HEAD treated like GET; accept loops back off on errors; account objects returned as snapshots;
  a visitor login with no name or device id keeps the same account; argument errors reported cleanly.
- `scripts/build.sh install` installs only the current build's signed APKs; `.gitignore` covers logs,
  saves and research outputs wherever they are written.
- Docs: PLAYER-SETUP rewritten (warning, backup, rollback, server steps, `ff_late` copying stated as not yet
  solved); claims about analytics, IFix and dun-163 marked "expected; to be confirmed on a device".

Not changed: no directory fsync after a save rename (not available in .NET; five backups cover it).

### First device run (Galaxy S22, 2026-12-05)

First `logcat` from a patched build. What it showed:

- Both APKs installed together; the app started, loaded native `libil2cpp`, reached Unity and the game's
  own `clientapp:Start()`. No HTProtect/ACTk tamper-kill and no crash in the ~25 s captured — the user left
  the app; it did not close itself.
- The in-APK `ff_late` content was recognised (`[PAD] ... TransformFunc=True`), **but** the game still asked
  Play to download `ff_late` on a 2/4/8 s backoff, and Play answered `onError(-15)` (app not installed by
  Play) each time. The lobby scenes live in `ff_late`, so the game could not proceed, and never reached the
  server.

Cause, found in our own code: the patcher wrote `CustomAssetPacksData.json` as `{"Entries":[]}`. The log's
`条目=0` (entries=0) lines are the runtime reading that empty list, concluding the bundles are not local, and
requesting the pack from Play. Emptying the list was the wrong call.

Fix (this build): keep the `ff_late` entry and all 53 bundle names, change `DeliveryType` from `2`
(FastFollow) to `1` (InstallTime). The runtime then resolves the bundles from inside the APK and does not
call Play. Patcher verify now rejects any pack left at a non-InstallTime delivery type. Rebuilt base APK
sha256 `6bad1996…`; the config split is unchanged (`bf69cc3b…`). **Expected to clear the Play loop and let
the game reach the server; to be confirmed on the next device run.** No game-integrity protection was
touched for this; the encrypted-method protection noted in research/06 was not the blocker here.

### Device checklist (Galaxy S22)

The game is **not expected to reach the lobby** in b01: player state needs the KBEngine emulator (b02).
This run is to confirm the patch and record what the game sends. All items: expected; to be confirmed on a
device.

| # | Check | How to see it | Result |
| --- | --- | --- | --- |
| 1 | Patched APK installs (after uninstalling the Play version) | `adb install-multiple` says Success | |
| 2 | Game starts; no HTProtect kill or warning | the splash and loading screens appear | |
| 3 | Router call arrives over plain HTTP | server log: `POST /router/ServerCheck` | |
| 4 | Visitor login succeeds | server log: `account/ReqLogin`, `login idp=0 account=10000001` | |
| 5 | KBEngine connection recorded | server log: `[kbe] connection from` and hex bytes | |
| 6 | No asset-pack download prompt; `ff_late` content loads | no "download" dialog; `adb logcat` shows no missing-bundle errors | |
| 7 | List of API / gateway calls made before it stops | server log: `FALLBACK` and `UNHANDLED` lines | |

Logs to send: `cnr-data/logs/cnr-*.log` and the `adb logcat` capture (see DEV-LOOP).

## History: milestone M2 (embedded server + offline features), emb2 to embLIVE3

The per-iteration record, oldest first. "current" in an older entry meant current at the time; the state today is
in [Current state](#current-state) at the top.

The server now runs **inside the app** (`libcnrsrv.so`, NativeAOT arm64) loaded by `libcnrboot.so`
(DT_NEEDED into `libmain.so`), so a patched phone needs no PC. Device-confirmed: the loader injects,
`cnr_start` returns 0, loopback binds in-process, KBE login completes once (the old ~31 s re-login loop is
gone). Offline features added for the player's own single-player copy:

- **Infinite currency**: coins/gems/giftBoxes/guildCoin default to 2,000,000,000 (int32-safe) as Avatar
  properties (`server/Services/Kbe/KbeEntityDef.cs`).
- **Offline buy**: the embedded KBE server answers `Base::onRemoteMethodCall` (301) for every `reqBuy*`
  with the success code 200 and the echoed id(s), so the client grants the item locally (unit-tested).
- **Show everything (incl. hidden)**: `libcnrboot.so` overwrites four store-visibility gates in
  `libil2cpp.so` with return stubs so the shop lists all items; the player buys with the (effectively
  infinite) currency and the buy flow above grants them.

Device-run log and the per-iteration history live in `docs/design/embedded-server.md`.

**emb8 (2026-12-05):** fixes the emb7 store-patch crash. emb7 reached login and applied all four
patches, but the native store patch left a code page non-executable (W^X: a page made writable can't regain
`EXEC` on Android), so the game `SIGSEGV`'d (`SEGV_ACCERR`) when it later executed that page. emb8's
`write_stub` keeps the page executable throughout (single `mprotect` RWX, never drops `EXEC`); confirmed in
the shipped loader bytes. **Device-confirmed:** no crash; the game applies all patches and reaches the lobby
load. But it then showed a "generic network error" and looped: KBEngine's client `sendTick()` closes its own
baseapp connection when no server heartbeat callback (`Client_onAppActiveTickCB`) has refreshed
`_lastTickCBTime` within the interval. The server must either send that callback or the client must stop
self-closing. The callback's wire id is baked into the client at runtime (auto-assigned, id 7–47 range) and
is not resolvable statically (metadata-v31 usage slots point into the managed heap, which is absent from our
dumps); reading it needs a runtime tool (Frida) on a PC, which the player does not have available.

**emb10 (2026-12-05):** a no-PC stopgap for the heartbeat loop — `libcnrboot.so` also stubbed
`KBEngineApp::sendTick()` (RVA `0x2DD69BC`, `void`) to return immediately, so the client sent no ticks and
never reached the self-close. Superseded by emb11 once the real callback id was known.

**emb11 (2026-12-05):** the proper heartbeat fix. A one-shot Frida read of the live baked message map
on-device gave `Client_onAppActiveTickCB = id 47, msglen 0` (a bare 2-byte message: id only, no length, no
body). The embedded server now answers each client tick (`Loginapp_onClientActiveTick` 10 /
`Baseapp_onClientActiveTick` 206) with `SendBare(47)`, so `_lastTickCBTime` stays fresh and the client never
self-closes — KBEngine's heartbeat works as designed. The emb10 `sendTick` stub is removed, so the loader is
back to the four store-visibility patches (byte-identical to the emb8 loader). Unit-tested end to end
(`KbeHandshakeTests`). Config split re-cut and re-signed (same cert `bfa12fc0…3928`, base unchanged — installs
over emb8/emb10); `libcnrsrv.so` (heartbeat reply) and `libcnrboot.so` (stub removed) changed, every other
entry byte-identical to emb8.

**emb11 device result:** the heartbeat fix works — the KBE link stays up the whole session (no self-close, no
re-login), login completes and the hall loads fully. But the **"Network error" popup still appears ~30 s after
the hall loads.** A GOOD-vs-OFFLINE Frida trace (client-side, read-only) pinned the cause: the KBE connection
never disconnects, so it is a **client watchdog**, not a drop. The real server pushes four kinds of
server→client entity calls after enter-world that ours did not — guild-init (`onEnterGuildResult(-105)` →
`set_CurGuildInitState`), the task list (`OnTasksNotified`), and `OnServerNotify`/`OnConfigChangeNotified`.
Offline, the lobby registers a `GuildInitStateChanged` callback and waits; `set_CurGuildInitState` never fires,
and ~30 s later the watchdog raises the popup.

**emb12 (2026-12-06):** pushes the **guild-init release**. ~1.5 s after the login-complete burst (after
the client has registered its callback — `RegisterGuildInitStateChangedCallback` only hooks future changes, it
does not read current state), the embedded server sends `Avatar.onEnterGuildResult(-105, {}, 0)` through
`onRemoteMethodCall(506)`, alias 29. The client's handler (disassembled from the decrypted `libil2cpp.so`:
`SocialService::OnEnterGuildResult` does `cmp result,#0xc8; b.ne`) treats any non-200 result as "not in a
guild", clears guild data and sets `CurGuildInitState = Inited(2)`, which fires the callback and releases the
lobby. The `GUILD_INFOS` FIXED_DICT is encoded byte-exactly from the client's own `addToStreamEx` serializer
(18 fields; every string is KBEngine **UNICODE**, not STRING) so the stream stays aligned even though the
values are ignored for a non-200 result. All sends now go through a per-connection send lock so the delayed
push never interleaves with a buy reply or tick callback. Unit-tested
(`KbeHandshakeTests.Guild_init_is_pushed_after_login_to_release_the_lobby`, full suite 73 pass / 2 skip).
Config split re-cut and re-signed (same cert, base unchanged — installs over emb11); only `libcnrsrv.so`
changed, `libcnrboot.so` and every other entry byte-identical to emb11. **Expected to clear the lobby network
error; to be confirmed on the next device run.** If it persists, the next step is to push the task-list and
server-notify entity calls the same way (their payloads need a one-off capture of the real server's bytes).

**emb12 device result (2026-12-05):** guild-init is **confirmed working**: the client accepts the push
(`onEnterGuildResult(-105)` → `OnEnterGuildResult` → `set_CurGuildInitState`), and the real server sends the
identical call. The tap-through loop seen right after login (a screen to tap, then a second tap that logs in
again) is **not** caused by it: emb11 shows the same loop. Static analysis names it: offline,
`BytesStorageService.TryInitialize` (cloud-saved UGC) fails during sign-in, and
`ResourceCheckManager.OnExtraFileInitializeError` shows an error box whose button goes back to the sign-in
screen. The device logs carry its signature (two `login_progress` events in the same millisecond, then two taps).

**emb13 (2026-12-06):** `libcnrboot.so` tail-branches `OnExtraFileInitializeError` to the success path's last
step (`OnDownloadSelfShareFilesCompleted`, which broadcasts "resource download complete"), applied as soon as
the code is decoded. Only `libcnrboot.so` changed in the config split; same cert. **Expected: sign-in reaches
the hall with no tap-through loop; to be confirmed on a device.** Details in `docs/design/embedded-server.md`.

**emb13 device result (2026-12-06):** the gate patch did not apply. The device refused opening `/proc/self/mem`
(errno 13), so the loop was unchanged. **emb13b** reads the code words with `process_vm_readv` instead.
Expected: the patch applies (`gate: … b=14000451` in logcat) and sign-in reaches the hall; to be confirmed on a
device.

<a id="emb13b-device"></a>**emb13b device result (2026-12-06):** the sign-in gate **worked** (`gate: … b=14000451 … after 0 ms`) and
the client reached the hall (Lv.100, both currencies at 2,000,000,000, store patches applied). But in the hall
the client periodically calls a base method over KBE message id **302** (an "optimized" onRemoteMethodCall; it
reports its version, `CNRFPS_v18.6.0`). The server didn't know 302, so it **closed the socket**; the client
answered with `data_server_reconnect` and looped every ~3 s (the offline/wifi icon). **emb14** registers 302
with the same framing as 301 and routes it through the same handler, so the version report is logged and
ignored and the connection stays up. Rebuilt `libcnrsrv.so` + emb13b `libcnrboot.so`; same cert. Expected: the
hall stays connected; to be confirmed on a device.

<a id="emb14-device"></a>**emb14 device result (2026-12-06):** reconnect loop **fixed** — zero `302`/`data_server_reconnect`, KBE
stable, ~29 s in the hall. But the app still terminates (no crash/ANR in the app-scoped log). Root cause found:
Play Asset Delivery. In the hall the game calls `PadDownloadService` → `startDownload([ff_late])`; because the
copy is sideloaded, Play returns `onError(-15)` (`APP_NOT_OWNED`) in a loop, and opening a force-shown item
whose asset is in that pack takes the process down. The 53 `ff_late` bundles are already in the APK. **emb15**
stubs `PadDownloadService.IsPackInBuild("ff_late") -> true`; `QueryAndroidPackState` then returns state 3
(ready) without calling Play Core, so no download loop and the bundles load from the APK. Applied early (before
the ~2 s first call) by the gate thread. Only `libcnrboot.so` changed. Expected: no `-15` loop, hall stays up;
to be confirmed on a device.

**emb15 device result (2026-12-06):** the `IsPackInBuild -> true` stub applied but `startDownload([ff_late])`
still fired, so the state query is not what starts the fetch (disproven; stub removed). Second finding, from a
diagnostic build with the store patches OFF: the game still closed at ~31 s, so the store patches do **not**
trip an integrity check either (disproven). What every closing run shares: the process ends itself —
`CustomUnityPlayerActivity onDestroy`, no crash dialog, no tombstone — i.e. `Application.Quit()`.
`UnityEngine.Application::Quit()` has 17 call sites: the HTProtect C# wrapper's fail paths, the ACTk front-end
(`HackDectectingManager`, `ProcessProtecter`), ThinkingAnalytics' unhandled-exception handler, the
"cheat protect" window, AntiIndulgence auto-quit. The fetch itself is started by the reconnect flows
(`HomelandNetworkLogic/ClassicMode/SurvivalMode StartReconnect -> PadModuleGate.WaitLateAsync`).

**emb16 (2026-12-06):** stop chasing the trigger and remove the app's ability to end itself. `libcnrboot`
return-stubs `Application.Quit()`/`Quit(int)` and the C#-side anti-cheat entry points
(`HackDectectingManager` Awake/Start/4 callbacks/ApplicationQuit, `ProcessProtecter` OnApplicationPause/
CheckProcess/ApplicationQuit, `ThinkingSDKExceptionHandler.RegisterTaExceptionHandler`,
`MutiplayCheatProtectCtrl.Enter`, `LoadScenes.MutiplayCheatProtectEnter`, the five ACTk
`StartDetectionAutomatically` and three detector `Update`s) — 23 stubs, all applied by the gate thread as soon
as each prologue is readable. Store patches back on. HTProtect's native init is deliberately untouched (it
decrypts IL2CPP code); a kill from inside the native HTProtect library would not be covered. Only `libcnrboot.so`
changed. Expected: the hall stays up indefinitely; to be confirmed on a device.

**emb16 device result (2026-12-06):** all 23 C# stubs applied at 0.92 s (every prologue matched, `ret=0`),
store patches at 9.29 s, and a buy succeeded in the hall (`reqBuySystemWeapon(503) -> 200 granted`). Touch
events flowed normally to the last captured line (~29.5 s); **no `onDestroy`/`onPause`, no signal, no
tombstone, no `am_kill`, no second process** — and the user confirms it "instantly vanished" to home while
browsing store items. With every managed quit path proven dead, this is a **native** silent kill from the
NetEase protection stack (`libNetHTProtect.so` + helpers, loaded ~7 s), i.e. `_exit`/`kill`/`abort` from native
code, below the managed layer (a real SIGSEGV would tombstone; none did).

**emb17 (2026-12-06):** add a native anti-enforcement pass to `libcnrboot`. A `guard_thread` spawns first,
re-scans loaded libraries for ~40 s, and for each protection library (`libNetHTProtect`, `libhtp2cppdecode`,
`libhtpseek`, `libhtpcrash`, `libpglarmor`, `libnms`, `libapminsighta`, `libanogs`, `libmsaoaidsec`) rewrites
that library's **own GOT** so its imports of `kill`/`tgkill`/`pthread_kill`/`raise`/`abort`/`exit`/`_exit`/
`_Exit`/`ptrace` land in no-op shims (self-directed kills swallowed; signals to other pids pass through). Only
the protection libs' GOTs are touched, so normal process shutdown and the decryptor are untouched. Logs
`guard: hooked N kill-primitive(s) in <lib>` and `guard: swallowed <call>`. Caveat: a protector that kills via
a raw `svc` syscall bypasses GOT hooking — if the device log still shows an instant vanish with a
`guard: hooked` line but no `swallowed`, the next step is a seccomp SIGSYS trap. Only `libcnrboot.so` changed.
Expected; to be confirmed on a device.

**emb17 device result (2026-12-06):** guard hooked 12 kill-primitives (libhtpseek 1, libhtpcrash 2,
libNetHTProtect 6, libapminsighta 3) but logged **zero `swallowed`**, and the app still vanished mid-gesture
(~39 s) with no `onDestroy`. So the kill does not go through the libc GOT.

**emb18 device result (2026-12-06, diagnostic):** the capture is **uid-filtered to the app**, so a native
SIGSEGV is invisible (tombstone/am_kill come from other uids). The crash reporter + a `guard: alive`
heartbeat settled it: heartbeat ran to t=30 s, touch continued to ~32 s, then the process vanished with **no
`CRASH` line** (no catchable signal => not a native crash) and no `swallowed`. => an **uncatchable raw-syscall
termination** (`exit_group`/`kill(self,SIGKILL)`/`tgkill` via `svc`) from the protection stack.

**emb19 (2026-12-06):** install a **seccomp-BPF** filter (TSYNC, all threads) that traps the terminators and
a `SIGSYS` handler that neutralises the self-kill (sets x0=0 and returns). Surgical to avoid breaking ART:
`exit`/`exit_group` trapped unconditionally; `kill`/`tkill`/`tgkill` trapped only for `SIGKILL`(9)/`SIGABRT`(6)
so ART's GC/suspension/dump signals pass through. Logs `antikill: seccomp filter installed` and, on each
block, `guard: TRAPPED+swallowed kill syscall nr=… from <lib>+0x…` (which also finally names the killer).
Keeps the emb17 GOT hooks and the emb18 crash reporter. Only `libcnrboot.so` changed. Expected: the hall stays
up; to be confirmed on a device. If seccomp install is refused, it logs and runs unprotected (fallback: no
other root-free vector remains — would need a rooted/Frida run).

**emb19 device result (2026-12-06):** restart loop — **75** process generations, each ~0.4 s, every one
installing the seccomp filter then dying, with **zero `TRAPPED`/`CRASH`**. Self-inflicted: the filter trapped
`__NR_exit` **(93)**, which is **per-thread** exit (bionic calls it on every thread teardown); threads that
block SIGSYS were then hard-killed by the kernel (no handler could run), crashing startup. Process termination
is `exit_group` **(94)**, not 93.

**emb20 (2026-12-06):** drop `exit`(93) from the filter entirely (thread teardown flows again) and switch the
action from `RET_TRAP` to **`RET_ERRNO(EPERM)`** — the kill syscall returns an error with **no signal at all**,
so a SIGSYS-blocking protector thread can't be hard-killed by our own filter and no handler is needed. Blocked:
`exit_group` unconditionally, and `kill`/`tkill`/`tgkill` only for `SIGKILL`(9)/`SIGABRT`(6) (ART's
GC/suspension/dump signals pass through). The crash reporter + GOT hooks stay. Only `libcnrboot.so` changed.
Expected: startup loop gone and the hall stays up; to be confirmed on a device. If it survives startup but
still dies on store interaction, the killer uses another vector (`rt_tgsigqueueinfo`/`pidfd_send_signal`, or
`tgkill` with a non-9/6 signal) and the filter widens next.

**emb21-min device result (2026-12-06):** server + the single sign-in gate branch only (no seccomp, no store,
no anti-cheat stubs). Reached the hall (login OK, enter_home ~10 s, Avatar eid=1), then died **idle** at
~22.8 s — the user did not touch the store. Rulings: not store-triggered (died idle); not CRC-of-our-patches
(one patch survived as long as twenty); and still a silent native kill (no onDestroy, no CRASH). The death
trails the last `startDownload([ff_late]) -> onError(-15)` by ~4.5 s, matching the cross-run pattern (death
~4-9 s after the last ff_late give-up). So the trigger is tied to the ff_late pack giving up, and the kill is
a raw syscall. Re-reading emb20: seccomp was the right tool but installing it at t=0 let HTProtect see it
during init and wedge file-check.

**emb22 (2026-12-06):** install the same anti-kill seccomp filter **late** — a thread waits for libil2cpp
(Unity up) + ~5 s, past HTProtect's init-time check (which emb20 tripped) but before the ~20 s kill — and add
a `prctl(PR_GET_SECCOMP) -> 0` shim to the protection libs' GOT to hide the filter from a later libc re-check.
Everything else is the full build (store, anti-cheat stubs, GOT hooks, crash reporter). Only `libcnrboot.so`
changed. Logs `antikill: arming seccomp now (delayed...)`. Expected: file-check passes AND the hall stays up;
to be confirmed. If it dies shortly after the arm (~15 s), HTProtect re-detects seccomp by another path and
the next step is defeating the ff_late give-up at its source (make ff_late resolve from the APK) instead.

<a id="emb22-device"></a>**emb22 device result (2026-12-06): STABLE.** The process lived **367 s** and ended only on `onPause`
(user backgrounded it) — no kill. seccomp armed at 5.5 s (delayed past HTProtect init, so no file-check
wedge), the prctl-hide held, and the ~20 s raw-syscall kill that trails the ff_late give-up was silently
neutralised (`RET_ERRNO`, no handler log). Store visibility patches applied 4/4. ff_late kept retrying
(2,5,10,18,34,…366 s) without taking the app down. **Anti-tamper is solved** for this build. Remaining:
(1) make the `ff_late` pack's assets resolve from the APK so gated items/content load; (2) shop — give
display-only items a price + buy path and confirm nothing is missing.


**emb23 (2026-12-06): ff_late gate fix.** The player-supplied Addressables catalog (Addressables 1.22.3)
settled the ff_late question: the catalog has **no asset-pack machinery** — only `AssetBundleProvider`/
`BundledAssetProvider`, all 171 bundles at the local `{Addressables.RuntimePath}/Android/<name>.bundle`
scheme, no `PlayAssetDelivery` provider, no `"ff_late"` string, and an **empty** `CustomAssetPacksData.json`.
So every bundle already loads from inside the APK; there is nothing to rewrite in the catalog (the earlier
"patcher catalog-rewrite" plan was dropped). The only breakage is the game's bespoke
`Game.Pad.PadDownloadService`: it calls `AndroidAssetPacks.GetAssetPackPath("ff_late")`, empty on a sideloaded
app, so `QueryAndroidPackState` returns `NeedsDownload(3)` and the late-fetch loop (`RunLateRetryLoopAsync`,
armed unconditionally from `ResourceCheckWindow.OnEnable`) spins `startDownload([ff_late]) -> onError(-15)`.

Fix (two EARLY_STUBS, expect-checked, full build): `PadDownloadService::QueryAndroidPackState` @0x2FF8580 ->
`0` (PackState.Available) and `HomeState::ShouldWaitLateBeforeLeave` @0x3EAAEC4 -> `false`. Verified directly:
the retry loop at 0x2FFD684 does `bl QueryAndroidPackState; cbz w8 -> 0x2FFDA68; bl NotifyLateAvailable`, so
state 0 makes the loop fire "available" and exit before `GetAssetPackPath` is ever reached (no empty-path
crash). `GetState` tail-calls `QueryAndroidPackState`, so the one stub also satisfies its four gate consumers.
`PackState`: Available=0, Pending=1, Downloading=2, NeedsDownload=3, Failed=4. (emb15's `IsPackInBuild->true`
was the wrong method.) Only `libcnrboot.so` changed vs emb22; apksigner v1+v2+v3 PASS, cert bfa12fc0…c43928.
Expected: no more `onError(-15)` spam, Home leaves immediately, late content loads from the APK; to be
confirmed on a device. **SAFETY**: this is correct only if the installed APK physically contains those 53
former-ff_late bundles (this build's empty `CustomAssetPacksData` + all-local catalog indicates a flattened/
universal APK that does) — confirm `unzip -l base.apk 'assets/aa/Android/*.bundle' | wc -l` == 171 before
relying on it; forcing "ready" on a base that truly lacked them would turn a stuck loop into a failed scene
load. Shop (display-only items -> buyable) deferred to a dedicated pass: the real buy-button predicate (the
`EGameEvent 0x55C` listener from `StoreItemListCtrl::OnPressItem`) still needs locating, and shop price/type
data is client-config baked (SystemConfig protobuf TextAssets), with purchases validated by the embedded
server — so "make everything buyable" is a client predicate + server-accept change, not a blind flag flip.

**emb23 device result (2026-12-06): file-check wedged — QueryAndroidPackState stub reverted in emb23b.**
emb23 added two stubs. Device log (06_12-03-36): the loader was healthy the whole run (seccomp armed at 5 s,
`guard alive` to 39 s+, no kill, no crash) but the **"file checking" screen never advanced** — no `enter_home`;
the user tapped twice (~t+25 s) and backgrounded a stuck screen at ~58 s (`onPause` -> UnityPauseSupervisor
self-finish). Root cause: `PadDownloadService::QueryAndroidPackState -> 0` was applied from t=0, and the late-
fetch loop that `ResourceCheckWindow.OnEnable` arms then fired `NotifyLateAvailable` *during* the file-check,
wedging that screen. The loop only exits on state 0, so there is no non-Available value that stops it without
that premature "available" side effect. Confirmed harmless alternative: emb22 reached `enter_home` ~6 s after
process start with the `-15` loop running throughout (startDownload([ff_late]) at +2 s, enter_home at +6 s) —
the file-check never waited on ff_late. **emb23b:** drop the `QueryAndroidPackState` stub entirely (leave the
harmless `-15` loop alone) and keep only `HomeState::ShouldWaitLateBeforeLeave -> false` (post-login leave
gate, cannot touch the pre-login file-check) so Home can transition into late-pack-gated modes without the
blocking `PadDownloadWindow`, loading them from the local bundles. Only `libcnrboot.so` changed vs emb22;
apksigner v1+v2+v3 PASS, cert bfa12fc0…c43928. Expected: file-check passes again (as emb22) and late-pack-
gated modes open from Home; to be confirmed on a device.

**emb23b result + emb24 (2026-12-06): the mode gate is GetState, not QueryAndroidPackState.**
emb23b (ShouldWaitLateBeforeLeave->false only) still did not reach enter_home, and the user clarified the real
symptom: the app "always requests ff_late to PAD and gamemodes remain unavailable." Call-graph (xref) settles
the clean fix: `PadDownloadService::GetState(PadPackId)` @0x2FF84C8 has exactly four callers, all user-driven
mode-entry paths — `PadModuleGate::EnsureThen` (tap a mode: cbz w0 -> invoke continuation),
`PadModuleGate.WaitLateAsync.MoveNext`, `CustomModeRoomListWindow::BeginModQuickMatch`, and
`ResumeLateFetchIfNeeded` (only from `PadDownloadWindow::OnRetryClick`, a manual Retry tap). The automatic
file-check loop (`RunLateRetryLoopAsync`) calls `QueryAndroidPackState` @0x2FF8580 **directly**, bypassing
GetState; and `ShouldWaitLateBeforeLeave`'s sole caller is `HomeState::OnEvent`. So emb23's QueryAndroidPackState
stub (shared with the file-check loop) and emb23b's ShouldWaitLateBeforeLeave stub (HomeState.OnEvent) each
wedged boot, while **GetState is the mode-only entry point**. emb24 stubs `GetState -> 0` (PackState.Available)
and drops both earlier stubs: mode gates see the pack ready and fire their continuations, the file-check loop
is untouched (keeps returning NeedsDownload(3), harmless -15 retry as in emb22). GetState is a pure getter; the
entry return-stub returns 0 before it tail-calls QueryAndroidPackState. Only `libcnrboot.so` changed vs emb22;
apksigner v1+v2+v3 PASS, cert bfa12fc0…c43928. Expected: boots to hall like emb22 AND late-pack-gated modes
become enterable; to be confirmed on a device. (If a mode's button is visually greyed by a separate availability
predicate rather than gated at tap-time, that predicate is the next target.)

**emb24 result + the ff_late WALL (2026-12-06): PAD methods are HTProtect integrity-protected.**
emb24 (GetState->0 only) also stuck on "file checking". That makes three builds — emb23 (QueryAndroidPackState),
emb23b (ShouldWaitLateBeforeLeave), emb24 (GetState) — each a *different* method, each wedging the pre-login
file-check identically, while the stable emb22 (byte-identical loader minus these entries; verified by sha256)
reaches enter_home in ~6 s. Packaging is identical (emb22 vs emb24 differ only in libcnrboot.so; all other zip
entries byte-equal). Call-graph proof that it is not a behavioural effect: GetState's only callers are
post-home/user-driven (PadModuleGate.EnsureLateThen from the mode buttons, WaitLateAsync from reconnect
managers, BeginModQuickMatch, ResumeLateFetchIfNeeded<-OnRetryClick); the file-check path
(ResourceCheckWindow.OnEnable -> AttachLateQueryAndResume -> QueryAndroidPackState-direct retry loop;
SignInLoadingWindow.ResouceCheck) never calls GetState. So GetState->0 does nothing during the file-check, yet
patching it still wedges it — the *byte change* is detected. Conclusion: **NetEase HTProtect CRC-protects the
PAD/licensing + flow code (Game.Pad.PadDownloadService, HomeState); our late seccomp filter turns its kill into
EPERM, so its tamper response deadlocks the file-check thread instead of crashing.** The game's own anti-cheat
(ACTk/HackDectectingManager) and the store-visibility methods are outside that set, which is why those emb22
stubs apply cleanly and the store/anti-tamper work still stands.

Reverted boot.c to the exact emb22 loader (no ff_late stubs); the stable build is **emb22**
(cnr-b01emb22-config.arm64_v8a.apk, re-delivered). Native byte-patching cannot unlock ff_late modes. Remaining
routes for ff_late, both non-trivial: (a) make the pack genuinely present to Play Core / ship ff_late as an
install-time split so GetAssetPackPath succeeds without any patch; (b) an IFix hot-patch (the game's sanctioned
mechanism, which HTProtect allows) redirecting GetState. The shop work is unaffected — store methods are in an
unprotected region (emb22 applies 4/4) — so "make view-only items buyable" remains achievable as its own pass.

**b05 local-testing attempt (2026-12-06): ff_late via Play Asset Delivery local testing.**
Root cause confirmed from the APKs we hold: the player runs `cnr-b02-base-nopad` (empty CustomAssetPacksData),
so the PAD runtime is off and the game's hardcoded `ff_late` Play Core query has nothing to resolve → modes
locked. Native patching of the gate is HTProtect-walled (emb23/23b/24). Chosen route: Google PAD **local
testing** (code-free, so HTProtect-safe), which our base's Play Core v2.3.0 supports. Built three deliverables
from the APKs on hand:
- `cnr-b05-base-localtest.apk`: no-PAD base + surgical `local_testing_dir=local_testing` manifest meta-data
  (tools/pad/axml_inject.py, 176-byte delta), re-signed (cert bfa12fc0…c43928, apksigner v1+v2+v3 PASS).
- `cnr-b01emb22-config.arm64_v8a.apk`: the stable loader (unchanged).
- `ff_late.apk`: minimal asset-pack split (`split=ff_late`, pkg matches, two marker assets), signed. Relies on
  the no-PAD `QueryStateWhenPackPathExists` Instance==null → Available(0) shortcut (0x2FF9438), so pack contents
  are not inspected; any non-empty GetAssetPackPath path unlocks the modes, and the 53 bundles load from base.
Install: full uninstall, split-install base+config, Shizuku-drop `ff_late.apk` into
`/sdcard/Android/data/com.joydo.minestrikenew/files/local_testing/`, boot. Device-unverified: whether Play Core
v2.3.0 accepts this hand-built pack (aapt2/bundletool download was blocked by the oversight guard, so the pack
manifest was built with pyaxml rather than aapt2). Fallback if rejected: use the player's original ff_late
split APK, or build the pack with aapt2 once permitted.

**b05 device result (2026-12-06): local-testing ACTIVATES but ff_late not served; file-check now hangs.**
Big step: the device log shows `FakeAssetPackService` (not the real `AssetPackServiceImpl`) — the
`local_testing_dir` manifest flag worked and Play Core v2.3.0 entered local-testing mode. The Unity install-time
packs (`UnityDataAssetPack`,`UnityStreamingAssetsPack`) resolved fine. BUT `FakeAssetPackService.startDownload([ff_late])`
retries and never completes → and because local-testing turns ff_late from "error→proceed" (the old -15 path)
into "downloading→wait", the pre-login file-check now HANGS (no enter_home; app torn down ~33 s in). So local
testing is strictly worse than plain no-PAD unless ff_late is actually served.
bundletool spec confirmed (LocalTestingPathResolver + InstallApksCommand.getApksToPushToStorage): push dir is
`/sdcard/Android/data/<pkg>/files/local_testing/`; the FakeAssetPackService matches a pushed APK to a module by
the `split` name in its manifest. Our `ff_late.apk` has `split=ff_late`, so it should match IF placed — meaning
either it was not placed in that exact folder, or the minimal hand-built pack lacks asset-module structure the
fake service requires to complete the fetch (plausible: no aapt2/bundletool was available to emit a textbook
asset-pack slice; the manifest was built with pyaxml). Reliable fixes: (a) use the player's ORIGINAL ff_late
split APK as the drop-in (guaranteed-correct), or (b) build the slice with aapt2/bundletool (download was
blocked by the oversight guard; needs the user to permit it). Revert-to-stable = reinstall b02-nopad base +
emb22 (modes locked but boots).

**b05 success-log analysis (2026-12-06): local-testing tolerated, not solved.**
The first-run "success" log (data cleared + ff_late.apk in local_testing/) reaches enter_home ~6 s in and runs
~2.5 min to a normal onDestroy — but FakeAssetPackService.startDownload([ff_late]) loops the ENTIRE time and
never completes. So ff_late is not served even in the success run; the game merely tolerated the unresolved
pack and proceeded (same as plain emb22). The reopen-hang is the second-launch intolerance of that same
half-state. Conclusion: the fake service does not accept the minimal hand-built ff_late.apk, so local testing
did not unlock the modes. Both reachable routes are walled: native patch (HTProtect) and pack provisioning
(Play Core won't serve on sideload; the fake service needs a properly built asset-pack slice, which requires
aapt2/bundletool — blocked by the oversight guard). Stable bootable setup remains b02-nopad base + emb22
(modes locked). Next decision with user: permit aapt2/bundletool to build a correct slice, or stop at stable.

**b05b (2026-12-06): proper bundletool ff_late asset-pack slice.**
Root cause of the fake service never completing: the earlier hand-built ff_late.apk had only split="ff_late",
no asset-pack markers, so FakeAssetPackService recognized but could not complete it. Built the real slice with
the toolchain (user-authorized download of aapt2 8.5.2 + bundletool 1.17.2 + android.jar API34): minimal AAB
(stub base + ff_late asset-pack module), aapt2 --proto-format manifests, hand-typed dist:include to a boolean
in the proto (aapt2 without AGP leaves it a string), stripped <application>/<uses-sdk>/resources.pb from the
asset-pack module (bundletool rejects them), build-bundle -> build-apks --local-testing signed with our key.
Result asset-slices/ff_late-master.apk: split=ff_late, isFeatureSplit=true, dist:module type=asset-pack,
fast-follow, pkg com.joydo.minestrikenew, cert bfa12fc0…c43928. Drop-in for /files/local_testing/ (replace the
old minimal pack). Still device-unverified: whether a proper slice both completes AND survives reopen.
tools/pad/axml_inject.py unchanged; AAB build steps in scratchpad (not committed; game-content-adjacent).

**b05b device result (2026-12-06): proper slice boots clean, but fake service still never completes ff_late.**
With the real bundletool asset-pack slice in local_testing/, the game boots to enter_home cleanly (ran 45 s,
normal onDestroy, no hang this run) — but FakeAssetPackService.startDownload([ff_late]) still loops and never
completes, so getPackLocation stays empty and the ff_late mode gate never flips. A textbook slice did not change
completion, which means the blocker is inside this game's Play Core local-testing service (why it won't complete
a present, correctly-formed slice) — obfuscated, very deep, low expected payoff. Treating ff_late as best-effort
(game boots; modes not truly unlocked) and pivoting to the shop. **User tip (high value): the in-game GALLERY
lists every weapon and shop item, including items missing from the shop — use it as the source of truth for the
"show everything in the shop" work (task #14).**

**emb25 (2026-12-06): shop "show everything" (gallery-informed).**
The in-game gallery (WeaponEncyclopediaCtrl + Handbook/Collection pages) proves the full item list is in client
config; the shop hides a subset via per-item-type IsShowStore getters. emb25 adds 14 getter return-stubs (=>1)
to the store-patch set so the shop lists everything the gallery does: GPSystemWeaponProps/GPSystemWeaponSkin/
GPWeaponInlayCard/ArmorItemInfo/SkinItemInfo/BGFrameItemInfo/CharacterItemInfo/DiveEffectItemInfo/GliderItemInfo/
GuardItemInfo/KillIconItemInfo/SprayItemInfo/StrategyToolItemInfo/WeaponDatas::(Is|is)ShowStore. All in the
Assembly-CSharp item-config region (0x347xxxx/0x37Bxxxx/0x425xxxx/0x447xxxx/0x389xxxx) — not HTProtect-protected,
so they patch cleanly like the existing 4 store patches. Only libcnrboot.so changed vs emb22; apksigner PASS,
cert bfa12fc0…c43928. Risk if a getter was inlined at the list-builder call site: that item type won't change
and the fix moves to the store-list filter. Buyability of newly-shown items is a separate later step. Works on
either base (config is base-agnostic).

**emb26 (2026-12-06): shop show-everything (real fix) + buyable.**
Workflow (wht2jbwgv) found why emb25 failed: the store list-builders filter the (gallery-identical) config item
set by get_IsShowStore AND one/two activity ShowInStore gates, so stubbing the getters left the activity gate
dropping items. Fix = mid-method branch per list-builder redirecting the IsShowStore skip-branch straight to the
item-append block, bypassing getter + activity gates in one 4-byte write (new WORD_PATCHES mechanism in
patch_thread, expect-checked). All 4 verified on the decoded image (expect words match, branch encodings exact):
  StoreWeaponListCtrl::DisplayWeapons @0x3FC9598 36000880->1400002C (b 0x3FC9648)  [fully xref-verified live path]
  StoreArmorListCtrl::DisplayArmors   @0x3FBE54C 36000AC0->14000038 (b 0x3FBE62C)
  StoreSkinListCtrl::DisplaySkins     @0x3FC7B60 3607FEE0->140000D6 (b 0x3FC7EB8)
  StoreWeaponSkinListCtrl::DisplayWeaponSkins @0x3FCA62C 3607F8E0->D503201F (nop)
Dropped emb25's 14 getter stubs (ineffective + blanket-risk). Price/buy need NO client patch: a listed item
shows its config price via the live cell and its buy reaches a reqBuy* the embedded server already grants
(KbeListener handles BuySystemWeapon/Skin/Armor/ItemGroup/SpecialStoreItem/WeaponEffect/TexturePkg/GuildItem/
LimitedPurchase -> result=200). Only libcnrboot.so changed vs emb22; apksigner PASS, cert bfa12fc0…c43928.
Caveats to confirm on device: (1) items genuinely priceless in config show 0 — handle those specifically
(targeted, not a blanket price override); (2) the system-store buy opens a BLOCKING overlay before the RPC, so
any reqBuy a tab uses that the server does NOT handle would hang the overlay — all main types are handled; if a
tab hangs, add its reqBuy to KbeListener. Store opens after the +8 s settle, so the writes are in place.

**emb27 (2026-12-06): shop buy-button always shown (final shop piece).**
Device: emb26 showed all items but some had no buy button. Cause: StoreDetailBtnInfoController::InitPrice gates
the buy button on arg b (w26) — `tbz w26,#0,#0x37D9A88` (word 0x3600055A) skips the block that SetActive(true)s
the buy button [this+0x48] (and SetActive(false)s go-get [this+0x60]/owned [this+0x98]); not-for-sale items are
passed b=false, so no buy button. Added WORD_PATCH: NOP that tbz -> buy block always runs, flow merges back at
the shared continuation; buy reaches a reqBuy* the embedded server already grants. Game.PL region, not
HTProtect-protected; verified tbz decode (Rt=w26,target=0x37D9A88). Only libcnrboot.so changed vs emb22;
apksigner PASS, cert bfa12fc0…c43928. Shop now: all items shown (4 list-builder branches) + always buyable
(buy-button NOP + server grants). Remaining minor: genuinely price-0 config items show 0 (cosmetic). With shop
done, next is task #15 (remove anti-tamper stack).

**emb28 (2026-12-06): shop buy-button fix — corrected (emb27 was wrong).**
Device on emb27: every weapon showed the OWNED button instead of BUY. Root cause: emb27 NOPped
`tbz w26,#0,#0x37D9A88` @0x37D99E0 believing w26 was a "for-sale" flag and [this+0x48] the buy button. It is the
opposite — w26 is isOwn and [this+0x48] is the OWNED tag — so forcing that block lit "owned" on everything.
Reverted. Workflow (wh9bunptj) re-mapped InitPrice adversarially: InitPrice(bool hasPrice=w25, bool isOwn=w26,
PropsType=w20, int price=w22, int discountPrice=w21, float, string tips=x23, bool isLimit=w24); buy button is
mBuyBtn [this+0x60], SetActive(true) at 0x37D9AC4 reachable iff isOwn==false AND hasPrice==true AND tips empty.
InitStore_Weapon always passes tips=null, so the only thing suppressing BUY on a not-owned weapon is
hasPrice=false (ActivityConfigManager::IsItemShowPrice, false for not-for-sale/activity-gated items). Fix: force
hasPrice=true at the single store site — `mov w22,w0` (store IsItemShowPrice result) @0x37D83A0 (word
0x2A0003F6) -> `movz w22,#1` (0x52800036); w22 feeds hasPrice at both InitPrice call sites. isOwn (w26) is
untouched, so genuinely-owned weapons keep the OWNED tag — this does NOT repeat emb27. Buy taps reach
OnClick_BuyBtn -> BuyItem -> StoreBuyConfirm -> reqBuySystemWeapon/reqExchangeSystemWeapon, which the server
grants. Weapon-scoped by design; other tabs have their own InitStore_* hasPrice site — extend the same way if
they also hide buy. Game.PL region, not HTProtect-protected; expect word verified on decoded image. Only
libcnrboot.so changed vs emb22; apksigner PASS, cert bfa12fc0…c43928. Delivered; awaiting device confirmation.
With the shop confirmed, next is task #15 (remove the anti-tamper stack).

**emb-htA (2026-12-06): anti-tamper Stage A — managed-watchdog defang + integrity canary (DIAGNOSTIC).**
Deep workflow analysis (w6a1kwmej) of the HTProtect enforcement path settled three build-critical facts:
(1) the HTProtectConfig get_* flag getters are DEAD (0 xref) — NetSecProtect::init @0x3D7995C reads InitThreadExit
/Crash as DIRECT field loads (0x3D79B20 ldrb w23,[x22,#0x49]; 0x3D79B58 ldrb w23,[x22,#0x4a]) and stores them
into the managed anti-tamper watchdog's static fields, so the originally-planned getter stubs would have been
INERT; (2) both field-read sites are CLEARTEXT at rest (on-disk words == decoded 0x394126D7/0x39412AD7), so an
EARLY gate-thread write wins the race vs the ~7s init coroutine (6s sign-in gate + WaitForSeconds(1.0f)); the
+8s patch_thread window is too late; (3) QueryAndroidPackState @0x2FF8580 is HTProtect-ENCRYPTED at rest
(0x7f9a8879; decoded 0xf81d0ffe), confirming it as a valid integrity canary.
New mechanism: EARLY_WORD_PATCHES[] (mid-method word writes, expect-checked, applied by gate_thread like
EARLY_STUBS but via write_word). Entries: NetSecProtect::init InitThreadExit=0 (0x3D79B20 394126D7->52800017)
and InitThreadCrash=0 (0x3D79B58 39412AD7->52800017) — force the managed watchdog to not-exit/not-crash on a
detected tamper, leaving init/initDecrypt(managed AES string decrypt, NOT il2cpp decode)/getAndroidConfig/Java
bring-up intact. Decode chain (libil2cpp->libhtp2cppdecode->libhtpseek) proven isolated, untouched.
Canary: re-added emb23's exact QueryAndroidPackState->0 to EARLY_STUBS. Experiment = emb23 (canary, wedged)
PLUS the defang. SURVIVE to lobby => tamper response was the managed watchdog, defang works, ff_late unblockable.
WEDGE => native-autonomous enforcement (Facet 4 predicts this is likely), escalate to physical libNetHTProtect
removal (Stage B design workflow wljdodesn running: hollow-stub vs load-block vs pthread-hook, Java-SDK native
table, boot-safety of letting the lib fail). Intentionally regresses ff_late in this diagnostic build. Only
libcnrboot.so changed vs emb22; apksigner PASS, cert bfa12fc0…c43928. Delivered; awaiting device + CNRBOOT log.
Inventory correction (Facet 3): pglarmor/buffer_pgl/file_lock_pgl/apminsight* are ByteDance SDK libs (geckox/
APM/xz-decompress), NOT NetEase detectors — leave alone. Real detector stack = libNetHTProtect + libnms +
libhtpcrash(_dumper).

**emb-htA RESULT (2026-12-06): BREAKTHROUGH — managed defang defeats the HTProtect tamper response.**
Device log (f20705d2, S22 SM-S901E, Android 16): second launch applied ALL patches at 0 ms — defang
InitThreadExit/Crash 394126d7/39412ad7 -> 52800017, the QueryAndroidPackState->0 integrity canary (was decoded
f81d0ffe), 4/4 store-visibility, 5/5 show-all, seccomp armed at +5 s — and REACHED enter_home and the gamemodes
screen, running ~81 s then closed cleanly (onTrimMemory/onPause/onDestroy, no crash/kill). This is decisive:
emb23 (the SAME QueryAndroidPackState->0 byte-patch on an HTProtect-PROTECTED method, NO defang) wedged the
file-check; emb-htA differs ONLY by the two-instruction managed-watchdog defang, and it now survives to home.
=> HTProtect's tamper RESPONSE for the PAD/flow CRC-integrity check is the MANAGED watchdog thread spawned by
NetSecProtect::init, gated by InitThreadExit/InitThreadCrash; zeroing those (0x3D79B20/0x3D79B58) neuters it.
Facet 4's "native-autonomous kill likely" did NOT materialize for this detector — the managed defang was
sufficient. The integrity wall that blocked ff_late (task #11) and any Game.Pad.*/HomeState byte-patch is DOWN.
Server served the account (user_level 100, coin/gem/luckypoint 2e9). The canary QueryAndroidPackState->0 is now
promoted from throwaway-diagnostic to a candidate ff_late lever (returning 0 let the flow reach gamemodes; the
exact value/method for full mode PLAYABILITY is the next question).
Non-issues observed: first launch crashed on an Android IME binder "Bad file descriptor" (BinderProxy.transact
-> InputMethodManager.setInputMethodSwitchDisable) on an early background/pause, with a secondary logging
SIGSEGV inside JVM_Exit's CallExitHook — an Android framework glitch, not a tamper kill and not in our patch
path; the relaunch was clean. The PlayCore SIGSEGVs were short-lived GMS helper processes (tombstoned perm
denied). Watch for IME-crash recurrence; if it repeats on background, investigate whether seccomp exit_group
-> EPERM perturbs clean shutdown (second run exited fine, so not reliably implicated).
Next: (A) lock the defang in as permanent (keep both field-zeros); (B) determine ff_late mode playability and
the correct PAD treatment for full unlock (task #11, now unblocked); (C) optional full physical removal of the
HTProtect lib stack (task #15) for a clean "removed, not just defanged" result — Stage B design wf running.

**emb-htB (2026-12-06): anti-tamper PHYSICAL removal — hollow-stub the NetEase detector libs.**
Scope confirmed by user: personal, offline/local only (not connecting the modified client to live multiplayer,
not distributed); modes will be bots + LAN/P2P, so the Photon/HTProtect token path is intentionally unused.
Design (Stage B workflow wljdodesn + direct verification): the IL2CPP decode chain (libil2cpp -> libhtp2cppdecode
-> libhtpseek) is isolated from the detectors, so replacing the detector .so files cannot break decode. The live
HTProtect consumers are init (fire-and-forget coroutine; Unity catches a thrown MoveNext so boot survives) and
getTokenAsync (Photon connect only — unused for offline bots/LAN). getDataSign + the whole localSave chain are
dead (0 xref); ioctl only fires on an offline-empty dun-163 config callback. So benign native returns are safe.
Replaced three libs with inert stubs (dex-verified JNI by-name exports, returning empty byte[]/""/0/void):
  libNetHTProtect.so 5.7 MB -> 5.7 KB   (13 com.netease.htprotect.factory.JNIFactory natives)
  libhtpcrash.so     75 KB  -> 4 KB     (3 NativeHandler natives)
  libnms.so          302 KB -> 4 KB     (3 com.netease.mobsec.xt.a natives)
Binding via ART by-name fallback (real libs RegisterNatives in JNI_OnLoad; stubs don't, so unregistered natives
resolve to our exported Java_<class>_<method> symbols); trivial JNI_OnLoad returns JNI_VERSION_1_6 so
System.loadLibrary succeeds. Instance-vs-static only changes the ignored 2nd arg. Sources in
hosts/embedded/native/htstub/ (build-stubs.sh, mkapk_multi.py). libhtpcrash_dumper left as-is (dlopened only by
the now-hollow libhtpcrash, so never loads). Kept this build as safety nets: the managed defang, the shop
patches, the QueryAndroidPackState canary, and seccomp — to be dropped next build once htB is confirmed clean.
Only 4 libs changed vs emb22 (the 3 detectors + libcnrboot); stub is valid AArch64 ELF; apksigner PASS, cert
bfa12fc0…c43928. Risk to watch on device: UnsatisfiedLinkError (would mean a stub symbol name is wrong -> fix
mangling) and the HTProtect self-update loader (loads an updated lib from internal storage if present; a clean
install has none, so the APK's stub loads). Acceptance: clean install + ff_late pack, boots to home + firing
range works, no UnsatisfiedLinkError. Delivered; awaiting device + logcat.

<a id="emb-htb-device"></a>**emb-htB RESULT (2026-12-06): physical removal CONFIRMED.** Device log (21127d1e): all three hollow stub
libs loaded "ok" (libNetHTProtect/libhtpcrash/libnms), NO UnsatisfiedLinkError, no HTProtect/netease errors,
reached enter_home + firing range. The JNI by-name hollow-stub approach works; the NetEase detector native
code is physically gone and the game boots clean. (A first-launch IME binder "Bad file descriptor" crash
recurred once then relaunched clean — an Android framework glitch, not ours; watch it.)

**embINV (2026-12-06): inventory persistence — bought items now saved.** User report: bought items don't save
to inventory. Root cause (confirmed by disasm): KBEngine.Avatar::onBuySystemWeaponResult self-adds the weapon
to the in-memory AvatarData.SystemWeapons on result==200, but the client reloads AvatarData from the server at
every login, and the server sent onConnectInitSuccessNew(datas) EMPTY — so purchases were lost on relogin.
The owned inventory lives in the Riovox.Protocol.Common.Client.AvatarData protobuf (systemWeapons map<id,
WeaponExtraData>, systemSkins/systemWeaponSkins/texturePkgs packed uint32, systemArmors map, props.weaponEffects
map), delivered in datas; no /api endpoint carries it. Fix (server): AccountStore persists owned items per
account (weapons/skins/armors/weaponSkins/texturePkgs/weaponEffects); buy handlers record each id; loginBaseapp
serialises them into AvatarData via a new hand-rolled ProtoWriter + AvatarDataBuilder (no Google.Protobuf dep in
the NativeAOT build). Encoder byte-exact vs the reference protobuf lib (7 new tests; suite 82 pass, 2 skipped).
A fresh account still serialises to empty AvatarData so the handshake is unchanged. Build = emb-htB (hollow
detector libs + defang loader, unchanged) with only libcnrsrv.so swapped; apksigner PASS, cert bfa12fc0…c43928.
Acceptance: buy a weapon, relog without clearing data, weapon persists. Server logs "…granted +owned" on buy and
"…inventory[w=N …]" at login. Covered: SystemWeapon/Skin/Armor/WeaponEffect/TexturePkg. Not yet mapped
(still reply 200, no persist): ItemGroup/SpecialStoreItem/GuildItem/LimitedPurchase — follow-up once their
AvatarData field mapping is confirmed. In-session display relies on the client's own self-add (confirmed); this
fix guarantees persistence across relogin. Delivered; awaiting device.

**embINV2 (2026-12-06): inventory now DISPLAYS owned items (grade fix).** embINV persisted + delivered the
inventory but items still didn't show. Cause (disasm-confirmed): AvatarData.systemWeapons values were sent with
grade=GradeType.Grade_Empty(0); the warehouse/inventory treats an Empty-grade weapon as not-owned and hides it.
The client's own onBuySystemWeaponResult avoids this by setting grade=GetSystemWeaponProps(id).defaultGrade and
level=GetSystemWeaponMinLv(id); the login AvatarData-load path does NOT fix it up, so the server must send the
real values. Fix: AvatarDataBuilder stamps each owned weapon with (defaultGrade, minLevel) from the game's
system_weapon config. That config is extracted from the player's own copy by tools/gen_weapon_grades.py (reads
the configs Unity bundle via UnityPy, hand-parses SystemWeaponProps id=1/lvInfos=4/defaultGrade=15) into the
git-ignored server/Services/Kbe/WeaponGrades.g.cs (615 weapons); WeaponGrades.cs provides a Grade_D/level-1
fallback so a plain checkout builds and an unknown id is never hidden. Generation is a step of the embedded build (DEV-LOOP.md, "Embedded build").
Distribution of real grades: mostly Grade_S (410/615) — so the earlier Grade_D guess would have been wrong;
minLv is 7 for 385 weapons. Encoder tests updated for the {grade,level} map value (83 pass, 2 skipped). Only
libcnrsrv.so changed vs embINV; apksigner PASS, cert bfa12fc0…c43928. Delivered; awaiting device. Skins/armor/
weaponSkins/texturePkgs are plain id lists (no grade) so they were never affected; weaponEffects likewise.

**embINV3 (2026-12-06): inventory DISPLAY fix (replay) + anti-tamper cleanup + ItemGroup persist.**
Workflow wfkg39iag (4 tracers) resolved why owned weapons didn't render despite a valid 14-weapon AvatarData
reaching the client: the warehouse (WarehouseWeaponListCtrl -> WeaponConfigManager.GetWarehouseWeaponNameListByType
-> IWeaponIOAccess.GetWarehouseWeaponNameListWithType @0x347E2C4) filters a config catalog by WeaponDatas.
get_IsEnabled (@0x388A128), which for system weapons = NewUserDataPrefs.GetWeaponLevel -> GetWeaponExtraData ->
TryGetValue on AvatarData.systemWeapons; visibility is level!=0 (level normalized to Max(minLv,stored)), NOT grade.
SetAvatarData (@0x33C8140) stores the server AvatarData into exactly the singleton field GetWeaponExtraData reads
(0x72f0000+0x858 ->0xb8 ->0x30 ->0x10) with no cache-overwrite — CONFIRMED correct. The KBE blob arg encoding is
also correct (MemoryStream.readBlob = BitConverter.ToUInt32 LE length + bytes = KbeWriter.Blob), and datas parses
as bare AvatarData (passed straight to SetAvatarData). The delta vs the working in-session buy: onBuySystemWeapon
Result (@0x3D65D00) adds to the SAME map AND fires KBEngine.Event.fireOut (warehouse refresh); SetAvatarData fires
NO event and triggers no IWeaponIOAccess rebuild. So statically the map is populated at login, but the display is
only refreshed by the buy event. Fix (server): after login replay onBuySystemWeaponResult(200,id,0) per owned
weapon — the proven path (adds to the live map + fires refresh). No popup at login (handlers have no toast; no
pending request); additive to datas; client add is TryGetValue-guarded. Weapons only this build. The grade work
(embINV2) turns out unnecessary for VISIBILITY (level!=0 is the gate) but correct to keep for proper rarity.
Also in this build: emb-htC anti-tamper cleanup (drop seccomp antikill_thread + GOT guard_thread + the
QueryAndroidPackState canary; defang kept; decode chain untouched) and BuySystemItemGroup persistence (4 lists ->
weapons/skins/armors/weaponSkins). SpecialStore/Guild/Limited grant via reward blobs (config) — deferred. 5 libs
changed vs emb22 (htC boot, new srv, 3 hollow stubs); apksigner PASS, cert bfa12fc0…c43928. 83 tests pass.
If the replay surfaces weapons, extend to skins/armor; if not, the display issue is deeper and needs a device/
Frida look (candidate: the config catalog's name->id key space vs the server's systemWeapons keys).

**embINV4 + warehouse-empty diagnosis (2026-12-06).** embINV4 restores QueryAndroidPackState->0 (the ff_late
gamemode-availability lever, wrongly dropped as a "canary" in htC — device showed startDownload([ff_late]) +
modes unavailable; restored, safe now that detectors are hollow). Inventory still empty. User-confirmed facts
that reframe the bug: the SHOP flips BUY->OWNED after purchase (so systemWeapons IS populated and read
correctly), but the WAREHOUSE/backpack AND loadout are COMPLETELY empty — not even default/free weapons. Since
our patches never touch the warehouse code, this is pre-existing OFFLINE behaviour: the warehouse catalog built
by IWeaponIOAccess.InitWeaponDataList (0x347EA30) is empty, independent of ownership (the shop uses
GetAllSystemWeaponProps directly and works; the warehouse uses the InitWeaponDataList catalog). Leading
hypothesis: InitWeaponDataList also loads CUSTOM weapons from a local encrypted file (GetAllCustomWeapons ->
ReadConfigFilePath/ReadAllBytes/Decrypto/ParseFrom ~0x347FA94); offline that file is absent, the read throws,
and the catalog build aborts after the dict-clear -> empty warehouse. Replay of onBuySystemWeaponResult at login
did NOT help (confirming it is NOT map population — it is the catalog). Device logs don't capture a warehouse-
open and no exception was seen; user can't run the Frida probe (tools/frida/cnr_inventory_probe.js) right now, so
root-causing statically via workflow w26496e9x (InitWeaponDataList build order + custom-file throw + caller
try/catch + free/EquippedData dependency). Fix will be server-side (e.g. populate EquippedData/defaults) or a
libcnrboot byte-patch (NOP/guard the throwing custom-weapon read). AvatarData grade/level + persistence remain
correct and are not the issue.

**embINV5 (2026-12-06): empty-warehouse ROOT CAUSE found + show-all workaround.** Workflow w26496e9x (4
tracers, high confidence, converging) definitively root-caused the empty warehouse and REFUTED the earlier
hypotheses (catalog build / custom-file throw / swallowed exception — all ruled out by disasm):
IWeaponIOAccess::GetWarehouseWeaponNameListWithType (0x347E2C4) builds the full 615-weapon catalog correctly
(system loop adds all BEFORE the custom-weapon disk read, which is File.Exists-guarded and skipped when empty,
so it never throws), then filters each WeaponDatas by get_IsEnabled (0x388A128) at the branch
`tbz w0,#0,#0x347E728` @0x347E78C. For a system weapon get_IsEnabled == (GetWeaponLevel(id)!=0) ==
(id present in AvatarData.systemWeapons via GetWeaponExtraData TryGetValue on NewUserDataPrefs[+0xb8][+0x30][+0x10]).
Offline that owned-map is EMPTY at display time, so EVERY weapon (incl. free/starter — get_isFree @0x42587B4
has 0 callers, no ownership bypass) is filtered out -> completely empty. Shop works because it lists not-owned
weapons with a BUY button and does NOT call this filter; an in-session buy self-writes level>=1 into the map,
which is why OWNED flips. EquippedData is a SEPARATE loadout panel (not the warehouse dependency).
Workaround shipped: WORD_PATCH NOP of the filter branch (0x347E78C, decoded tbz 0x3607FCE0 -> D503201F) so the
warehouse lists the whole catalog. Warehouse-scoped (no shop regression). Method is HTProtect-encrypted at rest
but the kept decoder decodes it; applies at the same +8s window as the working shop patches; expect-checked.
Trade-off: unowned weapons also appear (equip of a not-yet-owned weapon unverified).
OPEN (the real fix): WHY the server's onConnectInitSuccessNew(datas) AvatarData (sent with w=17, 187B, encoding
verified byte-exact vs the client descriptor; KBE readBlob = U32-LE-len+bytes = KbeWriter.Blob; datas=param3 ->
ParseFrom -> Avatar->0xc8 -> SetAvatarData -> the exact singleton the warehouse reads) does NOT populate the map
at display time. Static keeps saying it should work; a login-time replay of onBuySystemWeaponResult (which self-
writes the map) also did not surface them. This now needs RUNTIME truth (Frida probe tools/frida/
cnr_inventory_probe.js, or a logcat captured while opening the warehouse) — deferred until the user can run it.
Persistence/grade/ItemGroup server work remains correct; it is the datas-delivery-into-the-live-map that is the
unresolved wall. Gamemodes restored (embINV4). anti-tamper physically removed + workarounds dropped (htC, canary
re-added as the real ff_late lever).

**embINV6 (2026-12-06): diagnostic correction — the "empty owned map" was a diag artifact.**
AvatarData.systemWeapons is a Google.Protobuf `MapField<uint,WeaponExtraData>`, which holds its backing
`Dictionary` **by reference at MapField+0x10** (confirmed: GetWeaponExtraData's TryGetValue @0x4db00b4 does
`ldr x0,[x0,#0x10]` before touching the dict). The embDIAG reader dumped the MapField's own fields as if it
were a raw `Dictionary`, so its "count" (read at MapField+0x20) was meaningless — the prior "owned count = 0"
tells us nothing. (The warehouse-catalog read WAS correct: that one is a raw Dictionary, count=1195 at +0x20.)
embINV6 derefs one level deeper (`*(MapField+0x10)` then +0x20 = real count) and logs both `owned-mapfield`
and `owned-innerdict`. Loader-only change (boot.c diag); libcnrsrv.so unchanged vs embINV5; apksigner PASS,
cert bfa12fc0…c43928. Delivered; awaiting device log. The real count decides the next move: 18 ⇒ parse works,
pivot to the warehouse DISPLAY path (IFix patch on GetWarehouseWeaponNameListByType/DisplayWeapons bypassing
the native show-all NOP); 0 ⇒ genuine datas-parse bug.

**embINV6 DEVICE RESULT (2026-12-06): owned map = 18 — the parse WORKS; this is a DISPLAY bug.**
Corrected diag on device: `DIAG owned-innerdict ... ints[0x10..0x38]= ... 18 ...` (inner Dictionary count = 18) and
`warehouse-catalog ... 1195`. So onConnectInitSuccessNew(datas) DOES populate AvatarData.systemWeapons with all
18 owned weapons; the prior "empty map" was purely the MapField-vs-Dictionary diag misread. The warehouse still
renders empty with the map full, the catalog built, and the get_IsEnabled owned-filter NOP applied — so the fault
is in the WarehouseWeaponListCtrl display path (or its name-list source), NOT in parse/persistence/delivery.
Store/shop show-all is unaffected (different class, StoreWeaponListCtrl). Investigation workflow
wf_25c94038-df9 running: IFix-on-warehouse-methods, DisplayWeapons drop-everything, caller/args + data source,
GetWarehouseWeaponNameListByType builder, and get_IsEnabled/GetWeaponLevel reality (+ NOP polarity).

**embINV7 (2026-12-06): warehouse empty — FIX (name-list source redirect).** Root cause (5-agent workflow
wnjidbfbq, high confidence, cross-checked by hand): WarehouseWeaponListCtrl::DisplayWeapons (0x3FE25CC) renders
faithfully and get_IsEnabled passes for the 18 owned, but its name-list source
WeaponConfigManager::GetWarehouseWeaponNameListByType (0x30FF384) -> IWeaponIOAccess::
GetWarehouseWeaponNameListWithType (0x347E2C4) returns an EMPTY list (per-type grouping + type-keyed final
select 0x5768854, more gates than the single owned-filter the earlier NOP removed), so the item loop runs 0
times. IFix ruled out (no patch shipped; native runs). Fix: redirect the `bl` at 0x3FE2858 from 0x30FF384 to
GetSystemWeaponNameListByType (0x30FE784) — the store's proven config-only source (store DisplayWeapons calls
it at 0x3FC94C8). Both are (WeaponType)->List<string>, identical ABI; DisplayWeapons does its own
GetItemInfoByName. Decoded word 0x97C472CB -> 0x97C46FCB (hand-verified, decodes back to 0x30FE784). Replaces
the now-moot 0x347E78C NOP (that function is no longer on the warehouse path). Loader-only change; libcnrsrv.so
unchanged; apksigner PASS, cert bfa12fc0…c43928. Owned-map diag retained. Delivered; awaiting device. Trade-off:
warehouse now shows all weapons of each type (owned included) like the store, not owned-only.

**embINV8 (2026-12-07): inventory Weapon grid still empty on embINV7 — pivot to instrumentation.** Device
(embINV7) confirmed the name-list redirect APPLIED (97c472cb->97c46fcb) yet the Inventory>Weapon grid stayed
empty with "Count: ???". Two 5-agent workflows (wnjidbfbq, w5v7j6snv) + hand analysis established the full path:
StoreWeaponSelector::OnChange_WeaponType (All=0) -> WarehouseWeaponListCtrl::DisplayWeapons(0x3FE25CC) -> builds
List<WeaponDatas> into [ctrl+0x38] -> EventCenter 0x5A6 -> WarehouseWindow::OnRefreshList_Weapon(0x4553D4C) ->
RefreshWeaponList(0x4552FDC) -> grid + count label. Unanimous agent findings: (1) event IS delivered and the
window IS subscribed; (2) "Count: ???" is the untouched UI-prefab placeholder, proving OnRefreshList_Weapon's
set_text never ran -> it received a NULL list (cbz x19 skip at 0x4553EF4) or DisplayWeapons never dispatched;
(3) the redirect is downstream-inert and semantically wrong -> REVERTED this build. Instead of another blind
patch, embINV8 installs a read-only inline entry-hook (install_capture_hook) on DisplayWeapons that stashes
'this' (x0) into g_wh_ctrl; the diag now reads [ctrl+0x38] list count, +0x68 isCollection, +0x6c curType every
tick for ~2 min. Trampoline ARM64 encodings capstone-verified; 4 position-independent prologue words copied
verbatim; patched at boot settle before any UI loads DisplayWeapons. Loader-only; apksigner PASS, cert
bfa12fc0…c43928. Diagnostic build — decides upstream (DisplayWeapons builds empty/throws/not-called) vs
downstream (window sink) in one device log.

**embINV9 (2026-12-07): upstream PROVEN good — DisplayWeapons builds the 18-item list; probe now splits the
downstream fault.** embINV8's capture hook on WarehouseWeaponListCtrl::DisplayWeapons showed on-device:
`wh-ctrl isCollection=0 curType=0 listCount=18` (and curType=11 -> 0 when switching types) — i.e. DisplayWeapons
runs on the inventory Weapon tab and builds a correct 18-item owned list into [ctrl+0x38]. No managed exception
appeared. So the parse/build is fine and the empty grid + "Count: ???" is purely downstream in the
WarehouseWindow sink (OnRefreshList_Weapon @0x4553D4C -> RefreshWeaponList @0x4552FDC). Static trace: the handler
bails to a noreturn throw helper (0x2bc1cec) on any head null-check (window+0x48 grid container), but NO throw was
logged, and if it had completed it would print "Count: N" not the "???" placeholder — so the handler is NOT being
invoked, OR DisplayWeapons returns before the 0x5A6 broadcast (a silent, caught phase-2 throw on the All path).
embINV9 adds a second capture hook at the DISPATCH site (0x3FE2FE4, movz w0,#0x5a6) storing the broadcast list
(x19) -> g_wh_disp_list. New diag line `wh-dispatch`: if set after opening the inventory, the event IS raised
(=> delivery/subscription fault in WarehouseWindow); if it stays null while entry fired, DisplayWeapons throws
before dispatch (=> fix inside DisplayWeapons' All-case grade-grouping 0x3FE2B04). Generic hook installer;
encodings capstone-verified. Loader-only; apksigner PASS, cert bfa12fc0…c43928. Diagnostic build.

**embINV10 (2026-12-07): dispatch REACHED with count=18 — isolate subscription vs handler.** embINV9 device log:
`wh-dispatch list=... count=18` (14 for Rifle, 0 for Machine) — so DisplayWeapons raises the 0x5A6 broadcast with
the correct list. Still empty grid + "Count: ???", no exception. EventCenter dispatch works (store renders via its
own 0x56A), and WarehouseWindow::OnAddListener DOES register 0x5A6 (mov w0,#0x5a6 @0x454FA78). The broadcast
helper 0x485E288 calls OnBroadcasting(id) then `cbz x0` skips when no listener list exists. So the remaining fork:
the 0x5A6 listener is registered (=> fault inside OnRefreshList_Weapon) vs NOT registered at broadcast time
(OnAddListener/OnEnable didn't run for the open window => subscription bug). embINV10 adds a 3rd capture hook on
OnRefreshList_Weapon at 0x4553D5C (one past the prologue adrp; all 4 words position-independent — the trampoline
mmaps >4GB from libil2cpp so an adrp could not be relocated there). New diag `wh-handler`: INVOKED => handler-side
fix; NOT invoked while wh-dispatch set => subscription fix. Added reloc_word (adrp fixup, currently a no-op since
all hook sites are PI). Loader-only; apksigner PASS, cert bfa12fc0…c43928. Diagnostic build.

**embINV11 (2026-12-07): 0x5A6 broadcast reaches NO listener — find the real receiver / subscription.** embINV10
device log: `wh-dispatch count=18` every tick but `wh-handler: OnRefreshList_Weapon NOT invoked` every tick. So
DisplayWeapons raises 0x5A6 with the 18-list, yet WarehouseWindow::OnRefreshList_Weapon (0x4553D4C) never fires.
Discovery: 0x5A6/OnRefreshList_Weapon has MULTIPLE candidate receivers — WarehouseWindow (0x4553D4C),
WarehouseWeaponController (0x37374F8), WeaponEncyclopediaWindow/gallery (0x42C8DF4). The window registers 0x5A6
in OnAddListener (0x454FA78), but the broadcast (EventCenter.OnBroadcasting -> cbz skip when no listener) finds
none. embINV11 adds two hooks at natural entries (now that the trampoline is allocated within ADRP +/-4GB via
alloc_exec_near, so prologue adrp's relocate): WarehouseWindow::OnAddListener (did the window register at all?)
-> g_wh_subscribed; WarehouseWeaponController::OnRefreshList_Weapon (is IT the real 0x5A6 receiver?) -> g_wc_list.
New diag `wh-subscribe`/`wc-handler` line. Reveals: window-not-subscribed (lifecycle) vs delivery mismatch vs
wrong-receiver. Added reloc_word ADRP range check + alloc_exec_near. Loader-only; apksigner PASS, cert
bfa12fc0…c43928. Diagnostic build.

**embINV12 (2026-12-07): root cause = no 0x5A6 listener registered; fix the near-alloc so the subscribe probe
installs.** embINV11's broadcast disasm (0x485E288) is decisive: it does TryGetValue(listenerDict, eventId) at
0x485E324 and `tbz w0,#0,#0x485E374` — i.e. if no listener for 0x5A6, it returns WITHOUT dispatching. So the
18-item list is broadcast but no 0x5A6 listener exists in the dict (the store's 0x56A does — store works). So
WarehouseWindow never registers 0x5A6. embINV11's subscribe/wc-handler hooks didn't install ("ADRP out of
range") because alloc_exec_near's fixed hints found no in-range page. embINV12 rewrites alloc_exec_near to scan
/proc/self/maps for a real free gap within ADRP +/-4GB and MAP_FIXED_NOREPLACE there, so the two natural-entry
hooks (WarehouseWindow::OnAddListener, WarehouseWeaponController::OnRefreshList_Weapon) install. New wh-subscribe/
wc-handler readings become meaningful: OnAddListener not-run => the open "Inventory" is not WarehouseWindow (or its
lifecycle is skipped); RAN => registration goes to a different dict/key (delivery mismatch). Loader-only;
apksigner PASS, cert bfa12fc0…c43928. Diagnostic build.

**embINV13 (2026-12-07): confirmed Inventory=WarehouseWindow(type99) but OnAddListener never runs; probe the
lifecycle.** embINV12 device log (all 5 hooks installed, base 0x6ec3248000): wh-dispatch count=18 every tick,
wh-subscribe "OnAddListener not-run" every tick, wc-handler "not-invoked". So WarehouseWindow never registers its
0x5A6 listener -> broadcast's TryGetValue(0x5A6) at 0x485E324 returns false -> `tbz w0,#0,#0x485E374` skips
dispatch -> empty grid. WarehouseCtrl::Enter loads EWindowType 99 = EWT_WarehouseWindow (so it IS the right
window). OnEnable (0x4550978) does not call OnAddListener in its body (base lifecycle does, via vtable).
OnAddListener ignores its MethodInfo arg (safe to force-call later). embINV13 adds two store-hooks to map the
lifecycle before committing a fix: WarehouseWindow::OnEnable (does it fire on open?) and
WarehouseWindow::OnRemoveListener (is 0x5A6 stripped on hide?). New `wh-lifecycle` diag line. If OnEnable fires
but OnAddListener doesn't -> fix = force OnAddListener(this) from the OnEnable hook (methodInfo unused). Loader-only;
apksigner PASS, cert bfa12fc0…c43928. Diagnostic build.

**embINV14 (2026-12-07): THE FIX — force WarehouseWindow::OnAddListener from OnEnable.** embINV13 device log
settled the lifecycle: on opening the inventory, OnEnable RAN (window=0x69fb7ced80) but OnAddListener never ran
and OnRemoveListener never ran — so the window's 0x5A6 weapon-list listener is simply never registered (the base
lifecycle's OnAddListener invocation is skipped), and the broadcast is dropped. Fix: an inline hook on
WarehouseWindow::OnEnable (0x4550978) that force-calls OnAddListener(this,0) once per window instance (its
MethodInfo arg is unused; OnRemoveListener never fires so one registration persists). Custom call-trampoline
preserves x0/x1/x30 across the call, relocates the 4 PI prologue words, returns to OnEnable+16; all 17 opcodes
capstone-verified; trampoline allocated within ADRP range. Self-verifying via the retained diag: after the force,
wh-subscribe should read "OnAddListener RAN" and wh-handler "INVOKED", and the grid should show the 18 owned
weapons. Loader-only; libcnrsrv.so unchanged; apksigner PASS, cert bfa12fc0…c43928. First FIX build (not a probe);
awaiting device confirmation.

<a id="embeq-device"></a>**embEQ (2026-12-07): inventory fix confirmed + diagnostics stripped + weapon EQUIP implemented.** Inventory shows
all 18 owned weapons on device (embINV14 force-OnAddListener fix confirmed). This build: (1) boot.c diagnostics
removed (the capture hooks / diag thread), keeping only the force-fix — quiet logs. (2) Weapon equip via the
client's generic CommonRequest channel (base utype=126): KbeListener parses CommonRequest{CallId,Method,Content:Any}
-> EquipWeaponRequest{Index,WeaponId,IsSystem}/UnEquipWeaponRequest{Index}, updates+persists the account loadout,
replies onCommonResponse (alias 21, ErrorCode=Success(1), Content=Any{(Un)EquipWeaponResponse{Code=Success(1)}}),
and pushes onEquippedListChanged (alias 30, itemType=Weapon(4), bare EquippedList) for the in-session refresh.
AvatarData now always carries equippeds (field 6 = EquippedData{weaponLimitNum, weapons=EquippedList{EquippedItem
{id,isSystem}}}) so the loadout persists and slots are unlocked. New ProtoReader + EquipCodec; protocol recovered
by workflow wf_a14d5917-8be, two-reviewer pass wf_c317c4aa-5b1 (both ship_with_fixes; fixes applied: always-emit
equippeds, ProtoReader.Skip bounds). Byte-exact tests; full suite green (2 env-gated skipped). Both libs rebuilt
(libcnrboot.so cleaned, libcnrsrv.so new); apksigner PASS, cert bfa12fc0…c43928. Delivered; awaiting device.
Open items to confirm on device: equip visually applies; the derived type_url (onEquippedListChanged is the
fallback if it's off); slot/Index semantics for non-contiguous loadouts.

**embEQ2 (2026-12-07): read-only equip-state probe — all open items resolved on device.** A diagnostic-only
loader (equipdiag_thread, pointer reads only, no behaviour change) logged `EQUIPDIAG avatarData=… equippeds=
0x72a7d5a180 weaponLimitNum=3 weapons=… systemWeapons=18`. Conclusions: the login datas (AvatarData, incl. field 6
equippeds and weapon grades) DOES land — equippeds is non-null, weaponLimitNum=3 drove exactly 3 usable slots,
all 18 weapons present. On device the inventory showed every owned weapon WITH rarity, and equip targeted
slots 0/1/2 correctly (multi-slot). The earlier polish complaints (equip→slot0, blank rarity, grid empty until
"All Guns") were therefore timing/variance — interacting before login data settled — not persistent bugs. The
client reads its unlocked-slot count directly from weaponLimitNum.

**embEQ3 (2026-12-07): finalize — unlock all 8 weapon slots + remove the probe.** Server:
EquipCodec.DefaultWeaponSlots 3→8, so AvatarData.equippeds.weaponLimitNum=8 at login and all 8 of the game's
weapon slots are usable without the coin unlock (which the offline server does not model; the player has effectively
infinite coins regardless). Field-6 default vector is now `32020808`; 8 test vectors updated; full suite green
(94 pass, 2 env-gated skipped). Loader: the temporary equipdiag_thread probe + read_ptr removed (the force-
OnAddListener inventory fix and all store/gate patches untouched; libmain.so DT_NEEDED libcnrboot.so intact).
Both libs rebuilt (libcnrsrv.so b421ac3f…, libcnrboot.so 22576 B); repacked from the embEQ2 split, zipalign+
apksigner PASS, cert bfa12fc0…c43928. Also fixed a stale cert digest in docs/design/embedded-server.md
(`d16eddf5…`→ the real `bfa12fc0…c43928`). Delivered (config split; base unchanged); expected to give 8 usable
slots with the inventory/equip behaviour unchanged — to be confirmed on a device. Deferred (not built, pending
user call): forcing RefreshCurWeaponList on warehouse open to make the first-open render reliable without the
"All Guns" nudge.

**embEQ4 (2026-12-07): fix the auto-equip-on-buy burst (slot auto-fills itself).** embEQ3 device log confirmed
on device: probe gone, no crash/exceptions, all patches applied, equip reaching slots 3 and 4 (8-slot unlock
works). It also showed the "a slot fills itself" burst: ~12 EquipWeaponRequests, all different weapons, all to
ONE slot, right after the login inventory replay (and again after a reconnect). Root cause (disasm): our replay
of onBuySystemWeaponResult(result=200, id, arg3=0) — which exists only to fire the weapon-list refresh event
EGameEvent.eServerEvent_SystemWeapon_BuyResult(30), broadcast in CommonCtrl::OnBuySystemWeaponResult @0x3F2DEE4
BEFORE the gate — hits the auto-equip gate `arg3 == GetSystemWeaponMinLv(id)`, which is true for the ~12 owned
weapons whose minLv==0. Each calls CommonCtrl::AutoEquipWeapon (bl @0x3F2E14C) → an EquipWeaponRequest for the
first-free slot computed from the not-yet-updated equipped dict, so all land on the same slot and clobber it.
Fix: NOP the single BL at 0x3F2E14C (WORD_PATCHES, raw word 0x94000008→0xD503201F verified against libil2cpp.so).
The refresh event and grid render are untouched (broadcast precedes the gate); only auto-equip is removed, for
the replay and for genuine purchases alike (buy → equip manually from inventory). AutoEquipWeapon's two other
callers are unaffected. Loader-only (libcnrsrv.so byte-identical to embEQ3); repacked from the embEQ3 split,
apksigner PASS, cert bfa12fc0…c43928. Expected: no more self-filling slot; inventory/equip otherwise unchanged —
to be confirmed on a device.

**embDBG (2026-12-07): offline-matches P0 — inject the AIBattleTest dev menu (il2cpp AddComponent).** First build
toward offline matches (research: docs/design/offline-matches.md; battles run on Photon, not KBE, and the game
ships its own offline bot battle via Photon offlineMode + client-side AILogic — so no battle server or AI to
write). This build surfaces the game's leftover `AIBattleTest` MonoBehaviour: boot.c gains `cnr_inject_dbgmenu`
(resolves the il2cpp C API via dlsym(RTLD_DEFAULT), finds the Assembly-CSharp + UnityEngine.CoreModule images,
`new GameObject("CNRDebug")` + `DontDestroyOnLoad` + `AddComponent(typeof(AIBattleTest))` through
il2cpp_runtime_invoke) driven by an inline main-thread hook on `Game.View.HomeWindow::OnEnable` @0x431AEC8
(same trampoline shape as the proven force-OnAddListener hook, but it calls a C function). AIBattleTest's OnGUI
draws a GUI.Button → `LobbyManager::CreateRoom` = a one-click offline bot room. Two independent reviews
(wf_bce002d2-c9d): correctness/il2cpp+ARM64 = ship (runtime_invoke ref-arg convention, method/overload
resolution, trampoline offsets, ADRP reloc all verified vs binary; Boehm GC so C-local pointers survive); behaviour/
threading/risk = ship_with_fixes. Fixes applied: tolerant CoreModule image match; latch the once-guard only on
AddComponent success with a bounded 5-try retry (transient early miss recovers on a later lobby entry). Touch-input
concern resolved by evidence — the game is NGUI (UICamera ProcessMouse/ProcessTouches, 10 legacy UnityEngine.Input
uses, ZERO UnityEngine.InputSystem refs), so legacy input is on and IMGUI gets touch-as-mouse. Non-atomic 16-byte
site patch + one-shot install timing accepted (identical to the proven forcehook; login > the +8s install). Loader-
only; libcnrsrv.so byte-identical to embEQ4. apksigner PASS, cert bfa12fc0…c43928. Expected: a plain IMGUI button
on the lobby (and in-match, via DontDestroyOnLoad) that creates an offline bot match — to be confirmed on a device
(watch logcat `dbgmenu:` for attach; visual for render + tap).

**embDBG2 (2026-12-07): fix il2cpp symbol resolution (button didn't appear).** embDBG device log: the hook
installed and fired (`dbgmenu: HomeWindow::OnEnable hooked`), but injection stopped at `dbgmenu: il2cpp API
unresolved` — `dlsym(RTLD_DEFAULT, "il2cpp_*")` returned null because libil2cpp.so is not loaded RTLD_GLOBAL on
Android, so its exports are not in the default global symbol group (the risk the review flagged, now observed).
Fix: resolve through an explicit dlopen handle to libil2cpp.so instead. find_il2cpp_cb now also captures the
lib's real path; cnr_inject_dbgmenu dlopens it (RTLD_NOLOAD by path, then soname; non-NOLOAD load as a last,
idempotent resort) and dlsyms every il2cpp_* through that handle, which sees the lib's own exports regardless of
global scope. The whole injection/trampoline path is otherwise unchanged and was proven to run on-device. Loader-
only; libcnrsrv.so byte-identical to embEQ4. apksigner PASS, cert bfa12fc0…c43928. To be confirmed on a device.

**embDBG3 (2026-12-07): offline bot match via the Battle button (the real launcher).** embDBG2 device result:
the injected IMGUI button renders (`dbgmenu: attached`) but a tap does nothing — AIBattleTest::OnGUI calls
LobbyManager::CreateRoom RAW (no offlineMode, no connected master) so PUN silently drops it; it is a dev harness,
not an offline launcher. Full launch trace (subagent a491709cf10bcb8db, all disasm-verified + cross-checked):
the game's own offline AI battle is BattleBtnControl::OnBattleBtnClick → MatchingAIBattle, which sets the static
NetworkSceneInfo AI-battle intent (mIsAIBattle@+0xC, mIsRookieAIBattle@+0xE, mIsFirstThreeAIBattle@+0xF) then
PhotonNetwork.offlineMode=true; PUN then fires OnConnectedToMaster locally → the mIsAIBattle branch (OCM
@0x315E234 reads +0xC) → CreateRoom (GameMode=0xC, map from MapInterface/GetSection) → CreateRoomAddShadowFile →
local room → battle scene → NetworkLogic spawns AIPlayerNum(=11, a ctor constant @0x33209d0) AILogic bots. Intent
+ bot count are self-contained in that path (not rookie-only). Lever: force the Battle button into it for everyone
— a GATE_PATCHES branch overwriting OnBattleBtnClick @0x35F70D4 with `b MatchingAIBattle` (0x14000043); this/x0
passes straight through, exactly as the game's own `b` at 0x35f71d8 (verified 0x14000002→0x35f71e0). The region is
HTProtect-encrypted on disk, so expects are the runtime-decoded words (OnBattleBtnClick=0xF81E0FFE,
MatchingAIBattle=0xA9BE57FE from the recon dump) and the gate thread polls until both decode — robust to decrypt
timing, same mechanism as the sign-in gate. The injected AIBattleTest IMGUI button is kept (harmless; may re-launch
once offlineMode is set). Loader-only; libcnrsrv.so byte-identical to embEQ4. apksigner PASS, cert bfa12fc0…c43928.
Expected: pressing the lobby Battle button drops into an offline match vs 11 bots — to be confirmed on a device
(watch logcat `gate: ...OnBattleBtnClick -> MatchingAIBattle`; residual risk is the end-of-match result screen,
a P2 if it stalls on rewards).

**embDBG4 (2026-12-07): REVERT embDBG3 (Battle button) + remove the dev menu.** embDBG3 device result: the gate
patch applied cleanly but (1) forcing MatchingAIBattle cold is INERT — no Photon/offlineMode/OnConnectedToMaster/
CreateRoom fired, so the offline launch depends on runtime LobbyManager/connect state the rookie flow sets up
first (the static trace missed this); and (2) OnBattleBtnClick is the normal Battle button that opens the game-mode
select menu, so hijacking it broke mode selection. Reverted the OnBattleBtnClick GATE_PATCH. Also removed the
AIBattleTest IMGUI dev-menu injection at the user's request (research preserved: the il2cpp runtime-injection
capability was device-proven in embDBG2 and the full offline-launch analysis is in docs/design/offline-matches.md;
implementation is in git history 115eebc/6e8b2c6). Result: libcnrboot.so is now **byte-identical to the known-good
embEQ4 loader** (66a163e3…) — inventory fix + slot fix intact, mode menu restored, no dead button. libcnrsrv.so
byte-identical to embEQ4. apksigner PASS, cert bfa12fc0…c43928. The offline-match launch needs the runtime Photon-
callback sequence mapped (next attempt; do not force MatchingAIBattle cold or hijack the Battle button). Backend-
inventory sweep (wf_5417f09e-c58) kicked off in parallel toward "fully initialize the infrastructure"
(docs/design/infrastructure-map.md).

**Backend inventory complete (2026-12-07, wf_5417f09e-c58) — docs/design/infrastructure-map.md is now the master
map.** Six transports mapped: (1) bootstrap `/router/ServerCheck` — 3 compiled-in front URLs, ServerGroup returns all
11 backend keys; handled (patcher rewrites the literals, RouterService answers locally) and it is the single critical
gate. (2) HTTP `/api` V1 — 15 live services, ≈217 endpoints (ugc 80, social 35, benefit 24, account 17, rank 12,
battle-statistic 11, bytes-storage 7, recall 8, battle-pass 6, message 5, dun-163 5, pay 3, third-party 2, push 1,
destroy 1); only `account/ReqLogin` (the one hard gate) + `IsAccountNameExist` are typed; everything else is a shape-
valid empty fallback the client accepts → the whole `/api` surface is non-blocking, the gaps are dead features (UGC,
ranks, mail rewards, stats, reward claims, upload→readback). endpoints.json covers 97/217 (ugc/recall/push/pay/dun-163
survive on naming convention). (3) NetworkV2 gateways (UGC 82 / MSG / PAY, `*.WebResponse`) → generic empty 200
(empty-body parse unverified). (4) KBE — control messages + login chain + heartbeat + guild-init + 9 buys + equip all
handled/device-confirmed; ~75 reqXxx inert (log-and-ignore), incl. matchmaking and `reqLoadSingleGame`. Hard
constraint: reply aliases are HTProtect-encrypted and known only for the handled subset — recover before answering.
(5) Photon — 100% satisfied by `offlineMode` for bot matches; zero server code needed; real/LAN = non-goal. (6) SDKs —
accept-and-drop, none blocks. Prioritized 12-item gap list in the doc. KEY LINK to offline matches: the mode-select →
match lobby managers attempt a LIVE Photon connect (hang on OnConnectedToMaster) — fix is `offlineMode` + intent at
those entry points; and single/story mode is a ONE-reply server-controlled path (`reqLoadSingleGame` →
`onLoadSingleGameResult`, local scene) once its reply alias is recovered — the cleanest offline-match win.

**embINF1 (2026-12-07): infra gaps #2 + #1b — schema-verified endpoint table embedded in the server; single/story
mode via KBE.** Server-only build on the known-good embEQ4/embDBG4 loader (unchanged, 66a163e3…).
(#2) Root cause of the old 97-entry table: `svcmap.txt` was STALE (an older `svcmap()` wrote a garbage calls column on
116 of 238 lines, so `endpoints()` kept 23). Regenerated with the current generator (needed
`out/game/{libil2cpp.so,global-metadata.dat}`, symlinked to `rbuild/game`); `endpoints()` gained a schema-verified
naming-convention fallback (`{Method}Response|Res` in the service's protocol namespace, written only if the type exists
in the rebuilt schema) for the ~120 generic `CallRemoteService<TReq,TRes>` overloads whose signatures show only a `!!1>`
placeholder. Result: 129 entries = 97 typed (exact parity with the old table) + 34 convention, 0 conflicts; of 130
unique V1 fallback-routable endpoints only `account/ReqLogin` is absent — it has a typed handler and never uses the
table, so every fallback-served endpoint is now explicit. UGC's ~80 methods are NetworkV2 `Call` (bypass
FrontendService; not this table; `svcmap()` does not capture `V2.Call` yet). The in-APK server previously had NO table
on device (it loads `{DataDir}|{BaseDirectory}/content/endpoints.json`; neither exists there) and ran on pure naming
convention; the table now ships as an `EmbeddedResource` in `Cnr.Services` (conditional on the generated file,
`-p:CnrEndpointsJson=…`, a step of the embedded build in DEV-LOOP.md) and `GameServer.LoadEmbeddedEndpointTable` loads it first (files
still add/override; `ResponseNames.Add` is last-wins). Verified in the NativeAOT image (table strings present); device
breadcrumb `endpoint table: 129 entries from embedded resource` at startup.
(#1b) The complete Avatar alias table from the 2026-12-05 runtime extraction is in scratchpad
(`kbe-extract/cnr-entitydef.json`), so no new device run is needed for any KBE handler. `reqLoadSingleGame` = base
utype 80 (uint8 useRecord, int32 level) — the embEQ3 log's `utype=80 (unhandled) len=11` WAS single mode being
dropped; `onLoadSingleGameResult` = alias 39 (int32 success, uint8, int32). KbeListener now echoes success=200; on 200
the client fires `eGameEvent_IntoSingleplay` → `GS_Singleplay`, a fully local PvE scene — zero Photon, zero native
change. Match ids recorded (reqMatch 91, reqCancelMatch 95, notifyLeaveMatchBattle 96; onReqMatchResult 64,
onMatchResult 41, onMatchBattleResult 40) but reqMatch is deliberately NOT success-answered (it would trigger a LIVE
Photon connect = hang) pending the P1a runtime-chokepoint trace (in flight).
Tests: 3 new — single-mode byte-exact reply (alias 39, 200 + echo), endpoint-table file load, embedded-table load
(skips when not embedded) — 99 total, 97 pass, 2 env-gated. libcnrsrv.so dd8e03ea… (handler + table literals
confirmed in-image via UTF-16/UTF-8 grep). apksigner PASS, cert bfa12fc0…c43928. Expected: Single mode → pick a
difficulty → the local match loads; lobby/store/inventory unchanged — to be confirmed on a device.
<a id="story-device"></a>**DEVICE-CONFIRMED (2026-12-07, log dada4257): story mode works as intended.** Breadcrumbs: `endpoint table: 129 entries
from embedded resource` at startup; `reqLoadSingleGame(useRecord=0, level=1) -> onLoadSingleGameResult(200)` on the
difficulty pick; no crash. The first offline-match milestone is landed — via one server reply, zero native change.
Side-findings: a new unhandled base utype 81 (×5) = `notifySingleModeAction(int32,int32)` (fire-and-forget progress
ping; reply alias 80 `onSingleModeActionResult`) — benign (the match played through); `reqSingleModeCashGiftbox` (82 →
alias 81) is the single-mode reward box and WOULD be a dropped reward if opened — ids recorded in KbeEntityDef, no
handler yet. 866 ad/analytics SDK log lines in this one run → motivation for the SDK-removal milestone (requested).

**embMATCH1 (2026-12-07): offline BOT MATCH via the classic lobby's Match button (lever L2) — twice reviewed, to be
confirmed on a device.** Loader-only on the embINF1 server (dd8e03ea…); loader 8ea26bdd…. Five EARLY_WORD_PATCHES,
every word independently verified against the decrypted dump. In `LobbyMatchCtrl::MatchingJoinRoom` @0x3FAB9D8:
(1) 0x3FABE70 17C6D4C6→17D92CDC — the fragile tail-call to `LobbyManager::ConnectOfflineAsync` (NRE if already
offline / hangs if the peer is Disconnected) now goes to `BattleBtnControl::MatchingAIBattle`, same end state (AI flags +
Photon gameVersion + set_offlineMode(true)) from any peer state; (2) 0x3FABB60 540018A1→NOP — drop the gamemode==
KillingCompetition gate so every lobby tab takes the AI path (room mode = the selected tab's mSearchGameModeTag);
(3) 0x3FABB6C 360001C0→1400000E — always take the AI branch (mIsAIBattle regardless of level/record). In
`PhotonNetwork::set_offlineMode` @0x2EEF11C: (4) 0x2EEF1A4 54000081→NOP — drop the value==isOfflineMode early return;
(5) 0x2EEF1C8 360001C0→1400000E — skip the get_connected refusal. (4)+(5) fix the one regression both reviewers found:
without ConnectOfflineAsync's Disconnect(), a SECOND Match in a session would be a silent no-op (15 s spinner, popup)
because the result-window exit leaves offlineMode true; now re-entry follows the fresh-session path, and a genuinely
connected peer is disconnected instead of refused. Why this differs from the failed embDBG3: the launch runs from the
REAL context — the classic lobby, where LobbyManager is an active MonoBehaviour that receives the synchronous
OnConnectedToMaster → mIsAIBattle branch → CreateRoom(12,…,mSearchGameModeTag,AIMapId[record<3?0:1]) →
CreateRoomAddShadowFileFinshed (sync, system map) → PhotonNetwork.CreateRoom → local offline room → OnJoinedRoom →
battle scene → NetworkLogic spawns 11 AILogic bots. No server dependency; mode-select menu and the ranked BattleWindow
path untouched. Reviews (wf_6f0e02c9-3ea): A correctness/encoding/control-flow = ship_with_fixes (stack balanced at the
redirected tail-call, no stale-register fall-through, atomic concurrent-safe stores; MatchingJoinRoom sites cleartext at
rest → apply at tick 0; set_offlineMode sites encrypted at rest → gate polls, decoded by first tick in practice);
B behaviour/risk = ship_with_fixes (no crash paths; every failure degrades to the 15 s LobbyWaitingWindow timeout +
popup). Known/accepted: Chaos/Entertainment lobby Match buttons also become offline bot matches; map = AIMapId, not the
selected map; non-deathmatch tabs with AILogic bots are UNVERIFIED gameplay (deathmatch is the shipped bot mode); rookie
flags set for everyone (analytics/record-reset only). apksigner PASS, cert bfa12fc0…c43928. Expected: classic lobby →
Match → a bot match loads. Device breadcrumbs — boot: five `gate: … after 0 ms` lines (3 MatchingJoinRoom + 2
set_offlineMode; a word-mismatch/"NOT applied" line = stop); Match (success): LobbyManager OnConnectedToMaster LogError →
second LobbyWaitingCtrl::Enter/CreateRoom with NO UgcService::AddShadowFile HTTP → OnJoinedRoom LogError → battle scene,
no Photon UDP; failure signatures: "Can't start OFFLINE mode while connected!"; only the Match LogError then the 15 s
timeout popup (offlineMode no-op — should no longer occur); NRE/IndexOutOfRange naming OnConnectedToMaster or
GetSystemMapInfoListStruct (AIMapId/system-map table missing offline); OnConnectedToMaster early return
(isChangingToMultiplayerBuild). Also test a SECOND match in the same session. — to be confirmed on a device.

**embMATCH1 DEVICE RESULT (2026-12-07): FAILED — the match never starts; the game sits on the matching/searching
screen.** Boot was clean: all five `gate:` lines applied at 0 ms (3 MatchingJoinRoom + 2 set_offlineMode), server
ready, login/enter-world normal. During ~35 s of taps there was ZERO server traffic (no KBE base call at all, so no
`reqMatch` utype 91; only periodic social polling) and no Unity log line except two "referenced script … is missing"
warnings after one tap (a UI prefab load). No earlier device log contains any Photon/room Unity line either, so the
game does not log that activity and the expected "LogError" breadcrumbs were an unverified assumption. Not yet known
which UI path the player took (the home "Battle Now" mode menu vs the classic-lobby Match button that L2 covers).
Diagnosis workflow wf_255b3e17-259 is tracing both flows and designing native entry-trace hooks so the next device
run shows exactly which functions run.
Player confirmed the path: home "Battle Now" → picked a game mode. That is the ranked/mode-select flow (lever L1
territory), which never reaches `LobbyMatchCtrl::MatchingJoinRoom`, so the five L2 patches were not exercised. The
next build targets the mode-select flow.
**Correction, same day:** the diagnosis (wf_255b3e17-259) showed the player DID take the L2 path: Battle Now → mode
select → Classic card → classic lobby → Match. A `match_process` analytics event only `LobbyMatchWindow::MatchingGame`
can emit fired 0.7 s after the tap. The real cause was our own inverted patch at 0x2EEF1A4, which made every
`set_offlineMode` call a no-op. The spinner has no timeout in the classic lobby. Details and the embMATCH2 fix are in
docs/design/offline-matches.md.

**embMATCH2 (2026-12-07): fix for the embMATCH1 hang, plus SDK removal Phase A — expected; to be confirmed on a
device.** Loader-only change (server unchanged, `libcnrsrv.so` dd8e03ea…). Changes:
- 0x2EEF1A0 `cmp`→`cmn` replaces the inverted 0x2EEF1A4 NOP: `set_offlineMode(true)` now runs (root cause).
- 0x34AFF6C: `CheckSystemMapMD5` reports success after its own repair (pre-empts a second silent hang).
- 0x3E98F4C: the async `ConnectUsingSettings` always takes its empty-token skip (no live connect can call
  `set_offlineMode(false)` mid-match).
- 24 entry-trace hooks on the match chain, logging x0..x3, caller RVA and thread id (first 20 hits each).
- SDK Phase A: 11 entry stubs (AdsController init/load/show, LevelPlay init, ThinkingAnalytics init and
  `TAReport`, rating prompt); see docs/design/sdk-removal.md.
Reviews: A (correctness) — verifier found no defects; B (behaviour/risk) — ship with fixes; its findings (the
connect race, caller logging, four more trace targets) are applied. Loader sha256 83039daf…cb638; split
`cnr-b01embMATCH2-config.arm64_v8a.apk` signed with bfa12fc0…43928, v1/v2/v3 verified.
Expected device breadcrumbs: `gate:` lines for the three new word patches and the 11 stubs; `trace: hooked …` ×24;
on Match: MatchingGame → MatchingJoinRoom → MatchingAIBattle → set_offlineMode x0=0x1 → LobbyManager::OnConnectedToMaster
→ LobbyManager::CreateRoom → CreateRoomAddShadowFileFinshed → PhotonNetwork::CreateRoom → EnterOfflineRoom →
LobbyManager::OnJoinedRoom → CheckSystemMapMD5 → ChangeGameStateTo → NetworkLogic::Start; no LevelPlay or
ThinkingAnalytics log tags. A second match must also start.

**embMATCH2 DEVICE RESULT (2026-12-07): the match chain WORKS, the battle does not.** Every link fired in order, twice
(modes 3 and 2): MatchingGame → MatchingJoinRoom → MatchingAIBattle → set_offlineMode(1) → OnConnectedToMaster →
CreateRoom → CreateRoomAddShadowFileFinshed → PhotonNetwork.CreateRoom → EnterOfflineRoom → OnJoinedRoom → MD5 OK →
GS_Loading → GS_Mutiplay → NetworkLogic::Start. Leaving and starting a second match also worked. But in the battle:
"no bots and I wasn't on either team, I couldn't move around nor anything". Diagnosis (wf_700f4ca0-834, three
verifiers, none refuted): NetworkLogic::Start aborts with a managed exception after its entry and before
InitAllAIPlayer. Start always sends two server markers before its end (reqUpdateAvatarRecord base utype 125 when
mIsAIBattle, and reqCommonRequest OperateUserFlagsRequest for classic modes), and neither arrived after either
Start, though the KBE link was up (utype 5, a presence update, arrived 40 ms after Start). Unity swallowed the
exception because GameUILogic::Start sets Debug.unityLogger.logEnabled=false (0x355D7DC). The utype 5 call, the
cheat-protect stubs and the game-state machine are not gates. The exact throwing step is not knowable statically.

**embMATCH3 (2026-12-07): DIAGNOSTIC build — find the step that throws in NetworkLogic::Start.** Loader only (server
unchanged, dd8e03ea…). Changes: Logger::set_logEnabled forced true (0x6CC9708) and set_filterLogType stores Error
(0x6CC971C), both temporary; 23 more entry traces (Start's spawn chain in call order, il2cpp NRE/IOOR/raise
helpers, vm::Exception::Raise with exception class and message, Debug.LogError and LoadAsset with their string
argument); trace flags so the battle-only traces get a fresh 40-hit budget at every NetworkLogic::Start. Reviews: A
(correctness) no defects, one should-fix (hit budget); B (behaviour/risk) ship with fixes (a Bugly log loop through
the filter patch, refuted by its verifier but switched to the safer 'store Error' variant anyway; same hit-budget
fix). Both applied. Loader sha256 f37089bc…3fbf6; split `cnr-b01embMATCH3-config.arm64_v8a.apk` signed bfa12fc0….
What the device log should show: `E Unity` exception text with a managed stack once a battle starts, and the last
`trace:` line of the chain InitPlayer → GetCurEquippedSkin → ModeTeamAllocate → PhotonNetwork::Instantiate →
AddLocalPlayerComponent → set_team → OnChangedWeapon → LoadNavMeshScenes → InitAllAIPlayer → … before it. The
battle itself is expected to fail the same way in this build. Revert both DIAG word patches once the fix lands.
(Superseded 2026-12-10, native polish pass: both Logger word patches stay on purpose, because they are how managed
exception stacks reach the player's log, and their rows are no longer named DIAG.)

**embMATCH3 DEVICE RESULT (2026-12-07): the abort is named.** `E Unity: NullReferenceException` at
`NewUserDataPrefs.GetEquippedSkin ← SkinConfigManager.GetCurEquippedSkin ← NetworkLogic.InitPlayer ← NetworkLogic.Start`,
both battles; traces InitPlayer → GetCurEquippedSkin → NRE helper (lr rva:33d4210) agree. Cause: our server sent
AvatarData.equippeds without EquippedData.skins (field 3), so the client's skin list was null (0x33D4110 cbz → throw
0x33D420C). The same NRE also fired at every login, in the home-screen character preview. The diagnostic logging
worked as designed.

**embMATCH4 (2026-12-07): server fix — expected; to be confirmed on a device.** Server only; the loader is the
embMATCH3 diagnostic loader, unchanged (f37089bc…), so any next battle-path exception is logged. Changes
(audit wf_623808f0-37f, 4 auditors + 2 verifiers): EquippedData always carries weapons (12 00 when empty) and skins
(1a 00, empty, so the client falls back to its own SystemConfig default skin, the first free skin = 48 offline);
AvatarData always carries props (1a 00 unless weapon effects). An empty weapons list would otherwise be the next NRE
(GetEquippedWeapons from InitPlayer, and the first-equip handler); several lobby props readers also throw on null.
Fields left absent on purpose because absent and empty behave alike: achievements, singleData (story mode
unaffected), abyssData, survivalModeProps, specialFlags, homelandShared, EquippedData.weapons_2 and obsoleteArmors.
Bytes cross-checked with google.protobuf against the game's descriptor; tests 96 pass. Reviews: A and B, no defects
(two comment fixes applied). libcnrsrv.so ea7ebae0…; split `cnr-b01embMATCH4-config.arm64_v8a.apk` signed bfa12fc0….
Expected on device: no GetEquippedSkin NRE at login or in battle; in battle the traces continue past InitPlayer to
PhotonNetwork::Instantiate, AddLocalPlayerComponent, set_team, LoadNavMeshScenes, InitAllAIPlayer, 11 × InitAIPlayer,
ReqUpdateAvatarRecord and AddOrUpdateCustomFlag (the server also logs base utype 125 and OperateUserFlagsRequest).
If the player has no equipped weapons, the client's own empty-loadout auto-fill should arm them (unverified).
Follow-ups noted by the audit (not in this build): the server models equip slots by Slot, the client by list
position; validate equipped weapon ids against owned weapons; skin equipping (base utype 48) is not modelled.

<a id="embmatch4-device"></a>**embMATCH4 DEVICE RESULT (2026-12-07): bots spawn and play.** The player reports the match starts with bots
that move and fight, so the GetEquippedSkin NRE is gone. Two new problems: in some matches everyone spawns outside
the map, and at the end the result screen spins forever.

**embMATCH5 (2026-12-07): spawn + result screen — expected; to be confirmed on a device.**
Spawn: no-team modes (CheckIsNoteam mask 0xCB3 → modes 3,4,7,8,10,13,14; everyone on team 1, noteam) ask
the SpawnPositionManager for list 2 (NoTeam_Spawn, birth blocks 0x8003). The offline AI maps 33 and 1 have no 0x8003
blocks, so the list is empty. Bots got AILogic::GetSpawnPosition's zero-vector fallback (world origin, off the
NavMesh: "Failed to create agent") and the player the cached default spawnPoint (0,3,0), the map corner. Fixes:
- Bots: two loader words in AILogic::GetSpawnPosition, 0x322DFB8 `b.ne` → `mov w9,#3` and 0x322DFD4
  `mov w1,wzr` → `csel w1,wzr,w9,eq`: cop → list 0, robber keeps its own branch (list 1), any other team → list 3
  (all_Spawn = every cop/robber/solo/seeker/hider point; 20 on map 33, 28 on map 1). Covers first spawn and respawn
  (AILogic::Respawn is the only caller).
- Player: a 7-word trampoline on OnlinePlayerSpawn's list-2 case (0x32FCCC8 → `b tramp`): a null or empty
  NoTeam_Spawn falls back to the stock list-3 case; a non-empty one takes the stock path. So maps that do have solo
  points keep them (review B: patching Player_Base::GetSpawnPoint to list 3 directly would have widened spawns
  globally, for the boss/abyss/guild/match classes too). Player_Mutation's list-2 teams get the same fallback. Loader log: `spawnfb: OnlinePlayerSpawn(2) empty
  NoTeam_Spawn -> all_Spawn @…` (or `spawnfb: NOT applied`).
Cop/robber paths are byte-identical, so mode 2 is unchanged. Players and bots can still share a start point
(DetectGround's overlap check, same as stock team modes); spawn invincibility softens it.
Result screen: MutiplayResultWindow sends CommonRequest `CompetitionResultRequest` and resends every 5 s (12 times)
until a CompetitionResultResponse arrives; InitRewardAndRating dereferences Rewards unchecked. The server now
answers every request: errorCode Success, rating S on a win / C otherwise (an unreadable request also gets C and an
empty RewardList, never GameRatingTag.Nil), Rewards = Coin (100 + 10·kills + 5·assists + 100 on a win) and Exp
(50 + 5·kills + 50 on a win), each capped at 2000. Display-only: the result flow never calls AddRewardsToUserData,
and offline coins are already 2,000,000,000 and level 100. OnCompetitionResult ignores repeat answers (isShow), so
answering every retry is safe; extraResult is null-checked, so it stays absent. Also answered with empty bodies:
`TryAddWeaponRelationRequest` (callback only logs) and `TryReceiveBattlePassExtraRewardsRequest` (modes 9/17/18/20
show a modal spinner for it; isSuccess=false closes it and hands 0 exp to the callback).
New ResultCodec.cs; EquipCodec.CommonResponse is the generic wrapper, and equip bytes are unchanged (tested).
Tests: 107 pass, 3 skip. Reviews: A (correctness) and B (behaviour/risk), no blockers; fixes applied (rating C on
unreadable requests, the spawn fallback design, the battle-pass answer, comments).
Known gaps (not in this build): modes 9 and 19 wait for GetBattleSoloResultRequest / GetBattleResultRequest
instead (unhandled); the video double-reward buttons send CompetitionExtraRewardRequest if an ad ever completes
(ads do not load offline); free-for-all rating follows the client's isWin only.
Final verifier (adversarial, tramp + battle-pass): no blockers; nits applied. libcnrboot.so 112d9a0d…, libcnrsrv.so
ecff5db9…; split `cnr-b01embMATCH5-config.arm64_v8a.apk` signed bfa12fc0….
Breadcrumbs: loader gate lines for the two AILogic words and the spawnfb line; server
`<- CompetitionResultRequest(win=…, kills=…, assists=…) -> Success coins=… exp=…`.

<a id="embmatch5-device"></a>**embMATCH5 DEVICE RESULT (2026-12-07): spawn fix applied, result screen works.** Loader log: both AILogic words
applied at 0 ms and `spawnfb: OnlinePlayerSpawn(2) empty NoTeam_Spawn -> all_Spawn` installed. A mode-3 (free-for-all)
match on map 33 and a mode-2 match ran with no "Failed to create agent" lines. At the end of the mode-2 match the
server logged `TryAddWeaponRelationRequest -> Success` and `CompetitionResultRequest(win=True, kills=31, assists=0) ->
Success coins=510 exp=255`; the client ran OnCompetitionResult → ShowKillingCompetitionModeResult (its "未触发彩蛋" /
easter-egg-not-triggered LogError and the ads-not-ready warning are stock noise) and the player left with
MutiplayResultCtrl.NewGame 4 s later. New, not blocking: one NullReferenceException in BattleCtrl::CheckBattleScore
(lr rva 3f6bd90) on returning home; base utype 1 (a name string, sent while typing) and
`NewExtendUgcItemLimitRequest` are unhandled.

**embMATCH6 (2026-12-07): player-like bots (Tier 3) — expected; to be confirmed on a device.** Loader only (server
unchanged, ecff5db9…). New hosts/embedded/native/ai_hooks.c (#included by boot.c), design in
docs/design/ai-behaviour.md; spec workflow wf_75d6c6e8-e4a (4 specs, each adversarially verified, plus a synthesis
with a compile harness). Contents:
- Tier 1/2 words (aim spread 0.8°→3°, slower turning, no blind through-wall acquisition, 10 m all-round radius,
  less chasing through walls, shorter bursts with more reload pauses, isOptimize behaviours, coherent left/right
  strafing on 3 m legs with a 0.61 s tick, peek-weighted Warning cycle, retaliation) minus the dropped 0x4140FA0,
  0x32307D4 and the Search backpedal 0x4140D80; free-for-all damage 1.3x→1.0x (0x387F7FC).
- Five inline hooks (b → slot → C function with the il2cpp prototype; original via trampoline): AttackState::Execute
  (peek state machine REACT→ENGAGE→DUCK→HOLD→PEEK with a capped 0.25–0.4 s reaction, last-seen recorder),
  FindHidePosition (cover = gun line AND head line blocked, same floor, ≤8 candidates, 1 s cache keyed by flags),
  FindClosetTarget (go to the last-seen position, then sweep near it, then stock), GetWalkDir (strafe/backpedal/idle
  legs for AI bots, no Unity calls), RandomJump (per-frame tick). Two-phase all-or-nothing install, per-bot table
  with weak GC handles, kill switch after 3 anomalies or if `files/cnr_no_t3` exists (checked every 300 frames). Hop
  off (T3_ENABLE_HOP=0).
Reviews (wf_de8ce37b-83a: ABI, install, behaviour lenses, each finding verified) found no blockers; fixed: cover cache
keyed by flags, head-line cover test, search ring fallback, nextTime heal on every pass-through, walk freshness,
busy stamp, hold stutter, same-floor cover, process_vm_readv probe. A fix verifier then found no blockers; its
remaining items are applied too. libcnrboot.so a3fa274e…; split `cnr-b01embMATCH6-config.arm64_v8a.apk` signed
bfa12fc0….
Breadcrumbs: `ai: <name> @rva … -> …` per word; `t3: hooked …` ×5 and `t3: 5 hooks installed (hop=0)`; in the first
match `t3: main thread tid=…` and `t3: learned klass …`; `t3: stats` about every 1800 frames (sm, ph R/E/D/H/P,
hide/close/walk, cover); failures `t3: anomaly`, `t3: KILL SWITCH`, `t3: NOT installed`, `ai: NOT applied`.

<a id="embmatch6-device"></a>**embMATCH6 DEVICE RESULT (2026-12-08): Tier 3 runs clean.** All AI words applied and `t3: 5 hooks installed (hop=0)`
at boot; in the match `t3: main thread`, the three klasses learned, then `t3: stats` every ~1800 frames with 11 bots:
by f=15697, exec 34473 (sm 34417), peek phases R/E/D/H/P = 235/229/65/37/17, cover 130 searches / 120 found
(lc 362), hide 63/72 and close 39/283 answered by the hooks, walk 111478 leg samples, kill=0, no anomaly, no crash.
About 1800 frames per 16.5 s, so the frame rate held. Mode 2 match ran to the end (CompetitionResultRequest win,
kills=32) and the result screen showed; the BattleCtrl::CheckBattleScore NRE on returning home is the same as
before. How the bots feel is for the player to say.

**embMATCH7 PREVIEW (2026-12-08): avatar/profile services + Bots v2 — expected; to be confirmed on a device.**
Preview build made before the last review round (the deferred avatar items in 430ec7d are not yet reviewed).
libcnrboot.so 2115c108…, libcnrsrv.so 96d2f6d9…; split `cnr-b01embMATCH7preview-config.arm64_v8a.apk` signed
bfa12fc0…. Server (one wave, all avatar work): name/signature/icon/frame/bubble props and their requests, records
(key 10 pinned 0), user flags restored at login, UGC slot extension, weapon level, store/custom-weapon echo and
fail-closed rows, profile /api (SetUserIcon, rank basic, own profile, battle level, match history, survival),
alias 42/79/87 pushes, login-reward handler. Loader: B1 retune (harder), B2 per-bot profiles + no wall tracking +
per-bot FOV, B3 hearing/damage awareness, B5 target re-pick, reload rush, low-HP retreat; per-group install with
markers files/cnr_no_b2, cnr_no_b3, cnr_no_b5 (global files/cnr_no_t3 unchanged).
Breadcrumbs: `t3: group … installed`/`NOT installed`, `t3: record10=0`, `t3: profile …`, `t3: stats … pht … rot= chk=
dmg= heard= repick= rush= retreat=`; server `<- reqModifyAvatarNickName(len=…) -> …`, `<- reqUpdateAvatarRecord(10, …)
-> ignored`, `NewExtendUgcItemLimitRequest -> …`.
Final review of the deferred items (wf_ebdf1d8d-9d2, wire + risk lenses, verified): 5 findings, all fixed after the
preview — per-mode running counters so record totals keep counting past the 200 stored matches (the alias 42 push
replaces the client's entry), duplicate user-flag rows collapse, the flag cap ignores stale daily/weekly rows,
comment and doc corrections. Tests 293 / 287 pass / 6 skip. These fixes are NOT in the preview APK; they ship in the
next build.

**embMATCH7 PREVIEW DEVICE RESULT (2026-12-09):** the player reports everything works except the store's armor
shelf, which was empty. Device log 09_12-09-03-46: `NullReferenceException at WarehouseCtrl.CheckWarehouseNewTips
<- EventCenter.Broadcast <- StoreArmorSelector.OnChange_ArmorType <- InitSelector`. Cause (stock bug, exposed by
opening the Warehouse before the store): the Warehouse window's listener for event 0x99B throws on a null tip
object, and the store broadcasts 0x99B (CheckStoreArmorNewTips, 0x3764768) before DisplayArmors (0x37647A0), so the
throw aborts the shelf. Not caused by the new server data (traced: no new field is read on the armor path).

**embMATCH7 (2026-12-09): final — expected; to be confirmed on a device.** Preview + the five deferred-item review
fixes (6027d58) + seven expect-checked `cbz` retargets in WarehouseCtrl::CheckWarehouseNewTips (0x3F98800..0x3F988C0)
so a null tip is skipped instead of throwing (7aba0a9). libcnrboot.so 27f005c6…, libcnrsrv.so 9fc2e947…; split
`cnr-b01embMATCH7-config.arm64_v8a.apk` signed bfa12fc0…. Breadcrumb: `showall: WarehouseCtrl::CheckWarehouseNewTips
null-safe tip 1..7` and `showall: applied 13/13`.

**embMATCH7 DEVICE RESULT (2026-12-09):** `showall: applied 13/13`; the store armor shelf loads when the store is
opened first, but inventory armor tab → main menu → store armor tab still throws the NRE in
WarehouseCtrl.CheckWarehouseNewTips (log 09_12-09-26). The tip objects are not null: the Warehouse window was
DESTROYED with its 0x99B listener still registered, so GameObject.SetActive on a destroyed object throws.

**embMATCH7b (2026-12-09): expected; to be confirmed on a device.** Loader only. `install_warehouse_tips_guard`:
WarehouseWindow::CheckWarehouseNewTips 0x4550EF4 (first word d100c3ff) → trampoline that returns when the window's
m_CachedPtr (+0x10) is 0, else runs the original. Breadcrumb `whguard: … ignores a destroyed window`. The seven
null-safe words stay. `cnr-b01embMATCH7b-config.arm64_v8a.apk`, server unchanged from embMATCH7.

**embMATCH8 (2026-12-09): buy-all store — expected; to be confirmed on a device.** Design
docs/design/store-buy-all.md (workflow wf_5f79bb85-146 research + verify; wf_caa287fa-7b4 implement + two reviews,
6 findings fixed). Loader: InitPrice BUY unlock U1 (0x37D9A94 nop) covering every store family, limited weapon-skin
and weapon-effect words, hidden characters, and a 14-word OnEvent_BuySkin body (all-or-nothing group, staged write
order) so the skin confirm sends utype 37. Server: store CommonRequests (character items, fly effects, mutation
monsters + their equip list, survival props, collect toggle) persisted and returned at login; bundle (39) blob per
armor; buys 36–39 persist before replying. Includes embMATCH7b. Tests 317 / 311 pass / 6 skip.
libcnrboot.so edfeda87…, libcnrsrv.so 9f4fc0c9…; split `cnr-b01embMATCH8-config.arm64_v8a.apk` signed bfa12fc0….

<a id="embmatch8-device"></a>**embMATCH8 DEVICE RESULT (2026-12-09):** purchases work (log 09_12-10-18: BuyCharacterItem, ActiveFlyEffect,
EquipFlyEffect, ModifyEquippedCharacterItem all Success; `showall: applied 22/22`, `showall-group … 14/14 applied`),
but after buying, the inventory list went empty: NRE in UIWrapContent.CacheScrollView ← WarehouseWindow.OnRefreshList_Weapon.

**embMATCH8b (2026-12-09): expected; to be confirmed on a device.** Loader only (server = embMATCH8). Root cause (review
wf_809b7dc8-2d7): stock Show/Hide do call OnAddListener/OnRemoveListener; the embINV forcehook adds a second copy of the
26 WarehouseWindow listeners, and Hide removed only one, leaving a copy on the destroyed window. New
`install_warehouse_unlisten` (WarehouseWindow::OnDisable 0x45510C0, first word a9be57fe) removes the forcehook's copy
right after the stock removal. Breadcrumb `whunlisten: … removes the forced listeners`. Follow-up: drop the now-redundant
forcehook once a device log shows OnEnable completing (handlers currently run twice while the inventory is open).
libcnrboot.so 9370a690…; `cnr-b01embMATCH8b-config.arm64_v8a.apk`.

<a id="embnav1"></a>**embNAV1 (2026-12-09): generated bot navigation for every system map — expected; to be confirmed on a device.**
Design docs/design/navmesh.md (research wf_b44b2e7f-01f; implementation + two reviews wf_fd5aea1f-463, 12 findings
fixed). Generator tools/navgen (DotRecast; VAND v16 tiles; NavPoints; bundle + catalog writers; patcher step
NavAssets) and loader map selection (hosts/embedded/native/mapsel*.c/h). On the player's copy: 64 maps generated and
validated, 62 delivered (stock 1/33 kept), bundle 4 625 110 B, catalog +249 entries; host metrics: stock tiles 8/8
byte-identical round trip, map 1 IoU 1.000, map 33 IoU 0.902.
Delivered as TWO APKs (the bundle lives in base): `cnr-b01embNAV1-base.apk` = cnr-b01-base + catalog + bundle +
assets/cnr/nav_ready.txt (pools 1), `cnr-b01embNAV1-config.arm64_v8a.apk` = embMATCH8b + mapsel loader
(libcnrboot 2a41f00a…, libcnrsrv 9f4fc0c9… unchanged). Pools: KillingComp {1,3,5,28,33,55}, PartyWars {1,15,59},
Ghost {33}, FFA/ArmRace none (spawns on several islands → 33); one map per app session (session lock).
Breadcrumbs: `mapsel: nav marker ok …`, `mapsel: mode=… pool=… pick=…`, `mapsel: LoadNavMeshScenes map=… nav=yes`.
Kill switch: files/cnr_no_mapsel (restart the app). Device order: first team match after a fresh start (random pick).

**embONL1 — the online/avatar system offline; expected; to be confirmed on a device.**
Design docs/design/online-full.md. Server only (the loader is unchanged); no APK built yet. Seven steps on
`wip/embedded-server`: foundation (persisted `OnlineState` with migration, CommonRequest and KBE base-method
registries, refusal table, reward engine, periods, alias 26 / alias 79 builders with one ServerSwitches owner, login
push plan); the runtime game-config reader over the player's own APK (ZIP, UnityFS, LZ4, SerializedFile, TextAsset
decoders; git-ignored generated partials for client-baked tables); inventory (equip and cosmetics with the ownership
seed, weapons, badges, single mode); rewards and events (coupon skip-ad path, free gifts, chests, coupon shops,
special offers, COCGacha, FestivalGacha, cumulative recharge, DailyBattle); battle pass and tasks; homeland, guild,
friends, mail and chat; UGC and bytes-storage (index in the account, blobs on disk, GET routes). Integration: every
CommonRequest kind with a constructor site (165) has an owner (111 feature handlers, 41 refusal-table entries, 13
explicit listener cases); a handler that throws or declines still answers with an empty response of its class and
never drops the connection; `OnlineEndToEndTests` runs login, one happy path per feature group through the real
KbeListener and FrontendService, a relogin and the login blobs. Tests 596 / 573 pass / 23 skip without `CNR_XAPK`;
`scripts/build.sh test` green and the linux-x64 NativeAOT publish of hosts/embedded compiles without warnings. Two
reviews done in two rounds. Round 1 (correctness/wire, behaviour/risk, then a design-coverage critic): 6 findings and 3
P1 gaps fixed (UGC property cap, benefit pushes, single-mode saves, KBE 105/107 debris, exact PurchaseWithCoupon
product names, config read from every package APK with a start-up summary and an armor-type fallback). Round 2
(regression-focused, two refuters per finding): KBE 48 skin flag was inverted (the wire byte is isSystem); the guild-init
release (alias 29) is again sent first and on its own, and every login feature, contributor and seeder is isolated so
one failure only skips that feature; a whole-frame budget trims onConnectInitSuccessNew under 65,535 bytes; non-finite
floats can no longer stop saves. Tests 622 / 599 pass / 23 skip without `CNR_XAPK`.
Build: config split `cnr-b01embONL1-config.arm64_v8a.apk` (libcnrsrv 4992f9a9…, libcnrboot unchanged 2a41f00a…) with
the unchanged embNAV1 base APK. Device checklist: online-full.md §8.
<a id="embonl1-device"></a>**embONL1 device result (log 10_12-07-56): online features answered; firing range, workshop and custom mode hung at
loading — a base-APK regression from embNAV1, not the online wave.** The embNAV1 base was built from the base that keeps
the Play-Asset-Delivery runtime on (`CustomAssetPacksData.json` lists ff_late, `settings.json` has
`PlayAssetDeliveryInitialization`), so every ff_late bundle (gameplays_weapontest, scene_ugc, homeland assets, lobby
UI textures) resolved to `files/pad_pack_not_ready/...` and never loaded; logs before embNAV1 have no such line. Fix:
`cnr-b01embONL1b-base.apk` = the embNAV1 base with both files taken from the no-PAD base (`{"Entries":[]}`, `[]`);
catalog, nav bundle and nav marker unchanged. Expected; to be confirmed on a device.
<a id="embonl1b-device"></a>**embONL1b device result (log 10_12-08-12): no PAD misses; the workshop opens and saves** (AddUserFile, two ModUserFile saves,
custom-weapon upgrade/reset mirrored), homeland/fishing/Colee shop, card chest, cosmetic equips and newbie rewards answered. Open:
fish weight 0 on commit; ArmorReforgeWindow.OnLockBtnClick index error (reforge refused, empty property list); AILogic.RandomJump
NRE (in progress). Next: read-only official workshop bridge (research running) and removal of Lantern Wishing / Pumpkin Party.
**embONL1c build** — config split `cnr-b01embONL1c-config.arm64_v8a.apk` (libcnrsrv 610530d7…, libcnrboot 7e459029…) with the
unchanged `cnr-b01embONL1b-base.apk`. Since embONL1: S3/STORAGE addresses carry the HTTP port (palette/workshop downloads),
battle-credit coupon packs and client coupon prices, Lantern Wishing / Pumpkin Party removed, RandomJump null guard and its gate
word only with H_TICK, fish weight handling (junk rows have no weight by design), working armor reforge for system armors
(61-row client attribute pool), patcher PadOff step + verify. Two reviews (server; loader + patcher): no findings. Tests
653 / 630 pass / 23 skip. Expected; to be confirmed on a device.
Fish weight 0 (same log): not a decoding bug. The committed fish was id 2, one of the three junk rows of
AllHomelandFishAttribute (ids 1-3) that carry no minWeight / maxWeight (fields 8 / 9 absent); the decoder reads both as
fixed32 floats, as all.fds declares, and the weighted rows decode to their kg ranges. The client prints the weight only
when it is > 0 (HomeLandWindow.PopHomelandFishingSuccessNode 0x43EC44C), so weight 0 is the intended path for junk.
The two earlier throws of that log (fish 6, fish 3) sent no CommitFish (client side). CommitFish now logs why a weight
is 0, keeps the weight inside the configured range after rounding, and has end-to-end tests from synthetic config bytes
(stored, returned, pushed). Expected; to be confirmed on a device.
Coupon products (same log): `PurchaseWithCouponRequest` refused `battlecreditsmiddle` (developerInfo empty), the only
refused product in it. The client's battle credit packs are exactly `battlecreditssmall` / `battlecreditsmiddle` /
`battlecreditsbig` (PurchaseWindow's battle coin tab and QuickIAPWindow, both with an empty developerInfo); battle
credits are PropsType 37 EnergyPoint. The catalog now sells them for 1000 / 2200 / 4600 EnergyPoint (the amounts the
client's own money-flow report gives) at 300 / 600 / 1200 coupons, and every fixed-name product is charged its price
from the client's coupon price table. Expected; to be confirmed on a device.
Bot NRE (same log): one `NullReferenceException at Game.PL.AILogic.RandomJump ()`, thrown from stock RandomJump's jump
branch (lr 0x322E3F0 = the throw call after `ldr x0,[x19,#0x20]; cbz` at 0x322E370) right after a bot was spawned.
Ours, but not the navmesh: stock never calls RandomJump (AILogic.Update gates it on isOptimize, which nothing writes);
our Tier 1 word at 0x322E150 forces it every frame from the first Update, while mNetPlayerController (+0x20) is stored
only when the async AILogic.Init reaches InitComponnets. A 2-8% jump roll in that window threw (once per bot at most,
since jumpTime is advanced first). Fix in libcnrboot: H_TICK calls stock RandomJump only once +0x20 is set (logs
`t3: RandomJump skipped while mNetPlayerController is null` once); bot behaviour is otherwise unchanged. The 0x322E150
word now waits for the core Tier 3 group (H_TICK) and is skipped when Tier 3 is off (files/cnr_no_t3) or refused (log
`ai: isOptimize 1/5 ... NOT applied: H_TICK not installed`), so Update keeps stock's closed gate there and the forced
RandomJump never runs unguarded; every other Tier 1/2 word is unchanged. Host self-test covers the guard and the word
gate. Expected; to be confirmed on a device.
Armor reforge (same log): two `ArgumentOutOfRangeException at Game.View.ArmorReforgeWindow.OnLockBtnClick`. The list is
the window's `lockItems`: InitLockState (0x4522100) sets canLockCount from the armor's non-special attributes (1/2/3 ->
0/1/2) and leaves it 0 otherwise; the server sent every system armor an empty SystemArmorExtraData, so canLockCount stayed
0 and a lock tap read `lockItems[0]` on the empty list. The pool does exist in the client: ArmorAttributeToolClass's
static (PropertyType, WeaponType) -> (min, max) table (0x37BC388, 61 rows), and 445 of the 464 system_armor rows are
rinseable with no fixed attributes. Now every system armor has three attributes from that table (initial ones derived
from avatar id + armor id; changes stored per armor), sent at login (AvatarData 10), in the buy replies (aliases 14/15)
and in armor rewards (Reward.extraData). ReforgeArmorRequest answers Success + systemArmor{properties, tempProperties}
(lock indices kept, specials kept, free reforges counted under daily key 9); KBE 41 saves or discards and answers the
resulting attributes; 42 (attribute exchange) and 43 (card inlay) are mirrored on system armors. Custom (UGC) armors are
unchanged (attributes live in the UGC file; reforge refused with the empty response). Expected; to be confirmed on a
device.
Workshop archive, step 1 (probe slice; design: read-only, no login, empty token first, one-time archive on the
player's PC): new PC tool `tools/workshop-archive` (`cnr-workshop-archive probe`, `scripts/build.sh workshop-archive`),
the only outbound code in the repository and referenced by no server project. One send gate checks the final bytes of
every request: hosts only the front literal (no override) and the router's FRONTEND / S3 (public
names or addresses, also after the tool's own DNS lookup, behind a system proxy too), POST only `/router/ServerCheck` (constant body: `GOOGLEPLAY`, `v18.6.0`) and
`/api/ugc/{A1-A8}` with the token absent and the exact type_url, GET only `Share|Shadow/(Data|Preview)/UserFileX/{id}` and
`Show/UserFileUserIcon/{id}`, fixed headers, field bounds, and every id, tag, subType and cursor taken from an earlier
official answer; the request is re-encoded canonically and must match byte for byte. GetShareFileRank magicNumbers
(request field 7) must echo exactly the nextMagicNumbers (response field 3, all.fds) of the answer that handed out
the cursor for the same list, and are empty on page 1. The probe sends exactly two requests, the router check and one
Weapon / Hot GetShareFileRank page of 12 with no token (no S3 GET); it writes `probe-decision.json` (no personal
data; a transport failure is written as its kind only, never its message, which could name the player's proxy) with the decision and exit code (ACCEPTED 0, REJECTED_AUTH 10, ROUTER_FAILED 11,
UNREACHABLE 12, MAINTENANCE 13, REJECTED_OTHER 14, ACCEPTED_EMPTY 15), refuses to probe again within 24 h of a
REJECTED / EMPTY result without `--reprobe`, warns from 2027-01-17 and refuses from 2027-02-01; `--dry-run` prints every
request. Tests (fake senders only, synthetic recorded-shape answers; the real HttpClient path over an in-memory
connection): the gate table over all 81 ugc methods, the legacy WebRequest envelope, the other /api services and a
verb x host x path matrix; a seeded 120 000-case fuzz; no write type buildable (reflection, IL and string-literal
scans, project references); every probe decision row. Not run against the official server from here (port 15030 is
blocked in the build environment): the decision comes from a player's probe. Expected; to be confirmed by the first
probe-decision.json.
Ready-made probe programs for players without .NET: `scripts/build.sh publish-workshop-archive` builds
`cnr-workshop-archive` as one self-contained file each for win-x64, linux-x64 and osx-arm64 (single-file, not
NativeAOT; ad-hoc signed Mach-O, not notarized) and zips each with docs/workshop-archive.md. The archive tool's publish
never embeds endpoints.json (game-derived) and carries no .pdb or build path. Checked here: the linux-x64 program's
`--help` and `probe --dry-run` run in a namespace without network; the dry run opens no network socket (strace: only
the runtime's local diagnostics socket) and writes no file. The Windows and macOS programs were not run here.
Binaries are not committed.

**Workshop archive probe result (2026-12-10, player's PC):** the router answered normally (one product group); the
official `/api/ugc/GetShareFileRank` with no token answered **HTTP 401 → REJECTED_AUTH**, so listing needs a login token.
As decided, the probe stopped: no login was attempted, nothing was created. The workshop files are served from a public
object-storage bucket (downloads by known id need no token, as the client code shows); one anonymous bucket-listing
request (player-approved) was refused with AccessDenied, so the catalogue cannot be enumerated without the listing API.
Next decision (player): a single throwaway guest login for listing, downloads by known id only, or stop.

**Live official workshop, part (a): shared library + guest login (2026-12-10).** User decisions: one throwaway guest
login like a fresh install's guest start (random id made by the server, one guest per install, never the player's
account or device id), the workshop shown live on the phone (PC crawl / pack / import dropped), strictly read-only
beyond the login, the rest stays offline. New project `server/Official` (`Cnr.Official`, AOT/trim analyzers on): the send
gate, builders and router code moved out of the PC tool (`git mv`), plus the completed guest login: L1
`account/ReqLogin` (223-byte first-launch / 221-byte sign-in shape, re-checked byte for byte by rule L1), the
game-session handshake through `KbeGate` (ids 4, 3, 10, 200, 202, 206 only, in order, once each, then sealed and
closed as soon as LoginExtraData field 3 arrives), token extraction, `guest.json` / `session.json` stores (atomic;
R written before L1), the run budget (one login per PC run, at most two per phone process, at most 3 per 24 h, lock
codes make the guest unusable for good), `IRandomSource` (`/dev/urandom` on the phone, the OS CSPRNG in the PC tool) and
a managed SHA-256 for the Greetings-constant check (no System.Security.Cryptography in the library). The businessId is
looked up in candidate files of the player's own copy; nothing game-derived is committed. `GatePolicy.Live` (reads
A1-A9 with the guest token, G1-G3, never a write), A9 SearchShareFile (an official creator's page; a typed keyword only
with live search on, default off), systemTag / subType by range under the live policy (checker C5), and an
`ISeenIds` hook for the phone's persistent seen ids. The PC tool now references only `Cnr.Official`; `probe` is
unchanged, `login` / `guest-check` run the same library code (Windows and Linux builds checked: linux-x64 dry runs
here). Tests: the end-to-end guest flow against a fake account API (also one built on our own server's
`AccountHandlers`) and a fake KBE built with our server's KBE encoders (outcomes, budgets, token reuse / re-login /
TOKEN_REJECTED, timeouts with one tick per connection, loopback / private baseapp refused), rule L1, the token rule,
`KbeGate`, the frame reader, FIPS SHA-256 vectors, `/dev/urandom`, the live policy and A9, IL scans (no crypto, no
HttpClient, no P/Invoke in the library; literals pinned to `GuestConstants` / `RouterReply`). No live call anywhere;
this container cannot reach the official FRONTEND or KBE. Not yet wired into the embedded server (parts b and c).
Expected; to be confirmed on a device.

**Live official workshop, part (b): the libcnrboot HTTPS bridge (2026-12-10).** libcnrboot gains a JNI HTTPS pipe
(Java `HttpsURLConnection`, platform TLS; ABI in `hosts/embedded/native/https_bridge.h`, frozen layouts pinned on both
sides): JavaVM found lazily through `libnativehelper.so` (dlopen, API 31+), attach/detach per call, local frames,
every exception cleared and mapped by class, https only, no redirects, no caches, no cookie handler, the fixed headers
plus `Accept-Encoding: identity`, caps, timeouts clamped, at most 4 in flight, the kill-switch marker checked first.
`boot.c` hands the function table to libcnrsrv's new export `cnr_set_native_transport` before `cnr_start` (no DllImport
of libcnrboot; libcnrboot now has the soname `libcnrboot.so`). Managed side: `hosts/embedded/Live/NativeHttpsSender`
(only inside a `GatedTransport`; dedicated `LiveIo` threads; each answer freed exactly once, also for abandoned calls)
and the loopback self-check for the status page (expected `E_IO` / `UnknownServiceException` on the device, checker C2).
The PC tool's `HttpClientSender` stays the .NET transport for the PC and the tests. Host self-tests (rules, driver over a
fake transport; the JNI glue on a fake `JNIEnv` with the NDK's `jni.h`) run in `build-boot.sh`; the managed tests use a
fake table of `[UnmanagedCallersOnly]` functions; IL scans pin no libcnrboot import and the native calls to the transport
types. Build here: `libcnrboot.so` (arm64) with the three exports, `libcnrsrv.so` NativeAOT with `cnr_set_native_transport`
and no trim/AOT warnings. Nothing is sent by this part on its own (the live gallery is part c). No live call anywhere.
Expected; to be confirmed on a device.


**Live official workshop, part (c): the live gallery in the embedded server (2026-12-10).** New project
`server/WorkshopLive` (`Cnr.WorkshopLive`, AOT/trim analyzers on; wired only by the embedded host and only when the
loader handed over its HTTPS bridge): `LiveWorkshop` implements the new network-free extension point
`Cnr.Services.Online.Ugc.IOfficialGallery`. Nothing is sent at game start; the first live-capable gallery request starts,
in the background and single-flight, the one guest (`guest.json`, random R, never the phone's id), the gate
(`GatePolicy.Live`, persistent `seen.bin`), the router check (6 h) and the stored token (24 h) or one guest login; that
request waits at most 6 s and is otherwise answered local-only. Lists (GetShareFileRank incl. the official-only boards,
GetShareFileBySystemTags, GetRecommends, GetSystemRecommends, GetShadowRank, SearchShareFile as an official creator's
page; a typed keyword only with `LiveWorkshop.Search`, default off, otherwise matched in the items already seen) merge
the player's own shares first with the official items, ids mapped to `2^52 + id`, couponPrice dropped, the player's own
rating / recommend / author follow / copies overlaid; the client's int32 offsets run over the merged list, official
cursors and magicNumbers stay on the server, the official page size follows the client's count (5/10/12/30), at most
ceil(count / page) + 1 official calls per request, items deduplicated, lists cached 10 min (64 lists, 600 items, 5000
items cached). Count 5 (the rookie tip) stays local. GetShareFile / GetUserInfoByIds / GetShareFileVersionInfo read
official ids seen before. S3 GETs for official ids (previews, icons, Share/Shadow Data) go through a bounded disk cache
(`workshop-live/cache/`, 200 MiB by default, md5 / version tags, LRU) with a 2-minute negative cache; failures are 404.
"Use" (CopyShareFile, CopyShadowFile, BuySuit, BatchDownloadShareFiles) on official ids is a LOCAL copy through the
existing copy path (Data must gunzip to a message; COPY_MODEL on a weapon makes a weapon model; skins get level >= 1;
maps / map prefabs an empty property; a copiedFrom record and a local downloads delta); no official copy call exists.
Rate, view, follow, recommend and report on official items stay local. Budgets: lists 8 s, GETs 8 s, Data 20 s, copy
25 s; circuit breaker (3 failures: 10 min pause; 429 / RequestDuplicated: 5 min); a stale stored token gets one
re-login and one resend, this run's own token refused switches live off (TOKEN_REJECTED, risk GB1). Switches:
`online.json` → `LiveWorkshop` (Enabled, Search, CreatorIcons, CacheMiB, Shadows), the marker `cnr_no_live_workshop`
(files dir or the external files dir), the status page buttons (off / on, bridge self-check) and the end of life (from
2027-01-16 the first unreachable failure writes `ended.json`; from 2027-02-01 nothing is sent). Also fixed for the local
gallery (checker C4): a list never answers nextCursorId 0 with a full page (a board of exactly 12 own shares no longer
repeats). Tests: a synthetic official catalogue and a pool of fake game-session servers below the gates (merge and
offsets, page sizes, dedupe, lazy login, token reuse / re-login / TOKEN_REJECTED, no business id, budgets, breaker, 429,
marker / settings / status toggle with byte-identical local answers, end of life, disk cache and negative cache, copies
per type, local writes with the overlay, every ugc method with marker values that never leave, log redaction, the
GameServer wiring) and IL scans (no crypto, no outbound client, no socket, no P/Invoke, no request built outside the
library; Cnr.Services references neither Cnr.Official nor Cnr.WorkshopLive). No live call anywhere; this container
cannot reach the official FRONTEND or KBE. Expected; to be confirmed on a device (LD4-LD12, LD-C3/C4/C7/C8/C13).

**Live official workshop, part (d): docs (2026-12-10).** New behaviour-level page
[design/workshop-live.md](design/workshop-live.md): the four binding decisions, what the player sees (merged lists,
previews through the cache, creator pages, search local unless `LiveWorkshop.Search`, "use" = a local copy, rate /
follow / report local), when traffic happens (nothing at start, lazy session, budgets, end-of-list rules), the guest
and its token (random id, reuse, at most 3 logins per 24 h, one guest ever), the exact list of what leaves the phone and
what never does, what is stored in `workshop-live/`, the off switches (status page, marker, `online.json`), the
shutdown rules (2027-01-16 / 2027-02-01), the open points (GB1, LU1) and the **device checklist** (18 items at the time: LD1-LD12
with the checker's changes LD-C3/C4/C7/C8/C13; LD2 answered from the manifest). `workshop-archive.md` is trimmed to the
PC probe tool (`probe`, and the optional `login` / `guest-check` with their exit codes) with a pointer to live mode;
the archive crawl / pack / import is dropped. PLAYER-SETUP step 0 now points to the live workshop; MODULES links the
page. Docs only; no code changed. Expected; to be confirmed on a device.

**Live official workshop: review fixes (2026-12-10).** (1) The PC tool's `login` / `guest-check` commands are removed
(with GuestCheckRunner, GuestDecision and the tool's CSPRNG source): they made a second, PC-side guest per output
folder, against binding decisions (1) one guest per install, its random id made and stored by the embedded server, and
(2) live on the phone only, the PC side kept to the probe. `cnr-workshop-archive` has one command, `probe` (no login,
no token); an IL test pins that the tool references no guest / session / game-session / random-source type and never
attaches a session to a gate. The unused PC session gate policies and guest outcomes are gone; the shared guest login
stays covered by synthetic tests driven the way the phone drives it (GuestLoginTests, plus an unreadable-guest-file
test of the live session). (2) libcnrboot's HTTPS bridge clears the OutOfMemoryError that a NULL GetStringUTFChars
leaves pending (jx's class-name lookup, the loopback echo dump); the JNI host test covers both. (3) The game-session
frame reader caps one frame, not the buffer: a legal frame at the 4 MiB cap may arrive in one read with the start of
the next frames. (4) The 10-minute list TTL refreshes a list only on a first-page request, so a deeper page after the
TTL is never cut short. (5) Only 403 / 404 S3 answers are negative-cached; timeouts, transport errors, 5xx and 429 are
retried. (6) BatchDownloadShareFiles and BuySuit fetch official items in parallel (at most 4) under one 25 s deadline
and return what arrived; BuySuit writes no copy after the deadline plus a 2 s grace. Synthetic tests only; no live
call. Expected; to be confirmed on a device.

**embLIVE1 build (2026-12-10)** — config split `cnr-b01embLIVE1-config.arm64_v8a.apk`, built on top of embONL1c.
- libcnrsrv 4706251c… adds the live read-only official workshop.
- libcnrboot 3b25eff0… adds the Java HTTPS bridge.
- Install it with the unchanged no-PAD base `cnr-b01embONL1b-base.apk`.
- Signer SHA-256 bfa12fc0…c43928 (v1/v2/v3).
- Tests: 961 total, 960 pass, 1 skipped, run against the local game copy (CNR_XAPK, CNR_PROTOS, CNR_FF_LATE set). Loader host self-tests pass: https_pure 261 checks, JNI glue 302 checks.
- Every live-workshop item is expected; to be confirmed on a device. The checklist is in docs/design/workshop-live.md (items 1-18).
- Risk GB1 is the deciding check: whether the official server accepts the guest token after the game-session socket closes (item 9).

**Live official workshop: the guest's game session is held open while browsing (2026-12-10, design §K + §K checker).**
The embLIVE1 device run answered GB1: official reads with the guest token kept working after the game-session socket
closed, but only for a while (accepted about 11-12 s after the close, refused 55 s after it); the code then logged
"TOKEN_REJECTED: this run's new guest token was refused on its first read" (wrong: it had served reads) and switched
live off for the run, so the gallery showed no official creations from then on. User decision D6 (binding, replaces
"disconnect after the token"): keep the connection open while the workshop is in use, sending nothing but the stock
keep-alive, and close it after 2 minutes without workshop use. Built:
- `KbeGate` keep-alive phase: after alias 23 on this run's baseapp the gate accepts exactly one frame, the bare stock
  tick `CE 00` (`Baseapp_onClientActiveTick`, id 206, msglen 0), on the held connection only, at most once per 15 s
  counted per login (the stock client's one `_lastTickTime`), on a monotonic clock; everything else is refused before
  the socket; a sealed gate never re-opens. The handshake's own tick uses the same run-level rule.
- `KbeKeepAlive` (Official): one pump task per held connection, the only reader and writer after the hand-over. Ticks
  every 16 s (the stock effective interval); reads and discards every pushed frame undecoded (large bodies skipped
  without allocating them), never answers; closes on 2 min idle, 4 h max lifetime, the switches (polled every 5 s and
  at once on a switch change), the stock "no 47 for the previous tick" rule (TickTimeout), 517 (Kicked), 512 / 508 for
  the guest's own entity (EntityDestroyed), 522 / 523 / unknown id / malformed / over-cap frames (Protocol), > 1 MiB in
  60 s or > 64 MiB (InboundCap), EOF / reset, a frozen app (Stalled) and a gate refusal (Internal, never retried). Waits
  are >= 50 ms and the losing timer is cancelled.
- `GuestSession` (WorkshopLive): states Closed / Opening / Open with a generation per login; the token in memory only,
  bound to its generation with its good-read counts; workshop activity (every live entry point, also cache hits) moves
  the idle clock and never opens or sends; closes are non-blocking (the gate seal closes the socket at once), a switch
  off during the handshake cancels it before the next frame; our closes drop the token, server-ended closes keep it
  until it is refused. Auth rejections are classified (HTTP 401, TOKEN_INVALID, errorCode 4 on lists; HTTP 403 and
  errorCode 4 on by-id reads are not token events): REFUSED_FIRST_READ (one fresh login; twice in a row ->
  `TOKEN_REFUSED_FIRST_READ` off), EXPIRED (one login + one resend), DIED_WHILE_OPEN (one login + one resend; twice in
  10 min -> `TOKEN_DIES_WHILE_CONNECTED` off); each logged with token age, good reads and the session's tick / ack
  counts. `SESSION_DROPPED_REPEAT` is a diagnostic only.
- Logins: only from a player request that needs a tokened read (S3 GETs need only the router), at least 60 s apart,
  at most 8 per process and 16 per rolling 24 h; otherwise local-only with `LOGIN_CAP: ...`. No `session.json` any
  more (an old one is deleted unread). `IOfficialGallery` is `IAsyncDisposable`; `GameServer.DisposeAsync` (cnr_stop,
  tests) closes the held session; on the phone a killed process needs nothing.
- Status page: `game session: open ... (ticks, acks, last ack; idle n s of 120)` / `closed ... ago (reason)` and
  `guest logins: this run n of 8, last 24 h n of 16, next allowed ...`. The loginapp address is no longer logged.
- Tests (synthetic, recorded-SHAPE fakes, a virtual monotonic clock; no live call): the keep-alive gate (every other id,
  byte and pace refused; fuzz), the pump (ticks exactly every 16 s for 10 min, idle close at 120 s with nothing left
  running, pushes split at every byte and coalesced, push flood, no acks, kick / FIN / reset / protocol / own entity,
  forced gate refusal without a busy loop, stall, a 4 MiB push skipped without allocating it), the session end to end
  (10 min browse on one login, idle close and reopen = fresh login, S3 GETs and timers never log in, wall-clock jumps,
  kick with the orphaned token used until refused, a server that drops every session (8 logins at >= 60 s, no off),
  token died twice, 4 parallel refusals = one login, a read racing an idle close, a token dropped before the send, 403
  and errorCode 4 handling, every off switch, switch-off during the handshake, 200 rounds of parallel switch-offs
  without deadlock, GameServer dispose, the daily cap across restarts, log / status privacy) and NativeAOT reference
  checks. 1005 tests, all pass (1 skipped with the real-game variables set). libcnrsrv.so rebuilt with build-srv13.sh
  (no warnings); libcnrboot unchanged; not yet packaged into a config split.
- Every device claim is expected; to be confirmed on a device: whether the token stays valid while the connection is
  held (H1) and whether the official server keeps a guest that only ticks. Checklist items 4, 7, 9 changed, 19-23 new
  in docs/design/workshop-live.md.

**embLIVE1 device result (2026-12-10).** The guest login worked: account step, game session, token. Official reads with the token worked after the game-session socket closed, so risk GB1 is answered "yes, for a while": the token was last accepted about 12 s after the close and refused (HTTP 401) about 55 s after it. The old code took that 401 for a first-read refusal and switched live off for the run, so the gallery emptied. Fixed in c45c9fb and d4ca928: the session is held open while the workshop is in use (stock keep-alive `CE 00` every 16 s, closed after 2 min idle), and 401s are classified.

**embLIVE2 build (2026-12-10)** — config split `cnr-b01embLIVE2-config.arm64_v8a.apk`.
- libcnrsrv 21197c54…; libcnrboot 3b25eff0… (unchanged).
- Install it with the unchanged no-PAD base `cnr-b01embONL1b-base.apk`.
- Signer bfa12fc0…c43928.
- Tests: 1010 total, 1009 pass, 1 skipped (real-game env vars set).
- Expected; to be confirmed on a device: device checklist items 19-23 in docs/design/workshop-live.md.

<a id="emblive2-device"></a>**embLIVE2 device result (2026-12-10).** One 10-minute live session on the phone, read from the device log (no player
data copied here):
- (A) The held game session worked: open 602 s, 37 keep-alive ticks and 37 answers, 69 accepted official reads, no 401.
  It was then closed as `Idle ... no workshop use for 120 s` although the player was still in the workshop editing
  their own files (a local `ModUserFile` 0.9 s before the close): only gallery calls counted as workshop use.
- (B) The re-login 27 s later passed the account step, the loginapp and the baseapp hello, then got
  `onLoginBaseappFailed` code 8. That code is `SERVER_ERR_BUSY` in the client's own error table and upstream KBEngine;
  at loginBaseapp it means the account is still listed online while its old session is being destroyed. The stock
  client handles it like any baseapp failure (a full re-login after 2 s, up to 5 times). Our code counted it as a
  breaker failure, and the 60 s login spacing then left lists empty for a minute: an expired list was cleared before
  the login check.
- (C) 266 client NullReferenceExceptions: 199 in `UGCItemInfo.InitUGCData` while scrolling, 58 in the list callbacks
  (GetShareFileRank 45, GetRecommends 12, AddUserFollow 1), 7 in `UGCPreviewWindow.ShowDetailPanel`, 2 in
  `OnDownloadBtnClicked`. The cause, from the disassembly: `ShareFileData.extraData` was null. Our rewrite dropped
  field 28 from every official item without system tags, and own shares never had it. Four stock methods read
  `extraData.couponPrice` without a null check. Tag lists (all items tagged) had 0 errors in 27 replies.

**embLIVE3 build (2026-12-10): the embLIVE2 fixes.** Every item below is expected; to be confirmed on a device.
- (C) Every ShareFileData the server sends carries field 28 `extraData`: the official tags as sent (empty when there
  are none, bytes `E2 01 00`), own shares with their stored tags. A coupon price is never sent (a non-zero one opens
  the coupon purchase dialog). A weapon's property always carries `16 extraData`; it is added on serve only when
  missing, and the stored or cached bytes are not changed (ShowDetailPanel reads its level unchecked). The `[api] <-`
  lines of the share lists count `n with an empty extraData`.
- (A) Workshop presence: libcnrboot's existing `GameStateManager::ChangeGameStateTo` trace row gets a per-hit handler
  that passes the state to a new libcnrsrv export `cnr_game_state` (looked up with dlsym; no allocation, lock or
  logging in the handler). Workshop states are 9-16, 19, 20 and 26; states 4 and 18 inherit the previous one. While the
  player is inside, the idle clock does not run, up to 30 min without any request (`WorkshopSceneIdleCap`). After
  they leave, the session closes 2 min later. Every `/api ugc/*` call and every UGC file GET (own files included) moves
  the idle clock; none of them opens a session or sends anything.
- (B) No login within 60 s after a held session closed (`ReloginSettle`; not after a token refusal): `SETTLE: ...`.
  Code 8 / 10 on onLoginFailed / onLoginBaseappFailed is the new outcome `KBE_SESSION_STILL_HELD`. It is not a breaker
  failure and does not switch live off. Backoff after it: 60, 90, then 120 s; after the 4th answer, a 10 min hold
  (`SESSION_STILL_HELD_REPEAT`). The episode resets at the next successful login. Logins still happen only on a player
  request, within the same caps. Lists are served stale instead of empty: an expired list is refreshed only when a
  login is possible now, served as it is up to 60 min (`StaleMax`), and restored when a refresh brings nothing.
- Diagnostics: `re-login N s after the previous game session closed (<reason>) -> OK | <outcome> code C (<name>)` on
  every login. The denial log is deduplicated on the reason without its countdown. The status page shows "in the
  workshop for ... / left the workshop ... ago" and the "still held" count.
- Read-only policy unchanged: nothing but the stock keep-alive on the held socket, no writes, no new frame type.
- Tests: 17 new synthetic tests (`EmbLive2Tests`). They decode our replies and assert id, extraData without a coupon
  price, creator.details and a weapon's property extraData. The data is a mixed synthetic catalogue (tagged,
  coupon-only, no 28, empty 28) plus own shares made through the real share path, across Rank, Recommends, SystemTags,
  the creator page, search, GetShareFile and the gallery-less local path. They also cover: presence (stays open in
  the scene; GS_Home starts the 2 min; 4/18 inherit; 18 from the lobby does not count; the 30 min cap), local requests
  moving the idle clock with nothing sent, and a fake KBE answering code 8 (also 10; 3 stays a failure). That fake
  covers: settle at 27 s with the cached page served, backoff 60/90/120 then 10 min, breaker 0, no timer login, the
  episode reset. Further tests: stale / restore / StaleMax lists, log dedupe, the export and the loader row. Six
  existing tests were changed because a login right after our own close now waits out the settle window.
- 1027 tests: with the real-game variables 1026 pass and 1 is skipped; without them 1004 pass and 23 are skipped.
  libcnrsrv.so rebuilt with build-srv13.sh (generators OK, no warnings; exports `cnr_start`, `cnr_stop`,
  `cnr_set_native_transport`, `cnr_game_state`), sha256 1b0b87af…. libcnrboot.so rebuilt with build-boot.sh (all
  host self-tests pass), sha256 2a08f80e…. Not yet packaged into a config split. Both libraries are needed for the
  presence signal; with the old libcnrboot only requests count as workshop use.
- Open for the player: the 30 min scene cap and the 60 s settle window (both estimates). Device checklist items 24-30
  are in docs/design/workshop-live.md.

**embLIVE3 review fixes (2026-12-10).** Every item below is expected; to be confirmed on a device.
- R1: backgrounding the app counts as leaving the workshop. libcnrboot traces the stock `clientapp::OnApplicationPause(bool)`
  (RVA 0x3022E78, first word `stp x30, x21, [sp, #-0x20]!`) and passes the pseudo-states -1 (paused) / -2 (resumed) to
  `cnr_game_state`. While paused the player is outside the workshop (since the pause): the held session closes 2 min
  later (`Idle ... the app is in the background`), not after the 30 min scene cap. On resume the last scene counts
  again (a workshop scene from the resume). Nothing is sent for it.
- R2: a `Stalled` close after the socket was silent for at least `ReloginSettle` (60 s, last ack or the open time)
  needs no settle: the next request logs in at once. A shorter stall keeps the full settle from the close.
- R3: the "still held" backoff (60 / 90 / 120 s, then 10 min) now really comes on top of the 60 s spacing: it starts
  when the spacing of the answered L1 ends (or at the answer, if later), so the next L1 is 120 s after a code-8
  login, not about 63 s. The log line gives the wait from now.
- R5: the `answered local-only (next login allowed in N s; RULE)` line after a token refusal gives the longest timed
  wait (spacing, settle, still-held backoff) and the rule, not the spacing alone (`RunBudget.LoginWait`).
- Read-only policy unchanged. Tests: 4 new, 3 changed (all synthetic); 1031 tests: with the real-game variables 1030 pass
  and 1 is skipped; without them 1008 pass and 23 are skipped. libcnrsrv.so rebuilt with build-srv13.sh (generators OK,
  no warnings), sha256 b25098b8…; libcnrboot.so rebuilt with build-boot.sh (all host self-tests pass), sha256
  d658989f…. Both are needed for R1; with the previous libcnrboot a paused app still counts by its scene.

<a id="emblive3-build"></a>**embLIVE3 build (2026-12-10)** — config split `cnr-b01embLIVE3-config.arm64_v8a.apk`.
- libcnrsrv b25098b8…; libcnrboot d658989f…, which adds the scene-change and app-pause signal.
- Install it with the unchanged no-PAD base `cnr-b01embONL1b-base.apk`.
- Signer bfa12fc0…c43928.
- Contains the fixes from 3681a95 and 5e782d5:
  - extraData is always present (this fixes the 266 client NullReferenceExceptions of embLIVE2: 209 in tiles, preview,
    download and follow, 57 in the list callbacks);
  - the session stays open while the player is in a workshop scene;
  - a 60 s settle after a close, and a backoff on KBE code 8/10;
  - stale pages are served instead of empty lists.
- Tests: 1031 total, 1030 pass, 1 skipped (real-game env vars set).
- Expected; to be confirmed on a device: device checklist items 24-30 in docs/design/workshop-live.md.

<a id="emblive3-device"></a>**embLIVE3 device result (2026-12-10).** Clean run.
- The guest session was held for 825 s, with 51 ticks and 51 acks, and no 401.
- It closed as Idle 120 s after the player left the workshop (game state 7).
- No client NullReferenceExceptions: the 266 seen in embLIVE2 (209 in tiles, preview, download and follow, 57 in the
  list callbacks) are gone.
- Small leftovers: one official suit preview took 8 s to come back 404, and the own creator icon 10000001 was requested three times and got 404 each time.

<a id="polish-pass"></a>**Polish pass (2026-12-11)** — over everything on the branch up to the embLIVE3 device result (0b0b6d5).
Fixes for real bugs and robustness problems, removed leftovers and duplication, accurate comments and docs; no new
features and no intended change to the device-confirmed behaviour. Not in a delivered build yet; expected; to be
confirmed on a device.
- Server core: AtomicFile never leaves a temp file behind, AccountStore sweeps stale ones at start; every game-path
  write uses SaveOrWarn, now including the /api login (a full disk answered 500 after the token had already rotated);
  a closed KBE connection always leaves the live registry; the KBE frame payload limit is 65534 bytes (0xFFFF is the
  client's extended-length marker); dead base-method cases and the global Ports class removed.
- Online: the event / battle-pass window only rolls forward once it has ended; a window in the future (date set
  back) is left alone again, so setting the date back and restoring it no longer wipes the battle pass (a regression
  from earlier in this pass); online.json nulls and malformed files fall back safely; shadowed refusal rows removed;
  one migrate-and-mutate, one refusal helper (Grants.Refuse) everywhere; unused state members removed (old saves load).
- UGC and live workshop: stale router status fixed, follow cap answered honestly, cancelled shares drop their rating;
  UgcStore sweeps temp blobs a killed write left behind; a repeat or capped vote no longer rewrites accounts.json;
  the embLIVE2 diagnostics and write-only fields removed. Read-only policy unchanged.
- Official client: handshake reader race, close-reason order, socket leak on connect failure and budget locking
  fixed; the dead stored-token path removed.
- Native loader: hooks share a slab of RWX pages instead of one page each (the 39 refused hooks of one launch);
  dead CNR_MINIMAL and anti-kill code removed; one branch encoder.
- Tooling: same publish safety flags for every program; generators keep an existing snapshot when they read
  nothing; random map pools on by default in the patcher, as delivered; obsolete tools/frida removed.
- Docs: a current-state block at the top of this file, the embedded build recipe in DEV-LOOP, player setup for the
  in-app server, the htstub row in MODULES, and many stale lines.
- Tests: 1074 in total; with the real-game variables 1073 pass and 1 is skipped, without them 1051 pass and 23 are
  skipped. libcnrsrv.so rebuilt with build-srv13.sh (generators OK), sha256 584d2531…; libcnrboot.so rebuilt with
  build-boot.sh (all host self-tests pass), sha256 fce97f85…. Exports: cnr_start, cnr_stop, cnr_set_native_transport,
  cnr_game_state; cnrboot_https_init / _request / _free / _state / _transport.
- Patch step: `scripts/build.sh patch` no longer requires CNR_FF_LATE; the patcher names the pack when one is missing.

<a id="embpol1"></a>**embPOL1 build (2026-12-11)** — the polish pass in a delivered build. Config split
`cnr-b01embPOL1-config.arm64_v8a.apk` = the embLIVE3 split with libcnrsrv.so 584d2531… and libcnrboot.so fce97f85…
replaced (both checked inside the signed APK); the base stays `cnr-b01embONL1b-base.apk`. Signed v1/v2/v3 with the
project key (cert bfa12fc0…4928); install both together over the current build to keep the save. Expected; to be
confirmed on a device. What to look for in the next log:
- fewer or no refused hooks at start (the slab), with the map selection guard, the NetworkLogic::Start reset and the
  scene-change signal installed;
- the battle pass, sign-in and events keep their progress (window rule back to "roll only after it ended");
- the live workshop behaves as in embLIVE3 (held session, ticks acked, idle close after leaving, no NREs);
- no new errors from the save, UGC or official-client paths.

<a id="embroom1-wip"></a><a id="embroom1-build"></a>**embROOM1 build content (2026-12-11)** — polish tier 1, the room list
and hide and seek (design: research note DESIGN_browser_hns_polish.md, outside the repo; user decisions of 2026-12-10).
Not delivered yet; expected; to be confirmed on a device. The [summary for the player, the accepted caveats, the device
checklist, tests and hashes](#embroom1-summary) are at the end of this entry; the per-stage "what the next device log
should show" lists below are kept as history and are **superseded** by that [checklist](#embroom1-checklist) (their
hook counts and the HnS row on 33 with `src=keep` are out of date).

*Stage S1: polish tier 1, diagnostics switch, log hygiene* (checker K5 scope: tier 2 stays in the backlog).
- **Official suits (A1).** A suit's `config` (ShareFileData 23, SuitConfig items) now carries mapped item ids (other
  bytes kept, unmappable items dropped), so preview (BatchDownloadShareFiles) and use (BuySuit) ask for known ids
  (embLIVE3: `0 of 5 snapshot(s)` x9 and a client KeyNotFoundException per suit). BatchDownloadShareFiles, BuySuit and
  GetShareFile also accept a raw official id a phone kept from before (below 2^32, not an own share, handed out by an
  official answer) and answer under the id sent; bookkeeping uses the mapped id.
- **Official suits, review fixes.** The item ids in a suit's config are now recorded as seen (with the item's own
  type from SuitItem.type, 1..12 and not Suit; a type an item's own ShareFileData gave on the same page wins), so a
  suit opened straight from the Suit tab can fetch its items (GetShareFile, then the Data GET of that type) without the
  player browsing them in a list first. This widens the gate's evidence set: those ids were handed out by an official
  answer (like the creator ids already recorded), no new request type, still read-only. BuySuit makes one copy per
  mapped id when a request names one item in both forms (raw and mapped) and answers that copy under each id sent.
- **Recharge tiers (A2).** The six rows the client bakes in (CumulativeRechargeEventCtrl::CreateTiers 0x369C058):
  60 / 300 / 900 (+ icon frame 169) / 1600 (+ spray 67) / 2800 (+ background frame 17) / 3888 (+ armor 446), pushed
  the same in ConfigNotify 23. Old saves with 980 etc. in the received set still load.
- **Crafting VIP daily reward (A3).** Task 7001 (type VIP, no processName) is done while VIP type 1 is active (the
  embLIVE2 `task 7001 refused code=3`); claimable once a day; 7002 unchanged (no known UI).
- **Version history (A4).** The cursor is a version bound: 0xFFFFFFFF decreasing = from the newest
  (UGCPreviewWindow::ShowDetailPanel 0x2F8ABFC). Own items page locally (newest first, hasMore); the live gate accepts
  0xFFFFFFFF as an official item's first page and afterwards only versions an earlier answer listed for that item
  (the read-only policy is unchanged: GetShareFileVersionInfo was already an allowed read). Before: `0 version(s)` on
  every one of 75 requests.
- **Inventory double run (A5).** The embINV forcehook (WarehouseWindow::OnEnable 0x4550978) and its whunlisten
  (OnDisable 0x45510C0) are off by default, as a pair (embLIVE1/2: every `mDetailToggle` line twice, ~36 ms apart).
  whguard 0x4550EF4 and the seven null-check words stay. Dev fallback: the marker `files/cnr_wh_forcehook` installs
  both again (the forcehook only once its whunlisten is in place).
- **Diagnostics switch (A13/A14, K1.1/K1.2/K7.1).** The loader reads `files/cnr_diag` once at its start. Absent (the
  player default): only the 8 functional entry-trace hooks (MatchingJoinRoom, PressMathingButton,
  LobbyManager::CreateRoom, ChangeGameStateTo, OnApplicationPause, NetworkLogic::Start, LoadNavMeshScenes,
  InitAllAIPlayer) go in, each with one line at install and none per hit, and the two Unity logger words (0x6CC9708,
  0x6CC971C) are not written, so stock LogError noise and managed exception stacks stay out of the log. Present: all 49
  hooks (8 + 41 diagnostic), per-hit lines and the logger words, as before. The table moved to `trace_targets.h`;
  each row is tagged TF_FUNC or TF_DIAG and the new host test `diag_selftest` checks the tags against the handlers,
  the counts the build expects (next to the table, not in the test) and the install rules. The player has no adb, so
  the status page (`/cnr/status`, "Switch diagnostics on/off") writes or deletes the marker itself
  (`server/Services/LoaderSwitches.cs`); it counts from the next start. **Every device test run needs it on**
  (DEV-LOOP, Logs).
- **Log hygiene (A15/A16, trimmed per K5).** One `[req]` line per UGC / official GET (the handler's note rides on it;
  the separate `[http]` line is gone; a missing user icon is Debug); the request dumper escapes control characters and
  decodes nested messages (`{ 1={ 1="AbyssRank" } 3=100 }` instead of a line split in two); `[status]` is printed only
  when the counters changed; `rank/GetBannedBattleSeasonWeapons` has an explicit empty answer (the last FALLBACK).
- Correction to the design: none of the tier-1 items contradicted the binary. The checker's counts hold (49 trace
  targets = 8 + 41, not 52 = 8 + 44). The logger-word comments of the polish pass ("kept on purpose") are superseded by
  the user's decision (quiet for players, switch on the status page).
- Tests: 1087 in total; with the real-game variables 1086 pass and 1 is skipped, without them 1064 pass and 23 are
  skipped. New: PolishTier1Tests (dumper escaping, banned-weapons answer, one-line GET notes, `[status]` on change, the
  diagnostics switch with and without a loader files dir), suit config mapping (UgcTests), suits live with mapped and
  raw ids (LiveGalleryTests), recharge tiers (BenefitEventsTests), task 7001 (BattlePassTests), version paging
  (UgcTests) and the A8 gate (SendGateTableTests). build-boot.sh: all host self-tests pass (new: diag_selftest).
  libcnrsrv.so rebuilt with build-srv13.sh (generators OK: 615 weapon grades, baked tables, 464 armors, 129 endpoints),
  sha256 f59b4d2c…; libcnrboot.so sha256 a73aa5c3…. Exports unchanged.
- Review fixes: tests 1090 (+3: a suit opened without browsing its items first and one item in both forms
  (LiveGalleryTests), suit-config item ids as gate evidence (SendGateTableTests)); with the real-game variables
  1089 pass and 1 is skipped, without them 1067 pass and 23 are skipped. build-boot.sh: all host self-tests pass,
  libcnrboot.so unchanged (a73aa5c3…). libcnrsrv.so rebuilt with build-srv13.sh (generators OK), sha256 344d567e….
- What the next device log should show (expected; to be confirmed on a device): at start `switches: diagnostics off`
  and `diag: quiet log … 8 of 49 entry-trace hooks, logger words off`, 8 `trace: hooked` lines and no per-hit trace
  lines, `warehouse: stock listener lifecycle`, no `forcehook:` / `whunlisten:` lines; after switching diagnostics on
  and restarting: `switches: diagnostics ON`, 49 hooks and the two logger words as before, and with it one
  `mDetailToggle` line per inventory tap and no NRE in the inventory, the store after the inventory, or the armor tab;
  official suits preview (`n of n snapshot(s)`) and can be used, also when the Suit tab is the
  first workshop list opened after a restart (one `GetShareFile` for the suit's items); recharge tiers 900 / 1600 / 2800 / 3888 claim and pay
  the frame, spray, background frame and armor; the crafting-VIP daily reward claims once a day; the version panel
  lists versions for own and official items; one log line per official GET and a silent `[status]` while idle.

*Stage S2: hide and seek W0* (design Part C W0 with the checker's K3 corrections and the user decision "the wait label
shows the countdown"; details in [design/hide-and-seek.md](design/hide-and-seek.md)). Loader only, no server change.
Every RVA and expect word was read with dg6 from the decrypted dump (the clear one also from disk). Expected; to be
confirmed on a device.
- **Wait label.** `MutiplayHideNSeekWindow::RefreshWaitStartLabel` 0x44C7D34 `5400030D` (b.le after `cmp w20,#0x13`)
  -> `14000018` (b 0x44C7D94): the HUD counts down from 30 instead of "waiting for players 1/10" (PlayerCount is 1
  offline; both mode-7 device runs ended in those first 10 s). Clear at rest, applied at tick 0.
- **Spawn fallbacks 4/5/6.** `OnlinePlayerSpawn` cases 0x32FCCE0 / 0x32FCCEC / 0x32FCCF8 (decoded `F9403E61` /
  `F9404261` / `F9404661`: seeker / hider / wait lists +0x78/+0x80/+0x88) get the list-2 trampoline (embMATCH5): a null
  or empty list falls back to all_Spawn, a filled one keeps the stock path. On map 33 the player no longer starts in the
  (0,3,0) corner, and a human seeker is moved to a birth point, not back to the corner. The trampoline encoder moved to
  `stub.h` (`cnr_encode_spawn_fallback`), shared with list 2 (boot_selftest: word-identical to the old list-2 code).
- **Log lines** (`hns.c`; two `TF_FUNC | TF_HNS` rows, so not behind `cnr_diag`; both return 0 and change nothing):
  `HideNSeekMode::set_CurPhase` 0x33528CC (`A9BE57FE`; called every frame by Update, so the no-change path is one atomic
  exchange) logs each real phase change with the character list (N, bots, seekers, hiders, the human's team, the local
  actor id, bots with the local id), the `hns: chars` line at the edges into 2 and 4, the draw summary into 2 and the
  round end into 4. `NetworkLogic::SendHideNSeekModeAllocRoleRPC` 0x331FB3C (`D10103FF`) logs each role the draw sends.
  The managed calls (GetAllCharacters, GetTeam, PhotonNetwork.player) run only on a real change, on the main thread,
  each after its decoded first word is seen.
- **Switch.** `files/cnr_no_hns` (read once at start) turns the label word, the three fallbacks and both hooks off.
- **Corrections to the design:** a second log hook (the role RPC) was added: while bot roles go nowhere, the phase-2
  team counts show only the player's own role, so the draw's seeker count needs the RPCs; W1 replaces it with the H_ROLE
  stub (K3.1). `set_CurPhase` is called every frame (not only on changes): the handler filters on its last value and the
  static. The trace table now expects 10 functional (2 hide-and-seek) + 41 diagnostic = 51 entries.
- Tests: 1094 in total (+4 `HideAndSeekLoaderTests`: the label word, the spawn rows, the two hook rows, and a real-game
  check of the clear words against the player's libil2cpp.so); with the real-game variables 1093 pass and 1 is skipped,
  without them 1070 pass and 24 are skipped. build-boot.sh: all host self-tests pass (new: `hns_selftest`,
  `hns_hosttest`; extended: `diag_selftest` with the `cnr_no_hns` rule, `boot_selftest` with the shared encoder and the
  new slots in the slab window: 67 hooks in one page). libcnrboot.so sha256 ffddb153…; libcnrsrv.so unchanged (no
  server code changed).
- What the next device log should show (expected; to be confirmed on a device): at start `hide-and-seek W0 on`, the
  label word applied, `spawnfb: OnlinePlayerSpawn(4|5|6) ... -> all_Spawn`, `trace: hooked` for both hns rows (10
  functional hooks in a quiet log). Hide and Seek tab -> mode 7 on map 33: the countdown from 30; `hns: phase 0->1 ...
  chars=12`; after 30 s 12 `hns: role rpc` lines (3 seekers, 9 hiders; 11 to nobody, 1 to the player), `hns: phase 1->2
  ... human=in-list team=4|5` (or `MISSING` with a `!` bot: the id collision W1 must handle), `hns: draw: N=12 -> ... 3
  seeker(s)`; about 45 s later `hns: phase 2->3` followed at once by `hns: phase 3->4` and `hns: round end: ...`, then
  the result screen and rewards.

*Stage S2 review fixes* (two independent reviews of 4682367; each finding checked with dg6 before the change). Loader
only, no server change. Expected; to be confirmed on a device.
- **BIN-1 (held):** hns.c is the first trace handler that calls managed code, and `cnr_trace_common` had no unwind info
  (checked: no FDE covered it), so an il2cpp exception thrown inside the handler would end in std::terminate. The
  trampoline now carries CFI (`.cfi_def_cfa_offset 0x140`, x29/x30 at their save slots; `llvm-dwarfdump --eh-frame`
  shows the FDE over the whole trampoline): an exception unwinds into the hooked method's caller, as a stock one would.
  hns.c also calls `GetAllCharacters` only once `NetworkCharacter.networkCharacters` (.got 0x72F9A58, statics +0xB8,
  +0x8) reads non-null, its only throw path (0x32B4704 `cbz` -> NRE; new hns_hosttest case). The residual case (the
  human's `GetTeam` path) is written into design/hide-and-seek.md.
- **BIN-2 (held, log wording only):** the draw thresholds assume `HideNSeekMode.isTest` == false (Check 0x3353484 csinc
  5/1, Update 0x33544A4 csel 10/2); noted at `hns_draw_seekers` and in the design doc (the static hook has no `this`).
- **N1 (held, cnr_diag only):** new flag `TF_NOHITLOG` (functional handler rows only; diag_selftest checks the tag rule
  and the counts) on the `set_CurPhase` row, so Update's per-frame calls no longer spend its 40 per-hit trace lines.
- **N2 (held, wording):** the role-RPC row's reason now reads "confirms the draw ran and which roles reached a
  PhotonPlayer" (the seeker count follows from N); the docs say W1 must delete the row in the change that adds H_ROLE.
- **N3 (held):** the gate thread's W0 switch is the pure `hns_w0_wanted(no_hns)` (hns_pure.h), tested in hns_selftest
  and checked against `cnr_trace_wanted` for the TF_HNS rows in diag_selftest; the C# loader test matches the rows and
  calls with whitespace-tolerant regexes.
- Tests: 1094 in total (no new C# tests; the hide-and-seek rows are now matched token-wise); with the real-game
  variables 1093 pass and 1 is skipped, without them 1070 pass and 24 are skipped. build-boot.sh: all host self-tests
  pass. libcnrboot.so sha256 aeca2555…; libcnrsrv.so unchanged (no server code changed).
- What the next device log should show (expected; to be confirmed on a device): the same as stage S2; with
  `files/cnr_diag` no `trace: HideNSeekMode::set_CurPhase #n` lines (the `hns:` lines stay); no abort in mode 7.

*Stage S3: server browser (room list)* (design Part B with every checker K2 correction and the user decisions: Join
through the short matching screen, rows also for Hide and Seek, Peace and Parkour, recent rooms now with max 8; details
in [design/server-browser.md](design/server-browser.md)). Loader only, no server change. Every RVA and expect word was
read with dg6 from the decrypted dump and checked against the disk image (all clear at rest). Expected; to be confirmed
on a device.
- **Rows** (`ms_browser_rows`, mapsel_pure.h next to `ms_pick`): one local bot room per (mode, map) the picker would
  really play with that map as the pending selection (deterministic source, never bot-less), under the checker's pool
  rule (a pool mode only on its pool, FFA / ArmRace / HnS / Peace / Parkour only on 33). Fresh session with every map
  nav-ready: 14 rows (Team on 1, 3, 5, 28, 33, 55; FFA, ArmRace, Ghost, HnS, Peace, Parkour on 33; PartyWars on 1 and
  59); stock without the nav marker: 8 rows on 33; after the first match only the session map's modes (session 28: Team
  only). The selftest checks "Join plays the row" for every row.
- **Recent rooms**, persisted by the loader in `files/cnr_recent_rooms` (the loader already sees the room mode at
  `LobbyManager::CreateRoom` and the map at `LoadNavMeshScenes`; no IPC, and the server never learns a bot match's map):
  newest first, max 8, listed first only while they are still rows.
- **Words** (gate thread, tick 0): `LobbyRoomWindow::Update` 0x44036F4 / 0x4403724 (`bl get_insideLobby` -> `mov
  w0,#1`: Create and Join shown), 0x4403740 (-> `mov w0,#0`: no `_LobbyMatch` Disconnect), 0x440384C (`b.ne` -> nop:
  refresh in every state); the create-room redirects 0x43F6E9C `D102C3FF` -> `1400059A` (Create = Match) and 0x3FAB58C
  `54000101` -> `14000008` (HnS Match via MatchingJoinRoom). The list source is the window's own `m_Test_A` flag
  (+0x144, set by the fill handler), not the design's two code words 0x4404478/0x440447C (checker K2.1).
- **Fill** (`LobbyRoomWindow::OnEnable` 0x4402BA0, new `browser.c`): on every OnEnable sets `m_Test_A`, clears
  `mRoomList`, adds each row with the game's dev factory `CreateRoom_Test(11, 12, "", mode, "<map id>", 1)` through
  `il2cpp_runtime_invoke` (the il2cpp API through a dlopen handle, the device-proven embDBG2 method); row names "1".."N"
  from the factory's counter (the name field is never overwritten); direct construction (`RoomInfo(name, Hashtable)` +
  raw stores + `Dictionary.Add`) if the factory throws. Map name format settled: the 1-based system map id as decimal
  text (`SetRoomInfoUI` parses it for `GetSystemMapName` / `GetSystemMapInfoStruct(n)` = list[n-1]).
- **Join** (`LobbyRoomCtrl::JoinRoomAndStart` 0x3FADC80): for a current row (name and RoomInfo* match the last fill)
  sets the pending map, writes the mode, `IsClickQuickStart` and `IsMatch` on the LobbyMatchCtrl singleton (MethodInfo
  .got 0x73007C0; get_Instance invoked if still null), calls `LobbyRoomCtrl::Exit` and `MatchingJoinRoom(mode, false)`
  through the il2cpp API (ms_h_join picks the map; the short matching screen; the L2 AI branch) and returns
  `cnr_ret_stub`; anything else runs the stock method. Create opens the stock create-room window, whose Match / Create
  / HnS Match all reach the same `MatchingJoinRoom` bot path.
- **Switch:** `files/cnr_no_rooms` (read once at start) turns the six words and both hooks off. Two diagnostic traces
  for the device run (cnr_diag only): `GetAllSortedRoomList` 0x4404208, `LobbyCreateRoomCtrl::Enter` 0x3FA9EC4. The
  trace table now expects 12 functional (2 hide-and-seek, 2 room list) + 43 diagnostic = 55 entries.
- **Corrections to the design:** the LobbyMatchCtrl get_Instance slot is 0x73007C0 (loaded at 0x43FE9E8 / 0x315E588),
  not the one called at 0x43FEA50 (slot 0x7341130, another singleton); the join also sets `IsMatch` and
  `IsClickQuickStart` (as `LobbyMatchCtrl::Enter` and `MatchingGame` do), otherwise the waiting window's 15 s
  Disconnect + popup branch is armed; `RealseWidget` is 0x44023E4 (not used: `Dictionary.Clear`); rows cannot carry
  names like "Bots" without overwriting the name field, so they are numbered.
- Tests: 1098 in total (+4 `ServerBrowserLoaderTests`: the word table, the browser modes, the hook rows and wiring, and
  a real-game check of every patched or hooked word against the player's libil2cpp.so); with the real-game variables
  1097 pass and 1 is skipped, without them 1073 pass and 25 are skipped. build-boot.sh: all host self-tests pass (new:
  `browser_hosttest` on fake il2cpp objects and a fake il2cpp API; extended: `mapsel_selftest` with the rows, the
  invariant, recent rooms, the name parser and the words; `diag_selftest` with TF_ROOM and `cnr_no_rooms`).
  libcnrboot.so sha256 b0d893d3…; libcnrsrv.so unchanged (no server code changed).
- **Review fixes** (two reviewers; each finding checked with dg6 first):
  - *Create-room path state* (S3-R1 = S3-BIN-1, S3-R3 = S3-BIN-2, both held): `PressMathingButton` passes the window's
    `mGameModeTag` (+0x218) to `RandomMatchRoom` -> `MatchingJoinRoom` (HnS via the 0x3FAB58C redirect) and nothing on
    that path stores `LobbyMatchCtrl.mSearchGameModeTag` (+0x10), which `OnConnectedToMaster` passes to `CreateRoom`
    (0x315E5A0); with the room list open it is 2 (`LobbyMatchWindow::OnDisable` 0x43FEDA4) and `IsMatch` /
    `IsClickQuickStart` are 0 (`LobbyMatchCtrl::Exit` 0x3FAB3E4/E8). So the create-room HnS Match (and Peace / Parkour)
    built a Team room, and the waiting window's 15 s Disconnect + popup branch stayed armed. Now mapsel's
    `PressMathingButton` hook (`ms_press_room_state`, functional, outside `cnr_diag`, on while the room list is on,
    independent of `cnr_no_mapsel`) writes tag = the create-room mode, `IsClickQuickStart` = 1 and `IsMatch` = 1, as
    Join does. `ms_class_is` (the class-name check) moved from browser.c to mapsel.c for it.
  - *Row order* (S3-R2, held): `GetAllSortedRoomList` orders rows by `mLastAllRoomNameList` (+0xF8), which the stock
    code fills once with `RoomConfigManager::RandomSortList` (a random permutation) and whose stale-name loop skips the
    entry after each removal (old rows linger). The fill now clears and refills both order caches (+0xF8 and
    `mLastAllRoomInfoDic` +0x100) in row order through invoke (`List.Add`, `Dictionary.Add`), so recent rooms are on
    top and no earlier row lingers; on a failure both are cleared again (`order=stock` in the fill line).
  - *dlopen tiers* (S3-BIN-3, held): the plain `dlopen` of the path and the soname are back as the last tier, as in
    embDBG2.
  - *RoomTest key* (S3-BIN-4, held, nit): documented in design/server-browser.md (hardware keyboard only).
  - *Hashtable.set_Item overload* (S3-R4): refuted for this binary. `il2cpp_class_get_method_from_name` returns the first
    method with the name and argument count in metadata order, and Photon's `Hashtable` declares `set_Item(Object,
    Object)` (0x6145AC4) before `set_Item(Byte, Object)` (0x6145BD8); no change.
  - Tests: `browser_hosttest` checks the order caches (row order, recent first, session-lock shrink, undo on a failure,
    no name list) and the create-room Match for modes 7, 4, 10 and 2 from the room-list state (tag 2, IsMatch 0) through
    `ms_h_press` + `ms_h_join` (tag = mode, IsMatch = IsClickQuickStart = 1; off with the room list off, a wrong class,
    no singleton); `ServerBrowserLoaderTests` asserts the new wiring as text. 1098 tests (1097 pass, 1 skipped with the
    real-game variables; 1073 / 25 without); build-boot.sh: all host self-tests pass. libcnrboot.so sha256 e0e9436b…;
    libcnrsrv.so unchanged.
- What the next device log should show (expected; to be confirmed on a device): at start `switches: ... room list on`,
  `browser: room list on: ...`, six `gate: LobbyRoomWindow::Update ... / LobbyCreateRoomWindow::OnCreateRoomBtnClick
  ... / LobbyMatchCtrl::RandomMatchRoom ...` lines and `trace: hooked LobbyRoomWindow::OnEnable` / `...
  JoinRoomAndStart` (12 functional hooks in a quiet log). Classic lobby -> "back to room list": `browser: rows=14
  session=0 lock=on recent=0 via=CreateRoom_Test [...]` (8 rows on 33 without the nav marker), rows with map names,
  Create and Join visible. Join a Team row on 3: `mapsel: mode=2 ... pick=3 src=pending`, `browser: join row=2 mode=2
  map=3 pick=3 src=pending`, the matching screen, the battle with bots, no room list over it; back in the list:
  `rows=1 session=3`; after a restart the last room is the top row (`recent=1 order=rows`) and the rows keep the logged
  order on every refresh. Create: the create-room window; each Match / Create logs `mapsel: create-room Match mode=M:
  mSearchGameModeTag 2 -> M, IsMatch = IsClickQuickStart = 1`; its Create behaves as Match (no "not connected"); its HnS
  Match logs `mapsel: CreateRoom ... mode(w4)=7` and starts a mode-7 bot room; no `time: ...` Disconnect popup. If the factory's reflection is
  stripped: `CreateRoom_Test threw ... building the rest directly` and `via=direct`.

*Stage S4: hide and seek W1 (bot roles, disguise, death rule, cleanup) and W3 (the real map 32)* (design Part C W1 with
the checker's K3.1/K3.2/K3.5 and the user decisions of 2026-12-10: the stock random draw stays; real HnS maps now, map 32
first, with the "restart before a team match" caveat, overriding K6/K7.8; details in
[design/hide-and-seek.md](design/hide-and-seek.md)). Loader, plus one status-page note in the server. Every RVA and
expect word was read with dg6 from the decrypted dump (the clear helpers also from disk). Expected; to be confirmed on a
device.
- **H_ROLE** (`NetworkLogic::SendHideNSeekModeAllocRoleRPC` 0x331FB3C, decoded `D10103FF`): a Tier 3 hook of the new
  group `hns` (ai_hooks.c, glue in the new `hns_bots.c`) with a new slot shape (`mov x4, sp` before the no-link branch,
  checker K3.1): lr must be one of the draw's four calls (0x335366C / 0x3353C40 hider, 0x3353CC4 / 0x3353DDC seeker) and
  agree with w1; the NetworkCharacter is the caller's `sp+0x30`. A bot gets `set_team(4/5)` 0x32A1E6C, a table entry
  and a disguise block id (random from `GetHideNSeekBlockId`, once per match); the stock RPC (which reached nobody) is
  skipped; the human runs stock; a bot with the local actor id (K3.6) gets the role and the stock RPC gives the human the
  same one. W0's log row on that first word is gone (diag_selftest refuses any trace row on the W1 sites); the
  `hns: role rpc` lines now come from H_ROLE. The trace table expects 11 functional (1 hide-and-seek) + 43 diagnostic.
- **Getters** (`GetHideNSeekState/BlockPosition/BlockID/HideTime` 0x32AABEC / 0x32AACC0 / 0x32AADAC / 0x32AAE80,
  `F81E0FFE` x4): the bots' disguise interface for the bot view (UpdateNetPlayerModeInfo), staged per design C.2 (team ->
  block id one frame later -> state 1 one frame after the voxel; unhide / death: state 0 at once, team 4 the next frame);
  the position is a byte[3] of the bot's own (`il2cpp_array_new` + a strong GC handle, freed at the next battle start).
- **Controller** (`hns_ctl_tick`, driven every frame from W0's `set_CurPhase` handler; idle in every other match): bot
  hiders hide where they stand 10 s into the hide phase (cell = ties-to-even `Math.Round(pos - NewMapEngineOffsetX0Z)`
  as the human's HideNSeekCheckCanHide, `CanHide`, then `HiderBecomeBlock`), with their NavMeshAgent disabled (K3.5);
  bot seekers are placed at the draw (a seeker birth on 32, else the nav point farthest from the hiders on 33) and frozen
  for the hide phase (agent off, as AILogic::Respawn does around its own move; K3.2); the death rule unhides a dead hider
  and gives it team 4 the next frame (the stock respawn brings it back as a seeker); every voxel of ours is removed at
  the round end, when the kill switch or `cnr_no_hns` appears, or when its character disappears.
- **Targeting and detection** (inside the Tier 3 hooks): H_CHK makes seekers in the seek phase acquire the nearest hider
  that is not hidden (25 m, view cone, line of sight; the human included); hiders never acquire, and H_EXEC skips
  AttackState for hiders and frozen seekers. Minimal detection ahead of W2: a hidden bot hider within 5 m of a seeker with
  a clear line is found with chance 0.15 + 0.35 (1 - d/5) per 0.5 s and flushed out (re-hides 8 s later with no seeker
  within 6 m); at most 4 Linecasts per frame.
- **Risk T4, safe either way:** dg6 shows the disguise carries the remote-player hitbox, whose TakeDamage calls only
  NetworkCharacter.OnDamaged (a bot's own HitBox_AIPlayer also calls AILogic.OnDamaged), so a shot at a bot's disguise
  would most likely not damage it. **H_HBX** (`HitBox_Player::TakeDamage` 0x320D840, `D106C3FF`) runs stock and then
  the missing AILogic.OnDamaged for a tracked bot (installed now, not only after a failed device test). Log lines
  `hns: T4a disguise hit ...`, `hns: T4 hidden bot ... hit through its own hitbox` and the round-end summary answer T4 on
  the device. T4b (bot seekers vs a hidden human) does not arise in W1 (bots never target a hidden human).
- **W3:** mode 7 gets the pool `MS_POOL_HNS = {32}` and its own session class (`ms_session_own`): HnS may start a session
  on 32; after that, other modes are bot-less (`botless=hns-session ... restart the game ...` in the mapsel line) and
  the room list shows only the HnS row; a session started on a team map plays HnS there; without the nav bundle HnS
  stays on 33. The room list's HnS row is on 32 (and on 33 after a session that started there). The status page
  (`/cnr/status`) shows the caveat ("Restart the game before a team match"). `Loader_pools_match_the_game` checks the
  HnS rule (hider + seeker births on the mesh and on one island, wait excluded) and that exactly {32} passes it among
  17 / 32 / 35 / 60.
- **K4 (nav coverage of 32: 644 of 4108 m2, 16 %):** cheap mitigations only: bot targeting and detection need a line of
  sight, not a path; a seeker whose agent is on but off the mesh is moved to the nearest nav point (checked every 2 s).
  Recorded as research, not built: regenerating 32 with its dropped components explained, off-mesh links, the 0x800A
  anchor, and unloading the old nav mesh through the engine icall `NavMesh::RemoveNavMeshDataInternal` (the managed
  `RemoveNavMeshData` is stripped), which would end the one-map-per-session rule.
- **Corrections to the design:** H_HBX is installed in W1 (the cheap safe form) instead of after a device test; the
  bot freeze uses the stock pattern (agent off, transform move) instead of `NavMeshAgent.Warp`; the draw and the first
  `set_CurPhase(2)` can come in either order (the hide clock starts at the first tick with roles); the GetSpawnPosition
  "team 4 -> list 4" respawn trampoline is not built (respawns at all_Spawn are on the one island of 32).
- Tests: 1100 in total (+2 `HideAndSeekLoaderTests`: the W1 group's rows and wiring, and a real-game check that the W1
  sites are encrypted on disk and the clear helpers match; extended: the trace rows, `NavLoaderTests` (pool table),
  `NavGenRealGameTests` (the HnS rule), `PolishTier1Tests` (the status-page note)); with the real-game variables 1099
  pass and 1 is skipped, without them 1074 pass and 26 are skipped. build-boot.sh: all host
  self-tests pass (extended: `hns_selftest` with the role decision and slot, the stages, the cleanup list, the stock
  rule, hide time, cells, timing, seekers and detection; `hns_hosttest` with the per-frame tick and the reset;
  `diag_selftest` with the forbidden W1 sites; `mapsel_selftest` with the HnS pool, the session class and the rows;
  `browser_hosttest` with the HnS row on 32). libcnrboot.so sha256 ee79bba4…; libcnrsrv.so rebuilt with build-srv13.sh
  (generators OK: 615 weapon grades, baked tables, 464 armors, 129 endpoints), sha256 8beb5962….
- What the next device log should show (expected; to be confirmed on a device): `t3: group hns installed (6 hooks, 18
  sentinels)`; Hide and Seek in a fresh run: `mapsel: mode=7 pool=hns{32} pick=32 ...`, `LoadNavMeshScenes map=32`; at
  the draw 11 `hns: role nc=.. ai=1 seeker|hider block=..` lines and the HUD showing 3 seekers / 9 hiders; `hns: seeker
  bot=.. placed at .. (seeker birth) and frozen ...`; about 10 s into the hide phase `hns: hide bot=.. id=.. cell=..
  ok=1` and blocks in the map; in the seek phase bot seekers shoot visible hiders, `hns: detect ...` / `hns: unhide ...
  why=found|death`, `hns: bot=.. is a seeker now`; as a seeker, shooting a bot block damages it (`hns: T4a ...`);
  seekers win when every hider is out, hiders on time; at the round end `hns: unhide cell=.. why=cleanup (round end)`
  and `hns: W1 round end: ...`, no block left. A Team match afterwards in the same run: `botless=hns-session` and no
  moving bots (as the status page says); after a restart Team has bots again.

*Stage S4 review fixes* (two independent reviews; each finding checked against the code and dg6 first, all held).
Loader, plus the status-page wording. Expected; to be confirmed on a device.
- **Run-time off restores frozen bots (BIN-1 / R3):** with the kill switch or `cnr_no_hns` appearing in the hide phase
  before any hider had hidden (or with every hide refused), the restore pass never ran, so bot seekers frozen at the
  draw kept their NavMeshAgent off for the round. Now `hns_off_restore_due` (hns_pure.h) runs one pass when any voxel
  is placed OR any agent is frozen: `hns: W1 off at run time: N cell(s) removed, M frozen agent(s) given back`.
- **Hiding cell in single precision (BIN-2 / R7):** dg6 0x355A720 `fsub s13,s12,s13` then 0x355A730 `fcvt d12,s13`
  (same at 0x355A808/818 and 0x355A8BC/8CC): the game subtracts the offset as floats, then widens. `hns_cell` now does
  `(double)(float)(pos - off)`; new tie cases (101.6f - 0.1f = 101.5f -> 102, 100.8f - 0.3f = 100.5f -> 100) would
  round the other way in double.
- **After an HnS session other modes play on map 33 (R1):** the bot-less pick wrote the session map 32, which has no
  cop / robber / solo births, so a team human had no defined spawn. Now a bot-less pick under an HnS session map
  writes the stock map 33 (team births; still no second nav mesh, since a bot-less pick skips LoadNavMeshScenes), and
  KEEP modes get the same rule. Status page, design and the summary above say "plays on map 33 without bots".
- **Bot hiders off the seeker births (R2):** all_Spawn on 32 includes the 12 seeker births, so about half of the bot
  hiders started, and hid, next to the bot seekers. In the hide phase a bot hider within 6 m of a seeker birth is moved
  once to a hider birth (`hider_Spawn` +0x80, case 5's field) that is 6 m clear of every seeker birth, in turn
  (`hns_near_any` / `hns_pick_hider_birth`, host-tested), with the same agent-off / move / agent-on pattern and within
  the one-move-per-frame budget. Birth positions are read once per match (also used for the seekers now).
- **`cnr_no_hns` turns the map-32 pool off (R4):** `ms_in_t.no_hns` (boot's start value or the marker at the Match);
  mode 7 then has no pool and no session class and plays 33 as before W3 (`hns=off` in the mapsel line); the room list
  shows HnS on 33. trace_targets.h documents it.
- **Off-mesh move cap (R5):** at most 3 moves per seeker per match and 8 log lines per match (`hns_offmesh_may_move`).
- **Tests that can fail (R6):** the four draw callers are checked against the BL words read with dg6 (0x97FF3135,
  0x97FF2FC0, 0x97FF2F9F, 0x97FF2F59 at 0x3353668 / 0x3353C3C / 0x3353CC0 / 0x3353DD8, each `bl 0x331FB3C`); the
  Linecast budget moved to `hns_pure.h` (`hns_lc_take`) and is tested (4 per frame, refill on a new frame); the slab
  window test lists the six hns slots (0x30 role slot, five 0x28) and drops the old W0 trace slot on 0x331FB3C: 72
  hooks in 2 pages.
- **W0 says when W1 is missing (R8):** at the edge into phase 2, `hns: W1 group hns not installed or switched off: no
  bot roles and no role lines this match ...` when the group does not run (hns_hosttest checks it is asked once).
- Tests: 1100 (unchanged count; with the real-game variables 1099 pass, 1 skipped; without, 1074 pass, 26 skipped).
  build-boot.sh: all host self-tests pass (extended: `hns_selftest` callers, tie cases, budget, off-mesh cap, hider
  births, off restore; `hns_hosttest` the R8 query; `mapsel_selftest` / `mapsel_hosttest` the HnS-session map 33 rule,
  KEEP modes and `cnr_no_hns`; `boot_selftest` the slab window). libcnrboot.so sha256 4e5c4f7a…; libcnrsrv.so rebuilt
  with build-srv13.sh (generators OK: 615 weapon grades, baked tables, 464 armors, 129 endpoints), sha256 8e87cfe0….
- What the next device log should add (expected; to be confirmed on a device): `hns: births on this map: 12 seeker,
  14 hider` on 32; `hns: hider bot=.. stood by seeker birth .. -> moved to hider birth ..` for some bot hiders; no
  bot hider hidden next to a seeker at the start of the seek phase; a Team match after HnS: `mapsel: mode=2 ... pick=33
  src=session ... botless=hns-session`, the human at a team spawn on 33, no bots.

*Stage S5: hide and seek W2, basic hider and seeker behaviour* (design Part C W2 / C.3 step 9 with the research note's
6.2 / 6.3; details in [design/hide-and-seek.md](design/hide-and-seek.md#w2-hider-and-seeker-behaviour-basic-loader-hns_pureh-w2-hns_botsc-ai_hooksc)).
Loader only, no server change. Every RVA and word read with dg6 (and chk/w.py for the clear ones). Expected; to be
confirmed on a device.
- **Steering without a new state:** the stock SearchState / PatrolState walk a bot to what `FindClosetTarget` /
  `FindFarTarget` answer (then SetDestination, every 1-5 s). Core's H_CLOSE now asks `hns_goal_of` first, and the new
  group-hns hook **H_FAR** (`AILogic::FindFarTarget` 0x322EA68, encrypted, decoded `D102C3FF`) does the same; the
  controller also calls SetDestination / SetSpeed on a goal change and every 2 s while walking (at most 3 per frame),
  for hiders that stock OnDamaged left in AttackState. 0x322EA68 joined the trace table's forbidden first words.
- **Hiders:** 1 s into the hide phase each picks a spot from the nav points (+ hider births on real maps): >= 8 m from
  every seeker, >= 6 m from other hiders' spots, <= 45 m away (both relaxed when nothing else is left), scored by
  seeker distance, cover (one eye-line Linecast to the nearest seeker for the best four, from the shared 4-per-frame
  budget) and births; walks there and hides on arrival; a stuck walk (< 1 m gain in 4 s) or a spot that refuses three
  hides is dropped and re-picked (3 spots at most), else it hides where it stands; at the latest 30 s into the hide
  phase it hides where it stands. In the seek phase it flees when damaged, when found (W1 detection) or, once per
  episode with chance 0.4, when a seeker stays within 3 m for 1.5 s: unhide, a flee point away from the seekers, W1's
  re-hide rule there.
- **Seekers:** at the edge into phase 3 the points are split into one balanced angular sector per bot seeker; each
  walks to the nearest unvisited point of its sector, pauses 1.5 s, and starts over; outside AttackState and 8 s after
  it. A found hider runs and the seeker walks to it, so W1's H_CHK acquires it in view. Detection also covers the hidden
  human now (risk T4b): the finding seeker targets it and the human's HP decides `hns: T4b: ... took damage` or `no
  damage ... left alone for 15 s`; the human flush-out fallback waits for that device answer.
- **Correction to the design found against the binary:** only SearchState (0x4140E4C) and WarnningState (0x4141224)
  call CheckEnemy; stock PatrolState never looks, so a bot is blind while patrolling (in every mode; stock since the
  start). For tracked mode-7 seekers W2 adds a look: every 0.25 s in PatrolState it runs the mode-7 acquisition and on a
  hit enters AttackState as SearchState does (the AttackState klass from the slot SearchState loads, 0x7304AE0 via
  0x4140E58; the codegen object_new thunk 0x2BC1CDC; delay +0x18 = 0.2; `AILogic::ChangeState` 0x322CB68, decoded
  `F81E0FFE`). Four new group sentinels (22 in all). Team modes keep the stock blindness (a bot-tuning question).
- **A12 (no-team passivity), looked at:** confirmed the cause (RandomPlayer's cop/robber enemy list is empty for team
  1); mode 7 no longer depends on it (H_CHK answers every tracked bot). An FFA / ArmRace fix (modes 3 and 14 only, where
  damage counts; 4 and 10 must stay passive) would reuse `hns_chk`'s loop over a once-a-second character list and needs
  the battle's mode kept from `LobbyManager::CreateRoom`; written up in the design doc, not built in this stage.
- Not in W2 (basic): the seekers' pet-weapon hint, hider wandering in phases 0/1, facing a wall while frozen, the
  neighbouring-block disguise, profile-scaled detection, the human flush-out fallback, the design's step 10 (warping and
  freezing a human seeker on map 33, which has no cage).
- Tests: 1100 (unchanged count; `HideAndSeekLoaderTests` extended: the H_FAR row, the H_CLOSE / H_FAR / PatrolState
  wiring, and with the real game the three clear words of the PatrolState look); with the real-game variables 1099 pass
  and 1 is skipped, without them 1074 pass and 26 are skipped. build-boot.sh: all host self-tests pass (extended:
  `hns_selftest` W2 spots, walking, flee roll, sectors, sweep order, T4b verdicts, the H_FAR site and the look's
  constants; `diag_selftest` the forbidden H_FAR word; `boot_selftest` the H_FAR slot: 73 hooks in 2 pages).
  libcnrboot.so sha256 3e36763f…; libcnrsrv.so unchanged (no server code changed).
- What the next device log should show (expected; to be confirmed on a device): `t3: group hns installed (7 hooks, 22
  sentinels)`, `t3: hooked AILogic::FindFarTarget`; in the hide phase `hns: W2 points on this map: ..`, one `hns: spot
  bot=.. -> ..` per bot hider (spread out, some `cover yes`), the bots walking there and `hns: hide bot=.. ok=1
  at=spot`; at the seek phase `hns: sweep: 2|3 bot seeker(s) ..`, seekers covering different parts of the map; `hns:
  detect seeker=.. hider=..` followed by `hns: flee bot=.. why=found`, `why=damaged` after a non-lethal hit,
  occasionally `why=nervous`, re-hides `at=flee point`; possibly one `hns: T4b: ...` verdict as a hidden human; at the
  round end `hns: W2 round end: ...` (spots and arrivals near the bot-hider count, `patrol acquisitions=` > 0 on most
  rounds) and an unchanged frame time.
- **Review fixes (two reviews of S5):**
  - S5-1: the controller's walks no longer go through Tier 3's `pk_go`, which set the agent's turning speed to 0 (it
    relies on RotateToTarget, called only by IdleState and AttackState). `hns_go` now calls SetDestination, SetSpeed and
    `SetAngleSpeed(200)`, the value stock PatrolState / SearchState set (0x4141570 `52A86908`, 0x4140DEC), so a walking
    bot turns toward its path and a seeker's look cone points where it walks.
  - S5-2: the PatrolState look decodes SearchState's live words (`hns_movw8_f32`: 0x4140E3C, 0x4140E64/68) for the cone
    angle and the AttackState delay, so it matches SearchState with the loader's Tier 1/2 rows applied (70 degrees,
    0.6125 s) and the stock 50 / 0.2 otherwise.
  - S5-3: a seeker back from a fight starts a fresh stuck window on its sweep walk (it was flagged stuck on the first
    tick, its point marked visited unreached).
  - S5-R1: a hider whose walk gets stuck after the 10 s mark now picks a new spot (3 at most) instead of hiding where
    it stands: `hns_hider_hide_due` counts a pick still due as a pending goal (selftest cases for stucks at t2+5, +13,
    +17, no pick left, no AILogic, the deadline).
  - S5-R2: the design's C.3 step 10 (on map 33, warp and freeze a human seeker away from the hiders) is not built; it is
    now listed under "Not in W2" with the reason (32 with its cage is the default HnS map; moving the human needs an
    untried teleport path).
  - Tests: 1100 (with the real-game variables 1099 pass, 1 skipped; without, 1074 pass, 26 skipped;
    `HideAndSeekLoaderTests` also checks the four live words on disk). build-boot.sh: all host self-tests pass.
    libcnrboot.so sha256 72b967dd…; libcnrsrv.so unchanged (no server code changed).
  - The next device log (expected; to be confirmed on a device): bots facing their walking direction during W2 walks,
    more `hns: spot bot=..` lines after a `stuck walking to` line late in the hide phase, fewer `where it stood` hides,
    and fewer sweep stucks right after a fight.

*Final review (one critic of the whole of embROOM1; each finding checked against the code first).*
- **C1 (held):** the per-stage device lists contradicted each other and the final code (10 of 51, 12 functional, 6
  hooks / 18 sentinels, the HnS row on 33 with `src=keep`). One consolidated [checklist](#embroom1-checklist) below
  replaces them; the stage lists are marked superseded at the top of this entry.
- **C2 (held):** design/server-browser.md now says 11 functional (1 hide-and-seek, 2 room list) + 43 diagnostic = 54,
  that the host test joins a Peace (KEEP) and an HnS (pool 32) row, and device item 5 gives the HnS row's three cases
  (fresh 32 `src=pending`, after a 33 session 33 `src=session`, no nav bundle 33 `src=fallback`); design/embedded-server.md
  says 11 functional entry-trace hooks.
- **C3 (held):** `boot_selftest`'s slab window no longer copies the trace sites: it includes `trace_targets.h` (dummy
  handlers, as diag_selftest does), gives every `TRACE_TARGETS` row a 0x38 slot and takes the hns group's sites from
  the table's forbidden first words (H_ROLE's 0x30 slot first). It now prints `77 hooks (54 entry traces from
  TRACE_TARGETS) in 2 page(s)` (was 73: the four S3 rows were missing). The core / b2 / b3 Tier 3 sites stay listed in
  the test, and the new C# test `The_slab_window_test_counts_every_trace_row_and_every_tier3_slot` checks each hook row
  of ai_hooks.c (outside the hns group and the default-off `T3_ENABLE_HOP` block) against that list.
- **C4 (held):** the dead matchmaking buttons are now an Open item in the Current-state block.
- **C5 (held, research):** the checker's candidate for unloading the old nav mesh is refuted for this build: the
  player's libunity.so (config split, read through CNR_XAPK) has no `UnityEngine.AI.NavMesh::RemoveNavMeshDataInternal`
  icall string; the only `UnityEngine.AI.NavMesh::` icall left is `AddNavMeshDataInternal` (engine-code stripping
  removed the remove path with its managed caller), so `il2cpp_resolve_icall` would return null. Recorded with the
  remaining unchecked ideas in design/hide-and-seek.md; the one-map-per-session rule stays.
- **C6 (held, nit, documented):** with the developer marker `files/cnr_no_hns` the room list still lists Hide and Seek
  (on 33) and it starts the stock mode 7; written into design/server-browser.md (device item 5). No code change: the
  marker is developer-only.
- No loader code changed (libcnrboot.so is byte-identical to the S5 review-fix build) and no server code changed.

<a id="embroom1-summary"></a>*embROOM1 in short.* What each part does for the player (all expected; to be confirmed on a
device):
- **Polish tier 1 (S1):** official workshop suits preview and can be used; the cumulative recharge tiers 900 / 1600 /
  2800 / 3888 pay their frame, spray, background frame and armor; the crafting-VIP daily reward can be claimed once a
  day; the version panel lists versions; an inventory tap acts once instead of twice; the log is quiet by default, and
  `/cnr/status` has "Switch diagnostics on/off" (counts from the next start) for bug reports.
- **Room list (S3):** "back to room list" in the classic lobby shows local bot rooms the map picker really plays (14 on
  a fresh run: Team on 1, 3, 5, 28, 33, 55; FFA, ArmRace, Ghost, Peace, Parkour on 33; Hide and Seek on 32; PartyWars on
  1 and 59), with map names, tabs and search. Join starts exactly that room through the short matching screen; Create
  opens the create-room window, whose Match, Create and HnS Match start a bot room of the chosen mode; the last rooms
  played (up to 8) are listed first, also after a restart.
- **Hide and seek (S2, S4, S5):** the wait label counts down from 30 instead of "waiting for players 1/10"; players
  start at birth points; the stock draw gives the bots roles (3 seekers, 9 hiders with the player); bot hiders pick
  spread-out spots away from the seekers, walk there and turn into blocks, and flee when found or hit; bot seekers wait
  frozen at the seeker births during the hide phase, then sweep their own part of the map, look while patrolling and
  shoot hiders they see; a hider who dies comes back as a seeker; every block of ours is removed at the round end;
  Hide and Seek plays on its real map 32.

**Accepted caveats** (user decisions of 2026-12-10):
- After a Hide and Seek match on map 32, every other mode in the same run plays on map 33 without bots until the game
  is restarted, and the room list shows only the HnS row (the status page says "Restart the game before a team match").
  Unloading the old nav mesh, which would end this, has no route in this build (C5).
- Modes without working bots (Peace, Parkour) start rooms of their mode; their bots may be idle or missing.
- Not built: the human flush-out fallback (waits for the T4b answer), hider wandering before the hide phase, warping a
  human seeker on map 33; the nav mesh of 32 covers 16 % of its floor (bots stay on the island with the births).

<a id="embroom1-checklist"></a>**Device checklist (embROOM1, final code; expected; to be confirmed on a device).**
Replaces the per-stage lists above. Do the first start with diagnostics off (the player default), then switch
diagnostics on at `/cnr/status`, restart the game fully and do the rest with diagnostics on (the DEV-LOOP rule for test
runs). The `t3:`, `hns:`, `browser:`, `mapsel:` and `gate:` word lines appear with or without `files/cnr_diag`; per-hit
`trace:` lines, the two diagnostic room traces and the logger words need it.
1. **Start, diagnostics off:** `switches: diagnostics off (files/cnr_diag), warehouse forcehook pair off
   (files/cnr_wh_forcehook), hide-and-seek W0 on (files/cnr_no_hns), room list on (files/cnr_no_rooms)`; `diag: quiet log
   (files/cnr_diag absent; status page switch): 11 of 54 entry-trace hooks, logger words off`; exactly 11 `trace:
   hooked` lines (MatchingJoinRoom, PressMathingButton, LobbyManager::CreateRoom, ChangeGameStateTo, OnApplicationPause,
   NetworkLogic::Start, LoadNavMeshScenes, InitAllAIPlayer, HideNSeekMode::set_CurPhase, LobbyRoomWindow::OnEnable,
   LobbyRoomCtrl::JoinRoomAndStart); no per-hit `trace: ... #n` lines and no `gate: Logger::` lines; `warehouse: stock
   listener lifecycle`, no `forcehook:` / `whunlisten:` lines; CNR: `loader diagnostics marker absent: quiet log`; after
   about 3 s no stock `E Unity` LogError lines.
2. **Start words and groups (both modes):** `browser: room list on: ...` and the six room-list word lines (`gate:
   LobbyRoomWindow::Update ...` x4, `LobbyCreateRoomWindow::OnCreateRoomBtnClick ...`, `LobbyMatchCtrl::RandomMatchRoom
   ...`); `hns: W0 on: ...`, `gate: MutiplayHideNSeekWindow::RefreshWaitStartLabel: ... 5400030d -> 14000018` and three
   `spawnfb: OnlinePlayerSpawn(4|5|6) ... -> all_Spawn` lines next to the list-2 one; `t3: group hns installed (7 hooks,
   22 sentinels)` with seven `t3: hooked` lines for its sites (AILogic::FindFarTarget among them); no refused hooks.
3. **Diagnostics on (after the switch and a restart):** `switches: diagnostics ON`, `diag: files/cnr_diag present, full
   diagnostics: 54 of 54 entry-trace hooks, logger words on`, both `gate: Logger::` lines, per-hit trace lines; no
   `trace: HideNSeekMode::set_CurPhase #n` lines; with the room list open `trace: LobbyRoomWindow::GetAllSortedRoomList`
   about once a second, and `trace: LobbyCreateRoomCtrl::Enter` on Create.
4. **Room list, fresh run:** `browser: rows=14 session=0 lock=on recent=0 via=CreateRoom_Test [...]` with the HnS row on
   32 (8 rows, all on 33, without the nav marker); rows with map names, Create and Join visible, no exception; tabs
   filter, search by map name works, the full-room filter keeps the rows (11/12); the region / server-line widgets do
   nothing harmful. If the factory's reflection is stripped: `CreateRoom_Test threw ... building the rest directly` and
   `via=direct`.
5. **Join:** a Team row on 3: `mapsel: mode=2 ... pick=3 src=pending`, `browser: join row=.. mode=2 map=3 pick=3
   src=pending`, the short matching screen, the battle with moving bots, no room list over it; back in the list:
   `browser: rows=1 session=3`; after a restart the last room is the top row (`recent=1 order=rows`) and the rows keep
   the logged order on every refresh. Peace / Parkour rows start rooms of their mode (bots may be idle or missing).
6. **Create:** the create-room window opens; each Match / Create logs `mapsel: create-room Match mode=M:
   mSearchGameModeTag 2 -> M, IsMatch = IsClickQuickStart = 1`; Create behaves as Match (no "not connected" popup, no
   `time: ...` Disconnect popup); HnS Match logs `mapsel: CreateRoom ... mode(w4)=7` and starts a mode-7 bot room.
7. **Hide and Seek on 32 (fresh run, room-list row or tab):** `mapsel: mode=7 pool=hns{32} pick=32 src=pool|pending`,
   `LoadNavMeshScenes map=32`, no NavMesh errors, `hns: births on this map: 12 seeker, 14 hider`.
   - W0: the HUD counts down from 30, the player starts at a birth point; `hns: phase 0->1 ...`.
   - W1 at the draw: 12 `hns: role rpc` lines and 11 `hns: role nc=.. pid=.. ai=1 seeker|hider block=..` lines, the HUD
     shows 3 seekers / 9 hiders, `hns: N disguise block id(s) on this map`; `hns: seeker bot=.. placed at .. (seeker
     birth) and frozen for the hide phase`; some `hns: hider bot=.. stood by seeker birth .. -> moved to hider birth ..`.
   - W2 hide phase: `hns: W2 points on this map: ..`, one `hns: spot bot=.. -> ..` per bot hider (spread out, away from
     the seekers), the bots walk there facing their path and hide (`hns: hide bot=.. ok=1 at=spot`); a few `stuck
     walking` / `where it stood` lines are acceptable.
   - Seek phase: `hns: sweep: 2|3 bot seeker(s) ..`, seekers covering different parts of the map; `hns: detect
     seeker=.. hider=..` then `hns: flee bot=.. why=found`, `why=damaged` after a hit that does not kill, occasionally
     `why=nervous`, re-hides `at=flee point`; `t3: learned klass PatrolState` once; `hns: unhide bot=.. why=death`,
     `hns: bot=.. is a seeker now`. As a seeker, shooting a bot block: `hns: T4a disguise hit ... hp a->b` and the bot
     dies. As a hidden human near a bot seeker: possibly one `hns: T4b: ...` verdict (it decides the flush-out fallback).
   - Round end: seekers win when every hider is out, hiders win on time; `hns: unhide cell=.. why=cleanup (round end)`,
     `hns: W1 round end: ...`, `hns: W2 round end: ...` (spots and arrivals near the bot-hider count, `patrol
     acquisitions=` above 0 in most rounds), no block left, the result screen and rewards, an unchanged frame time.
     Look for a respawned seeker bot still carrying a block.
8. **Team after HnS on 32, same run:** the room list shows only the HnS row; a Team match from the tab logs `mapsel:
   mode=2 ... pick=33 src=session ... botless=hns-session ... restart the game`, the player at a team spawn on 33, no
   bots. After a restart Team has bots again. Team matches otherwise show no `hns:` lines and unchanged bots.
9. **Polish tier 1:** one `mDetailToggle` line per inventory tap (weapon, armor and character tabs, then the store and
   its armor tab) and no NRE; an official suit preview logs `BatchDownloadShareFiles -> n of n snapshot(s)` (also when
   the Suit tab is the first workshop list after a restart) and "use" copies the items; the recharge tiers 900 / 1600 /
   2800 / 3888 claim and give frame 169, spray 67, background frame 17 and armor 446; with the crafting VIP active the
   daily reward (task 7001) claims once and is greyed until the next day; the version panel lists versions for an own
   and an official item; one `[req]` line per official GET, `[status]` silent while idle, no `api.fallback` for
   GetBannedBattleSeasonWeapons.

**Tests and binaries.** Tests: 1101 (+1 over S5: the slab-window check in `HideAndSeekLoaderTests`); with the real-game
variables 1100 pass and 1 is skipped, without them 1075 pass and 26 are skipped. build-boot.sh: all host self-tests pass
(`boot_selftest`: 77 hooks in 2 pages). libcnrboot.so (build-boot.sh) sha256
`72b967dd764c186fa2eaf729fb00280c095cba97c4d4b665ca840e41df7fcbfa`; exports `cnrboot_https_init` / `_request` / `_free` /
`_state` / `_transport`. libcnrsrv.so (build-srv13.sh; generators OK: 615 weapon grades, baked tables, 464 armors, 129
endpoints) sha256 `a6eb23963a46218fe5f2293396b7cc148fa781a68e2dbb6d79ec9a96e1e30ab0`; exports `cnr_start`, `cnr_stop`,
`cnr_set_native_transport`, `cnr_game_state` (unchanged). Not delivered yet; expected; to be confirmed on a device.

<a id="embroom1-delivered"></a>**embROOM1 delivered (2026-12-11)** — config split `cnr-b01embROOM1-config.arm64_v8a.apk` = the embPOL1
split with libcnrsrv.so a6eb2396… and libcnrboot.so 72b967dd… replaced (both checked inside the signed APK); the base
stays `cnr-b01embONL1b-base.apk` (its nav_ready.txt already lists maps 1-64, map 32 included). Signed v1/v2/v3 with the
project key (cert bfa12fc0…4928). Content and device checklist: [embROOM1 build content](#embroom1-build),
[checklist](#embroom1-checklist). Expected; to be confirmed on a device.

<a id="embroom1-device"></a>**embROOM1 device result (2026-12-11, log 11_12-00-59)** — Galaxy S22, diagnostics off (player default).
- Start: `switches:` and `diag: quiet log ... 11 of 54 entry-trace hooks` as expected; all Tier 3 groups installed, `hns`
  with 7 hooks / 22 sentinels; no refused hooks; no managed exception, no crash.
- Room list: `browser: rows=14 session=0 ... via=CreateRoom_Test` (the HnS row on 32); after the HnS match `rows=1
  session=32 ... [7@32r]` (recent row) and a Join from it (`browser: join row=1 mode=7 map=32 (recent)`). Create from the
  create-room window: `create-room Match mode=4 ... pending map 17` (Peace), correctly bot-less after the HnS session.
- Hide and seek on 32: `mapsel: mode=7 pool=hns{32} pick=32`, nav loaded, countdown 20 s, stock draw 3 seekers / 9 hiders
  (the human a hider), 12 role rpcs, 64 disguise blocks; seekers placed at seeker births and frozen; 10 hider spots, 8
  bots hid as blocks; seek phase 203 s; seekers won (no hider left). **T4 answered: shooting a bot's disguise damages
  it** (`T4a disguise hit ... forwarded to AILogic.OnDamaged`, 35 hits; bots fled when found or damaged and died after
  enough hits). The player hid as a block and was shot by a bot seeker (player's report), about 1684-1701 s by the
  shot counters, after every bot hider was dead; yet `human detections=0` and `T4b hit=0`: the stock AttackState acquired
  the disguised human outside the W2 detection rule (bots see through the disguise) and the T4b counters missed the
  hit. Next: seekers only acquire a disguised, still human within the same close range as bot hiders (or when it
  moves or shoots), and count that path. The app was sent to the background four times during the round (the hide phase spans 189 s of wall clock for
  67 s of game time).
- Second HnS Join (recent row): the battle loaded on 32 and the room list was back 6 s later, before the countdown;
  the player confirmed they left themselves (not a fault).
- The accepted caveat showed four times: Peace (create-room), FFA, Team and Stronghold after the HnS session ran
  bot-less on 33 (`botless=hns-session`). This is the main thing to remove next (unloading the old nav mesh).
- Live workshop: two held sessions ended by the official server with EOF after 154 s and 79 s (earlier runs held 602 s
  and 825 s); the token stayed good 13-18 s after the EOF, then 401 EXPIRED; the settle window answered local-only for
  about 30 s each time, then a re-login worked (61 s and 70 s after the EOF). Three guest logins this run, 9 of 16 in 24 h.
  The third session closed by the idle rule 120 s after the player left the workshop.

<a id="embnav2-build"></a>**embNAV2 build content (2026-12-11)** — complete on the branch (commits 49efab5, 97890c6, 81ded5b, cae876d
and the critic-fix commit that records this entry); not delivered yet; expected; to be confirmed on a device.

- **What each part does for the player.**
  - **N1, bot map swap:** before each match the loader removes the previous match's bot navigation map with the
    engine's own routine and only then loads the new one, checking on the engine's surface table that nothing of the
    old map is left. So the one-bot-map-per-run rule of embROOM1 is no longer needed while the swap is active.
  - **N2, fair bot seekers:** in Hide and Seek a bot seeker no longer sees through the player's disguise: a still,
    disguised (or hidden) player is found only up close (5 m, clear line, the same odds as bot hiders), or after
    moving more than 1 m or firing in view; once found, normal combat for 10 s.
  - **Safety switches (critic fixes):** the status page has a "Bot map swap switch" (off = the embROOM1 rule from the
    next start, back on with one press; no adb). If a run stops inside the swap's engine calls (a crash, an ANR kill),
    the next start switches the swap off by itself and the status page says why, so a fault there cannot repeat at
    every start. The `nav: added` lines carry the swap's own time per battle.
- **What changed for the player (expected; to be confirmed on a device).** Any order of maps and modes keeps its bots
  while the swap works: Team, FFA, Stronghold, Peace and the rest after a Hide and Seek match on map 32 now play on their
  usual maps with bots (Peace / Parkour bots may still be idle, as before), without a restart; the room list lists every row (15) again after an HnS match; the status page
  drops the "Restart the game before a team match" caveat while this run's swap is active ("Bot map swap: active"). In
  Hide and Seek, a player who stays disguised and still is no longer shot from across the map.
- **Remaining caveats.**
  - No engine call of the swap (UnloadData 0x80504C, slot-2 cleanup 0x836FF4, AddNavMeshDataInternal from our frame) has
    run on a device yet. Any failed verification brings the embROOM1 rule back for the run (the battle that failed is
    bot-less, the map still loaded stays the session map); a crash switches the swap off from the next start.
  - A removal that fails right before a Hide and Seek battle gives a bot-less HnS round (only the player; the stock
    draw hands out no roles with 5 or fewer characters, so it may end at the draw). Host-tested, not seen on a device.
  - The design's ghost probe was not built (Detour tile header layout unconfirmed, it moves a bot); the surface table,
    the `dt=` count (with diagnostics) and the asset tile count stand in. Whether the stock teardown already releases
    the nav bundle between battles is a device question (`surfaces=0` with `(stale ...)` would say yes).
  - N2: whether the stock state getters read 0 for the local human (candidate (b) of the N2 review) is decided by the
    new raw-value line; under (b) N2 changes nothing. Removing the player's disguise when found is not done.
  - Unchanged from embROOM1: Peace and Parkour rooms start, but their bots may be idle or missing; FFA bots stay
    passive until the FFA fix; the matchmaking-only buttons have no offline route.
- **Device checklist (what the next log should show; all expected; to be confirmed on a device).**
  - *Start (N1):* `mapsel: nav-swap: libunity words ok; the one-map-per-session lock stays until the AddNavMeshData hook
    is installed`, `trace: hooked NavMesh::AddNavMeshData`, `mapsel: nav-swap ready (libunity f1ffdb3a3a4ea748 bias=0x...,
    14 word groups ok, AddNavMeshData hooked)`; `diag: quiet log ... 12 of 54 entry-trace hooks`; no refused hooks; the
    status page shows "Bot map swap: active", no restart caveat, and "Bot map swap switch: on".
  - *HnS on 32 (N1):* `nav: before map=32 surfaces=0`, then `nav: added map=32 id=1 tiles=N links=0 surfaces=1 (asset
    tiles N) in T ms (removal R ms, add A ms)`.
  - *Team on 3 in the same run (N1):* `mapsel: mode=2 ... lock=off (nav swap)` without `botless=hns-session`; `nav: before
    map=3 surfaces=1 [id=1 ...]` (or `surfaces=0` with `(stale ...)`: record which); `nav: unload UnloadData -> surfaces 1
    -> 0, id1(map 32)=gone data 0x..=gone`; `nav: added map=3 id=2 ... in T ms (...)`; bots move; no "not close enough to
    the NavMesh" lines. Record `T - A` (the swap's own cost; expected a few ms).
  - *FFA (33), HnS on 32 again, Team on stock 33, a stock-1 mode (N1):* one surface after each step; HnS bots as before.
    *HnS twice in a row:* `nav: keep surface id=.. map=32 (same data ...): nothing added in T ms`.
  - *Room list after an HnS match (N1):* every row (15), each playing with bots.
  - *With diagnostics on (N1):* the ` dt=N` counts follow the surface counts. No `Warp` (ghost probe) line anywhere.
  - *Switch (critic F1):* "Switch the bot map swap off" and a restart: `nav-swap off: files/cnr_nav_lock at the start
    (forced)`, "Bot map swap switch: off", `botless=hns-session` after an HnS match (the embROOM1 rule); "Switch the bot
    map swap back on" and a restart: ready again.
  - *After a crash or forced stop during a battle start (critic F1):* `mapsel: nav-swap: files/cnr_nav_inflight found:
    the previous run stopped inside a nav swap ...`, `nav-swap off: the previous run stopped inside a nav swap
    (files/cnr_nav_lock written)`, and the switch off on the status page with the loader's note.
  - *Failures (N1 / critic F2):* no crash or ANR at battle start. A `nav: removal NOT verified (...) after T ms` line means a
    bot-less battle, the lock back and the status page saying "failed": a result to analyse, not a crash. Right before
    an HnS battle, that round has no bots and should start and end without errors; the next pick stays on the pinned
    map with bots.
  - *HnS on 32 with the player hiding (N2):* a disguised, still player is shot by a bot seeker only after `hns: human
    detection seeker=N reason=close d=<5.0 (disguised|hidden, hp=..)` (or `reason=moved` / `reason=shot`, up to 25 m);
    each bot hit logs `hns: T4b: bot seeker N damaged the human hider: hp a->b, ...`; `hns: human hider state=S block=B
    (level)` shows a block id while disguised; at the round end `hns: W2 round end: ... human detections=N (close a moved b
    shot c) T4b hit=M ...` with M > 0 if a bot shot the player, and `hns: N2 round end: human acquisitions ...`. Bot-hider
    behaviour unchanged (the same `hns: detect` and T4a lines).
- **Tests and binaries.** dotnet: 1109 tests; with the real-game variables 1108 pass and 1 is skipped, without them
  1082 pass and 27 are skipped. build-boot.sh: all host self-tests pass (`boot_selftest`: 77 hooks in 2 pages;
  mapsel_hosttest and hns_hosttest also clean under ASan/UBSan on the host). libcnrboot.so (build-boot.sh) sha256
  `42a1567608d0438198d4bcb6f9edff4f9296a34082cfe284ceac8b0b8a69503d`; exports `cnrboot_https_init` / `_request` / `_free`
  / `_state` / `_transport`. libcnrsrv.so (build-srv13.sh; generators OK: 615 weapon grades, baked tables, 464 armors, 129
  endpoints) sha256 `b70684a5e448482a0b1821eef3c0db23160ff30fae211a30b2a098dcf3e7d3c6`; exports `cnr_start`, `cnr_stop`,
  `cnr_set_native_transport`, `cnr_game_state` (unchanged). Not delivered yet; expected; to be confirmed on a device.
- **Critic fixes (embNAV2 final; each finding checked against the code).**
  - F1 (held): no player-reachable way to turn the swap off and no self-recovery from a crash in an engine call. Added
    the status-page switch (POST `/cnr/navswap/off|on`, `LoaderSwitches.SetNavSwap`, writes / deletes `cnr_nav_lock`, the
    marker's first line shown encoded) and the crash breadcrumb `files/cnr_nav_inflight`: written just before the first
    engine call (every UnloadData, slot-2 and AddNavMeshDataInternal call now lives in `nav_swap_engine`, called only
    between the write and the unlink), removed after the last re-read. Found at the start, it is deleted and the swap
    goes `off` ("the previous run stopped inside a nav swap"). Deviation from the suggested fix: the loader also writes
    `cnr_nav_lock`, so the swap stays off at later starts until the player switches it back on (a one-run off would let
    a crash repeat every other start).
  - F2 (held, coverage): mapsel_hosttest now runs Team on 3, then HnS on 32 with both removal routes failing (a bot-less
    mode-7 battle, 3 pinned with the lock back, the next Team pick on 3 with bots via KEEP); hns_hosttest runs a zero-bot
    round (only the human: edges logged, no roles, the round ends at the draw). Checklist item added.
  - F3 (held): the `nav: added` line prints `in T ms (removal R ms, add A ms)`, the keep lines `in T ms`, the failure line
    `after T ms`. `A` is the stock icall alone, so `T - A` answers design §8.9 without a stock run.
  - F4 (held, doc only): navmesh.md now says that a `cnr_no_mapsel` created mid-run leaves the swap as decided at the
    start.
  - F5 (held, doc only): navmesh.md's checklist keeps "FFA (33)", notes that the research design's "FFA on 55" was
    wrong, and says no ghost-probe (`Warp`) line is expected (the `dt=` witness replaces it).
- **Build record (the steps above, as committed).**
  - **N1, nav-mesh swap: remove the previous map before the next loads** (design
    [navmesh.md, Nav-mesh swap](design/navmesh.md#nav-mesh-swap-embnav2)). The embROOM1 device result showed the accepted
    caveat four times (`botless=hns-session` after the HnS match). The loader now replaces `NavMesh::AddNavMeshData`
    0x6C68CEC (the former TF_DIAG row became `TF_FUNC | TF_ARM`, handler `ms_h_addnav` in the new `mapsel_nav.c`;
    functional, outside the cnr_diag gate): it validates the incoming NavMeshData first (wrapper, `m_CachedPtr`,
    NavMeshData vptr; anything else runs the stock method), reads the engine's surface table, keeps the surface on a
    direct repeat of the loaded map, otherwise removes every surface this session added with the engine's own
    `NavMeshManager::UnloadData` (libunity 0x80504C, through `GetNavMeshManager` 0x806B04), falls back to the NavMeshData
    slot-2 cleanup (0x836FF4 = PurgeData by data pointer), verifies on the table that nothing of ours is left, then adds
    through `AddNavMeshDataInternal` 0x6C68DC4 and records the id. If a removal cannot be verified nothing is added, the
    battle is bot-less and the one-map-per-session lock comes back for the run with the map still loaded (never two
    overlapping meshes). libunity is resolved once with `dl_iterate_phdr`: build-id `f1ffdb3a3a4ea748` from its PT_NOTE,
    14 word groups (`NAV_LU_WORDS` in `navswap_pure.h`), the relocated vtable slot and AddNavMeshDataInternal's four
    words; any mismatch = the old rule (`mapsel: nav-swap off: <reason>`). Every address and word was re-checked against
    the player's libunity.so (config split) and the decrypted libil2cpp dump.
  - **Session lock** = `ms_nav_session_lock(cnr_nav_lock, cnr_mapsel_multi, state)`: off while the swap is ready; the
    room list uses the same call, so after an HnS match it lists every row again (15, as with `cnr_mapsel_multi`). New
    start markers: `cnr_nav_lock` (force the old rule) and `cnr_nav_slot2` (slot-2 route only, device test).
  - **Status page:** the loader writes `files/cnr_nav_state` (pid, state, reason); the page drops the "Restart the game
    before a team match" caveat only while this run's state is `ready` ("Bot map swap: active"), and shows the state
    (off / failed / not reported) under the caveat otherwise.
  - **Corrections to the design:** the caller words 0x330AE94/98 are HTProtect-encrypted at rest (checked with dg6 on
    the dump); the markers are read once at the start (a mid-run lock marker would make the stock add overlap a surface of
    ours); extra validation (vptr of the incoming object, missing manager, unreadable table at the first battle); KEEP
    still applies after a failure; the room list shows 15 rows, not 14; the dtNavMesh witness table and `m_NavMeshTiles`
    offsets, left open by the research, were verified (0x827080/0x826F7C, 0x803B14/0x803BA4). Not built: the diag-only
    ghost probe (Detour tile header layout unconfirmed; it moves a bot).
  - **Tests:** `mapsel_selftest` (lock in 32 cases, table geometry, plans, verification, build-id, words),
    `mapsel_hosttest` (the handler on fake engine functions: 32 → 3 → 55 → 32 → 33 → 32 → 32, released bundle, null /
    dead data, slot-2 fallback, failure and HnS failure paths, markers, unreadable tables, the state file),
    `browser_hosttest` (15 rows with the swap, HnS-only after a failure), `diag_selftest` (the row), and
    `NavSwapLoaderTests` (row, lock call sites, state file, status page; with `CNR_XAPK` every libunity word, the
    build-id, the vtable relocations and the libil2cpp words on the player's copy). dotnet: 1106 tests; with the
    real-game variables 1105 pass and 1 is skipped, without them 1079 pass and 27 are skipped. build-boot.sh: all host
    self-tests pass (`boot_selftest`: 77 hooks in 2 pages); libcnrboot.so sha256
    `d6d3a67e339e5f66c81527491ddb515ffa9afa113401e17206aa2fafb127904b`; libcnrsrv.so (build-srv13.sh; generators OK: 615
    weapon grades, baked tables, 464 armors, 129 endpoints) sha256
    `fd4376079b387e19639bcbe1b7ac07d4a9c9fc6c089a94d94243abbac19f2ee6`; exports unchanged.
  - **N1 review fixes (2026-12-11):** the swap goes `ready` (lock off, every row, "Bot map swap: active") only once the
    libunity check passed **and** the `NavMesh::AddNavMeshData` hook is installed (boot.c reports the row's install
    result through `mapsel_nav_hook_result`; until then `unknown` with the lock on, a refused or never-decoded hook =
    `off`); the added surface is recorded even when the re-read misses it, and a table unreadable right after the add
    latches `failed` with that map pinned; after a failure no other data is added while a surface of ours is still loaded
    (or the table is unreadable with one recorded): that battle is bot-less whatever map it asks for; the table log line
    is clamped to its buffer; the status page text is worded as expected behaviour ("should keep their bots ...
    (expected; not yet confirmed on a device)"); hook counts in embedded-server.md / server-browser.md are 12 + 42.
    Tests: mapsel_hosttest gains the hook-order cases, the post-failure no-add cases, the missed / unreadable re-read and a
    garbage-table log line (also run under ASan/UBSan on the host); NavSwapLoaderTests checks the boot.c hook-result
    calls and the hedged page text. dotnet: 1106 tests (1105 pass + 1 skipped with the real-game variables, 1079 + 27
    without); build-boot.sh all host self-tests pass; libcnrboot.so sha256
    `dc608e8b04c935b0917ce426116371c1be49a3ec78d082f279b158229526175b`; libcnrsrv.so (status page text; generators OK)
    sha256 `1b6f3ea34af9d3f5ac1e7d1bfb238f9baec5011605ef0ca373977f94e33f0d8b`.
  - **N2, fair bot seekers against a disguised player** (design
    [hide-and-seek.md, N2](design/hide-and-seek.md#n2-fair-bot-seekers-against-a-disguised-player-embnav2)). Which path
    acquired the human in embROOM1: SearchState / WarnningState -> `CheckEnemy` -> H_CHK -> `hns_chk`'s human branch, which
    took the human hider as a normal target whenever the stock state getter read 0 (two candidate reasons, see the review
    fixes below: disguised but not snapped, or the getters read 0 for the local human); the window's counters rule out the others
    (`patrol acquisitions=0`, Tier 3 OnDamaged calls unchanged at 43, `heard=0/0`; AttackState::Execute and shots rose and
    Tier 3 learned PlayerStateManager, i.e. a bot targeted the human, at 1670.9 s). Only detection counted the human, and it
    required state 1, so `human detections` and the T4b verdict stayed 0. Now a disguised or hidden human hider is acquired
    only by the bots' close-range detection (5 m, clear line, the same chance per 0.5 s), in view when it moved more than
    1 m or fired a gun within 3 s, or while found (10 s after the last detection, in-view acquisition or seeker hit; then
    normal combat); an undisguised human hider is a normal target; team modes untouched. One line per human detection
    (`hns: human detection seeker=.. reason=close|moved|shot d=..`), one line per bot-seeker hit on the human hider
    (`hns: T4b: bot seeker N damaged the human hider: hp a->b, ..., found (..)`, from a 0.1 s HP watcher), the round end
    splits detections by reason and adds `hns: N2 round end: human acquisitions ...`. No new hook or patched word (the
    shot tell rides on the existing H_SHOT hooks; all functional, outside the cnr_diag gate). Tests: `hns_selftest`
    `n2_fair_human`, `HideAndSeekLoaderTests.N2_...`. dotnet: 1107 tests (1106 pass + 1 skipped with the real-game
    variables, 1080 + 27 without); build-boot.sh all host self-tests pass (77 hooks in 2 pages); libcnrboot.so sha256
    `8be091e0f9d8c8e5c4e217b247a979050c8a1a9acf779373e7269b94369f8196`; no server change (libcnrsrv.so as N1).
    Expected; to be confirmed on a device: a still, disguised player is shot only after a `reason=close` detection (or
    `moved` / `shot`), and every bot hit logs a `T4b:` line with `T4b hit=` > 0 at the round end.
  - **N2 review fixes** (two reviews, each finding checked against the code and the binary). Held and fixed:
    the embROOM1 diagnosis is now stated as two candidates, not a fact: (a) disguised but not snapped (state 0, block id
    set) or (b) the stock getters read 0 for the local human (`GetHideNSeekState` 0x32AABEC returns 0 when
    `photonPlayer` at +0xF0 is null, `cbz x19` at 0x32AAC68, else reads custom property `s`; never seen on a device). Under
    (b) N2 would change nothing; a new line `hns: human hider state=S block=B (level)` (on change in the seek phase, first 16
    per match; functional, outside cnr_diag) decides. `T4b hit` now counts only hits on a disguised or hidden human;
    seeker hits on an undisguised human hider count apart (`undisguised hits=` in the N2 round-end line, their own log
    line). A hit on a disguised human while no seeker targets it at that 0.1 s sample but a T4b episode runs is that
    episode's seeker's T4b hit (`(episode seeker, no longer targeting it)`), and the episode verdict reads the same HP
    samples (start HP too), so a HIT verdict always comes with a counted hit (`hns_hit_class` in hns_pure.h, self-tested).
    For a hidden (state 1) human, `hns_chk`'s in-view line ends 0.6 m in front of its cell as detection's does (it would end
    inside the block otherwise); the design no longer promises that every seeker fights a found hidden human, the stock
    AttackState's own checks are left to the device. Held as a guard only: the B5 re-pick and the B3 hearing / damage
    reaction can `SetTarget` without the N2 rule, but both read the stock enemy list, which `RandomPlayer` fills with team
    2 / 3 players (0x322EFD4 `cmp w8,#2` / `cinc`), so it is empty in mode 7 (`repick=0`, `heard=0/0` in embROOM1); both
    now ask `hns_t3_gate` (a disguised, unfound human without a tell is skipped; a re-pick needs a tell within 25 m) and a
    switch that takes is counted as a human acquisition / detection (`by Tier 3 re-pick N, hearing M`). Doc only: the shot
    tell matters only if a hider can fire, not expected with stock hider weapons (`SwitchHider` turns weapons off).
    dotnet: 1107 tests (1106 pass + 1 skipped with the real-game variables, 1080 + 27 without); build-boot.sh all host
    self-tests pass (77 hooks in 2 pages); libcnrboot.so sha256
    `13a4f02016e7c1702f933f078e3e70f4fcc7ccf184d5f15d27adb2e428aebe2a`; no server change. Expected; to be confirmed on a
    device: the raw-value line shows a block id while the player is disguised, and bot hits on the disguised player log
    `T4b:` lines counted in `T4b hit=`.

<a id="embnav2-delivered"></a>**embNAV2 delivered (2026-12-11)** — config split `cnr-b01embNAV2-config.arm64_v8a.apk` = the embROOM1
split with libcnrsrv.so b70684a5… and libcnrboot.so 42a15676… replaced (both checked inside the signed APK); the base
stays `cnr-b01embONL1b-base.apk`. Signed v1/v2/v3 with the project key (cert bfa12fc0…4928), zip-aligned. Content and
device checklist: [embNAV2 build content](#embnav2-build). Expected; to be confirmed on a device.

<a id="embnav2-device"></a>**embNAV2 device result (2026-12-11, log 11_12-03-50)** — Galaxy S22, diagnostics off (player default).
- Start: `nav-swap: libunity words ok`, `trace: hooked NavMesh::AddNavMeshData`, then `mapsel: nav-swap ready (libunity
  f1ffdb3a3a4ea748 ..., 14 word groups ok, AddNavMeshData hooked)`; `12 of 54 entry-trace hooks`; Tier 3 groups as in
  embROOM1 (`hns` 7 hooks / 22 sentinels); no refused hooks, no managed exception, no crash, no `cnr_nav_inflight`.
- **Nav swap confirmed on a device.** Hide and Seek on 32 (`nav: added map=32 id=1 tiles=8 ... in 3.2 ms (removal 0.2 ms,
  add 3.0 ms)`), then in the same run FFA on 33, Team on 5 and Team on 28, each `lock=off (nav swap)`, each with one
  surface and bots that walked, fought and scored (t3 walk/shot/dmg counters rising; zero "not close enough to the NavMesh"
  lines). Answer to the open question: every later battle logged `nav: before map=N surfaces=0` and `nav: unload (stale: the
  bundle was already released)`, so **the stock battle teardown already removes the previous surface**; the engine
  UnloadData / slot-2 paths were never needed on this device, and the swap acted as a verifier. Swap cost 0.2-0.6 ms.
- **N2 fair seekers, partly confirmed.** Raw line `hns: human hider state=0 block=5 (disguised)` at the seek start, then
  state=1 (hidden) once snapped, toggling as the player moved. The player was first picked only on a tell: `human detection
  seeker=11 reason=moved d=24.2` and `seeker=9 reason=moved d=22.8` (no close detection), each followed by `T4b:` hit lines
  (`T4b hit=8`; no `NOT found` line, Tier 3 re-pick 0 / hearing 0, as expected). **Defect:** the found window never
  lapsed: every in-view pick while found restarts it (`N2 round end: ... found=5200`), so a seeker that kept the hidden
  block in sight held it found for about 100 s without a new tell, and the final hits (hp 38->0 at 1672 s) still read
  `found (moved)` from the 1563 s detection. Next: sight alone no longer extends "found"; only a new tell, a close
  detection or a hit does, and a seeker drops a still, disguised human once it is no longer found.
- Seekers won at 182 s (the player died last). Bot hiders: 22 hides, 20 found, `T4a forwarded=39`, as in embROOM1.


<a id="embnav3-build"></a>**embNAV3 build content (2026-12-11)** — loader only (libcnrboot.so; no server code changed since 966559a, libcnrsrv.so
not rebuilt); commits 0a717ac (N3) and the review-fix commit that records this entry. Not delivered yet; expected; to be
confirmed on a device.

- **What changed for the player (expected; to be confirmed on a device).** In Hide and Seek, a disguised player whom a
  bot seeker found is no longer hunted for the rest of the round just because a seeker keeps the block in view: the 10 s
  "found" window is now started or extended only by a close detection, a pick while the player moved or fired (within
  3 s), or a seeker's hit on them. Once it runs out while the player sits still, disguised or hidden, they are lost
  again and every bot seeker targeting them lets go and goes back to sweeping; moving, firing or being hit again can
  find them again. Undisguised players, bot hiders and every team mode play as in embNAV2. Design:
  [hide-and-seek.md N3](design/hide-and-seek.md#n3-a-found-disguised-player-is-lost-again-without-a-new-tell-or-hit-embnav3)
  (fix for the [embNAV2 device](#embnav2-device) defect).
- **How (N3, 0a717ac).** `hns_chk` and `hns_t3_took` count picks through `hns_human_picked`; a FOUND pick on sight alone
  acquires but no longer refreshes the window. `hns_human_lost_tick` (every seek-phase tick): `hns_human_lapse` reports a
  lapse once per window; while `hns_human_letgo` holds, a seeker targeting the player leaves AttackState the stock
  dead-target way (SetAttackState(false), a fresh SearchState from slot 0x7304A68 with delay 2.0, ChangeState; read
  back), then SetTarget(null) (read back), and its `chase_until` is cleared. A refused switch keeps the target, retried
  after 1 s. All checked with dg6; no new hook or patched word.
- **Review fixes (two reviews; each finding checked first).**
  - *A window that ran out while the player was undisguised (N3-R1, minor; held).* It stayed open, so a later disguise
    counted as an instant lapse: seekers attacking the then-undisguised player let go at once and the line gave a
    misleading duration (a never-found player disguising in the same spot kept its attacker). `hns_human_unfind` now
    closes a run-out window, and a lapse, while the player is sampled undisguised; a later disguise starts like a
    never-found player (N2's rule). A window still running is kept. *The lost flag kept while undisguised (N3-R3 nit;
    held)* is fixed by the same helper.
  - *A seeker the lost player hurt without a gunshot (N3-R2, minor; held).* Checked with dg6: stock
    `AILogic::OnDamaged` makes the attacker the target when `mTarget` is null (0x3230D24 `Random.Range(0,10) <= 7`,
    0x3230D50 `op_Equality`, 0x3230D60 `SetTarget`), and a knife or grenade is no tell, so the next tick cleared that
    retaliation. `hns_pre_dmg` now records when the player (`DamageEventArgs.Id` +0x04 = the playerId key of
    `NetworkCharacter.Get` 0x32B22FC, compared with `playerId` +0xCC) damages a bot seeker; that seeker keeps its
    target for 10 s (`HNS_HURT_KEEP_S`) and a hit of its own then finds the player again (T4b).
  - *`kept` counted retries (N3-R3 nit; held).* `kept` and the new `held` now count seekers once per lapse.
  - *The lost line's duration (N3-R2 nit; held).* The line now gives both times: `found lapsed Y.Y s after the last
    detection, tell or hit (found for X.X s; ...)`.
  - *Device summary in hide-and-seek.md gave both detections to seeker 9 (N3-R1 nit; held).* Now `seeker=11 ... d=24.2`
    and `seeker=9 ... d=22.8`, as the log and the embNAV2 device entry have it.
- **Remaining caveats.** Whether hiders can knife or throw grenades in mode 7 is unknown (stock `SwitchHider` turns the
  weapons off), so the hurt exception may never trigger. The let-go's state switch has not run on a device; a refused
  switch leaves the stock target (counted `kept`). A disguised player whom a seeker keeps attacking without ever
  hitting and without a found window (re-disguised after the window closed) keeps that attacker, as in N2.
- **Device checklist (Hide and Seek on 32, player disguised; CNRBOOT lines; all expected; to be confirmed on a device).**
  1. After a `hns: human detection seeker=.. reason=..` line and any T4b hits, once the player sits still and nobody hits
     them for 10 s: `hns: human hider lost: found lapsed 10.0 s after the last detection, tell or hit (found for X.X s;
     seekers that let go: N)`, with N >= 1 when a seeker was on them.
  2. After that line, no more `hns: T4b: bot seeker .. damaged the human hider ... found (...)` lines until a new `human
     detection` line, or until the player moves or fires again.
  3. Hits that keep coming still read `found (...)`; 10 s after the last one, the lost line follows.
  4. Round end: `hns: N2 round end: human acquisitions undisguised=.. found picks=P (extended on a tell E) moved=..
     shot=.. ...; N3 found lapses=L let-gos=G (kept 0, held by a seeker it hurt H; windows closed undisguised U)`, with P
     far below embNAV2's found=5200 and L >= 1 in a round where the player was found and then sat still.
  5. No `hns: N3: the SearchState klass slot did not resolve` warning and kept 0; either would mean the let-go was refused.
  6. No crash or managed exception after a let-go; seekers keep sweeping (`sweep points=` keeps growing).
  7. Team modes and bot hiders look the same as in embNAV2.
- **Tests.** `hns_selftest` `n3_found_lapse` (N3 cases plus the review fixes: found -> undisguised past the window ->
  re-disguised = no lapse, no let-go, out of reach on sight; a quick re-disguise lapses at the window's end; lost then
  undisguised clears `lost`; a hurt seeker is kept 10 s; the lost line's two times); `HideAndSeekLoaderTests.N3_...`
  (helpers, controller call, let-go order, attacker-id check, hurt exception, per-seeker `kept`, log texts, no `g_diag`).
  dotnet: 1110 tests (1109 pass + 1 skipped with the real-game variables, 1083 + 27 skipped without).
  build-boot.sh: all host self-tests pass. libcnrboot.so sha256
  `aebbc8152542168699fa6c72554a4838031746eab669190ac9ad21bf14f62e59`; libcnrsrv.so (no server change since 966559a, not rebuilt; the
  file at emb13srv) sha256 `b1627d4c44df70801493c31b01c193c3e6a92d28faa6df7702105ea203c5530c` (the copy inside the delivered embNAV2 split
  reads b70684a5…: same server sources, a different build of them).
- The nav-swap open question is closed in [navmesh.md](design/navmesh.md) (the stock teardown releases the previous
  surface: every later battle logged `surfaces=0 ... stale`).

<a id="embnav3-delivered"></a>**embNAV3 delivered (2026-12-11)** — config split `cnr-b01embNAV3-config.arm64_v8a.apk` = the embNAV2
split with only libcnrboot.so replaced (aebbc815…, checked inside the signed APK). libcnrsrv.so is kept as delivered in
embNAV2 (b70684a5…): no server code changed, and the later local rebuild (b1627d4c…) is not byte-identical, so it was not
shipped. Base stays `cnr-b01embONL1b-base.apk`. Signed v1/v2/v3 with the project key (cert bfa12fc0…4928), zip-aligned.
Content and device checklist: [embNAV3 build content](#embnav3-build). Expected; to be confirmed on a device.
