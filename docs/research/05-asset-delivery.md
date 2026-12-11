# 05 Asset delivery

**Current answer (2026-12-10).** The patcher turns Play Asset Delivery off in every base it makes (`PadOff`, "PAD off
in every patched base" at the end), so each ff_late bundle loads from its plain catalog location inside the APK; and
`libcnrboot.so` keeps the `QueryAndroidPackState -> 0` word (`hosts/embedded/native/boot.c`, EARLY_STUBS), the lever
that makes the extra game modes available. Device result: no PAD misses, the workshop opens and saves (docs/STATUS.md,
embONL1b device result). The catalog rewrite and the local-testing pack below were abandoned. The sections below are
the history, in order; statements they make that this supersedes are marked.

## Findings

- Addressables catalog (`assets/aa/catalog.json`) uses the standard `AssetBundleProvider`; every bundle's
  internal id is `{RuntimePath}/Android/<name>.bundle`.
- `assets/CustomAssetPacksData.json` lists one fast-follow pack, `ff_late` (DeliveryType 2), with 53
  bundles. Play Asset Delivery downloads it after install into the app's files
  (`assetpacks/ff_late/1362/1362/assets/*.bundle`), and the game redirects only the listed bundles there.
- `gplaydl` (and the Play API it uses) returns the base and splits but not fast-follow packs, so the player
  copies `ff_late` from their phone.
- All 53 bundles in the player's copy are valid UnityFS files and decompress cleanly. The catalog carries no
  sizes or hashes for them, so there is nothing more to compare against.

## How the patch works

**Superseded on 2026-12-10: the patcher now turns PAD off; see "PAD off in every patched base" at the end.** The
original approach, kept for the record: the 53 bundles are added to the APK at `assets/aa/Android/<name>.bundle`, stored (uncompressed, aligned)
like the bundles already there. `CustomAssetPacksData.json` keeps the `ff_late` entry and all 53 bundle
names, but its `DeliveryType` is changed from `2` (FastFollow) to `1` (InstallTime). The runtime then treats
the bundles as shipped inside the app and loads them locally, instead of asking Play for the pack.

## First device run (2026-12-05): empty list was wrong

The first patched build emptied the list instead (`{"Entries":[]}`), on the theory that "no packs listed =
nothing to fetch". The device log disproved it:

- `[PAD] 本地初始化完成，映射条目=0` / `初始化未挂上映射，已同步补读 CustomAssetPacksData.json，条目=0` — the custom
  Play-Asset-Delivery runtime read the empty list and built an empty bundle→pack map.
- With no local mapping, requesting an `ff_late` bundle fell through to `AssetPackServiceImpl :
  startDownload([ff_late])`, repeated on a 2/4/8 s backoff, each answered `onError(-15)` (the app was not
  installed by Play, so Play refuses).

So the runtime needs the pack **listed** to know its bundles are local; the delivery type is what decides
whether it also calls Play. InstallTime says "already in the app". The relevant custom runtime methods
(`PlayAssetDeliveryRuntimeData::ArePackBundlesReady`, `ResolveBundleFilePath`, `TryRegisterPackPathFromDevice`)
sit in an assembly whose method bodies are encrypted at rest (see research/06), so this was confirmed from
the device log and the data structures, not from reading those method bodies.

## Confidence

(Superseded: see "Current answer" at the top.) Medium until seen on a device. The InstallTime relabel is expected to stop the Play download and let the
bundles load from the APK; to be confirmed on the next device run.

## Device finding (2026-12-05): ff_late is gated by explicit game code, not the catalog

All 171 Addressables bundles — including the 53 ff_late bundles — are physically in the base APK at
`assets/aa/Android/*.bundle`, all with local InternalIds (`{Addressables.RuntimePath}/Android/...`), zero
remote, zero missing (verified from `catalog.json`). The other 118 load locally and run fine. So ff_late's
content is fully on-device; nothing needs downloading.

`onError(-15)` is Play Core `AssetPackErrorCode.APP_NOT_OWNED`: a *sideloaded* app isn't "owned" by a Play
account, so the Store refuses to serve the pack. The game asks anyway and loops.

Two experiments pin the cause:
- **emb2** (PAD runtime intact): reached the login page; `[PAD]` logs show `GetAssetPackPath("ff_late")`
  empty -> "not on device" -> `startDownload` -> `-15`.
- **b02 no-PAD** (removed the `PlayAssetDeliveryInitialization` extra-init from `settings.json` so the
  Addressables transform never mounts): the `[PAD]` logs vanished, **but `startDownload([ff_late])` ->
  `-15` still fired**, and the app took a native crash (`npth`/`xcrash`/`crashpad`) ~18 s in and restarted.

Conclusion: the ff_late fetch is an **explicit call in the game's own lobby/login code** (it calls Play Core
directly and checks `UnityEngine.Android.AndroidAssetPacks::GetAssetPackPath`), independent of the
Addressables transform. Removing the transform does not reach it and destabilises the game. So the fix must
be in-process (make `GetAssetPackPath("ff_late")` return a real local path, or neutralise the gate), not a
catalog/data edit. `GetAssetPackPath` lives in the cleartext `UnityEngine.AndroidJNIModule`
(RVA 0x6C7B6EC in libil2cpp); the surrounding gate (`ArePackBundlesReady`, `ResolveBundleFilePath`,
`ProbePackBundleFiles`, `TryRegisterPackPathFromDevice`) is in the HTProtect-encrypted
`AddressablesExtends.Runtime`. Candidate fixes: an in-process hook on `GetAssetPackPath`, or an IFix
hot-patch served by our server (works with the protection). To be chosen with server-side logs.


