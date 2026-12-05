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
like the bundles already there, and the pack is removed from `CustomAssetPacksData.json`
(`{"Entries":[]}`). The normal provider then finds them in the APK. Expected; to be confirmed on a device.

## Confidence

Medium until seen on a device (the game could still ask Play for pack state).
