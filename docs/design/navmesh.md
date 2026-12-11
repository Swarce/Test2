# Bot navigation assets for every system map

Status: generator, bundle writer, catalog append, patcher step and the loader side (nav-ready marker, map selection
handler, LoadNavMeshScenes guard, per-mode pools) are built (2026-12-09). Nothing here has run on a phone: every
runtime statement is **expected; to be confirmed on a device**.

Code: `tools/navgen/Cnr.NavGen` (library), `tools/navgen/Cnr.NavGen.Cli` (dev CLI), `patcher/Steps/NavAssets.cs`
(patch step), `hosts/embedded/native/mapsel*.{c,h}` (loader). Tests: `tests/Cnr.Tests/NavGen*Tests.cs`,
`tests/Cnr.Tests/NavLoaderTests.cs`, `hosts/embedded/native/mapsel_selftest.c` and `mapsel_hosttest.c`.

## Ground rule

Everything the generator produces (tiles, NavMeshData, prefabs, the bundle, the patched catalog, reports, block
tables, voxel dumps, the map-description password) is derived from the player's own copy **at patch time** and is
**never committed**. The repo holds generator code, synthetic tests, and tests that read the player's copy through
`CNR_XAPK` and skip without it. No golden hash, tile or catalog fragment of the game is stored anywhere in the repo.

## Why

The game ships navigation assets (a Unity `NavMeshData` plus a `NavPoints` prefab) for two maps only. Bots need both
to move, so offline matches with bots are limited to those maps. The generator rebuilds them for all 64 system maps
from the voxel map data, the same way Unity baked the stock ones.

## Pipeline (per map, patch time)

| step | code | notes |
| --- | --- | --- |
| inputs | `GameFiles.cs`, `NavGenerator.cs` | map.zip (voxels + encrypted descriptions), the block table bundle, the metadata (password search), the guide bundle (templates), catalog.json |
| voxels → collision mesh | `Voxel/` | z-fastest decode, y 0 dropped, clipped to the loaded world, exact block shapes (Fence_2 boxed) |
| Recast | `Nav/RecastBuild.cs` | DotRecast, stock Unity bake settings, monotone regions, heightfield top = source max y + 2.1 |
| tiles | `Nav/TileConverter.cs`, `Nav/Vand*.cs` | Unity "VAND" v16 tiles, detail + BV rebuild, validation (errors fail the map) |
| poly graph | `Nav/NavGraph.cs` | internal neighbours + cross-tile portals within the 0.4 m climb; union-find components |
| NavPoints | `Nav/NavPoints.cs` | see below |
| report | `NavAssetBuilder.cs` (`MapReport`) | tiles, polys, walkable / kept m², islands, points (cover), max gap, cop/robber on one island, births per list (off the mesh, islands spanned), islands of all lists, unmatched portals |
| bundle | `Unity/NavBundle.cs`, `Unity/BundleWriter.cs`, `Unity/TypeTreeWriter.cs` | see "Delivery" |
| catalog | `Unity/Catalog.cs` | see "Delivery" |
| checks | `NavAssetCheck.cs` | structural re-read of the bundle and catalog, before writing and again from the output APK |

### NavPoints

Readers in the game: `FindClosetTarget` (random point within 25 m, else the origin), `FindHidePosition` (first point
within 10 m), `FindFarTarget` (> 20 m) and our `cnr_find_cover` (first 192 points, 1.5..14 m on the same floor).

1. Components that a birth block (spawn marker) stands on are kept (or the largest one when a map has no births);
   components under 4 m² are dropped.
2. Samples on a 0.5 m grid inside the kept polys; each gets its distance to the nearest boundary edge on its level
   and that edge's outward normal (polys wind clockwise seen from above).
3. Cover pass: samples within 1 m of a boundary whose far side is a wall (solid blocks at feet + 0.5 and + 1.5,
   0.9 m beyond the edge), in seeded random order (SplitMix64, seed = map id), 7 m apart, up to half the cap.
