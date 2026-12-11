# 04 KBEngine

## Findings

- Newer KBEngine Unity plugin: generated `Message_*` classes with ids compiled in, generated entity defs.
- `KBEngine.Avatar`: 210 methods; `EntityBaseEntityCall_AvatarBase`: 85 calls to the server.
- Flow: hello, `login_loginapp`, `Client_onLoginSuccessfully`, `login_baseapp`, `Client_onCreatedProxies`,
  then property updates and remote calls.
- After the account login the client sets `clientapp.ServerUrl` from the router's `KBE` entry and logs in
  with the account token.

## Plan (b02)

Extract message ids, argument layouts and the Avatar property list from the generated classes; compare with
the bytes recorded on the device in b01; implement loginapp + baseapp + the Avatar entity with saved state.

## Confidence

Medium for the flow (standard plugin), low for details until the device recording is in.

## Device finding (2026-12-05): login works end-to-end; KBE is the frontier

With the embedded server logging to logcat + a player-reachable mirror, a device run showed the full
front-end handshake succeeding against the in-APK server:

```
[router] ServerCheck ... -> 200
[api] account/ReqLogin riovox.protocol.account.client.LoginReq {...}
[account] login idp=0 account=10000001 channel=GOOGLEPLAY -> 200
[kbe] client connected from 127.0.0.1:54320
[kbe] recv 21 bytes: 04001100312E312E313000302E312E300000000000
```

So HTTP login (router + `/api/account/ReqLogin`) is done. The client then opens KBEngine on
`127.0.0.1:20013` and sends `Loginapp::hello`:

- `04 00` = msgID 4 (little-endian) = hello
- `11 00` = payload length 17
- `"1.1.10\0"` KBEVersion, `"0.1.0\0"` scriptVersion, `00 00 00 00` = blob(uint32 len 0) encryptedKey

