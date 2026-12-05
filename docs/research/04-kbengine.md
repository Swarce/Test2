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
