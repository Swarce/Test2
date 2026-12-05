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
