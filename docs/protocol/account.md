# Account service

Package `riovox.protocol.account.client`. The account service uses `XxxReq`/`XxxRes` names.

## `account/ReqLogin`: `LoginReq` -> `LoginRes`

`LoginReq`: idp (1, IdentityProvider; Visitor = 0), accountName (2), password (3), token (4),
autoCreate (5), countryCode (6), deviceId (7), platform (8; GooglePlay = 2), extraData (9),
publishChannel (10).

The server finds the local account by account name, then by device id, or creates one (ids from
10,000,001; one avatar per account with the same id). Every login issues a new random token. Accounts are
saved in `<data>/saves/accounts.json`.

`LoginRes`: code (1) Success, account (2) `common.client.Account`, token (3), deviceLockTime (4) not sent.

`Account` fields sent: id (1), idp (2), accountName (3), createTime (7), lastLoginTime (8),
countryCode (11), lastDeviceId (15), platform (16) = GooglePlay, publishChannel (19), relatedAvatarId (20).
Times are Unix **seconds**; unverified (expected; to be confirmed on a device).

After a successful login the client sets `clientapp.ServerUrl = "{KBE address}:{port}"` and calls
`clientapp.Login(...)`, which opens the KBEngine connection (see [kbe.md](kbe.md)).

## `account/IsAccountNameExist` -> `IsNameExistRes`

Returns code Success (the name is free). The response type comes from the client's callback, not the
naming rule.
