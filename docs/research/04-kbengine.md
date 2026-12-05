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
