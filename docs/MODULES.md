# Modules and code rules

## Layout

| Path | Project | What it is |
| --- | --- | --- |
| `server/Core` | `Cnr.Core` | logging, clock, settings, counters, HTTP/1.1 server, protobuf wire helpers |
| `server/Services` | `Cnr.Services` | game services: router, frontend API, account, KBE, storage, `GameServer` |
| `hosts/standalone` | `cnr-server` | the server as a computer process (dev loop) |
| `hosts/embedded` | `Cnr.Embedded` (`libcnrsrv.so`) | the server as a NativeAOT native library inside the APK (`NativeEntry`: `cnr_start`, `cnr_stop`, `cnr_set_native_transport`, `cnr_game_state`); `Live/` binds libcnrboot's HTTPS bridge (`NativeHttpsSender`, only ever inside a `GatedTransport` of `Cnr.Official`) |
| `hosts/embedded/native` | C, `libcnrboot.so` | the loader (DT_NEEDED from `libmain.so`): starts the server, applies the in-memory client patches (`boot.c` tables, `ai_hooks.c` bots, `mapsel.c` map selection, `hns.c` + `hns_bots.c` + `hns_pure.h` hide and seek (W1 bot roles as the Tier 3 group `hns`), `browser.c` room list with its rows in `mapsel_pure.h`), the HTTPS bridge (`https_bridge.c`); pure headers with host self-tests; built and tested by `build-boot.sh` |
| `hosts/embedded/native/htstub` | C + Python | inert stand-ins for `libNetHTProtect.so`, `libhtpcrash.so` and `libnms.so` (`*_stub.c`) and the split repack script (`mkapk_multi.py`); built by `build-stubs.sh` with `CNR_NDK`; outputs never committed |
| `patcher` | `cnr-patch` | APK patcher: zip I/O, metadata rewrite, asset pack merge, signing |
| `tests/Cnr.Tests` | xunit v3 | unit tests on synthetic data, plus real-game tests behind `CNR_*` |
| `tools/research` | Python + `rvamap` | facts derived from the player's copy; output in `build/research` |
| `tools/pad` | Python | `axml_inject.py`: adds one `<meta-data>` to a binary AndroidManifest (used for the abandoned Play-Asset-Delivery local-testing experiment, research note 05; not part of the build) |
| `tools/gen_*.py` | Python | build-time generators of git-ignored `*.g.cs` partials from the player's copy (run by `scripts/build.sh build`): `gen_baked_tables.py` (client-baked online tables, `CNR_BAKED`), `gen_armor_types.py` / `gen_weapon_grades.py` (armor-type and weapon-grade fallback snapshots, `CNR_XAPK`, UnityPy). Never committed; a run without input (or without UnityPy) keeps an existing partial, and the features fall back as documented when none exists |
| `tools/navgen` | `Cnr.NavGen`, `cnr-navgen` | bot navmesh generator used by the patcher (patch time, from the player's copy; outputs never committed) and its dev CLI |
| `server/Official` | `Cnr.Official` | read-only official-workshop client code shared by the PC tool and the embedded server's live gallery ([design/workshop-live.md](design/workshop-live.md)): the HTTP send gate and typed builders (A0-A9, G1-G3), the router reply, the one throwaway guest login (account L1 + game-session handshake, gated), a random source and a managed SHA-256. No crypto library, no HttpClient, no P/Invoke; references only the wire primitives of `Cnr.Services` |
| `server/WorkshopLive` | `Cnr.WorkshopLive` | the live, read-only official workshop inside the embedded server (design §L.3): implements `Cnr.Services`' network-free `IOfficialGallery` on top of `Cnr.Official` (lazy guest session, live lists with merged offsets, item cache, bounded disk cache of S3 objects, copy sources, settings / kill switch / end of life, circuit breaker). It never holds a raw sender: the host's factory wraps its sender in a `GatedTransport` around the gate it builds. Wired only by `hosts/embedded`, only with the loader's HTTPS bridge |
| `tools/workshop-archive` | `cnr-workshop-archive` | PC-only, read-only probe tool for the official workshop ([workshop-archive.md](workshop-archive.md)): one command, `probe` (no login, no token), on top of `Cnr.Official`. It has no login path of any kind: the one guest is the phone's (made and stored by the embedded server, one per install); the PC archive crawl is dropped (live on the phone instead) |
| `scripts/build.sh` | | single entry point |

## Rules

- **.NET 10, C# latest, nullable on, warnings are errors.**
- **Server code must stay trim- and NativeAOT-safe** (`IsAotCompatible`): it will be compiled for
  `linux-bionic-arm64` and loaded into the game's process. That means:
  - no reflection-based serialization: JSON uses source-generated `JsonSerializerContext`s;
  - protobuf is written and read with the wire helpers in `Cnr.Core.Wire` (`WireWriter` / `WireMessage`) and, for the
    KBE and online payloads, `Cnr.Services.Kbe.ProtoWriter` / `ProtoReader` (field numbers from the research notes),
    not with generated classes, so no game schema has to live in the repo;
  - no `dynamic`, no runtime code generation, no assembly scanning.
- **Never block the game.** Unknown calls get a well-formed empty answer and a log line, not an error.
- **Saves are written atomically** (`AtomicFile`: temp file, flush, rotate five backups, rename) and a file
  that cannot be read is never overwritten.
- **Deterministic and offline.** No network calls from the server or the patcher. The only outbound code in the
  repository is `server/Official` (`Cnr.Official`) and the PC tool on top of it: every HTTP request goes through
  the one `SendGate` (allow list: router-given hosts, `/api/ugc` reads A1-A9 by policy, S3 GETs, the guest's account
  login L1 only with an attached session and its run budget (only the phone's live gallery attaches one; the PC tool
  never does), the token absent or exactly the guest's, ids only from
  official answers), and every game-session byte through `KbeGate` (six handshake ids, then sealed). `Socket.Connect`
  appears only in `Kbe/TcpKbeConnector`, `HttpClient` only in the tool's `Net/HttpClientSender` (the .NET transport for
  the PC and the tests). On the phone HTTPS goes through libcnrboot's JNI bridge (`hosts/embedded/native/https_bridge.c`,
  Java `HttpsURLConnection`), whose function table the loader hands to `cnr_set_native_transport`; there is no
  DllImport of libcnrboot, and the native function pointers are called only in `Live/NativeHttpsSender`. The live
  gallery (`Cnr.WorkshopLive`) builds no request and opens no connection of its own: it gets a gated transport from the
  host's factory and the game-session connector for the guest login; `Cnr.Services` sees it only as the network-free
  `IOfficialGallery`, and every client write on an official item is answered locally. `Cnr.Core` and
  `Cnr.Services` reference neither; IL scans in the tests pin all of this, and the tests use fakes only (never a live
  call). Time comes from `IClock`
  so tests (and later the events calendar) can move it.