## Fix (emb15, 2026-12-06): stub IsPackInBuild -> true, confirmed from server+device logs

The emb14 device log settled it: `AssetPackServiceImpl : startDownload([ff_late])` → `onError(-15)`
(`APP_NOT_OWNED`, sideloaded) looping in the hall, driven by `Game.Pad.PadDownloadService`. The decision point
is `QueryAndroidPackState(pack)`: it calls `IsPackInBuild(pack)` first and, if true, returns state `3`
("ready/in build") **without** ever calling `GetAssetPackPath`/Play Core (disasm: `bl IsPackInBuild;
tbz w0 -> ...; mov w0,#3`). Every gate (`GetState`, `PadModuleGate`, `EnsureLateSharedAsync`,
`WaitUntilPackBundlesReadyAsync`) flows from that state. For `ff_late` the honest answer is "yes, it is in the
build" (all 53 bundles are in the APK), so `libcnrboot` forces `IsPackInBuild` (RVA 0x2FF9520, cleartext
`Assembly-CSharp`) to return `true`. The download loop never starts and the bundles load from their local
Addressables ids. Patched early by the gate thread (the first `QueryAndroidPackState` is ~2 s in, before the
+8 s store settle). Expected; to be confirmed on a device.

## emb15 device result: disproven, and who really starts the fetch

The stub applied (`gate: ... ret=1`) but `startDownload([ff_late])` still fired 9× in the hall. So
`QueryAndroidPackState`/`IsPackInBuild` is not on the path that starts the download; the stub was removed in
emb16. Xrefs: `FetchAndroidPackAsync` is called from `EnsureLateSharedAsync`/`EnsurePackAsync`;
`EnsurePackAsync` from `PadModuleGate.WaitLateAsync` and `PadDownloadWindow.StartDownload`; and
`PadModuleGate.WaitLateAsync` only from the **reconnect** flows (`HomelandNetworkLogic+<StartReconnect>`,
`ClassicModeReconnectManager+<StartReconnect>`, `SurvivalModeReconnectManager`,
`GameMatchMgr.WaitLateBeforeReconnectAsync`). Timeline across runs: a first fetch sequence with 2.1× backoff
(3, 6, 11, 19, 35, 67 s) from app start, then a second out-of-pattern sequence ~20 s after `enter_home`, and
the process ends with that second sequence's last `onError(-15)`. The retry loop itself is tolerated; the exit
is a `Application.Quit()` (see STATUS emb16), now stubbed. Making `ff_late` resolve from the APK remains open.


## ff_late resolution path, fully traced (why it can't be a runtime .so patch)

Disassembly of `AddressablesPlayAssetDelivery.PlayAssetDeliveryRuntimeData` (runtime-decoded dump,
`AddressablesExtends.Runtime`) settles how an `ff_late` bundle is located at load time:

- `PlayAssetDeliveryAssetBundleProvider::LoadFromAssetPack(ProvideHandle)` (+0x25c) and
  `PlayAssetDeliveryRuntimeBootstrap::AppBundleTransformFunc(IResourceLocation)` (+0x320) both call
  `ResolveBundleFilePath(pack, bundle)` (RVA 0x2CF5714).
- `ResolveBundleFilePath` is entirely `System.IO.File.Exists`-gated: cached path → `File.Exists` →
  `TryRegisterPackPathFromDevice` → `TryFindBundleUnderPack` → `RefreshDownloadedPackPath` →
  `TryFindBundleUnderPack`.
