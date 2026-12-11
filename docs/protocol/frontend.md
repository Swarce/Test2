# Frontend API (V1) and gateway (V2)

## V1: `POST /api/{service}/{method}`

Body: `riovox.frontend.protocol.client.APIRequest{token (1) string, content (2) google.protobuf.Any}`.
The `Any` type URL is `type.googleapis.com/<full message name>`.

Reply: `APIResponse{errorCode (1), content (2) Any}`. ErrorCode: Unknown 0, Success 1, ServerError 2,
MethodNotFound 3, PermissionDenied 4, InvalidParameter 5, NetworkError 6, ServiceNotFound 7.

Services (`[RiovoxService(ServiceName = ...)]`): account, battle-pass, battle-statistic, benefit,
bytes-storage, destroy, dun-163, message, pay, push, rank, recall, resource, social, task, third-party, ugc.
Method names are string literals at each call site (238 mapped; research note 03).

### How the server answers

1. A registered handler for `service/method`. The registrations are in the `GameServer` constructor
   (`server/Services/GameServer.cs`): account, profile / rank / record screens, benefit, recall, battle pass, social
   (with `push/UploadDeviceToken`), message, UGC and bytes storage.
2. Otherwise **Success with an empty message of the response type the client will unpack**. The client
   calls `Any.Unpack<T>` for one specific `T`, so the type URL must be exact. The type is found by:
   1. the endpoint table: the generated table embedded in the server (`tools/research` `endpoints`, 129 entries:
      97 response types from the method's callback signature, the rest schema-verified naming), loaded first;
      `content/endpoints.json` in the data folder or next to the binary adds to or overrides it;
   2. the naming rules `XxxRequest -> XxxResponse` and `XxxReq -> XxxRes` (account).
   The first fallback per endpoint is logged as `FALLBACK service/method -> empty <type>`.
3. A request type with neither: `MethodNotFound` and an `UNMAPPED` log line on each call.

An empty message means all defaults: lists empty, numbers zero, enums at their zero value. Whether each
screen copes with that is checked per feature on the device.

## Gateway (NetworkV2)

`POST {gateway}/{path}` with an `authorization` header and a raw protobuf body, 15 s timeout. The server
answers every such call with an empty `200`, which parses as an all-defaults message, and logs
`UNHANDLED POST <path>` with a decoded summary of the body on every call.

## Everything else

- GET of a file the server does not have: `404` (the game keeps its cache).
- Analytics, ads, crash reports that reach the server: accepted and dropped. Third-party SDKs (AppLovin,
  Pangle, APM Insight) use their own hosts, which the patch does not redirect; offline those calls fail.
  That none of them blocks the game is expected; to be confirmed on a device.
