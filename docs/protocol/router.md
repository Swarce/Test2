# Router: `/router/ServerCheck`

The first call the game makes. `GetFrontServiceUrl` picks one of three compiled-in URLs (CN build:
`https://cnrfps.riovox.com:15030`; otherwise `https://proxy.riovox.com:15030` or
`https://cnrfps-ga.jdgames.us:15030`) and POSTs a `GetServerAddrRequest` to `{front}/router/ServerCheck`.

## Request: `riovox.protocol.serverrouter.client.GetServerAddrRequest`

`languageCode` (1, enum), `platform` (2, string, e.g. `GooglePlay`), `gameVersion` (3, e.g. `v18.6.0`),
`lastAgreementVersion` (4), `channel` (5), `hash` (6). The server logs them, warns when the version is not
18.6.0, and echoes the agreement version.

## Response: `GetServerAddrResponse`

| # | Field | Server sends |
| --- | --- | --- |
| 1 | `code` (StateCode) | 1 = Success |
| 2 | `serverGroup` (repeated ServerGroup) | one group |
| 4 | `agreement` | `version` (5) echoes the request's agreement version, so no new terms dialog |
| 5 | bool | false |

`ServerGroup`: `state` (1) Normal = 0, `id` (2) `"1"`, `name` (3) `"product"` (the first letter picks the
server type: d = Develop, a = Audit, p = Product), `servers` (4, map<string, ServerUrl>).

`ServerUrl{protocol (1), address (2), port (3)}`, read back with `AccountServiceKit::GetServerAddress(key)`
0x3DA37B4. Protocol: Http 1, Https 2, Tcp 3, Udp 4, Kcp 5. Not every consumer reads the port:

| Key | Consumer | URL built |
| --- | --- | --- |
| FRONTEND | `ServiceKit::<Start>b__9_1` 0x3DF0768 | `"{0}://{1}:{2}"` (protocol, address, port) |
| GATEWAY | `NetworkV2 Client::RefreshServiceUrl` 0x60C1908 | `"{0}://{1}:{2}"` |
| KBE | `AccountService::LoginCallBack` 0x3DA6E1C | `"{0}:{1}"` |
| KBE_PROXY | `clientapp::<set_ServerUrl>g__FetchBaseappProxy` 0x3024F3C | address + port |
| S3 | `UgcService::Init` 0x3E0210C | `"{0}://{1}/"` and the mod base `"{0}://{1}"`: **address only** |
| STORAGE | `BytesStorageService.<Initialize>d__35` 0x3DB97E8 | `protocol + "://" + address`: **address only** |
| RESOURCE | `ResourceService::get_RESOURCE_URL` 0x3DEE5F8, `CodeUpdate::DefineServerUri` 0x3E6AF9C | `"{0}://{1}/Android"`, `"https://" + address + "/CodePatch/Android/v18.6.0/"`: address only |
| UGC, PAY, MSG, PUSH | no `GetServerAddress` caller found (only the key list in the `.cctor`) | — |

What the server sends:

| Keys | Value |
| --- | --- |
| FRONTEND, GATEWAY, UGC, PAY, MSG, PUSH, RESOURCE | Http, `127.0.0.1`, 15030 |
| S3, STORAGE | Http, `127.0.0.1:15030` (the port the HTTP server actually bound), 15030 |
| KBE, KBE_PROXY | Tcp, 127.0.0.1, 20013 |

With a bare address the S3 / STORAGE GETs went to port 80 (a device log shows
`download [http://127.0.0.1/palette/summary/<avatarId>?timestamp=…] error: Cannot connect to destination host`), so
for those two keys the address carries `host:port` (`RouterService.AddressOnlyKeys`). The port-appending keys keep
the bare host, or they would build `127.0.0.1:15030:15030`. RESOURCE keeps the bare host on purpose: its traced
consumer hard-codes `https://`, which this plain-HTTP server cannot answer, so a refused connection on 443 is better
than a TLS hello parked on our port. The palette GET is then served by `UgcGetRouter` (`/{key}/summary/{avatarId}`:
200 with a `ContentSummary`, 404 when empty; never 500). Expected; to be confirmed on a device.

The client's proxy table (ProxyType Russia) is not used by the default strategy.
