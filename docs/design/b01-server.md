# Design: server skeleton (b01)

## Requirements

Answer every request the game makes without blocking it; log everything needed to implement the next
feature; stay NativeAOT-safe so the same code can run inside the APK.

## Decisions

- **Own HTTP/1.1 server on a `TcpListener`** bound to 127.0.0.1: keep-alive, Content-Length and chunked
  bodies, size limits, one log line per request. No ASP.NET dependency (size and AOT on Android).
- **Wire-level protobuf** (`WireWriter`/`WireMessage`) with field numbers from the research notes; no
  generated classes, so no game schema in the repo. The test suite checks replies against the schemas the
  player rebuilds locally.
- **Router** points every HTTP service at the server itself and KBE at port 20013.
- **Frontend**: handlers by `service/method`; otherwise Success with an empty message of the exact response
  type (endpoint table, then naming rules); unknown request types get MethodNotFound. Each fallback is logged
  once, so the log is a to-do list.
- **Accounts**: visitor login finds or creates a local account (by name, then device id), new token per
  login, saved atomically with five backups; a save that cannot be read is never overwritten.
- **Gateway and other paths**: empty 200 for POST, 404 for GET.
- **KBE**: record-only listener for b01 (hex of the first 64 KiB per connection); replaced since by the full
  loginapp/baseapp listener (`KbeListener`, [protocol/kbe.md](../protocol/kbe.md)).
- **Ports**: 15030 and 20013 are what the patched game knows; a bind clash on either is a hard error (the game
  cannot be told another port, so the server never moves to one).
