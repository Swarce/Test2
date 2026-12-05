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