4. Fill pass: farthest-point sampling over samples ≥ 0.3 m from the boundary until every sample is within 6 m of a
   point. Cap 180 (< 192).
5. Prefab: root `NavPoints` (Transform only) with children `NavPoint`, `NavPoint (1)`, …; child local position =
   world − 0.5 on each axis, y = block top (nav y − 1/12). The game instantiates the prefab at (0.5, 0.5, 0.5).

Connectivity, kept area and off-mesh births are **report-only**: they never fail a patch. They feed the per-mode map
pools of the loader step. The report shows, per birth list, how many births lie off the mesh and how many navmesh
islands the others span, the islands all lists span together, and "cop/robber on one island" (every cop and robber
birth on a single island; an overlap of some cop and some robber island is not enough).

## Delivery

One new bundle `assets/aa/Android/cnrnav_assets_all_<md5>.bundle` in base.apk (Stored), plus appended entries in
`assets/aa/catalog.json`. The game loads nav assets with a plain Addressables key lookup, so no code change is needed
for the assets themselves.

**Bundle** (uncompressed UnityFS, flags 0x40; one SerializedFile v22):
- type entries for Transform, GameObject, NavMeshData and AssetBundle are copied raw from the player's guide bundle;
  the template type trees must contain every field the writer sets (`NavBundleTemplate.RequiredFields`), otherwise
  the step refuses (another Unity version fails loudly instead of writing garbage);
- objects are template objects with fields replaced, serialised by `TypeTreeWriter` (the exact inverse of the
  reader: writer(reader(object)) is byte-identical on every stock object of those classes);
- AssetBundle at path id 1; other path ids = first 8 bytes of md5(name); object table sorted by signed path id;
  object data 8-byte aligned; file size = end of data; container keys `n<id>m|p|b|r` sorted ordinally;
  `m_PreloadTable` = every object of each asset; CAB name `CAB-` + md5(bundle name); no externals, no scripts;
- per map: NavMeshData `<id>` (tiles, zero tile hashes, source bounds; build settings, position, rotation, agent
  type copied from the stock template), the NavPoints prefab, and empty `Blue|RedNavInstruction_<id>` roots (the
  game instantiates them in rookie team matches and drops the instance);
- the md5 in the name is over the generator version and the delivered content, so the output is deterministic.

**Catalog** (Addressables 1.22 JSON): the four base64 blobs are decoded; writing splices only those values and the
tail of `m_InternalIds` into the original bytes (a no-op round trip is byte-identical). Appended: one bundle location
(AssetBundleRequestOptions copied from an existing bundle, `m_Hash` = `m_BundleName` = md5, `m_Crc` 0,
`m_BundleSize` = file size), one new dependency key (an unused int32 as ascii) and four BundledAssetProvider entries
per map keyed by `Gameplays/Guide/NavMesh/<id>.asset` and `Gameplays/Guide/Prefabs/Nav/Nav_<id>/{NavPoints,
BlueNavInstruction_<id>,RedNavInstruction_<id>}.prefab`. A key is never added twice (Addressables would throw at
start): maps whose keys already exist (the two stock maps) are skipped unless `--nav-regen-stock`, which re-points
exactly their existing keys.

## Patcher step

`patcher/Steps/NavAssets.cs`, called from `ApkPatcher.PatchBase`:
- **all or nothing**: every system map 1..64 must generate and validate, or the patch fails ("Nothing was written");
- refuses an APK that already holds a `cnrnav_assets_all_*` bundle or catalog entries for one;
- after writing, re-reads the bundle and catalog from the output APK, compares them with what was generated and
  repeats the structural checks;
- the report gets one line per map plus the bundle sha256 and the catalog delta;
- a failure of any map (an unexpected exception included) names the map and the exception type, and every nav
  failure message ends with "(pass --no-nav to patch without the bot navigation assets)".

- writes `assets/cnr/nav_ready.txt` (Stored) for the loader: the maps whose four keys resolve in the patched catalog,
  the bundle entry and size, and the CRC-32 of the patched catalog (see "Loader"); verified on the output like the
  bundle.
