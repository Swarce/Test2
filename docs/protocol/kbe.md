# KBEngine

Player state (avatar, inventory, currencies, progression) lives in a KBEngine connection. The client uses
the newer KBEngine Unity plugin (1.1.10) with generated `Message_*` classes (message ids compiled in, never
imported) and generated entity definitions: `KBEngine.Avatar` has 210 methods and `EntityBaseEntityCall_AvatarBase`
85 calls. Base-method utypes and client-method alias ids come only from the runtime entitydef extraction
(`AvatarDef` in `server/Services/Kbe/KbeEntityDef.cs`); an alias the client does not know breaks its receive loop.

## Flow (device-confirmed)

Served by `KbeListener` on `127.0.0.1:20013`; loginapp and baseapp share the port and are told apart by the hello id.

1. TCP connect to the `KBE` address from the router (`127.0.0.1:20013`).
2. `hello` -> loginapp (`onHelloCB`); `login` -> `Client_onLoginSuccessfully` naming the same listener as baseapp
   (no udp port).
3. The client reconnects: `hello` -> baseapp; `loginBaseapp` -> `onCreatedProxies` (Avatar), `onUpdatePropertys`
   (stats and the four strings), `onEntityEnterWorld`, then `onConnectInitSuccessNew(avatarId, now, datas, extra)`
   (alias 23) with the persisted `AvatarData` and `LoginExtraData` protobufs, which takes the client out of the login
   screen. About 1.5 s later the login task pushes the guild-init release (`onEnterGuildResult`, -105 without a
   guild), the owned-weapon replay and the online state pushes (`LoginPushPlan`).
4. Heartbeats are answered with the bare `onAppActiveTickCB` (47).
5. In the world, `Base::onRemoteMethodCall` (301): the online registry first (`KbeMethodRegistry`), then the store
   buys (persisted in `AccountStore`, then answered with 200), the profile methods (`AvatarProfileHandlers`), the
   table-driven store rows (`AvatarStoreHandlers`) and the generic `reqCommonRequest` channel (`CommonRegistry`, then
   the explicit kinds). Anything else is logged and ignored; a message id we cannot frame closes the connection.

The details, ids and the device logs behind them are in [research/04-kbengine.md](../research/04-kbengine.md) and
the online features in [design/online-full.md](../design/online-full.md).

A `riovox.protocol.kbe.client` protobuf file (1,121 messages) is also in the game; the field numbers the server
writes come from the client's own descriptors (research note 03).
