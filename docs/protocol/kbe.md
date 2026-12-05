# KBEngine

Player state (avatar, inventory, currencies, progression) lives in a KBEngine connection. The client uses
the newer KBEngine Unity plugin with generated `Message_*` classes (message ids compiled in) and generated
entity definitions: `KBEngine.Avatar` has 210 methods and `EntityBaseEntityCall_AvatarBase` 85 calls.

## Expected flow (from the plugin; not yet seen on a device)

1. TCP connect to the `KBE` address from the router (`127.0.0.1:20013`).
2. `hello` -> loginapp; `login_loginapp` with the account and the token from `LoginRes`.
3. `Client_onLoginSuccessfully` gives the baseapp address; `login_baseapp`.
4. `Client_onCreatedProxies` creates the Avatar entity; property updates and remote method calls follow.

A `riovox.protocol.kbe.client` protobuf file (1,121 messages) is also in the game; its descriptor does not
rebuild yet (research note 03).

## Build 01

The server listens on 20013 and **records** connections and the first bytes (hex, up to 64 KiB per
connection) without answering. The first device run gives the real byte sequence for the emulator in b02.
