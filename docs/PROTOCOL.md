# Protocol overview

What the game sends and what the server answers. Field numbers come from the game's own protobuf
descriptors, rebuilt locally by `tools/research` (research note 03). Every reply is checked against those
descriptors by `RealGameTests.Server_replies_conform_to_the_games_own_schemas` when `CNR_PROTOS` is set.

| Channel | Transport | Details |
| --- | --- | --- |
| Router | `POST {front}/router/ServerCheck`, protobuf | [protocol/router.md](protocol/router.md) |
| Frontend API (V1) | `POST /api/{service}/{method}`, `APIRequest`/`APIResponse` with `Any` | [protocol/frontend.md](protocol/frontend.md) |
| Account | frontend service `account` | [protocol/account.md](protocol/account.md) |
| Gateway (NetworkV2) | `POST {gateway}/{path}`, raw protobuf, `authorization` header | [protocol/frontend.md](protocol/frontend.md#gateway-networkv2) |
| KBEngine | TCP to the `KBE` server from the router | [protocol/kbe.md](protocol/kbe.md) |
| Resources / patches | HTTP GET to `RESOURCE` / `STORAGE` | 404 unless a file was placed under `cnr-data/patches/` (`PatchService`; none is): the game keeps its cached copy. The IFix fetch on `RESOURCE` uses `https://` and never reaches the server; workshop files on `STORAGE` / S3 are served by `UgcGetRouter` |

`{front}` is one of three URLs compiled into the game; the patcher makes all three `http://127.0.0.1:15030`.
The game allows plain HTTP (`insecureHttpOption = 2`, research note 02).

## Confidence

- Router and API envelope: **high** (descriptors + call sites + a conformance test).
- Login fields: **high** for field numbers, **medium** for semantics (times in seconds is unverified).
- Fallback response names: **high** for the 97 endpoints whose response type comes from the client's own
  callback; **high** for the naming rule elsewhere (all non-photon request types pair up).
- KBEngine: **high** for the handshake, the login-complete sequence, the heartbeat and the store buys (device-confirmed,
  docs/STATUS.md); alias and utype ids come only from the runtime entitydef extraction. **Medium** for the online
  features: each reply follows the client's disassembly; the paths not yet exercised on a device are expected, to be
  confirmed on a device.