- Play Asset Delivery stays off in the same base (research/05 "PAD off in every patched base"): the catalog append
  adds only plain `AssetBundleProvider`/`BundledAssetProvider` locations and leaves `CustomAssetPacksData.json` and
  `settings.json` alone; `PadOff` empties both PAD switches and the verify step fails the build if either is still on.
  The embNAV1 base had nav assets on a PAD-on base and its ff_late content (firing range, workshop, custom mode) hung
  at loading (device log 10_12-07-56).

Options: `--no-nav` (skip), `--no-nav-pools` (keep every bot match on map 33; random per-mode pools are on by default,
see "Loader"), `--nav-regen-stock` (also replace the stock maps' assets; off until device test i-b), `--nav-maps a,b`
(device tests: deliver only these maps; all are still generated and checked).

Cost: about 25 s for 64 maps on 4 cores (password search ~6 s, generation in parallel), ~4.6 MB bundle. Memory: at
most 4 maps are generated at once whatever the core count (`NavAssetOptions.MaxParallelism`); peak about 1.2 GB
measured at 4 (navgen report), plus the APK entries cnr-patch holds in memory.

## Loader: which map a match uses

The game picks the AI match map from the static `LobbyMatchCtrl.AIMapId` (stock `{33, 1}`, slot 0 always used
offline): the room map is read at 0x315E45C and the navmesh map at 0x3309908, with the same index rule. libcnrboot
(`hosts/embedded/native/mapsel.c`, rules in `mapsel_pure.h`) adds handlers to five existing entry-trace stubs; each
runs on every hit, before the trace log budget:

| site | what the handler does |
| --- | --- |
| `LobbyMatchCtrl::MatchingJoinRoom` 0x3FAB9D8 (clear, `F81C0FFE`) | checks x0 is a LobbyMatchCtrl (klass read through the .got slot 0x72FA1F8 and the metadata variable it points at, resolved and class initialised), for modes 2, 3, 5, 14, 20 writes the mode w1 to `mSearchGameModeTag` (+0x10; the AI branch creates the room with it), picks a map and writes it to **both** `AIMapId[0]` and `[1]` (array length ≥ 2) |
| `LobbyCreateRoomWindow::PressMathingButton` 0x43F8504 (clear, `A9BE57FE`, new trace target) | remembers the create-room selection `mCurCustomIndex + 1`, read from memory (MethodInfo through the .got slot 0x7300818 and its variable); the next Match within 15 s uses it if it is in the mode's pool |
| `NetworkLogic::LoadNavMeshScenes` 0x330A77C (enc, `D102C3FF`) | guard: a system map without nav assets, or a session map not safe for the mode (below), resumes at a `ret` (bot-less battle, no throw); otherwise records the session map |
| `NetworkLogic::InitAllAIPlayer` 0x330B204 (enc, `FC1D0FE8`) | skipped for the rest of a bot-less battle (NewRoundInitPlayer tail-calls it) |
| `LobbyManager::CreateRoom` 0x315E608 | logs the room's mode argument (w4) |

**How the loader knows what is installed.** It cannot ask the Addressables catalog from C, so the patcher writes
`assets/cnr/nav_ready.txt` next to the bundle:

```
cnrnav-ready 1
bundle assets/aa/Android/cnrnav_assets_all_<md5>.bundle <size>
catalog assets/aa/catalog.json <crc32 of the patched catalog>
maps 1,2,3,...
pools 1          (the default; not with --no-nav-pools)
```

Both il2cpp addresses the loader reads are `.got` slots: each holds the address of a metadata variable, and that
variable holds the `Il2CppClass*` / `MethodInfo*` once the runtime has resolved it (an odd token before). The loader
reads them with two loads, as the game does (MatchingJoinRoom 0x3FABFFC) and as `ai_hooks.c` does for NetworkLogic.

At start (gate thread; retried at the first Match if needed) the loader finds the installed `base.apk` (the mapping
in `/proc/self/maps` whose folder is this package's install folder, since WebView and other packages map their own
`base.apk` too; else next to its own library), reads the ZIP central directory, and trusts the list only if the
marker is Stored with a good CRC, the bundle entry exists with that size and the catalog entry has that CRC. A
player without the generated bundle (`--no-nav`, an older patch, or a catalog replaced later) has no valid marker and
keeps today's behaviour: every match uses map 33; the guard allows only the stock maps 1 and 33.

**Pools switch.** A valid marker without `pools 1` (`cnr-patch --no-nav-pools`) makes the listed maps loadable (the
guard, `cnr_mapsel_force`) but the picker keeps map 33 for every mode. Random per-mode pools (`pools 1`) were first
opt-in (`--nav-pools`, staged rollout); the delivered builds carry them since embNAV1, and they are cnr-patch's
default.

**Policy** (v1: stock agent, no off-mesh links, no spawn filter):

| mode | pool (∩ nav-ready) | otherwise |
| --- | --- | --- |
| 2 KillingComp | 1, 3, 5, 28, 33, 55 | 33 |
| 5 Ghost | 33 | 33 |
| 3 FFA, 14 ArmRace | none (every map offering them fails the rule below) | 33 |
| 20 PartyWars | 1, 15, 59 | 33 |
| 1 Stronghold | none yet (no objective AI) | 33, `warn=no-objective-ai` |
| any other (KEEP) | no pool: the session map under the lock, else 33; written only if slot 0 differs | |

One rule for every pool: every birth of the lists the mode uses (team modes: cop/robber; no-team modes: every list,
because bots spawn on all_Spawn) lies on the mesh **and on one navmesh island**, the kept area is ≥ 350 m², and the
map's own description offers the mode. Every map offering FFA/ArmRace (6, 9, 11, 12, 13) has its births spread over
several islands (map 9: 12) or off the mesh, so those modes stay on 33 until off-mesh links or a spawn filter exist.
`NavGenRealGameTests.Loader_pools_match_the_game` checks every pool on the player's copy, and that no FFA map passes
the rule unnoticed. The pools are plain map ids; no geometry or description data is stored.

**Session-safe maps** {1, 3, 5, 28, 33, 55, 59}: all birth lists on one island and on the mesh, cop and robber
births present, kept ≥ 350 m² (checked by the same test). Bots reach each other on them whatever mode is played.

Order of the pick: a device-test force file, then the **session map** (one AI map per app session: the game never
removes a NavMeshData and all maps share world coordinates, so a second map could leave ghost floors), then the
pending create-room selection, then a random pool map, then 33. Under the session lock the first map of a session
comes from the session-safe part of the pool (15 is picked only with `cnr_mapsel_multi`), because every later mode
plays on it. If the session map is neither session-safe nor in the mode's pool (only after a forced map, or the lock
toggled), the battle runs bot-less on it (`botless=session-map-unsafe-for-mode`) rather than on a map where bots
cannot reach each other or on a second navmesh. KEEP modes (no pool) play on the session map (or 33), whatever their
description offers.

