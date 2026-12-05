# 07 Local data and caches

## Findings (from a backup of the player's own app data; no personal values reproduced)

- `files/il2cpp/` – Unity's extracted copy of `global-metadata.dat` and the managed resources, plus
  `unity.ver`. `unity.ver` equals `assets/bin/Data/unity_app_guid`, and `libunity.so` says it re-extracts when
  that guid is empty, so the copy is reused while the two match (inferred). A patched APK installed over an
  older install would keep running the old metadata; the patcher therefore writes a new guid derived from the
  patched metadata.
- `files/AvatarData/<avatar id>/` and `FileCache` – per-avatar caches from the servers.
- `files/config/Maps`, `files/config/MapPrefabs` – downloaded map configurations (format still to decode:
  compressed or encrypted).
- `files/CodePatch/Android/` – IFix patches.
- `cache/UnityShaderCache/` – shader cache.
- Android/obb may hold a stale OBB from an older version (not used by 18.6.0).

## Notes

- Installing the patched game requires uninstalling the Play version first (different signature), which
  removes this data. Player-side backup of anything worth keeping is described in PLAYER-SETUP.
- `adb backup` does not include app data at target SDK 36.

## Confidence

Medium; the il2cpp cache rule is inferred from strings and matching values.
