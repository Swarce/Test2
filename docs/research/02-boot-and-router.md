# 02 Boot and router

## Findings

- The game's first server call is `POST {front}/router/ServerCheck` with `GetServerAddrRequest`.
- `GetFrontServiceUrl` chooses `{front}` from three string literals: `https://cnrfps.riovox.com:15030` (CN
  build), `https://proxy.riovox.com:15030`, `https://cnrfps-ga.jdgames.us:15030`. Each is a single entry in the metadata string-literal
  table and shares no bytes with another literal.
- The reply's server group maps service keys (FRONTEND, GATEWAY, KBE, KBE_PROXY, UGC, PAY, MSG, PUSH,
  RESOURCE, S3, STORAGE) to `{protocol, address, port}`; every later address of the Riovox backend comes
  from it. So rewriting the three router literals should redirect all of it (expected; to be confirmed on a
  device). Third-party SDK hosts are separate and not redirected.
- The first letter of the group name selects the server type (d Develop, a Audit, p Product).
- The hard-coded proxy table applies to ProxyType Russia only; the default strategy never picks it.
- Plain HTTP is allowed: PlayerSettings `insecureHttpOption = 2`. Requests go through `UnityWebRequest`
  (`Riovox.Client.Utils.WWW`), Unity's native stack, so Android's cleartext policy should not apply.
  Expected; to be confirmed on a device.

## How the patch works

The literal table is `{uint32 length, int32 dataIndex}` pairs into a data blob. `http://127.0.0.1:15030`
(22 bytes) is shorter than every original (30–34 bytes), so the patcher writes it over the original bytes,
zero-fills the rest and shortens the length. Nothing else in the file moves; the real-game test checks that
only those bytes change.

## Evidence

Disassembly of `GetFrontServiceUrl` and the router request code with literal slots decoded; metadata
literal table; PlayerSettings in the game data.

## Confidence

High for the redirect. Medium for cleartext on Android until seen on a device.
