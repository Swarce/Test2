# 03 API, services and schemas

## Findings

- V1 API: `POST /api/{service}/{method}`, `APIRequest{token, Any}` -> `APIResponse{errorCode, Any}`.
- V2 (NetworkV2): `POST {gateway}/{path}`, `authorization` header, raw protobuf body, 15 s timeout.
- Service names come from `[RiovoxService(ServiceName = ...)]` on 17 classes. Method names are literals at
  the call sites: 238 service methods map to a call (`CallRemoteService` 114, `...Async` 23,
  `...AsCoroutine` 2; the rest are helpers, config paths such as `system/configs/battle_pass`, or V2).
- Protobuf: the game contains protoc's C# output. Each file's descriptor is embedded as base64 chunks in a
  `*Reflection` static constructor; 53 of 56 rebuild. The three that do not: a test message, a non-protobuf
  class, and `riovox.protocol.kbe.client` (1,167 chunks; the chunk collection loses its place in this very
  long method). Open for b02.
- There is no shared envelope beyond `APIRequest`/`APIResponse`. Of 283 request-like types, all but five
  pair by name (`XxxRequest`/`XxxResponse`, account `XxxReq`/`XxxRes`); the five are photon (multiplayer) and
  one KBE-side login message.
- 97 endpoints have a response type taken directly from the callback parameter
  (`Action<APIResponse.ErrorCode, T>`) of the method that makes the call; this table is preferred over the
  naming rule.

## Evidence

`tools/research` steps `protos`, `svcmap`, `endpoints`; conformance test against the server.

## Confidence

High.

## Open

- Which screens need non-empty answers to be usable (per feature, on the device).
- The Kbe descriptor rebuild.