- `TryRegisterPackPathFromDevice` (0x2CF9024) chokes on one call:
  `UnityEngine.Android.AndroidAssetPacks::GetAssetPackPath("ff_late")` (0x6C7B6EC, **cleartext**). On a
  sideloaded app Play returns empty → `TrySetDownloadedPackPath` is never called → the pack-path dict stays
  empty → every downstream lookup fails → `ArePackBundlesReady`→false → `MakePackNotReadyPath` → the
  `startDownload([ff_late]) → onError(-15)` loop.
- `TryFindBundleUnderPack` (0x2CF91F0) builds candidates with `System.IO.Path.Combine` and tests them with
  `System.IO.File.Exists`. **It only finds loose files on disk.** The sole APK-zip reader in the layer,
  `TryReadFromApk` (0x2CF7E0C) ← `TryReadCustomAssetPacksDataSync`, is used only to read the
  `CustomAssetPacksData.json` metadata, never the bundles.

Consequence: forcing `GetAssetPackPath` (or `ArePackBundlesReady`, or the transform) to a "ready" value does
**not** make the bundles load, because the provider re-resolves every bundle through `File.Exists`, and the 53
`ff_late` bundles are zip entries inside `base.apk` (`assets/aa/Android/*.bundle`), not loose files. The PAD
provider cannot load a bundle from inside the APK. So **ff_late is not fixable from `libcnrboot.so`.** (Superseded:
with PAD off the bundles take their plain in-APK catalog locations, and libcnrboot's `QueryAndroidPackState -> 0`
covers the mode gate; see "Current answer" at the top.)

The clean fix (abandoned for PAD off) is a **build-time catalog rewrite in the patcher** (needs the local APK via `CNR_XAPK`):
repoint the 53 `ff_late` bundle locations in the Addressables catalog from `PlayAssetDeliveryAssetBundleProvider`
(PAD/loose-file) to the normal `AssetBundleProvider` with their in-APK `jar:file://…/base.apk!/assets/aa/Android/<name>.bundle`
InternalIds — i.e. exactly how the other 118 bundles already load from inside the APK. That also removes the
`startDownload`/`onError(-15)` loop at its source, since the lobby's `GetAssetPackPath("ff_late")` probe is only
consulted for PAD-provided bundles. (A runtime-only fallback, if the catalog rewrite is undesirable, is to merely
silence the lobby download-retry loop; it leaves any ff_late-gated content absent.)

## ff_late via Play Asset Delivery local-testing mode (the non-patch route, chosen 2026-12-06)

Native byte-patching the PAD gate is walled by HTProtect (see research 06 / STATUS emb24). The sanctioned
offline route is Google's **Play Asset Delivery local testing** mode, which makes Play Core serve a pack from
local storage instead of Play — triggered entirely by data, no game-code change, so HTProtect is not involved.

Mechanism (from bundletool `LocalTestingPreprocessor.java` + the official test guide):
- The **base** manifest's `<application>` carries one element:
  `<meta-data android:name="local_testing_dir" android:value="local_testing"/>`.