- **Logs**: one file per start in `<data>/logs`, ten kept. Every request is logged with sizes, status and
  duration; unhandled endpoints are easy to find: `FALLBACK` (frontend API, once per endpoint), `UNMAPPED` (frontend API
  request type with no known response type, every call) and `UNHANDLED` (gateway and other HTTP, every call).
- **Patcher refuses rather than guesses**: exact byte matches, verification of every output entry, and a
  report of every change.

## Online features (`server/Services/Online`)

The offline online/avatar system (battle pass, events, cosmetics, homeland, guild, mail, UGC). The paths the
embONL1 / embONL1b device logs exercised are recorded in `docs/STATUS.md`; everything else is expected behaviour, to be
confirmed on a device.

- **State**: one `OnlineState` under `LocalAccount.Online`; each feature's state class lives in its own folder
  (`Online/<Feature>/<Feature>State.cs`). Every member defaults, so old saves load; `OnlineMigration` brings an
  account to the current schema at world login. Deep copies are a JSON round trip (source-generated context).
- **Registration lists are the only shared edits**: a feature step adds one line per handler to
  `Common/OnlineHandlers.cs` (CommonRequest kinds, base-method utypes, match hooks), `Common/OnlineContributors.cs`
  (AvatarData / LoginExtraData fields), `Common/LoginPushPlan.cs` (login pushes) or `Common/OnlineMigration.cs`
  (seeders). Feature folders never edit each other's files.
- **Replies**: handlers are synchronous and pure over the store (`CommonCtx.Mutate`), return a `CommonReply` with its
  Before / After pushes, always reply (a refusal rather than silence) and always write a rewards field on success
  (`CommonCodec.WriteRewards`). Dead kinds are answered by `RefusalTable` (the registry fallback).
- **Rewards** go through `RewardEngine.Apply` only (mirrors the client's `AddRewardsToUserData`; alias 1 only for
  grants no reply applies).
- **Login fields** are emitted only when non-default, so an untouched account keeps its bytes (the always-on additions
  are listed in the tests).
