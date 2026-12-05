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

`ServerUrl{protocol (1), address (2), port (3)}`; the client builds `"{protocol lower}://{address}:{port}"`.
Protocol: Http 1, Https 2, Tcp 3, Udp 4, Kcp 5.

| Keys | Value |
| --- | --- |
| FRONTEND, GATEWAY, UGC, PAY, MSG, PUSH, RESOURCE, S3, STORAGE | Http, 127.0.0.1, 15030 |
| KBE, KBE_PROXY | Tcp, 127.0.0.1, 20013 |

The client's proxy table (ProxyType Russia) is not used by the default strategy.