- The on-device dir is `<externalFilesDir>/local_testing` = `/sdcard/Android/data/com.joydo.minestrikenew/files/local_testing/`.
- fast-follow/on-demand pack APKs are placed in that dir. On the game's fetch request (we already see
  `startDownload([ff_late])`), Play Core local-testing extracts the pack there and `getPackLocation("ff_late")`
  returns a real assetsPath → `QueryAndroidPackState` runs `QueryStateWhenPackPathExists` →
  `TrySetDownloadedPackPath` + `ArePackBundlesReady` (which does `ProbePackBundleFiles`→`TryFindBundleUnderPack`
  →`File.Exists` on the pack's bundle files) → Available(0) → the mode gate (`GetState`) opens. No patch.

Reconstruction without the original AAB (we only have a flattened universal APK):
1. **Base manifest edit** — inject the single `local_testing_dir`=`local_testing` meta-data into base
   AndroidManifest.xml (binary AXML, surgical insert of one `<meta-data>` under `<application>`), then re-sign
   base with our key. (Not a code change; our router-literal rewrite already proves base edits survive HTProtect
   as long as the signature is our accepted cert.)
2. **ff_late pack APK** — build a split APK (split name `ff_late`, asset-pack manifest) whose assets contain the
   53 ff_late `.bundle` files from `CNR_FF_LATE`, laid out where `TryFindBundleUnderPack`'s `Path.Combine` looks
   (confirm the exact subpath against the pack root). Sign with our key.
3. **Install** base + config (+ any install-time packs) via `install-multiple`, then push the ff_late pack APK to
   `/sdcard/Android/data/com.joydo.minestrikenew/files/local_testing/` (adb push or a file manager).

Risks / unknowns to validate on device:
- The game's bundled Play Core (`com.google.android.play:asset-delivery`) must be a version that honours
  `local_testing_dir`. The logs show `AssetPackServiceImpl`/`AssetPackStateListenerRegistryV2` (reasonably
  recent), but the exact version is unconfirmed.
- Exact pack-APK layout `ArePackBundlesReady`/`ProbePackBundleFiles` requires under the pack root.
- Local-testing "updates not supported": the player must fully uninstall before reinstalling a new build.
- HTProtect is expected to tolerate the manifest meta-data (signature stays our cert; no code CRC touched), but
  this is to be confirmed on device.

## Breakthrough (2026-12-06): the player is on the no-PAD base; local-testing is buildable from our APKs

Inspecting the APKs we already hold settled the picture:
- `cnr-b01-base.apk`: `CustomAssetPacksData.json` lists `ff_late` as `DeliveryType:1` (InstallTime) with the 53
  bundles, and `settings.json` keeps `m_ExtraInitializationData=[PlayAssetDeliveryInitialization]`.
- `cnr-b02-base-nopad.apk`: both emptied (`{"Entries":[]}` and `[]`). **The player's uploaded
  `CustomAssetPacksData.json` is empty → they run the no-PAD base.** With PAD init removed,
  `PlayAssetDeliveryRuntimeData.Instance` is null.
- Base Play Core version: `com.google.android.play.core.assetpacks.versionCode = 20300` (2.3.0) — new enough to
  honour `local_testing_dir`. App is split-installed (`com.android.vending.splits.required=true`).

Decisive gate detail (disasm 0x2FF9438): `QueryStateWhenPackPathExists` does `get_Instance(); cbz x0 -> return
0 (Available)`. So on the no-PAD base, **any non-empty `GetAssetPackPath("ff_late")` yields Available(0)** and
`ArePackBundlesReady`/the pack's bundle contents are never inspected. The 53 bundles already load from base's
local catalog. Therefore a **minimal** ff_late pack (enough for Play Core local-testing to hand back a path) is
sufficient; it need not carry the bundles.

Plan (all buildable from the APKs we hold + the player's `CNR_FF_LATE`):
1. `tools/pad/axml_inject.py` (verified): surgically add `<meta-data name=local_testing_dir value=local_testing>`
   under `<application>` of the no-PAD base manifest (176-byte delta, all else byte-identical), re-sign base.
2. Build an `ff_late` asset-pack split APK (the player's original phone copy of the pack is the ideal template).
3. Install base+config with `install-multiple`; place the pack APK in
   `/sdcard/Android/data/com.joydo.minestrikenew/files/local_testing/`.
Still device-unverified: Play Core honouring local-testing here, and the exact pack-APK layout it accepts.

## PAD off in every patched base (2026-12-10)

Device log 10_12-07-56 (embONL1): firing range, workshop and custom mode hung at loading. The embNAV1 base had been
built from the base that keeps the Play-Asset-Delivery runtime on (`CustomAssetPacksData.json` lists `ff_late` as
InstallTime, `settings.json` `m_ExtraInitializationData` holds `PlayAssetDeliveryInitialization`), so every ff_late
bundle (gameplays_weapontest, scene_ugc, homeland assets, lobby UI textures) resolved to
`files/pad_pack_not_ready/<name>.bundle` and never loaded, although the bundles were inside the APK. The base the
player ran before empties both (`{"Entries":[]}` and `[]`; otherwise byte-identical, catalog unchanged); with the
PAD init gone the transform is not mounted and each ff_late bundle takes its plain catalog location
`{RuntimePath}/Android/<name>.bundle` inside the APK.

The patcher (`patcher/Steps/PadOff.cs`, called from `ApkPatcher.PatchBase`) now does this on every base it
produces, with or without `--ff-late`, `--skip-asset-packs` and the nav step: the pack config becomes
`{"Entries":[]}`, and only the PAD entries of `m_ExtraInitializationData` are removed (every other byte of
`settings.json` is kept). A base that already holds every listed pack bundle needs no `--ff-late`. The verify step
re-reads the output and fails the build if either file still turns PAD on, or if a listed pack bundle is not inside
the APK. The nav step only appends `AssetBundleProvider`/`BundledAssetProvider` entries to `catalog.json` and never
touches either file, and the PAD check runs after the nav verify. The 2026-12-05 failure of the empty list came
from emptying it while the PAD init was still on. The PAD-off base was device-confirmed in embONL1b (no PAD misses;
docs/STATUS.md); the patcher step itself produced the same two files and is expected to behave the same, to be
confirmed on a device with a base it made.