- **Game config** comes from the player's own APK at runtime through `GameConfig`; a missing table is empty and every
  consumer has a fallback. No config data in the repo. `Online/Config`: `ApkLocator` picks the source
  (`GameConfigDir` for tests, `GameApk` / `CNR_XAPK` for the standalone host, this package's `base.apk` and then its
  other mapped APKs from `/proc/self/maps` in the embedded host; `GameConfig.WarmUp` logs the row counts at start), `ZipDir` / `UnityFs` / `Lz4` / `SerializedFile` read the TextAssets of the
  config bundle on first use, and `Tables/ConfigTables.cs` decodes them (field numbers noted per table). Expected to
  work on the device's installed APK; to be confirmed on a device.
- **Inventory features** (step 2; expected, to be confirmed on a device): `Online/Equip` (equip and cosmetics
  CommonRequests, KBE 48 skin / 50 texture equip, the EquippedData login fields with armorPlanInUse and the two armor
  plans written at every login, and the config-derived ownership seed `OwnAllCosmetics`), `Online/Badges` (badge chest,
  compose, durability, chance-up), `Online/Weapons` (skin chests, rebuild and its daily modifier top-up, inlay cards incl.
  KBE 99/101, relations, promotion buys, monster retrofit, KBE 53, WeaponExtraData 3/4/5, AvatarData 25/39) and
  `Online/Single` (KBE 80/81/82 single mode with AvatarData 12, 95/91/51). `AvatarStoreHandlers` keeps the store-only KBE
  rows (70 custom armor, 74 mould, 103/104 card bag, 108 components). INFERRED constants (chest odds, debris rates, the
  card exchange cost, component rates) are named and commented in `Online/Weapons/WeaponTables.cs` and
  `Online/Badges/BadgeHandlers.cs`.
- **Rewards and events** (step 3; expected, to be confirmed on a device): `Online/Benefit` (the coupon skip-ad path:
  every ad ends in `SkipAdsRequest{Coupon}`, answered with the stored balance, never 0; ads / newbie / daily free gift /
  FreeVip / rookie gifts; KBE 54 notifyCustomAction with WatchAdsForGem as a grant; `/api benefit/*` incl. the
  GetWeeklyRetain / GetOfflineRewards / GetDailyTimeRangeRewards polled at every login and local redemption codes
  (`RedemptionCodes`: "type,num[,itemId[,level]];..."); `/api recall/*` typed refusals; both /api services are registered
  in `GameServer`) and `Online/Events` (CommonSlots, GetCustomSkinEntryReward, BuyItemWithCoupon from the client's
  AllCouponItemGroups, PurchaseWithCoupon catalog, special offers in LoginExtraData 8 generated per day,
  FestivalGacha EventVIP, cumulative recharge with ConfigNotify 23; login LoginExtraData 11/23/24 and CommonNotify
  EventVIPNotice; Xmas items 1000 + 500 a day; the Halloween COCGacha light event and DailyBattle special boss are
  removed, their kinds refused). Every coupon
  spent fills the recharge counter. INFERRED tables (stage, exchange, tier rewards, prices) are named in
  `Online/Events/EventTables.cs` and the handler constants. Theme chests are not implemented and stay refused (NotInEvent); `ThemeChests` only opens their window.
- **Battle pass and tasks** (step 4; expected, to be confirmed on a device): `Online/BattlePass` (`/api battle-pass/*`
  with GetCurrentSeason answered from the persisted state, tier claims from the generated tier table or a fallback,
  free golden unlock, level upgrade, extra gifts past the last tier; the task collection generated per day / week from
  the client's AllBattlePassTaskConfigs, deterministic per account, pushed at login as CommonNotify
  BattlePassTaskCollection and moved by the one-minute timer, claims and the match hook; post-match exp capped at 50 a
  day (moved out of KbeListener); game battle counter (LoginExtraData 16), level speed-up (LoginExtraData 26), growth
  fund (AvatarData 30, records[32] while the premium pass is on), season weapon vote, extra match reward, handbook only
  with `Handbook`) and `Online/Tasks` (achievement and daily tasks from the client's `task` table: ReceiveTaskRewards
  with the task.client type_url, TaskNotify at login and after progress). Task progress mapping, the "Classic" modes,
  handbook claim exp and level size, growth-fund gems and extra-gift contents are INFERRED and named in
  `BattlePassTasks.cs`, `Progression.cs` and `Tasks/TaskHandlers.cs`. The season state resets when the one-year window
  rolls forward.
