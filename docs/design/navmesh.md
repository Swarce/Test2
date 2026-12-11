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
(`hosts/embedded/native/mapsel.c`, rules in `mapsel_pure.h`) adds handlers to six entry-trace stubs; each
runs on every hit, before the trace log budget:

| site | what the handler does |
| --- | --- |
| `LobbyMatchCtrl::MatchingJoinRoom` 0x3FAB9D8 (clear, `F81C0FFE`) | checks x0 is a LobbyMatchCtrl (klass read through the .got slot 0x72FA1F8 and the metadata variable it points at, resolved and class initialised), for modes 2, 3, 5, 14, 20 writes the mode w1 to `mSearchGameModeTag` (+0x10; the AI branch creates the room with it), picks a map and writes it to **both** `AIMapId[0]` and `[1]` (array length ≥ 2) |
| `LobbyCreateRoomWindow::PressMathingButton` 0x43F8504 (clear, `A9BE57FE`, new trace target) | remembers the create-room selection `mCurCustomIndex + 1`, read from memory (MethodInfo through the .got slot 0x7300818 and its variable); the next Match within 15 s uses it if it is in the mode's pool |
| `NetworkLogic::LoadNavMeshScenes` 0x330A77C (enc, `D102C3FF`) | guard: a system map without nav assets, or a session map not safe for the mode (below), resumes at a `ret` (bot-less battle, no throw); otherwise records the session map |
| `NetworkLogic::InitAllAIPlayer` 0x330B204 (enc, `FC1D0FE8`) | skipped for the rest of a bot-less battle (NewRoundInitPlayer tail-calls it) |
| `LobbyManager::CreateRoom` 0x315E608 | logs the room's mode argument (w4) |
| `NavMesh::AddNavMeshData` 0x6C68CEC (clear, `A9BE57FE`; embNAV2, `mapsel_nav.c`) | the per-battle nav-mesh swap: removes the surface the previous battle added, verifies it on the engine's surface table, then adds the new data ([Nav-mesh swap](#nav-mesh-swap-embnav2)) |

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

