# Live official workshop on the phone (read-only)

The official Cops N Robbers servers close on **16 January 2027**. Until then, the patched game shows the **official
public workshop live** (other players' shared weapons, skins, maps, armors, map prefabs and custom-mode maps) next to
the player's own shares, while the player browses. Anything the player "uses" (downloads) from it becomes the player's
**own local copy**, which keeps working offline and after the shutdown. The rest of the game stays offline.

This page describes the behaviour. The full design, with the reasoning, the byte-level shapes and the review that
corrected it, lives outside the repository (design §L and the §L checker); the code is in `server/Official`,
`server/WorkshopLive`, `hosts/embedded/Live` and the libcnrboot HTTPS bridge (see
[embedded-server.md](embedded-server.md), "HTTPS bridge for the live read-only workshop"; module map in
[MODULES.md](../MODULES.md)). The PC probe tool is described in [workshop-archive.md](../workshop-archive.md).

Everything about the official servers' behaviour on this page is **expected; to be confirmed on a device**. Nothing
here was ever tested against the official servers from the project's machines: they cannot reach the official FRONTEND
or the game-session server, and the tests use only synthetic fakes.

## Binding decisions (player, 10 December 2026)

1. **One throwaway anonymous guest** login is allowed, made exactly like a fresh install's guest start. Never Google
   Play sign-in, never the player's account, never the phone's real device id: the embedded server generates a
   **random** device id once, stores it, and reuses it. One guest per install, ever.
2. **Live on the phone only.** The embedded server asks the official workshop live while the player browses. The PC
   archive (crawl, pack, import) is dropped; the PC probe tool keeps working (`probe` only: it has no login, and the
   one guest exists only on the phone).
3. **Strictly read-only** beyond that guest login: no uploads, no official CopyShareFile / CopyShadowFile, no views,
   ratings, follows, reports, purchases, mail, chat or reward claims, and no game-session call beyond the login
   handshake (the connection is closed as soon as the token arrives).
4. **The rest of the game stays offline.**

## What the player sees

- **Workshop lists** (hot, new, recommended, the official-only boards such as GodWorks and OfficialShow, tag lists,
  the selection window, the store's custom-works list, official custom-mode maps): the player's own shares first, then
  the official items of the same list. Scrolling pages through the official list; the client's own page sizes are kept
  (12, 30 in the selection window, 10 in the store and for custom-mode maps).
- **Previews and creator icons** load from the official file server through a cache on the phone; a second visit loads
  from the cache without any network use.
- **Creator pages** of official creators list that creator's public works.
- **Search** with a typed keyword is answered from the player's own shares and the official items already seen. The
  keyword is **not** sent to the official server unless the player turns on `LiveWorkshop.Search` (default off; open
  decision LU1).
- **Use** (download a weapon, skin, map, armor, map prefab or suit): the item's file is fetched once from the public
  file server and stored as the player's own local file through the existing copy path. No official copy call is ever
  made. From then on the copy is an ordinary local file: it works in airplane mode and after the shutdown.
- **Rate, view, follow, recommend, report** on an official item: recorded locally only (shown on the item for this
  player), never sent.
- **Joining a room on an official custom-mode map** fetches that map's file (with the longer download budget) and keeps
  it in the cache, so the second join works offline.
- **When anything fails** (no network, a slow answer, the official side refusing): the player simply sees fewer items
  (the local gallery), a default tile instead of a preview, or a "download failed" message for a copy. Nothing hangs
  longer than its budget and no error is turned into a sign-in prompt.

The rookie-rewards tip (the "top five skins" request, count 5) stays local: it is a tooltip, not browsing.

## When traffic happens

- **Nothing at game start.** The game's own login to the local server never waits on anything live; no router call,
  login or socket happens until a workshop list is opened.
- **The first live-capable request** (normally the first workshop tab; the store's custom-works list counts too) starts
  the session in the background: the router check, then either the stored guest token or one guest login. That request
  waits at most 6 s and is otherwise answered from local data; the next request (tab switch, scroll) uses the session.
- **Budgets** (expected values; the client's own timeouts are unknown until a device run): a list request 8 s in total,
  an official read 6 s, the router 8 s, a preview or icon 8 s, a file download 20 s, a whole copy 25 s. A request that
  needs several official items at once (a batch download of up to 50 items, a suit of up to 12) has one 25 s deadline
  for all of them together: the items are fetched in parallel (at most 4 at a time, the bridge's limit), what has not
  arrived by then is left out, and a suit writes no copy after that deadline (plus a 2 s grace for the local writes).
- **Missing files:** only a real "not there" answer of the file server (403 / 404) is remembered for 2 minutes; a
  timeout, a busy bridge, a network error, a server error or a rate-limit answer is simply retried on the next request.
- **End of a list:** the client stops paging at the first short page. The server fills each page from the official list
  (at most ceil(count / page) + 1 official calls per client request, items deduplicated) and never answers "cursor 0"
  with a full page. If a budget runs out mid-list, the short page ends that list for the visit; reopening the tab
  continues. A list is kept for 10 minutes, counted from its first page, but it is only refreshed when the client asks
  for its first page again: a player still scrolling after 10 minutes keeps the list they are on, so a deeper page is
  never cut short. (The same "never cursor 0 with a full page" rule now also fixes a local board of exactly 12, 24, ... own
  shares that used to repeat.)

## The guest and its token

- **Identity:** 16 random bytes from `/dev/urandom` as 32 hex characters, made once by the server and written to
  `guest.json` before the first login is sent. Never derived from the phone, the player or the time. The device strings
  sent with the login are fixed generic values stored in `guest.json`, not the phone's model or OS build.
- **The login** is the stock fresh-install sequence: the account login (`/api/account/ReqLogin`, the random id as account
  name, password and device id, autoCreate on, the stock platform constants) and the game-session handshake (TCP to the
  router's game-session address and the baseapp it names; only the handshake messages, each at most once, then the
  connection is closed). It needs the game's stock Greetings channel, which is read at run time from the player's own
  installed game (Unity's extracted metadata, else the installed APK) and checked against a hash; nothing game-derived
  is in the repository. If it is not found, the live feature is off (`NO_BUSINESS_ID`) and nothing is sent.
- **Reuse:** the token is stored (`session.json`) and reused across game restarts for up to 24 hours.
- **Limits:** at most one login per game run plus one re-login, and at most **3 logins per 24 hours** per install.
- **A refused token:** a stored token from an earlier run that is refused is deleted, followed by one login and one
  resend of that read. If the token from **this** run's own login is refused, live is off for the rest of the run
  (`TOKEN_REJECTED`; this is the main open risk GB1, see below).
- **A locked or banned guest** (account codes 3, 5, 17, 18, 19): the guest is marked unusable and live stays off for
  this install. **No second guest is ever made** without a new decision by the player.

## What leaves the phone (exact list; nothing else)

1. The router check (`POST https://cnrfps-ga.jdgames.us:15030/router/ServerCheck`), the stock fresh-install body.
2. Rarely, the guest login (above): the account login to FRONTEND and the game-session handshake.
3. Workshop **reads** with the guest token and public parameters only: list type, rank, sub-type, tag, counts, the
   previous official cursor, ids taken from earlier official answers, and (only with `Search` on) the typed keyword.
4. **File GETs** from the public file server by path (previews, creator icons, item files); no body.
5. Fixed headers (the Unity user agent, which also replaces Android's default user agent that would name the phone
   model, the Unity version, the form content type for POSTs, `Accept-Encoding: identity`) plus what the platform adds.
   No cookies.

Unavoidable: the phone's public IP address and its TLS fingerprint reach the official servers and Amazon; DNS goes to
the phone's resolver. The official side learns about one new guest account tied to the random id and that IP, as with
any fresh install.

**Never sent:** the player's account, avatar id, nickname, any local id or token, the phone's real device id, Android id,
model or OS build, the save, logs, the locale, cookies, and the client's own request bytes. The live proxy never
forwards a client body: it reads the few public fields it needs and builds each official request from scratch with a
typed builder.

**How this is enforced:** every HTTP request passes the send gate of `Cnr.Official` (`GatePolicy.Live`: reads A1-A9
and file GETs G1-G3 only, with no row for any write) on its final bytes; every game-session frame passes `KbeGate`. The
live gallery never holds a raw sender or socket, only these gated objects. HTTPS host checks are by name (DNS happens
inside Java); game-session addresses must be public (a router answer pointing at loopback or a private network is
refused, so the guest client can never reach the game's own local server). Tests drive every ugc method of the client
through the local server with marker values and check that no marker and no write ever reaches the fakes; IL scans pin
where outbound code may exist.

## What is stored on the phone

All in `<files>/cnr-data/workshop-live/` (the app's internal storage, not readable by other apps, never copied to the
external log mirror):

| file | contents |
| --- | --- |
| `guest.json` | the random id, the fixed generic device strings, the Greetings channel found, login times, last outcome, the unusable mark |
| `session.json` | the guest token and when it was obtained |
| `seen.bin` | official ids seen in official answers (ids only, capped), so later reads only use ids that came from the official side |
| `cache/` | previews, creator icons and item files, 200 MiB by default (`CacheMiB`, 16-1024), oldest unused dropped first; a changed item checksum or version refreshes the entry |
| `ended.json` | written once the official side is gone after the shutdown (below) |

Logs only ever say `guest: present` / `guest: created` and `token: present (n chars)`; never the random id, the token,
the account name or the game-session address.

## Switching it off

Any one of these stops all live traffic at once (the gallery is then the local gallery, byte for byte as without the
feature):

- the status page (`http://127.0.0.1:15030/cnr/status` on the phone): **Switch the live workshop off** / **Switch it back
  on** (writes or deletes the internal marker);
- the marker file `cnr_no_live_workshop` in the app's files folder, or in `Android/data/com.joydo.minestrikenew/files/`
  (reachable with some file managers); the HTTPS bridge in libcnrboot checks it too, before every request;
- `online.json` → `LiveWorkshop.Enabled: false`. Other settings there: `Search` (default false), `CreatorIcons`
  (default true), `CacheMiB` (default 200), `Shadows` (official custom-mode maps, default true).

Automatic pauses: after 3 failures in a row live pauses for 10 minutes; a rate-limit or duplicate-request answer pauses
it for at least 5 minutes. The status page shows the state, the last outcome, the cache size and the guest/token
presence (never their values). Builds without the HTTPS bridge (an older loader, the desktop server) simply have no
live feature.

## After the shutdown

- From **16 January 2027** (device clock), the first failure of the "unreachable" kind (DNS, connect, TLS, router error,
  maintenance) writes `ended.json` and live stays off for good. Deleting that file allows one new attempt.
- From **1 February 2027** (the official certificate's expiry) nothing is sent at all, whatever the files say: an
  abandoned domain could later serve something else.
- Copies already made stay; the gallery is the local gallery.

## Open points and risks

- **GB1, the main unknown:** the official reading token may be bound to the live game-session connection. Decision 3
  says to close it after the token, so every read could be refused. Only a device run can tell (checklist item 9). If
  it happens, live switches itself off and the status page says `TOKEN_REJECTED`; keeping the connection open or
  logging in per batch would each need a new decision by the player. Neither is built.
- **LU1:** may the typed search keyword be sent? Default off.
- The guest login being accepted at all, risk-control locks, and rate limits on the official side (all I).
- The Greetings channel must be found in the installed game (checklist item 6).
- JNI from NativeAOT threads, TLS on old CA stores or inspecting networks, and the client's own timeouts on lists and
  copies (all expected to be fine; device soak and timings in the checklist).
- Mobile data use: bounded by the cache and the switches.

## Device checklist (Samsung S22)

Every item: **expected; to be confirmed on a device.** Logs to send: `adb logcat` (`CNRBOOT` lines) and
`cnr-data/logs/cnr-*.log` (`[live]` lines). Do not send `workshop-live/` (it holds the guest and its token).

| # | Check | How to see it | Result |
| --- | --- | --- | --- |
| 1 | Game start with the new build: the bridge is handed over and nothing live happens yet; the game's own login is as fast as before | logcat `CNRBOOT https: transport handed to libcnrsrv`; server log `live official workshop ready (nothing is sent until the gallery is opened)`; no `https:` request lines until the workshop is opened | |
| 2 | `android.permission.INTERNET` in the manifest | answered from the delivered split (present) | done |
| 3 | Status page **Check the HTTPS bridge** | result `E_IO as expected (the platform refuses plain http)`; logcat names `java.net.UnknownServiceException`; the bridge-echo line lists the request properties (User-Agent = the Unity constant, no Dalvik/model string, X-Unity-Version, Accept-Encoding identity, no Cookie) | |
| 4 | First workshop open: router and guest | server log `router OK`, `guest: created`, `[L1] ... first-launch shape`, `guest login OK; token: present (n chars); game session closed after the token`; the random id and the token appear nowhere in logcat or the external log mirror | |
| 5 | The first tab shows own shares, then official items, within about 6 s (or on the next tab switch); scrolling pages through several official pages; official-only boards are filled | on screen | |
| 6 | The Greetings channel is found in the installed game | no `NO_BUSINESS_ID` line in the server log | |
| 7 | The game-session login works from inside the game process, and its sockets close right after the token | the item 4 log line; `adb shell ss -tn` shows no connection to port 20013 or the baseapp afterwards | |
| 8 | Selection window (30 per page): scroll; pages of 30 keep coming | on screen | |
| 9 | The first read with the token is accepted (the feature works) or refused (`TOKEN_REJECTED` on the status page: risk GB1, report back). Restart the game: no new login (stored token reused) until a refusal or 24 h | server log; status page `guest logins in this run: 0` after the restart | |
| 10 | A board whose length is a multiple of 12 ends cleanly, with no repeated first page | on screen | |
| 11 | Previews and creator icons load; a second visit loads from the cache (no new `https:` lines); airplane mode mid-browse: tiles fall back, the gallery stays usable, no hang, no crash | on screen, logcat | |
| 12 | "Use" an official weapon, skin, map, armor, map prefab and suit: they appear in own files, work in game, and keep working in airplane mode and after deleting `workshop-live/cache/`; only file GETs (and a by-id read when the item was not cached) are logged for the copy, never an official copy call | on screen, server log | |
| 13 | Opening the store's custom-works list may make the first live call (expected) | server log | |
| 14 | Join a room on an official custom-mode map twice, the second time in airplane mode: the map loads both times | on screen | |
| 15 | Open an official creator's page: their works are listed; no sign-in prompt | on screen | |
| 16 | Rate, follow, recommend, report an official item: all local, no outbound line. Soak: 15 min of fast scrolling, no crash, memory stable | server log, logcat | |
| 17 | Status page **Switch the live workshop off** (or the marker file): the gallery is the local gallery and there are zero outbound connections; **Switch it back on** restores it | status page, `adb shell ss -tn` or a firewall app | |
| 18 | After 16 January 2027: the first failed attempt writes `ended.json`; later opens are local-only at once | server log `the official workshop is gone` | |