`mSearchGameModeTag` is written only for the modes that play on their pick (2, 3, 5, 14, 20): a create-room "Match"
with mode 3, 5, 14 or 20 makes a room of that mode instead of mode 2. Stronghold (1) and the KEEP modes (4, 10, ...)
keep the stock tag (a mode-2 room) as before, since map 33 lacks their features (capture points, race blocks).

Device switches (files in `/data/data/com.joydo.minestrikenew/files/`): `cnr_no_mapsel` (handlers and guard do
nothing from then on; `AIMapId` is a static that keeps the last pick, so full stock behaviour needs an app restart),
`cnr_mapsel_multi` (no session lock, for device test iii), `cnr_mapsel_force` (a map id; used if its nav assets
exist, e.g. `1` for the first map-1 test; works with `--no-nav-pools` too).

Breadcrumbs: `mapsel: nav marker ok ... N maps nav-ready ...; pools on|off` (or the reason it is not trusted),
`mapsel: mode=%d pool=%s pick=%d src=force|session|pending|pool|fallback|keep tag_was=...`,
`mapsel: LoadNavMeshScenes map=%d nav=yes|no`, `mapsel: CreateRoom ... mode(w4)=%d`. The `pick` must equal
`LoadNavMeshScenes map` and `SetMode x0` must equal the mode.