This build is **record-only** on KBE, so it never replies; the client waits, and the process takes a native
crash ~11 s later (the game's npth/xcrash dumpers fire; the backtrace is unreadable because HTProtect blocks
the dumper's ptrace). Unknown yet whether the crash is the stalled KBE handshake or a ~20 s integrity timer;
implementing the handshake (needed regardless) is the cleanest way to find out.

ff_late still loops `-15` in the background, but the game now proceeds **past** it to `GameUILogic:Start()`
— ff_late is the per-mode lobby packs, not the main menu, so it is a later item, not the current blocker.

### KBE implementation facts (from the dump, open-source KBEngine 1.1.x)
- Wire format: `MemoryStream` little-endian; a message is `uint16 id` then, for variable-length messages,
  `uint16 len`, then payload. `Message` fields: `id, name, msglen, argtypes, argsType`.
- Bootstrap messages present in the client: `Loginapp_hello`, `Client_onHelloCB`,
  `Loginapp_importClientMessages`, `Client_onImportClientMessages`, `Loginapp_login`,
  `Client_onLoginSuccessfully` / `Client_onLoginFailed`, `Baseapp_hello`, `Baseapp_loginBaseapp`,
  `Client_onCreatedProxies`, `Client_onLoginBaseappFailed`, entity enter/leave world + `onUpdateData_*`.
- Method bodies are encrypted in the dump, so layouts follow public KBEngine and are confirmed against the
  recorded device bytes.

### Plan (b02, loginapp first)
1. Reply to `hello` with `Client::onHelloCB`.
2. Serve `importClientMessages` -> `onImportClientMessages` (we own the id<->name map we send).
3. `login` -> `onLoginSuccessfully` returning baseapp = `127.0.0.1:20013` (same in-process port) + a session key.
4. `Baseapp::hello` + `loginBaseapp` -> `onCreatedProxies` + `onEntityEnterWorld` for the saved Avatar.
Then the Avatar property set and remote calls, backed by the local save.

## Loginapp handshake implemented (2026-12-05, emb4)

The server now answers the KBE loginapp handshake in-process (`server/Services/Kbe/`: `KbeStream.cs` wire
primitives, `KbeProtocol.cs` message ids + payloads, `KbeListener.cs` the stateful per-connection dispatcher).
Every field layout was checked byte-for-byte against the open-source Unity plugin source (fetched to the local
scratchpad, never committed): `Client_onHelloCB` (`ver, scriptVer, protocolMD5, entitydefMD5, int32 ctype` —
`ctype` is only logged, never validated; `onServerDigest` just caches, so empty MD5s are accepted),
`onImportClientMessages` (`uint16 count; {uint16 id, int16 msglen, string name, int8 argstype, uint8 argsize,
argsize×uint8}`), `Loginapp_login` (`int8 clientType, blob clientdatas, string user, string pass`),
`Client_onLoginSuccessfully` (`string account, string baseappIP, uint16 port, uint16 udpPort, blob`). Outgoing
framing matches the client `MessageReader`: a `msglen == -1` message carries a `uint16` length prefix, a
`msglen == 0` message carries none.

Flow served: `hello(4) → onHelloCB(521)`; `importClientMessages(5) → onImportClientMessages(518)` (our id↔name
map; `Client_*` names bind by reflection on the client, the rest become sendable messages); `importServerErrorsDescr(6)
→ onImportServerErrorsDescr(12)` (zero errors); `login(3) → onLoginSuccessfully(10)` redirecting the client to
baseapp `127.0.0.1:<kbe port>` (the same in-process listener). The client then opens a **fresh** TCP connection
whose first message is `Baseapp_hello(200)`, which we tell apart from loginapp's `hello(4)` and answer with
`onHelloCB`. Chosen non-fixed ids: `login=3, importServerErrorsDescr=6, onClientActiveTick=7,
onLoginSuccessfully=10, onLoginFailed=11, onImportServerErrorsDescr=12, onAppActiveTickCB=13`.

Verified by `tests/Cnr.Tests/KbeHandshakeTests.cs`, which speaks the client wire by hand (no game files) and
asserts the dictionary, the error descr, and the login redirect carry the right bytes. **Expected on a device:**
the client completes loginapp login and reaches the baseapp hello; **to be confirmed on a device** from the
`CNR` logcat / cnr-logs mirror. The baseapp protocol import, `importClientEntityDef`, and entity enter-world
(`onCreatedProxies` + `onEntityEnterWorld` for the saved Avatar) are the next build — they need datatype ids
from the EntityDef, so this build record-logs the baseapp import request and stops there. If the ~11–20 s
native crash timing changes with the handshake answered, that points at the KBE stall rather than an integrity
timer (the open question in research/06).

## Device log (2026-12-05, emb5): login reaches KBE; ids corrected to engine fixed-defaults

First device run with the KBE server answering. The mirror log showed the whole chain working up to the login
reply: `ServerCheck 200`, `account/ReqLogin 200 account=10000001`, then on the KBE socket
`loginapp hello ver=1.1.10 script=0.1.0` and immediately `loginapp login ctype=7 user=Riovox`. Key findings:

- **The client uses a baked local message map; it does NOT import.** It went straight `hello → login` with no
  `importClientMessages` and no `importServerErrorsDescr`. The dump confirms it: one generated class per
  message (`KBEngine/Message_Client_onLoginSuccessfully.cs`, …). So the server must use the engine's canonical
  **fixed-default ids** (`kbe/res/server/messages_fixed_defaults.xml`), not ids it invents; the whole
  import/onImportClientMessages path is dead for this client and was removed.
- **`onHelloCB` (521) was accepted** — the client sent `login` from inside its `Client_onHelloCB` handler, so
  the `ver, scriptVer, protocolMD5, entitydefMD5, int32 ctype` layout is right.
- **`onLoginSuccessfully` must be id 502** (engine default), not the 10 we first used. Our 10 was wrong, and in
  this client **id 10 is the loginapp heartbeat tick** (seen as `0A00` ~16 s later) — so the client never
  recognised our login reply, sat for its ~16 s login timeout, ticked, and we closed it. `Loginapp_login` did
  arrive as **id 3**, matching the xml, which is what told us the client is on fixed defaults.
- **No udp port.** `KBEngineApp` in the dump has `baseappIP` + `baseappPort` and **no `baseappUDPPort` field**,
  so `onLoginSuccessfully` is `account, ip, uint16 port, blob` — the newer plugin's extra `udpPort` must not be
  written or it misaligns the blob.
- **The proxy entity type is `Avatar`** (`clientapp.onLoginSuccessfully(ulong, int, Avatar, ulong)`), and the
  entity fields are `entity_uuid (u64), entity_id (i32), entity_type (string), spaceID (u32)` — the args for
  `onCreatedProxies(504)` and `onEntityEnterWorld(507)`.
- **The ~16–20 s "crash" is the KBE login timeout, not an integrity timer** — the server survived; the client
  gave up waiting for a valid login reply. This resolves the open question from research/06.

Fixed ids now served (all engine fixed-defaults): `Client_onHelloCB=521`, `onLoginSuccessfully=502`,
`onLoginFailed=503`, `onCreatedProxies=504`, `onEntityEnterWorld=507`, `onUpdatePropertys=511`;
`Baseapp_loginBaseapp=202`, `Baseapp_onClientActiveTick=206`; `Loginapp_onClientActiveTick=10` (this build),
ticks consumed. emb6 serves loginapp (`login → onLoginSuccessfully 502`, no udp) and, on the baseapp reconnect,
`loginBaseapp(202) → onCreatedProxies(Avatar) + onEntityEnterWorld`. The Avatar enters with default properties;
`onUpdatePropertys(511)` needs the EntityDef datatypes and is the next build (task #12). **Expected:** the
client accepts login, reconnects to baseapp, and the Avatar enters the world — **to be confirmed on a device.**

## Device log (2026-12-05, emb6): login works end to end; retry loop at enter-world (needs properties)

The id fixes landed. Device mirror showed the full chain succeed:

```
loginapp hello ver=1.1.10 -> login user=Riovox -> onLoginSuccessfully(502)
client disconnected (loginapp)            <- accepted the redirect
baseapp hello -> loginBaseapp account=Riovox -> onCreatedProxies(Avatar) + onEntityEnterWorld eid=1 space=1
... baseapp held ~31 s, then the GAME re-ran account/ReqLogin and repeated the whole cycle
```

So **onLoginSuccessfully=502 (no udp) and the baseapp reconnect are confirmed working on a device**, and the
client accepts `onCreatedProxies(Avatar)` + `onEntityEnterWorld` without crashing (same pid throughout; no
SIGABRT). The game reaches `clientapp:Start()` / `GameUILogic:Start()` and the PAD local init completes
(`[PAD] 本地初始化完成，映射条目=53`). The client's own KBEngine logging is stripped, so nothing is logged
during the KBE exchange, but the behaviour is unambiguous: the Avatar enters the world with **no properties**,
the game's "account data loaded" gate never passes, and after a ~31 s login-completion timeout the game
restarts the whole login (HTTP + KBE) in a loop.

**Next (task #12):** send `onUpdatePropertys(511)` for the Avatar right after `onCreatedProxies`, before
`onEntityEnterWorld`, populated from the save/synthetic defaults. This needs the Avatar EntityDef — property
utypes/aliasIDs and datatypes — read from the client's baked entity classes in the dump (`KBEngine/Avatar*`,
the generated `Message_*`/`EntityDef`), since the client never imports the entitydef either. That is the step
that should get the game past login into the lobby.

## Task #12 reality check (2026-12-05): the lobby gate needs baked alias ids we cannot read statically

Investigating #12 against the client source (fetched KBEngine 1.x plugin) and the dump changed the picture.

**What the client actually does after enter-world.** `clientapp` (a `KBEMain`) exposes a *game-custom*
completion callback `onLoginSuccessfully(ulong rndUUID, int eid, Avatar accountEntity, ulong now)`. The engine's
own enter-world carries no `now` and no account entity, so this 4-arg callback is not fired by enter-world — it
is delivered by a **server → client base remote method on the Avatar** (`Client_onRemoteMethodCall`, engine id
**506**). `AvatarBase` has exactly such a method, `onConnectInitSuccessNew(ulong avatarId, ulong now, byte[]
datas, byte[] extra)`, whose args match (avatarId, server time, state blobs). Until that method arrives the
game's "account loaded" gate never passes, and after ~31 s it re-runs the whole HTTP+KBE login — the loop we see.

**So properties were the wrong lever; the gate is a remote method.** And `onUpdatePropertys(511)` turns out not
to be the cause of the loop: sending an empty property set is a valid no-op (the client's read loop never runs),
so a property-less Avatar does not by itself crash or stall — it is the missing completion call that stalls it.

**Why we still cannot finish it blind.** Both the completion remote method and any real property update need the
Avatar's **baked alias ids**:

- `onUpdatePropertys(511)` = `int32 eid`, then per property `(uint8 aliasID | uint16 utype)` + datatype value.
  The client indexes `idpropertys[id]` and **throws `KeyNotFoundException` on an unknown id**.
- `onRemoteMethodCall(506)` = `int32 eid`, then `(uint8 aliasID | uint16 utype)` method id, then the args. Same
  `idmethods[id]` throw on an unknown id.

Those alias ids (and the Avatar's module id used by `onEntityEnterWorld`) are assigned by the KBEngine server
from its `entities.xml`/`*.def` files and compiled into the client's generated `EntityDef.initScriptModules()`.
That code lives in `Assembly-CSharp-firstpass`, which is **HTProtect-encrypted** — its method bodies are garbage
at rest (`libil2cpp.so`'s first `DT_NEEDED` is `libhtp2cppdecode.so`; see 06-integrity.md). The Cpp2IL dump
gives field/method *signatures* only (and lists methods alphabetically, destroying def order), so the ids are
not recoverable from the dump, and they are not shipped as a readable asset. Guessing them would hand the client
ids that throw — strictly worse than sending nothing. So we do **not** guess.

**Unlock paths (either one makes #12 finishable):**
1. A device read of the client's KBEngine `Dbg` output — but this build's KBEngine logging is stripped, so this
   likely yields nothing.
2. Runtime extraction of `EntityDef.moduledefs["Avatar"]` (module id, `usePropertyDescrAlias`/`useMethodDescrAlias`,
   `idpropertys`, `idmethods`) once the bodies are decoded in memory — i.e. a Frida/rooted run, which 06 already
   records we do not have on the stock S22. This is the same wall as the `ff_late` resolution methods.
3. The original KBEngine server `entities.xml` + `Avatar.def` (not public for this commercial build).

**What this build does, then.** The listener sends the device-confirmed-good chain only:
`onHelloCB → onLoginSuccessfully(502) → onCreatedProxies(Avatar) → onEntityEnterWorld(507)` and **nothing
speculative past it**. Two corrections/additions landed:

- `onEntityEnterWorld(507)` now sends the correct shape `int32 eid, uint8 moduleId, int8 isOnGround` (was
  `int32 eid, uint32 spaceID`, which is not the engine layout — there is no spaceID here). It worked before only
  because the low byte of `spaceID=1` happens to be a valid module id and the proxy already exists from
  `onCreatedProxies`, so the client takes the "entity exists" branch; the fixed shape no longer relies on that.
- `KbeMsg.UpdatePropertys(511)` and `KbeMsg.RemoteMethodCall(506)` builders + the datatype serializers
  (`Float`/`Double`/`Vector2-4`/`Unicode`) are implemented and unit-tested against the known wire format. They
  take the alias id as an argument, so the moment an id is recovered the completion call can be sent with a
  one-line wiring change — no protocol work left. The wire format is a known fact; only the ids are missing.

**Expected effect of this build on a device:** unchanged from emb6 (still loops at the login-completion gate) —
the value here is the correctness fix and the ready, tested machinery, not a new device outcome. To be confirmed
on a device.

## Runtime extraction + decrypted-body analysis (2026-12-05): the lobby gate is solved on paper

A rooted-device Frida run (frida-il2cpp-bridge reading live `KBEngine.EntityDef`) recovered the baked Avatar
ids, and a memory dump of the HTProtect-decrypted `libil2cpp.so` let us disassemble the login-complete method.
Both sets of artifacts are kept out of the repo (device data); see the local extraction notes.

### Avatar EntityDef (from the live managed objects)

- `moduleId` = **1** (the uint8 `onEntityEnterWorld` carries — our default was already correct).
- `usePropertyDescrAlias` = `useMethodDescrAlias` = **true** → properties and methods go on the wire as a
  **uint8 alias id**, and the client throws on any id it does not know, so only recovered ids are safe.
- Client properties (alias id → name, properUtype, flags): 0 position(40000,cell), 1 direction(40001,cell),
  2 spaceID(40002,ownclient), then the **base-and-client** stats (flag 32): 3 coins(9), 4 exp(13), 5 gems(10),
  6 giftBoxes(11), 7 guildCoin(12), 8 icon(4,str), 9 iconFrameId(5), 10 iconId(3), 11 introduction(18,str),
  12 level(2), 13 name(1,str), 14 secret(6,str), 15 subscriptionExpiryTime(15), 16 subscriptionLevel(16).
  The four string props are omitted from our update until STRING-vs-UNICODE is confirmed (this build's
  `Property` carries no datatype field to read); the ten INT32 stats are sent. (Superseded: the four strings are sent
  as KBEngine UNICODE in the login 511, `server/Services/Kbe/AvatarProfileCodec.cs`, embMATCH7.)
- Login-complete method: **`onConnectInitSuccessNew`**, alias **23**, methodUtype 146,
  args **(UINT64 avatarId, UINT64 now, BLOB datas, BLOB extra)**.

### What `onConnectInitSuccessNew` actually does (disassembled from the decrypted segment)

Reconstructed a decrypted `libil2cpp.so` by overlaying the in-RAM segments onto the on-disk image at their file
offsets (the single 10 MB exec segment at file off 0x2cc2000 is the only HTProtect-encrypted region; 99.96% of
it differs from disk). Disassembling `KBEngine.Avatar::onConnectInitSuccessNew` (RVA 0x3D649F0) shows:

```
datas -> Google.Protobuf MessageParser.ParseFrom(byte[])  -> this.avatarData  (field 0xC8)
extra -> Google.Protobuf MessageParser.ParseFrom(byte[])  -> this.extraData   (field 0xD0)
MineAvatarId = ObscuredULong(avatarId)
Game.PL.NewUserDataPrefs.SetCurAvatar(this) / SetAvatarData(avatarData) / SetExtraData(extraData)
Game.Ctrl.FriendCtrl.Init();  Game.Ctrl.GuildCtrl.Init();  (+ singletons)
KBEngine.Event.fireOut("onLoginSuccessfully", [...])   <-- leaves the login screen
```

So `datas` is a **`Riovox.Protocol.Common.Client.AvatarData`** protobuf and `extra` a **`LoginExtraData`**
protobuf (both present in the rebuilt descriptor set). Google.Protobuf `ParseFrom(empty)` returns a valid
default message with **no exception**, so calling `onConnectInitSuccessNew(avatarId, now, "", "")` runs the
whole body and fires `onLoginSuccessfully`. There are no required-field or non-empty checks on the parse path.

### What the server now sends (implemented)

On `loginBaseapp` the listener drives: `onCreatedProxies(Avatar, eid=1)` → `onUpdatePropertys(511)` with the ten
INT32 base stats (uint8 alias ids 3..16) → `onEntityEnterWorld(507, moduleId=1)` → `onRemoteMethodCall(506)`
calling `onConnectInitSuccessNew` (alias 23) with `avatarId`, `now` (unix seconds), and **empty** AvatarData /
LoginExtraData blobs. `AvatarDef` holds the recovered ids; `KbeMsg.UpdatePropertys`/`RemoteMethodCall` build the
wire bytes (unit-tested). (Superseded: both blobs carry the persisted state, built by `AvatarDataBuilder` and
`LoginExtraDataBuilder` with the online contributors; docs/STATUS.md from embINV, design/online-full.md §1.5.)

**Expected:** the client parses the two default protobufs, completes login, and reaches the lobby with default
(zeroed) avatar data. **To be confirmed on a device.** Open points for the next build: populate real AvatarData
/ LoginExtraData (field layouts are in the descriptor set) so the lobby shows real values; confirm `now` units
(seconds vs ms) and the `avatarId` the game expects; decide STRING vs UNICODE for the four string properties.

## Store / buying offline (infinite currency) — implemented

Goal: let the player spend currency in the shop offline and have items actually unlock. Two independent layers.

### Currency (server data — done)

Main currency is **KBEngine INT32 Avatar properties**, not AvatarData: `coins`(alias 3), `gems`(5),
`giftBoxes`(6), `guildCoin`(7). The login `onUpdatePropertys(511)` now sends each at **2,000,000,000** (int32-safe,
reads as effectively unlimited and survives heavy spending). `level`=100 and a high `subscriptionLevel`/far-future
`subscriptionExpiryTime` are set too, to clear level- and VIP-gated store entries. All in `AvatarDef.Int32Props`,
trivially tunable.

### Buying (server protocol — done, device-pending)

The client sends a store purchase as a **base** entity method via `Base::onRemoteMethodCall` (engine fixed id
**301**; body `int32 entityID, uint16 methodUtype, <args>` — base methods carry no alias, so the id is the full
uint16 utype). The server now frames id 301 (variable length) and dispatches by utype:

| req (utype)                | args                          | reply method (client alias) | reply args                         |
|----------------------------|-------------------------------|-----------------------------|------------------------------------|
| reqBuySystemWeapon (36)    | u32 id, i32, u8, u8           | onBuySystemWeaponResult (17)| i32 **200**, u32 id, i32 0         |
| reqBuySystemSkin (37)      | u32 id                        | onBuySystemSkinResult (16)  | i32 200, u32 id                    |
| reqBuySystemArmor (38)     | u32 id                        | onBuySystemArmorResult (14) | i32 200, u32 id, blob{}            |
| reqBuySystemItemGroup (39) | u32[]×4                       | onBuySystemItemGroupResult (15)| i32 200, same u32[]×4, blobList{}|
| reqBuySpecialStoreItem(124)| u32 id, u8                    | onBuySpecialStoreItemResult (13)| i32 200, u32 id, u8 **1**       |
| reqBuyWeaponEffect (71)    | u32 id, i32                   | onBuyWeaponEffectResult (19)| i32 200, u32 id, i32 0             |
| reqBuyTexturePkg (44)      | u32 id                        | onBuyTexturePkgResult (18)  | i32 200, u32 id                    |
| reqBuyGuildItem (33)       | u32 id                        | onBuyGuildItemResult (11)   | i32 200, u32 id, blob{}            |
| reqBuyLimitedPurchase (88) | u32 id                        | onBuyLimitedPurchase (12)   | i32 200, u32 id, blob{}            |

**Why 200 is enough:** every `onBuy*Result` in the decrypted `libil2cpp.so` begins with `cmp wN, #0xc8`
(200 = KBEngine success); on success the handler **adds the id to the client's own owned-collection**
(e.g. onBuySystemWeaponResult does a dictionary insert keyed by weaponId). So the grant is client-local — the
offline server needs no inventory store, just a 200 reply echoing the id(s). (Superseded: the client reloads
AvatarData at the next login, so the server persists every buy in `AccountStore` before replying; docs/STATUS.md,
embINV.) `onBuySpecialStoreItemResult` also
requires the trailing byte `!= 0` (`tst w,#0xff; b.eq skip`), so we send 1. Unmodelled base calls (e.g.
`reqAddProps` 77) are logged and ignored; the connection stays usable. Unit-tested in
`KbeHandshakeTests.Store_buys_are_answered_with_success_so_the_client_grants_offline`.
**Expected to grant items and spend currency offline; to be confirmed on a device.**

### Showing hidden items (client patch — not server; superseded: built in libcnrboot, docs/STATUS.md emb26-emb28 and embMATCH8, design/store-buy-all.md)

Which items the store *displays* is decided client-side from bundled config (`ShopConfig`/`StaticPropsConfig`
tables, `StoreItemListCtrl`, `GetAllStoreItemList`), filtered by `Game.PL.NewUserDataPrefs::IsHideWeaponInStore(uint32)`
(and `ActivityConfigManager::IsHideInEncyclopediaWeapon/WeaponSkin`). The server cannot force-show a client-config
item. To reveal hidden/unreleased entries, patch `IsHideWeaponInStore` (RVA 0x3401ADC) to return false — an
IFix/native-hook change in the client-patch workstream, not the embedded server.

## Device run (emb7, 2026-12-05): login-complete sequence accepted

First on-device run of the embedded build with the login-complete sequence + the native store patch.
From the player's logcat (tags CNR / CNRBOOT):

- Loader injected, `cnr_start` returned 0 (server bound 127.0.0.1:15030/20013 in-process).
- `libil2cpp.so` base found; **all 4 store-visibility patches applied to real decoded code** — the bytes read
  before patching were genuine prologues (`IsHideWeaponInStore` = `str x30,[sp,#-0x30]!` = `f81d0ffe`), proving
  HTProtect had decoded the segment and the RVA→runtime mapping is exact. No tamper-kill in the window.
- Full login: router `ServerCheck` 200 → `account/ReqLogin` 200 → KBE loginapp `onLoginSuccessfully` → baseapp
  `loginBaseapp` → Avatar eid=1, props=10, **`onConnectInitSuccessNew(avatarId=10000001)`**.
- **`loginBaseapp` fired exactly once — no re-login loop** (the long-standing ~31 s symptom is gone), and the
  process stayed alive and rendering afterwards.

The capture ends ~2 s after login, so lobby entry, the store showing hidden items, and a purchase are **not yet
exercised**; a longer capture that opens the store and buys is the next confirmation. (A buy would log as
`[kbe] <- reqBuy… -> result=200 granted`.)

## Device run (emb8, 2026-12-05): store patch no longer crashes; baseapp heartbeat loop found

emb8 (the W^X fix: `write_stub` keeps the page `RWX` and never drops `EXEC`) ran with **no crash** — the
SIGSEGV that killed emb7 is gone. The game reached the lobby-load screen. But the baseapp connection now loops
every ~3 s (connect → `loginBaseapp` → disconnect → re-login), surfaced on screen as a generic network error.
In the ~3 s window the client sends **no** `Base::onRemoteMethodCall(301)` — so the lobby's own requests never
start; the connection dies first.

Cause, from the client's own KBEngine source recovered from the dump (`KBEngine.cs::sendTick`): after login the
client sends `Baseapp_onClientActiveTick` every `serverHeartbeatTick` and **requires the server to reply with
`Client_onAppActiveTickCB`** (the only thing that refreshes `_lastTickCBTime`; every other refresher is a
one-time connect callback). If no callback arrives by the next interval, `_lastTickCBTime - _lastTickTime` goes
negative → `"Receive appTick timeout!"` → `_networkInterface.close()` → reconnect. Our server was consuming the
tick and sending nothing (a wrong earlier assumption that this build has no callback). So the fix is to answer
each `onClientActiveTick` with `onAppActiveTickCB`.

The reader (`MessageReader.process`) looks the id up with `Message.clientMessages[msgid]` (a plain dictionary
indexer), so an **unknown id throws and breaks the receive loop** — the callback must be sent with the exact
baked id, never a guess.

### The id is auto-assigned — read it from the live map

`onAppActiveTickCB` is **not** in this server's `messages_fixed_defaults.xml` (`mfd.xml`) Client section
(which is contiguous 501–524); it is an auto-assigned id baked into the client by `KBEngine.Messages.init()`
(RVA 0x2DE4490). That init registers all 84 messages by calling the base `Message::.ctor` (0x2DE2744) with the
id in `w1` and the name as an il2cpp string literal in `x2`. The ids extracted from the native code (in
registration order) are: Client block = **7–47 (auto) + 501–524 (fixed)**, Loginapp = {2,3,4,5,6,7,10,11,25,26,
48,51,55}, Baseapp = {200,202,204,205,206,207,208,302}. So `onAppActiveTickCB`'s id is one of the 7–47 autos —
but which one needs the name per registration, and the names resolve through metadata-v31 usage slots that are
runtime-filled (on-disk value 0; on-disk code is HTProtect-encrypted). The string literal exists
(`Client_onAppActiveTickCB`, literal index 7487) but its wire id is only knowable at runtime.

**Resolved (device dump, 2026-12-05).** A one-shot Frida read of the live `KBEngine.Messages.clientMessages`
map (`scratchpad/frida/entitydef/dump-messages.ts`, same il2cpp-bridge path as the entitydef dump) gave the
whole baked client map. The answer:

> **`Client_onAppActiveTickCB` = id 47, `msglen = 0`.**

`msglen = 0` is decisive for framing: on the wire this message is the **2-byte id alone** — no `uint16`
length, no body. The client's `MessageReader` keys straight off `clientMessages[47].msglen == 0` and
dispatches the instant it reads the id; if the server appended a length (even `0x0000`) the client would read
those two bytes as the *next* message id (`clientMessages[0]` → `KeyNotFoundException`, fatal). The dump also
confirmed the id is an auto (the 7–47 block is the `onUpdateData*` / `onReqAccount*CB` family, with
`onAppActiveTickCB` last at 47), as predicted.

### The fix (emb11): the server answers the heartbeat

With the id known, the correct fix is server-side, and the earlier client-patch workaround is dropped:

- `KbeMsg.Client_onAppActiveTickCB = 47`, and a `SendBare(id)` helper in `KbeListener` writes the 2-byte id
  with no length/body.
- The `Loginapp_onClientActiveTick` (10) and `Baseapp_onClientActiveTick` (206) cases now reply
  `SendBare(Client_onAppActiveTickCB)` instead of silently consuming the tick. The same Client_ callback
  answers both phases. Unit-tested end to end (`KbeHandshakeTests.Heartbeat_tick_is_answered_with_a_bare_
  onAppActiveTickCB`): a bare tick in → a bare id 47 out, and the stream stays in frame for the next message.
- The emb10 `sendTick` stub (RVA `0x2DD69BC`) is **removed** from `libcnrboot.so`, so KBEngine's heartbeat
  works as designed (client still sends ticks; server keeps `_lastTickCBTime` fresh). The loader is back to
  the four store-visibility patches only.

**Expected to hold the baseapp connection open and let the lobby finish loading; to be confirmed on a device.**

## The lobby "network error" is a client watchdog, not a disconnect (emb11 → emb12)

emb11 held the connection open (device-confirmed: no self-close, no re-login, hall loads), **but the
"Network error" popup still appeared ~30 s after the hall loaded.** A read-only client-side Frida trace
captured the same login both online (GOOD) and against our server (OFFLINE) and diffed them:

- The KBE link never disconnects offline — it is `valid` for the whole capture — so the popup is a
  **client watchdog**, not a dropped socket.
- The real server pushes four kinds of **server→client entity calls** after enter-world that ours did not:

  | client callback (trace) | KBE delivery | GOOD | OFFLINE |
  | --- | --- | --- | --- |
  | `SocialService::OnEnterGuildResult(-105)` → `set_CurGuildInitState` | `onRemoteMethodCall(506)` alias 29 | 1 | 0 |
  | `TaskService::OnTasksNotified` (task list) | `onRemoteMethodCall(506)` | 258 | 0 |
  | `UgcService::OnServerNotify` | `onRemoteMethodCall(506)` | 27 | 0 |
  | `BattlePassService::OnConfigChangeNotified` | `onRemoteMethodCall(506)` | 27 | 0 |

  The lobby registers a `GuildInitStateChanged` callback a few frames after login-complete and then waits on
  it; `set_CurGuildInitState` never fires offline, and ~30 s later the watchdog raises the popup.

### Guild-init: the wire facts (recovered statically, no device round-trip)

`Avatar.onEnterGuildResult(int result, GUILD_INFOS infos, uint64 lastLeftTime)` — client-method **alias 29**,
`methodUtype 135` (from the runtime entitydef dump). The handler was read from the **decrypted** `libil2cpp.so`
(`SocialService::OnEnterGuildResult`, RVA `0x3DF9288`):

```
cmp  w21, #0xc8          ; result == 200 ?
b.ne <no-guild branch>   ; any non-200: clear guild data, set CurGuildInitState = Inited(2)
```

So **any `result != 200` marks guild-init done without reading `GUILD_INFOS`**; the real server sends
**`-105`** ("not in any guild", seen in the GOOD trace), which we mirror. `RegisterGuildInitStateChangedCallback`
(RVA `0x3DF1920`) is just a `Delegate.Combine` — it does **not** read the current state — so the push must
arrive *after* the client registers (the real server sends it ~1 s in; we delay ~1.5 s). The trailing `uint64`
is passed to `NewUserDataPrefs::SetLastLeftGuildTime`; `0` is correct for a fresh avatar.

`GUILD_INFOS` is a FIXED_DICT. Its exact wire shape came from disassembling the client's own serializer
`DATATYPE_GUILD_INFOS::addToStreamEx` (RVA `0x2DC5EF0`) in the decrypted image and cross-checking
`createFromStreamEx` (RVA `0x2DC5D30`). **18 fields, in this order; every string is KBEngine `UNICODE`
(uint32 length + UTF-8), NOT a NUL-terminated `STRING`:**

```
u64 dbid | unicode name | i32 lv | i32 avatarNum | i32 iconId |
unicode icon | unicode declaration | unicode bulletin | u64 regtime |
i32 atp | i32 coins | unicode captain | i32 state |
u64 last | u64 extraId | u64 extraId2 | i32 renameCount | u32 lockTime
```

KBEngine reads the whole dict off the wire even for a non-200 result, so it must be present and correctly
framed (an empty dict = all zeros / empty UNICODEs) to keep the stream aligned.

### The fix (emb12): the server pushes the guild-init release

- `AvatarDef.Method_onEnterGuildResult = 29`, `AvatarDef.GuildNotInAnyResult = -105`.
- `KbeProtocol.GuildInfosEmpty` / `EnterGuildResultArgs` encode the empty dict and the method args.
- `KbeListener`, ~1.5 s after the login-complete burst (`GuildInitDelayMs`, tunable for tests), pushes
  `onEnterGuildResult(-105, {}, 0)` via `onRemoteMethodCall(506)`. All sends now take a per-connection
  `SendLock` so the delayed push never interleaves with a buy reply or tick callback.
- Unit-tested (`KbeHandshakeTests.Guild_init_is_pushed_after_login_to_release_the_lobby`): the 5th baseapp
  frame is id 506, entity 1, alias 29, result -105, a byte-exact empty `GUILD_INFOS`, then `u64 0`.

**Expected to clear the lobby "network error"; to be confirmed on a device.** If the popup persists, the task
list / server-notify pushes are the next candidates; their payloads are game content (a 257-task list, config
blobs), so they need a one-off capture of the real server's `onRemoteMethodCall(506)` bytes to replay, rather
than a static reconstruction like guild-init.


## Base method calls arrive over two ids: 301 and 302 (device, emb13b)

The client calls base-entity methods through **two** message ids, not one:

- `Base_onRemoteMethodCall` (301) — the full form we already handle (the `reqBuy*` family).
- `Base_onRemoteMethodCallOptimized` (302) — KBEngine's "optimized" entity-message id. On this build it
  carries the **same** `int32 entityID + uint16 methodUtype + args` layout as 301. Once in the hall the client
  sends, over 302, a base method call (utype 5) whose arg is its version string `CNRFPS_v18.6.0`, repeated
  periodically.

Both are framed with a `uint16` length after the id and dispatched the same way. An unmodelled method (the
version report) is logged and ignored; the connection must stay up. The emb13b device log shows what happens
otherwise: 302 fell through to the unknown-id branch, the server closed the socket, and the client reconnected
every ~3 s (`data_server_reconnect`), which reads on screen as the hall going offline. Fixed in emb14.
