# tools/navgen: bot navigation assets for every system map

`Cnr.NavGen` builds Unity NavMesh tiles for the game's system maps 1..64 from the player's own copy of the game, at
patch time, plus the NavPoints prefabs, one new bundle and the catalog entries that deliver them. Design:
[docs/design/navmesh.md](../../docs/design/navmesh.md).

**Everything this code produces is derived from the game and is never committed**: tiles, NavMeshData, bundles,
catalog fragments, block tables, voxel dumps, reports with geometry, the map-description password. The repo holds
only the generator code, synthetic tests and tests that read the player's copy through `CNR_XAPK` and skip without
it.

## Pipeline (per map)

| step | code | what |
| --- | --- | --- |
| inputs | `GameFiles.cs`, `NavGenerator.cs` (`NavInputs`) | `assets/ConfigData/map.zip`, the ve bundle, `global-metadata.dat` from the player's .xapk / .apk / folder |
| bundles | `Unity/` | LZ4 block decoder, UnityFS reader, SerializedFile v19-22 + type-tree reader, Mesh reader |
| description | `Voxel/Description.cs` | AES-256-CBC map info; the password is searched among the player's metadata string literals at run time (never stored) |
| voxels | `Voxel/Nbt.cs`, `Voxel/VoxelGrid.cs` | region NBT, z-fastest cell decode, world y 0 dropped, clip to the loaded world |
| blocks | `Voxel/BlockTable.cs`, `Voxel/Rotation.cs` | `VEFPS_GAME_1` block table, id resolution, direction → rotation/state |
| collision | `Voxel/CollisionMesh.cs` | triangle soup of collidable blocks (exact shapes; Fence_2 falls back to its box), source bounds, liquid floors unwalkable |
| Recast | `Nav/RecastBuild.cs` | DotRecast per 256-cell tile with the stock Unity bake settings (monotone regions, heightfield top = src.max.y + 2.1) |
| tiles | `Nav/TileConverter.cs`, `Nav/Vand*.cs` | polymesh → Unity "VAND" v16 tile, detail + BV rebuild (old triangulateHull, MSVC-qsort BV), validation |
| graph + points | `Nav/NavGraph.cs`, `Nav/NavPoints.cs` | poly components (portals within the climb), NavPoints on the birth components (cover pass + farthest-point fill, cap 180) |
| bundle | `Unity/TypeTreeWriter.cs`, `Unity/BundleWriter.cs`, `Unity/NavBundle.cs` | uncompressed UnityFS + SerializedFile v22, type entries copied raw from the player's guide bundle |
| catalog | `Unity/Catalog.cs` | Addressables 1.22 JSON catalog codec (byte-identical round trip) and append |
| orchestration | `NavAssetBuilder.cs`, `NavAssetCheck.cs` | all maps → bundle + catalog + report, structural re-read checks; used by `patcher/Steps/NavAssets.cs` |

Measured on the player's copy (2026-12-09; expected; to be confirmed on a device): map 1 regenerates 3 of 4 stock
tiles byte-identically (IoU 1.000), map 33 IoU 0.902, all 64 maps validate with 0 errors.

## Tests

```
scripts/build.sh build
dotnet test --project tests/Cnr.Tests                                  # synthetic tests (NavGenTests)
CNR_XAPK=<your game copy> dotnet test --project tests/Cnr.Tests        # + NavGenRealGameTests (~60-75 s)
```

The real-game tests read everything in memory and write nothing.

## Dev CLI

`Cnr.NavGen.Cli` (`scripts/build.sh navgen report|assets|tiles`, needs `CNR_XAPK`) writes only under a git-ignored
`build/` folder (default `build/nav`) and refuses any other folder inside a git work tree.

## Loader

The device side lives in libcnrboot: `hosts/embedded/native/mapsel.c` (handlers on MatchingJoinRoom,
PressMathingButton, LoadNavMeshScenes, InitAllAIPlayer) with its rules in `mapsel_pure.h` (pools, picker, guard,
nav-ready marker). The patcher writes `assets/cnr/nav_ready.txt` with the bundle; random per-mode pools are on by
default (`cnr-patch --no-nav-pools` keeps every bot match on map 33).
Design: [docs/design/navmesh.md](../../docs/design/navmesh.md) "Loader".

## Not done yet

Off-mesh links and a spawn filter for births off the mesh or on small islands (FFA/ArmRace maps; they stay on map 33).
Bot matches on the generated maps and the per-mode map selection are device-confirmed; still open (expected; to be
confirmed on a device): `--nav-regen-stock`, the larger and special maps, several maps in one session
(`cnr_mapsel_multi`) and FFA/ArmRace bots. Third-party notices: [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