## Dev CLI

```
CNR_XAPK=<your copy> scripts/build.sh navgen report [--map 3 ...]        # per-map report, writes nothing
CNR_XAPK=<your copy> scripts/build.sh navgen assets [--regen-stock] [--maps 3]   # bundle + catalog + report → build/nav
CNR_XAPK=<your copy> scripts/build.sh navgen tiles --map 3               # VAND tiles → build/nav/3/
```

The CLI refuses an output folder inside a git work tree unless it is under a (git-ignored) `build/` folder.

## Tests

- Synthetic (always run; `NavGenTests`, `NavGenOutTests`): codecs, writer round trips on a hand-made template bundle,
  bundle structural checks and tamper detection, catalog round trip / append / re-point / duplicate refusal, poly
  graph connectivity, NavPoints coverage, cap and determinism, the patcher's refusal without map data.
- Real game (`NavGenRealGameTests`, `RealGameTests`; `CNR_XAPK`, skip without it; in memory, nothing written):
  stock tile round trips, map 1/33 regression, all 64 maps, NavPoints coverage (every reachable sample within 10 m;
  every stock point of maps 1/33 within 6 m of a generated one), catalog no-op round trip, type-tree writer on every
  stock object, bundle + catalog verification against the stock catalog (with and without `--nav-regen-stock`),
  and the full patch with the nav step.

## Device tests (in order)

1. Catalog + bundle (`--nav-maps 3`, `--no-nav-pools`): the game boots and plays map 33 as before, no Addressables
   errors; the log has `mapsel: nav marker ok ... 3 maps nav-ready {1,3,33}; pools off`.
2. `--nav-regen-stock` (`--no-nav-pools`): regenerated map 33 through the new bundle; bots behave as with the stock
   asset; no "Loading NavMesh failed" messages.
3. Map 1 with `cnr_mapsel_force` = `1` (stock assets, never run on a device).
4. A connected team map: `cnr_mapsel_force` = `3` (or 5, 28, 55): `LoadNavMeshScenes map=3`, no NavMesh /
   AssetBundle / "not close enough" errors, bots cross to the enemy side.
5. Larger and special maps (a 9-tile map, map 17 world clip, a roof-layer map), then the random pools
   (the default; `--nav-pools` while they were opt-in).
6. Several maps in one session with `cnr_mapsel_multi` (NavMeshData is never removed by the game; meshes may pile
   up). Until this passes the loader keeps one map per app session.

## Open items

- Unity's acceptance of a bundle written this way (uncompressed, raw-copied type entries): device test 2.
- Liquid floors unwalkable and the Fence_2 box fallback (gen-core decisions) need a device look.
- Off-mesh links (steps, drops, ladders) and a spawn filter for births off the mesh: later.
- Loader: the create-room "Create" button and create-room hide-and-seek now reach MatchingJoinRoom (the 0x43F6E9C /
  0x3FAB58C redirects of DESIGN_modes_maps A4b, installed with the room list in embROOM1: [server-browser.md](server-browser.md);
  expected; to be confirmed on a device); the create-room window itself is reachable through the room list's Create
  button. Bot-less Peace/Parkour on their own maps is not offered by the picker (the guard alone supports it); FFA bots
  stay passive until the FFA fix.
- The `mCurCustomIndex + 1` = map id rule for the create-room selection is read from code, not seen on a device.
- The session lock keeps the first AI map (session-safe: bots reach each other in every mode) for every later mode of
  the app session, also a mode the map does not offer in its description (e.g. Ghost or FFA after a KillingComp match
  on 55). Today's stock build does the same with map 33 for every mode; expected to play, to be confirmed on a device.
- A bot-less battle (guard, or an unsafe session map) has not run on a device; the picker avoids both in normal use.
- Random pools are on by default (as delivered since embNAV1); `--no-nav-pools` turns them off.
