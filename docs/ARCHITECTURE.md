# Architecture

## Today (build 01)

```
 Phone (patched game)                          Computer
 ┌────────────────────────────┐   USB / adb    ┌──────────────────────────────┐
 │ Unity game                 │   reverse      │ cnr-server                   │
 │  router  http://127.0.0.1:15030 ──────────────▶ /router/ServerCheck          │
 │  API     http://127.0.0.1:15030 ──────────────▶ /api/{service}/{method}      │
 │  gateway http://127.0.0.1:15030 ──────────────▶ any other path (empty 200)   │
 │  KBEngine tcp 127.0.0.1:20013  ───────────────▶ KBE listener (records only)  │
 └────────────────────────────┘                └──────────────────────────────┘
```

1. **Patcher** (`cnr-patch`) rewrites the three front-service URLs compiled into the game's IL2CPP metadata
   to `http://127.0.0.1:15030`, moves the `ff_late` asset pack into the APK, and re-signs base and split with
   the player's key.
2. On start the game asks the **router** (`/router/ServerCheck`) where its services are. The server answers
   with one server group whose every service (frontend, gateway, resource, storage, pay, message, push, UGC,
   S3) is `http://127.0.0.1:15030`, and KBEngine at `tcp://127.0.0.1:20013`.
3. **Frontend API** calls (`/api/{service}/{method}`, protobuf `APIRequest` with an `Any`) go to a handler
   if one exists (login today), otherwise get `Success` with an empty message of the exact response type
   the client unpacks.
4. **Gateway (NetworkV2)** and other HTTP calls get an empty `200` (an all-defaults protobuf). GETs for files
   we do not have get `404`, so the game keeps its cached copy.
5. **KBEngine** is where the player's state lives (avatar, inventory, currencies). Build 01 records the
   connection and bytes; the emulator is the core of M1.

## Target (M2 onwards)

The same `GameServer` compiled with NativeAOT for `linux-bionic-arm64` as `libcnrserver.so`, added to the
`config.arm64_v8a` split and started from the game's `Application.onCreate` (`CustomApplication`) through
`System.loadLibrary` before Unity starts. The server stays on 127.0.0.1, so the patched URLs do not change.
Saves move to the app's private storage.

## Data on the device

- `files/il2cpp/` – Unity's extracted copy of the metadata, reused while `unity.ver` equals
  `assets/bin/Data/unity_app_guid`. The patcher writes a new guid derived from the patched metadata, so an
  install-over update re-extracts it.
- `files/AvatarData/`, `files/config/`, `files/CodePatch/` – caches the game keeps per avatar, map configs,
  IFix patches. See research note 07.