- **Homeland and social** (step 5; expected, to be confirmed on a device): `Online/Homeland` (the HomelandSpace seeded
  at migration: 2000 coins, a Primary rod, 20 Primary bait, the Colee shop open with both pack unlocks; pushed at every
  login as a homeland.client CommonNotify and never after a reply; fishing decided by the server with the per-account RNG,
  rod / bait / prop shops, sell, the client's 9-row crystal exchange, prayers, gifts, the guide, the weapon rack in
  AvatarData 36, Colee gifts / draws / hire / auto fish; rods only through AddFishingRodsNotice pushed Before the reply;
  every currency total filled in every reply; the homeland_props minCount seed stored before the first change),
  `Online/Guild` (KBE guild utypes 10-33 through the KbeMethodRegistry with the GuildNotify pushes the client needs for
  every change, alias 29 + 35 at login while in a guild, guild store rows from the client's guild_store table through the
  reward engine, GuildDonate / GuildRename and idle guild-battle answers; the GuildUtil constants are code constants),
  `Online/Social` (`/api social/*` friends = roster bots, auto-accepted; three NPC guilds to join; bot applicants for an
  own guild, one more a day; KBE 8 private chat with a stored log and a canned bot reply, guild chat as a GuildNotify;
  address echo; `push/UploadDeviceToken`) and `Online/Mail` (`/api message/*`: the welcome mail, claims once through the
  reward engine with one alias 1 push, TakeAllRewards, ClearMessages; MailNotify for in-session mails). The profile
  answers (`Profile/ProfileApiHandlers`) cover bot ids and the guild fields. INFERRED values (starter amounts, fish
  quality weights, the prayer pool, guild upgrade spending its funds, the canned replies, NPC guild contents) are named
  in `Homeland/HomelandTables.cs`, `Guild/GuildRules.cs`, `Social/ChatMethod.cs` and `Mail/MailBox.cs`.
- **UGC and bytes-storage** (step 6; opening the workshop and saving are device-confirmed in embONL1b, the rest is
  expected, to be confirmed on a device): `Online/Ugc`. The index (file rows with
  their property blobs, shares, room snapshots, follows, votes, bytes-storage details) is `UgcIndexRef` in the account
  JSON; the content bytes are blobs on disk in `UgcStore` (`<SaveDir>/ugc/<avatarId>/...`, `<SaveDir>/storage/...`;
  validated path components, atomic writes, 64 MiB cap). `UgcApi` answers `/api ugc/*` (AddUserFile / CopyShareFile /
  CopyShadowFile always carry the file, so the client wrapper no longer throws; a local gallery of the player's own
  shares; instant review pass; own rows on the user rank; election and reviewer kinds "not in an election" / "not a
  checker"; with the live workshop, `IOfficialGallery` merges read-only official items and creators into the lists, the
  by-id reads and the local copies, see `design/workshop-live.md`), `BytesStorageApi` answers `/api bytes-storage/*` (palette and homeland layout; a success always has its
  detail; at most 8 keys per account), `UgcGetRouter` serves the S3 and STORAGE GETs in `GameServer` before the fallback (404 when absent, never
  500). AvatarData 8 carries nextId and the per-type property maps (each property capped at 4 KB, all of them within a
  16 KB login budget so the one-frame login stays under the KBE limit); KBE 66/67/68/70 mirror the property the client now
  holds (72 is not mirrored: the field depends on the weapon-effect config); custom icons use negative ids with
  AvatarInfo.iconMD5. MD5 and SHA-1 are managed code (`UgcHash`), because the OpenSSL shim is absent in the game
  process. INFERRED: the GetBattleSeasonMapStatus week flag, the share counter keys, the homeland content file name,
  the summary GET formats and the cap for types without a slot limit (`UgcRules`).
- **Integration** (step 7; expected, to be confirmed on a device): the KBE listener answers a CommonRequest whose
  handler throws or declines with `ErrorCode=1` + its response class and an empty value (`KbeListener.FallbackReply`),
  and a throwing base method or match hook is logged and skipped; the connection always stays up.
  `KbeListener.ExplicitCommonKinds` lists the kinds still answered by explicit listener cases; a new kind belongs in
  the registry, not there. `OnlineEndToEndTests` holds the coverage audit (every constructed kind has exactly one
  owner) and the end-to-end login -> features -> relogin run; extend both when a feature adds a kind or a login field.
  Design and status: `docs/design/online-full.md`.
- **Client-baked tables** (battle-pass tiers, newbie, weekly retain, basic chest) are git-ignored `*.g.cs`
  partials next to `Config/Baked/BakedTables.cs`, written by `tools/gen_baked_tables.py` from the research extractors'
  output when `CNR_BAKED` is set for `scripts/build.sh`; absent, the tables are empty and the features fall back.