Order of the pick: a device-test force file, then the **session map** (one AI map per app session, **only while the
session lock is on**: the game never removes a NavMeshData and all maps share world coordinates, so a second map could
leave ghost floors; since embNAV2 the lock is off while the [nav-mesh swap](#nav-mesh-swap-embnav2) is ready), then the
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
exist, e.g. `1` for the first map-1 test; works with `--no-nav-pools` too), and since embNAV2, read once at the start:
`cnr_nav_lock` (no nav swap, session lock on whatever `cnr_mapsel_multi` says: exactly the pre-embNAV2 behaviour) and
`cnr_nav_slot2` (the swap uses only its slot-2 route; device test). `cnr_no_mapsel` present at the start also keeps
the swap off; created mid-run it stops the picker and guard as before, but the swap stays as decided at the start (a
swap that stopped mid-run would leave the next stock add next to a surface of ours). `cnr_nav_lock` needs no adb: the
status page's "Bot map swap switch" writes or deletes it (POST `/cnr/navswap/off|on`, from the next start), and the
loader writes it itself after a run that stopped inside a swap (crash breadcrumb, below).

Breadcrumbs: `mapsel: nav marker ok ... N maps nav-ready ...; pools on|off` (or the reason it is not trusted),
`mapsel: mode=%d pool=%s pick=%d src=force|session|pending|pool|fallback|keep tag_was=...`,
`mapsel: LoadNavMeshScenes map=%d nav=yes|no`, `mapsel: CreateRoom ... mode(w4)=%d`. The `pick` must equal
`LoadNavMeshScenes map` and `SetMode x0` must equal the mode.

<a id="nav-mesh-swap-embnav2"></a>
## Nav-mesh swap (embNAV2): remove the previous map before the next one loads

Until embNAV2 the loader kept **one AI map per app session** (the session lock above), because the game never removes
a NavMeshData: after a Hide and Seek match on map 32 every other mode in the same run was bot-less
(`botless=hns-session`, device log 11_12-00-59: four times). The swap removes the previous battle's nav surface with
the engine's own routine before the next battle's data is added, so the lock is no longer needed while the swap is
ready. Expected; to be confirmed on a device. Code: `hosts/embedded/native/mapsel_nav.c` (device glue, `#include`d by
mapsel.c), rules and tables in `navswap_pure.h` (included by mapsel_pure.h).

**Mechanism (all read statically; libunity = the player's config split `lib/arm64-v8a/libunity.so`, 20774032 bytes,
GNU build-id `f1ffdb3a3a4ea748`, ELF vaddrs; libil2cpp = RVAs).**

- `NetworkLogic::LoadNavMeshScenes` 0x330A77C has one caller (NetworkLogic::Start+0x230), so it runs once per battle
  scene on the main thread. It loads the Addressables asset `Gameplays/Guide/NavMesh/{map}.asset` and calls
  `NavMesh::AddNavMeshData` 0x6C68CEC at 0x330AE94 (its only caller); 0x330AE98 drops the returned
  NavMeshDataInstance; 0x330AE9C calls `InitAllAIPlayer`. (Both call words lie in the HTProtect-encrypted range;
  checked on the decrypted dump with dg6.)
- `NavMesh::AddNavMeshDataInternal` 0x6C68DC4 (`F81E0FFE A9014FF4 90005FF4 F946AE81`, clear at rest) is the icall
  wrapper: x0 = data, x1 overwritten, surface id in w0. Its icall body (libunity 0x481D78) passes the wrapper's
  `m_CachedPtr` (+0x10) to `NavMeshManager::LoadData` 0x80387C **without a null check**.
- `GetNavMeshManager` 0x806B04 (`900062C8 F946B500 D65F03C0`) returns the manager singleton.
- `NavMeshManager::UnloadData(mgr, int id)` 0x80504C (`F81D0FFE A90157F6 A9024FF4 B9000FE1 AA0003F3 F9404C00`): crowd
  sync, sorted lookup (a missing id returns at 0x80519C, so a stale id is a no-op; ids come from an increasing
  counter and are not reused), off-mesh link removal, `RemoveTile` for every tile ref, vector compaction (new end at
  mgr+0x100), `NavMesh::RemoveSurface` 0x81BA34.
- Surface vector: mgr+0xF8 begin / mgr+0x100 end (lookup 0x807C64: `ldp x19,x23,[mgr+0xC0+0x38]`), element 0x58 (the
  /11 magic on (end-begin)>>3): id i32 @0, NavMeshData* @8, tile refs @0x10, tile count u64 @0x20, link refs @0x30,
  link count i32 @0x40.
- NavMeshData vtable 0x13845A8 (stored by the ctor 0x836F74); slot 2 at 0x13845B8 = `R_AARCH64_RELATIVE 0x836FF4`
  (`A9BF4FFE AA0003F3 97FF3EC2 AA1303E1 A8C14FFE 17FF3889`): GetNavMeshManager, then `PurgeData` 0x80522C, which
  collects every record whose data* is the object (0x8051AC) and unloads each. Unity runs it when a NavMeshData is
  destroyed, before the free.
- Re-checked here (the research left them open): the dtNavMesh surface table `[mgr+0xA8]`+0x38/+0x40, element 0xE0
  (RemoveSurface's erase 0x826F3C, lookup 0x827058), used only as the `cnr_diag` witness; the asset's
  `m_NavMeshTiles` at native+0x78/+0x80, element 0x30 (LoadData 0x803B14 / 0x803BA4), logged next to the added
  surface's tile count.

**Resolution (once, gate thread, after libil2cpp).** `dl_iterate_phdr` finds the object whose name ends in
`/libunity.so`; its PT_NOTE must carry build-id `f1ffdb3a3a4ea748`; then every row of `NAV_LU_WORDS` (14 groups: the
three functions above, PurgeData and the instructions that pin the record offsets and strides), the relocated vtable
slot (`[bias+0x13845B8] == bias+0x836FF4`) and AddNavMeshDataInternal's four words must match. Any mismatch =
`mapsel: nav-swap off: <reason>` and the old rule. libunity not loaded yet: one retry at the first LoadNavMeshScenes.
The state goes `ready` only once the check passed **and** boot.c installed the AddNavMeshData row below
(`mapsel_nav_hook_result`, called with install_trace's result, the "row not wanted" case and the end-of-loop "NOT
hooked" case). Until both, the state is `unknown` (the old rule, lock on); a hook that is refused or never decoded =
`off` ("NavMesh::AddNavMeshData hook not installed (...)"), so the lock never drops while nothing would remove the
previous surface. Both changes are taken under one small lock (gate thread and the main thread's one retry).

**The hook.** `{ "NavMesh::AddNavMeshData", 0x6C68CEC, 0xA9BE57FE, TF_FUNC | TF_ARM, ms_h_addnav }` (the former
TF_DIAG row, converted: one row per site; quiet mode installs 12 of 54 entry traces). Functional, so outside the
`cnr_diag` gate; TF_ARM only limits the per-hit trace lines (cnr_trace_log calls the handler first). Per battle:

1. **Validate first**: null wrapper, unreadable or zero `m_CachedPtr`, or a native object whose first word is not the
   NavMeshData vtable → return 0, the stock method runs (and throws its own ArgumentNullException for a dead wrapper,
   as before). Nothing is ever passed to the engine unchecked, so no managed exception can start in our frames from
   bad input. A non-NavMeshData object latches the old rule (if one of ours is loaded, step 6 instead).
2. Read the surface table (reads only, through safe_read, at most 64 records) and log it.
3. **KEEP**: a surface we recorded still carries this native object (a direct repeat of the loaded map) → add nothing.
4. **Remove** every recorded id still in the table with `UnloadData(GetNavMeshManager(), id)`, re-read; for a surface
   of ours still there (by id or by data*), call slot 2 on its data pointer after the vptr check, re-read
   (`cnr_nav_slot2`: slot 2 only).
5. **Clean** (no recorded id and no recorded data* left) → `AddNavMeshDataInternal(data, NULL)`, record `{id, native,
   map}`, resume at `cnr_ret_stub` (the caller ignores w0). The record is kept even when the re-read misses the
   surface (by id, else by data*, else the returned id: UnloadData on a missing id is a no-op). A table unreadable
   right after the add latches `failed` with this map pinned (the add ran, so this battle keeps its bots).
6. **Not clean** (a surface survives both routes, or the table cannot be read with one of ours loaded) → nothing is
   added, `g_ms_botless = 1` (ms_h_initai skips InitAllAIPlayer, which runs next), the swap is latched `failed`: the
   session lock comes back with the map still loaded as the session map. Two overlapping meshes are never created.
   After a failure a repeat of the pinned map still takes KEEP (no duplicate surface). Any other data while a surface
   of ours is still loaded (or the table is unreadable with one recorded) adds nothing and makes that battle bot-less
   too, whatever map it asks for (e.g. a battle reached without a new pick that reuses AIMapId); only with nothing of
   ours left does the stock add run (the lock keeps the map).

Scene-owned surfaces (scene NavMeshSettings) are never touched: only ids we added are unloaded. The only managed call
is AddNavMeshDataInternal, after step 1; cnr_trace_common carries CFI, so if it threw anyway (e.g. the icall's thread
check) the exception would unwind into LoadNavMeshScenes as if AddNavMeshData had thrown, with our records left as
stale (harmless) ids. A table unreadable at the first battle (nothing of ours loaded) latches the old rule and lets the
stock add run.

**Session lock** (`navswap_pure.h`): `ms_nav_session_lock(cnr_nav_lock, cnr_mapsel_multi, state)` = 1 with
`cnr_nav_lock`; 0 while the swap is `ready`; otherwise `!cnr_mapsel_multi` (today's rule). ms_h_join and the room list
(browser.c) both call `ms_session_lock_now()`, so the room list follows: after an HnS match with the swap ready every
row is offered again (15 rows: without the lock the session-safe first-map rule is gone too, so PartyWars on 15 is
listed, as with `cnr_mapsel_multi`). `g_ms_session_map` keeps its meaning "the system map whose nav is loaded now".

**Crash breadcrumb (critic F1).** None of the engine calls has run on a device yet, so a fault in one must not repeat at
every start. `ms_h_addnav` writes `files/cnr_nav_inflight` (`pid N map M`) just before the first engine call (all of
UnloadData, slot 2 and AddNavMeshDataInternal live in `nav_swap_engine`, called only between the write and the
unlink) and removes it after the last table re-read. A run that faults, is killed by an ANR, or has a managed exception
unwind past the handler leaves it behind; the next resolution deletes it, writes `cnr_nav_lock` ("switched off by the
loader: the previous run stopped inside a nav swap ...") and goes `off` with that reason (`mapsel: nav-swap:
files/cnr_nav_inflight found ...`). The old rule then holds at every start until the player presses "Switch the bot
map swap back on" on the status page, which shows the marker's first line. A kill in the few milliseconds of the
calls (swiping the app away exactly then) gives a false positive with the same outcome.

**State for the status page.** The loader writes `files/cnr_nav_state` (`pid N` / `state ready|off|failed|unknown` /
`why ...`) at the resolution, when the hook result arrives and on a failure. The status page (`LoaderSwitches.NavSwap`, `GameServer.HideAndSeekSection`)
trusts it only with this process's pid; it drops the "restart before a team match" caveat only while the state is
`ready`, and shows the state otherwise.

**Logs (CNRBOOT, always on, one to three lines per battle):**

```
mapsel: nav-swap ready (libunity f1ffdb3a3a4ea748 bias=0x..., 14 word groups ok, AddNavMeshData hooked): ...   # once; or: nav-swap off: <reason>
nav: before map=3 surfaces=1 [id=1 data=0x.. tiles=N links=0]
nav: unload UnloadData -> surfaces 1 -> 0, id1(map 32)=gone data 0x..=gone           (+ " slot2" if used; "(stale: ...)")
nav: added map=3 id=2 tiles=M links=0 surfaces=1 (asset tiles M') in T ms (removal R ms, add A ms)
nav: keep surface id=.. map=32 (same data 0x.. still loaded, tiles=..): nothing added in T ms
nav: removal NOT verified (...) after T ms: map 3 not added, this battle is bot-less, ...   # the failure path
nav: map=55 not added after the failed removal (a surface of ours is still loaded): this battle is bot-less ...
```

With `cnr_diag` each table line also carries ` dt=N` (the dtNavMesh surface count). Battle-start cost (design §8.9,
critic F3): `T` is the handler's time from entry; `A` is the AddNavMeshDataInternal call alone, the same icall the stock
method makes, so the swap's extra cost per battle is `T - A` (removal, table reads, logging) without needing a stock run
to compare against. Pass criteria for one swap: the old
id and data are `gone`, the count is back to its pre-add value, the new record's tile count matches the asset's.
Behavioural evidence: bots move on the new map, no "Failed to create agent because it is not close enough to the
NavMesh" lines, bots do not walk over floors of the previous map.

**Corrections to the design found against the binary / while building.**

- The caller words 0x330AE94 / 0x330AE98 are HTProtect-encrypted at rest; only the hook site and AddNavMeshDataInternal
  are clear (both checked on disk and in the dump). The hook site needs no decode wait.
- `cnr_nav_lock` / `cnr_nav_slot2` (and `cnr_no_mapsel` for the swap) are read once at the start instead of at every
  Match: a lock marker created mid-run would otherwise make the stock add overlap a surface of ours.
- Extra validation not in the design: the incoming native object's vptr, a missing manager, and an unreadable table at
  the first battle (all latch the old rule without touching the engine).
- After a failure the design returned the stock add for every later battle; a repeat of the pinned map now takes KEEP
  (no second identical surface, which is what a repeat added before the swap: log 11_12-00-59, second HnS on 32).
- Review fixes (N1): `ready` waits for the installed AddNavMeshData hook (before, the libunity check alone dropped the
  lock, even if the hook was then refused); the add's record survives a missed re-read and an unreadable table after
  the add latches `failed`; after a failure no other data is added next to a surface of ours; the table log line is
  clamped to its buffer.
- The room list after an HnS match lists 15 rows, not 14 (PartyWars on 15, see above).
- mapsel_hosttest did not redirect `MS_FILES` yet; it now runs in a scratch dir (build-boot.sh passes it).
- Not built: the design's `cnr_diag` ghost probe (Warp a bot to a tile only the old map had): the Detour tile header
  layout in `m_NavMeshTiles` is unconfirmed and the probe moves a bot; the table witness and the tile counts stand in.
  No `Warp(probe)` line is expected on a device; the ` dt=N` count (with `cnr_diag`) and the asset tile count replace it.
- The research design's checklist step 3 said "FFA on 55"; FFA has no pool (`MS_POOL_FFA` is 0 in mapsel_pure.h) and
  plays 33, as the checklist below says.
- Critic fixes (embNAV2 final): the status-page switch for `cnr_nav_lock` and the crash breadcrumb (above), the
  battle-start timings on the added / keep / failure lines, and host coverage of a removal that fails before a Hide and
  Seek battle (a bot-less mode-7 battle; hns_hosttest runs a zero-bot round).

**Tests.** `mapsel_selftest` (build-boot.sh): the session lock in all 32 combinations, the table geometry (stride,
end < begin, > 64 records, null-ish base), parse / find, every plan (add, unload + add, keep, stale, several records,
slot-2 only, unreadable, scene-owned surfaces), verification, the build-id note parser and the word compare.
`mapsel_hosttest`: the handler on a fake manager with the real record layout, a fake UnloadData that compacts it, a
fake slot 2 and a fake AddNavMeshDataInternal: the sequence 32 → 3 → 55 → 32 → 33 → 32 → 32 (one record after each
step, ids increasing, KEEP on the direct repeat, no `botless=hns-session`), a released bundle, null / dead / unreadable
data, the slot-2 fallback, the failure path (bot-less, latched, the next pick locked on the old map, KEEP after it),
the HnS failure (the HnS session rule back, LoadNavMeshScenes skipped, records unchanged), no add next to a leftover
after a failure (other data, another map, an unreadable table), the add's surface missing from the re-read or the
table unreadable after the add, `ready` only with both the libunity check and the hook (in either order; refused or
never decoded = `off`), a garbage 7-record table log line, `cnr_nav_slot2`, the slot-2
vptr check, a non-NavMeshData, unreadable tables, no manager, `cnr_nav_lock` (beats `cnr_mapsel_multi`, today's
behaviour) and `cnr_no_mapsel`, the state file, a removal failing before an HnS battle (Team on 3 then HnS on 32: a
bot-less mode-7 battle, 3 pinned, the next Team pick on 3 with bots), and the crash breadcrumb (present during every
fake engine call, gone after every handler return; found at the start: `off`, deleted, `cnr_nav_lock` written; the next
start still off; off until the marker is deleted). `hns_hosttest`: a zero-bot HnS round (only the human: edges logged,
no roles, the round ends at the draw). `browser_hosttest`: 15 rows after an HnS session with the swap
ready, the HnS-only row after a failure. `diag_selftest`: the row, its flags and the quiet-mode install.
`NavSwapLoaderTests` (dotnet): the row, the lock call sites, the state file format, the status page, the swap switch
(POST `/cnr/navswap/off|on` writes / deletes `cnr_nav_lock`, the loader's note shown encoded) and the breadcrumb
bracketing (every engine call inside `nav_swap_engine`, called only between the write and the unlink); with
`CNR_XAPK` every libunity word, the build-id, the vtable relocations and the libil2cpp words on the player's copy.

**Device checklist (expected; to be confirmed on a device).**

0. Fresh start, no markers: `mapsel: nav-swap: libunity words ok; the one-map-per-session lock stays until the
   AddNavMeshData hook is installed`, then `trace: hooked NavMesh::AddNavMeshData` and `mapsel: nav-swap ready
   (libunity f1ffdb3a3a4ea748 ..., AddNavMeshData hooked)`; `diag: quiet log ... 12 of 54 entry-trace hooks`; the
   status page shows "Bot map swap: active" and no restart caveat.
1. HnS on 32: `nav: before map=32 surfaces=0` → `nav: added map=32 id=1 ... surfaces=1`; bots as in embROOM1.
2. Team on 3 in the same run: `mapsel: mode=2 ... lock=off (nav swap)` without `botless=hns-session`; `nav: before
   map=3 surfaces=1 [id=1 ...]` (or `surfaces=0` and `(stale ...)`: then the stock teardown already released the
   bundle; record which), `nav: unload UnloadData -> surfaces 1 -> 0, id1(map 32)=gone ...`, `nav: added map=3 id=2`;
   bots move, no "not close enough" lines.
3. FFA (33), HnS on 32 again, Team on stock 33, a mode on stock 1: one surface after each step; HnS bots hide and seek.
4. HnS on 32 twice in a row: `nav: keep surface id=.. map=32 (same data ...)`; bots fine.
5. With `cnr_diag`: the ` dt=` counts follow the surface counts.
6. `cnr_nav_slot2` (adb, device test only): `nav: unload slot2 -> ...`, same pass criteria.
7. Status page "Switch the bot map swap off", then a restart: `nav-swap off: files/cnr_nav_lock at the start (forced)`,
   "Bot map swap switch: off" and today's behaviour (`botless=hns-session` after HnS); "Switch the bot map swap back
   on" and a restart: ready again.
8. Room list after an HnS match: every row (15) with bots.
9. No crash or ANR at battle start. The `added` lines carry `in T ms (removal R ms, add A ms)`: record `T - A` (the
   swap's own cost; expected a few ms). A `removal NOT verified` line is a device result to analyse (bot-less battle,
   lock back, the status page says "failed"), not a crash.
10. If a removal is NOT verified right before a Hide and Seek battle: that HnS round has no bots (only the player; the
   stock draw hands out no roles with 5 or fewer characters, so it may end at the draw); it should start and end
   without errors, and the next pick stays on the pinned map with bots.
11. After a crash or a forced stop during a battle start: the next start logs `mapsel: nav-swap: files/cnr_nav_inflight
   found ...` and `nav-swap off: the previous run stopped inside a nav swap`, the status page shows the switch off with
   the loader's note. No ghost-probe (`Warp`) line is expected anywhere.

**Device answer (embNAV2, log 11_12-03-50).** Question 2 above ("`surfaces=1` or `surfaces=0` and stale?") is answered:
the stock teardown already releases the previous battle's surface. Every later battle of that run logged `nav: before
map=.. surfaces=0`, then `nav: unload (stale: the bundle was already released) -> surfaces 0 -> 0, id<n>(map ..)=gone
data 0x..=gone` and `nav: added map=.. id=<n+1> tiles=4 links=0 surfaces=1` (map 32 -> 33 -> 5 -> 28; removal 0.2 to
0.4 ms, add 0.1 ms). So the session lock was never needed for the surface itself: releasing the Addressables asset at
the battle teardown already removes it, and the unload step stays as a cheap verified no-op guard (a stale id is a
no-op in `UnloadData`). Battles after the HnS match had bots (embNAV2 STATUS entry); the slot2 path and the switch-off
steps were not part of that run.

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
6. Several maps in one session: since embNAV2 the [nav-mesh swap](#nav-mesh-swap-embnav2) removes the previous map's
   surface first (its device checklist). `cnr_mapsel_multi` without the swap (with `cnr_nav_lock` it stays locked)
   still lets meshes pile up; until the swap passes on a device, a failed removal brings the one-map-per-session rule
   back for the run.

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
- The session lock (only while the nav swap is off or failed) keeps the first AI map (session-safe: bots reach each other in every mode) for every later mode of
  the app session, also a mode the map does not offer in its description (e.g. Ghost or FFA after a KillingComp match
  on 55). Today's stock build does the same with map 33 for every mode; expected to play, to be confirmed on a device.
- A bot-less battle (guard, or an unsafe session map) has not run on a device; the picker avoids both in normal use.
- Random pools are on by default (as delivered since embNAV1); `--no-nav-pools` turns them off.
