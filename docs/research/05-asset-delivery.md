# 05 Asset delivery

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

The 53 bundles are added to the APK at `assets/aa/Android/<name>.bundle`, stored (uncompressed, aligned)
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

Medium until seen on a device. The InstallTime relabel is expected to stop the Play download and let the
bundles load from the APK; to be confirmed on the next device run.
