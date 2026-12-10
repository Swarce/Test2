# Architecture

## Today: the embedded server (milestone M2)

```
 Phone (the player's patched copy, one process)
 ┌────────────────────────────────────────────────────────────────────────────┐
 │ Unity game                                                                 │
 │  router  http://127.0.0.1:15030 ─────▶ libcnrsrv.so  /router/ServerCheck   │
 │  API     http://127.0.0.1:15030 ─────▶  (NativeAOT    /api/{service}/{method}
 │  gateway http://127.0.0.1:15030 ─────▶   GameServer)  any other path        │
 │  KBEngine tcp 127.0.0.1:20013  ──────▶                KBE loginapp+baseapp  │
 │                                                                            │
 │ libmain.so ──DT_NEEDED──▶ libcnrboot.so (loader + in-memory client patches)│
 └────────────────────────────────────────────────────────────────────────────┘
```

1. **Patcher** (`cnr-patch`) rewrites the three front-service URLs compiled into the game's IL2CPP metadata
   to `http://127.0.0.1:15030`, moves the `ff_late` asset pack into the APK, and re-signs base and split with
   the player's key. The arm64 split carries two added libraries.
2. **`libcnrboot.so`** (C, `hosts/embedded/native`) is brought in by a `DT_NEEDED` entry in `libmain.so`. Its ELF
   constructor starts a thread that `dlopen`s `libcnrsrv.so`, hands over the HTTPS bridge table
   (`cnr_set_native_transport`, used only by the live official workshop) and calls `cnr_start` with the app's files
   dir; other threads apply the small in-memory client patches (store visibility, sign-in gate, map selection, bot
   hooks; logcat tag `CNRBOOT`).
3. **`libcnrsrv.so`** is `GameServer` (`server/Core`, `server/Services`, `server/Official`, `server/WorkshopLive`)
   compiled with NativeAOT for `linux-bionic-arm64` (`hosts/embedded/NativeEntry.cs`). It binds loopback 15030
   (HTTP) and 20013 (KBE) inside the game process, so the patched URLs need no PC and no `adb reverse`. Saves and logs
   live in `<files>/cnr-data`.
4. On start the game asks the **router** (`/router/ServerCheck`) where its services are. The server answers
   with one server group whose services point at `127.0.0.1:15030`, and KBEngine at `127.0.0.1:20013`
   (RESOURCE keeps a bare address: its consumer hard-codes `https://`, so the IFix patch fetch is refused at once).
5. **Frontend API** calls (`/api/{service}/{method}`, protobuf `APIRequest` with an `Any`) go to a registered
   handler (account, profile and rank, benefit, battle pass, social, mail, UGC, bytes storage, ...), otherwise get
   `Success` with an empty message of the exact response type the client unpacks.
6. **Gateway (NetworkV2)** and other HTTP calls get an empty `200` (an all-defaults protobuf). GETs for files
   we do not have get `404`, so the game keeps its cached copy.
7. **KBEngine** is where the player's state lives (avatar, inventory, currencies). `KbeListener` runs the real
   loginapp and baseapp handshakes, sends the avatar's persisted state at login (`AvatarData` / `LoginExtraData`),
   answers the heartbeat, store buys and profile calls, and routes the online features through their registries
   (`server/Services/Online`). State is saved in `accounts.json` (`AccountStore`, atomic writes). See
   [protocol/kbe.md](protocol/kbe.md) and [research/04-kbengine.md](research/04-kbengine.md).

The standalone host (`hosts/standalone`, `cnr-server`) runs the same `GameServer` on a computer for the dev loop
(the phone reaches it through `adb reverse`).

## Data on the device

- `files/il2cpp/` – Unity's extracted copy of the metadata, reused while `unity.ver` equals
  `assets/bin/Data/unity_app_guid`. The patcher writes a new guid derived from the patched metadata, so an
  install-over update re-extracts it.
- `files/AvatarData/`, `files/config/`, `files/CodePatch/` – caches the game keeps per avatar, map configs,
  IFix patches. See research note 07.
