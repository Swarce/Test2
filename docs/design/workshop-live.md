# Live official workshop on the phone (read-only)

The official Cops N Robbers servers close on **16 January 2027**. Until then, the patched game shows the **official
public workshop live** (other players' shared weapons, skins, maps, armors, map prefabs and custom-mode maps) next to
the player's own shares, while the player browses. Anything the player "uses" (downloads) from it becomes the player's
**own local copy**, which keeps working offline and after the shutdown. The rest of the game stays offline.

This page describes the behaviour. The full design, with the reasoning, the byte-level shapes and the review that
corrected it, lives outside the repository (design §L and the §L checker; the held game session: design §K and the §K
checker); the code is in `server/Official`,
`server/WorkshopLive`, `hosts/embedded/Live` and the libcnrboot HTTPS bridge (see
[embedded-server.md](embedded-server.md), "HTTPS bridge for the live read-only workshop"; module map in
[MODULES.md](../MODULES.md)). The PC probe tool is described in [workshop-archive.md](../workshop-archive.md).

The guest login, the held game session and the live lists ran on the device in embLIVE1-3 (docs/STATUS.md, the
embLIVE2 and embLIVE3 device results; checklist items 2, 7, 9 and part of 24 below). Every other statement about the
official servers' behaviour on this page is **expected; to be confirmed on a device**. Nothing here was ever tested
against the official servers from the project's machines: they cannot reach the official FRONTEND or the game-session
server, and the tests use only synthetic fakes.

## Binding decisions (player, 10 December 2026)

1. **One throwaway anonymous guest** login is allowed, made exactly like a fresh install's guest start. Never Google
   Play sign-in, never the player's account, never the phone's real device id: the embedded server generates a
   **random** device id once, stores it, and reuses it. One guest per install, ever.
2. **Live on the phone only.** The embedded server asks the official workshop live while the player browses. The PC
   archive (crawl, pack, import) is dropped; the PC probe tool keeps working (`probe` only: it has no login, and the
   one guest exists only on the phone).
3. **Strictly read-only** beyond that guest login: no uploads, no official CopyShareFile / CopyShadowFile, no views,
   ratings, follows, reports, purchases, mail, chat or reward claims, and no game-session call beyond the login
   handshake and the stock keep-alive (decision 5).
4. **The rest of the game stays offline.**
5. **Keep the guest's game-session connection open while the workshop is in use** (decision of 10 December 2026, after
   the first device run; it replaces "close the connection as soon as the token arrives"). On it the phone sends
   **nothing but the stock client's own keep-alive** (the bare 2-byte tick, every 16 s, exactly as the game does), reads
   and throws away everything the server pushes without ever answering, and **closes it 2 minutes after the last
   workshop request**. No extra logins: a **fresh login only** when the token is refused, or when the workshop is used
   again after such a close (the old token dies with its session).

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
- **Every tile, preview and download works for every item** (embLIVE2 fix): the client reads each item's
  `extraData` (tags and coupon price) without checking that it is there. Items without tags used to go out without it,
  and every tile, preview, download button, follow and list callback of such an item threw in the client (266 errors
  in embLIVE2: 209 in tiles, preview, download and follow, 57 in the list callbacks; tiles stopped refreshing while
  scrolling). Every item the server sends, official or your own, now carries `extraData` (the tags as sent, never a
  coupon price, so no coupon dialog), and a weapon's property always carries its own `extraData` (the preview reads its
  level). Device-confirmed in embLIVE3: no client NullReferenceException (docs/STATUS.md, embLIVE3 device result).
- **Official suits** (polish tier 1, A1): a suit's `config` (ShareFileData field 23, `SuitConfig{1 items rep
  SuitItem{1 shareId, 2 type, 3 subType}}`) names its items by official share id. Those ids are mapped like every other
  official id (other bytes kept as sent; an item that cannot be mapped is dropped), so the suit preview
  (`BatchDownloadShareFiles`) and "use suit" (`BuySuit`) ask for ids the server can map back. The item ids of a suit
  are recorded as seen when the suit list arrives (with `SuitItem.type`, 1..12 and not Suit), so those items can be
  fetched by id even if the player never browsed them in a list; one item named in both forms is copied once. Before the fix they went out raw
  (embLIVE3: `0 of 5 snapshot(s)` and a client `KeyNotFoundException` per suit). A raw official id a phone kept from
  an earlier visit is still recognised when it is below 2^32 (own ids are avatarId*100000+n, about 1e12), is not one
  of your shares and an official answer handed it out; the answer then carries the id the client sent. Expected; to be
  confirmed on a device.
- **Version history** (polish tier 1, A4): the panel asks with `cursorId` 0xFFFFFFFF, decreasing, count 10
  (`UGCPreviewWindow::ShowDetailPanel` 0x2F8ABFC): the cursor is a version bound, not an offset. Your own items list
  the versions below the cursor newest first (increasing: above it, oldest first); official items read the history live
  once the gate accepts 0xFFFFFFFF as the first page, and later pages only with a version an earlier answer listed for
  that item. Before the fix every answer was `0 version(s)`. Expected; to be confirmed on a device.
- **When anything fails** (no network, a slow answer, the official side refusing): the player simply sees fewer items
  (the local gallery), a default tile instead of a preview, or a "download failed" message for a copy. Nothing hangs
  longer than its budget and no error is turned into a sign-in prompt.

The rookie-rewards tip (the "top five skins" request, count 5) stays local: it is a tooltip, not browsing.

## When traffic happens

- **Nothing at game start.** The game's own login to the local server never waits on anything live; no router call,
  login or socket happens until a workshop list is opened.
- **The first live-capable request** (normally the first workshop tab; the store's custom-works list counts too) starts
  the session in the background: the router check, then one guest login. That request waits at most 6 s and is
  otherwise answered from local data; the next request (tab switch, scroll) uses the session. Previews and other file
  GETs need only the router check, never a login.
- **While you are in the workshop** the game-session connection of that login stays open and the phone sends one 2-byte
  keep-alive on it every 16 s (the stock client's own heartbeat), nothing else. "In the workshop" (embLIVE2 fix) means
  two things: the game is in one of its workshop scenes (the gallery, any editor, the workshop's weapon test; the
  loader reports each scene change to the server, which only notes it), and every workshop request counts as use,
  your own files included (saving or deleting your own creation, opening your own files, a list, a page, a preview, a
  creator, a download). The session therefore stays open while you edit your own files. **2 minutes after you leave
  the workshop** (to the lobby, a match, the store) the connection is closed and the token forgotten. Sitting in the
  workshop scene for **30 minutes without any workshop request** closes it too (an idle player; open decision, see
  below). Coming back after a close logs in again (one login, about 3-4 s). Sending the game to the background counts as
  leaving the workshop (review R1: the loader also reports the stock `clientapp::OnApplicationPause`, because pausing
  changes no scene), so 2 minutes in the background close it the same way (`Idle ... the app is in the background`),
  or earlier as `Stalled` if Android freezes the app; coming back within 2 minutes keeps it open. A `Stalled` close
  after the connection was silent for a minute or more needs no 60 s wait below: the next request logs in at once.
- **A quick return after a close:** the official server needs about half a minute to release the previous session (on
  the embLIVE2 device run a login 30 s after the close was answered "busy", KBE code 8 `SERVER_ERR_BUSY`). So no new
  login is made until **60 s after the previous session closed** (`SETTLE: ...` in the log); meanwhile the lists you
  already saw are shown from the phone's memory, also when they are older than 10 minutes. If the server still answers
  "previous session still held" (code 8, or 10 `ACCOUNT_IS_ONLINE`), that is not counted as a failure: the next login
  waits 60, 90, then 120 s on top of the 60 s spacing (so 120, 150, then 180 s after the answered login), and after a
  4th such answer no login is made for 10 minutes, also on top of the spacing
  (`SESSION_STILL_HELD_REPEAT`, a diagnostic); cached pages are shown throughout. The stock client itself retries
  such a login every few seconds, up to five times; the guest is gentler. A close for a refused token keeps its "one
  login and one resend" without the 60 s wait.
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
  never cut short. A page the server already holds for that list is answered from it without a login (also after an
  idle close, and also when no login is possible at that moment); only a page it does not hold yet needs the token.
  An expired list is refreshed only when a login is possible right then; otherwise its pages are shown as they are
  (up to 60 minutes old; older lists are dropped), and a refresh that brings nothing keeps the old pages
  (embLIVE2: the Hot board and the recommendations were empty for a minute after a quick return).
  (The same "never cursor 0 with a full page" rule now also fixes a local board of exactly 12, 24, ... own
  shares that used to repeat.)

## The guest and its token

- **Identity:** 16 random bytes from `/dev/urandom` as 32 hex characters, made once by the server and written to
  `guest.json` before the first login is sent. Never derived from the phone, the player or the time. The device strings
  sent with the login are fixed generic values stored in `guest.json`, not the phone's model or OS build.
- **The login** is the stock fresh-install sequence: the account login (`/api/account/ReqLogin`, the random id as account
  name, password and device id, autoCreate on, the stock platform constants) and the game-session handshake (TCP to the
  router's game-session address and the baseapp it names; only the handshake messages, each at most once). The
  loginapp connection is closed; the baseapp connection is then **held** (decision 5): from that moment the send gate
  allows exactly one frame on it, the bare tick `CE 00`, at most once per 15 s. It needs the game's stock Greetings channel, which is read at run time from the player's own
  installed game (Unity's extracted metadata, else the installed APK) and checked against a hash; nothing game-derived
  is in the repository. If it is not found, the live feature is off (`NO_BUSINESS_ID`) and nothing is sent.
- **The token** lives **only in memory and only as long as its game session**. There is no `session.json` any more; a
  file left by an older build is deleted unread at the first workshop open (log: `old stored token deleted`). After a
  restart the first workshop open logs in again.
- **When the server ends the session** (it closes the connection, kicks the guest, stops answering the ticks, or
  destroys the guest's entity), the token is kept and used until it is refused; the first refusal then costs one login
  and one resend. Our own closes (2 minutes idle, a switch, the game stopping, a frozen app) drop the token at once.
- **Limits:** logins happen only when the player uses the workshop (never from a timer), **at least 60 s apart**, at
  most **8 per game run** and **16 per 24 hours** per install (the stock game itself logs in on every launch, after an
  app pause and on every reconnect). A request that would need a login sooner is answered local-only
  (`LOGIN_CAP: next login allowed in N s`); the next request after that logs in. So one local-only answer right after
  a refusal is expected, not a bug. A login that fails before its game-session step (no answer to the account login,
  a cancel, a switch-off) still counts against these limits but never blocks the next one. A request that arrives while
  another request's refusal is logging in again waits for that same login (never a second one).
- **A refused token** (HTTP 401, or a "token invalid" / permission-denied answer on a list; HTTP 403 and a
  permission-denied answer on a by-id read are ordinary failures, not token events) falls in one of three cases, each
  logged with its class, the token's age and good reads, and the game session's tick / ack counts:
  - `REFUSED_FIRST_READ`: the token of a login was refused on its very first read while its game session was open: the
    session is closed and **one** fresh login is made. Only when the next login's token is also refused on its first
    read, live is off for the run (`TOKEN_REFUSED_FIRST_READ`).
  - `EXPIRED`: the token's game session had already ended (the server's doing) or a close raced the read: one fresh
    login and one resend.
  - `DIED_WHILE_OPEN`: the token had worked and stops working although its game session is open and acking: the
    session is closed, one fresh login and one resend. Twice within 10 minutes, live is off for the run
    (`TOKEN_DIES_WHILE_CONNECTED`).
- If the official server keeps dropping the guest's session within minutes, the log and status page say
  `SESSION_DROPPED_REPEAT` (a diagnostic only; the login limits above bound the cost and live stays on).
- **A locked or banned guest** (account codes 3, 5, 17, 18, 19): the guest is marked unusable and live stays off for
  this install. **No second guest is ever made** without a new decision by the player.

## What leaves the phone (exact list; nothing else)

1. The router check (`POST https://cnrfps-ga.jdgames.us:15030/router/ServerCheck`), the stock fresh-install body.
2. Rarely, the guest login (above): the account login to FRONTEND and the game-session handshake.
3. While the workshop is in use: the **keep-alive** on the held game-session connection, the 2 bytes `CE 00` to the
   baseapp every 16 s, nothing else. **Nothing is answered:** everything the game server pushes on that connection is
   read and thrown away undecoded.
4. Workshop **reads** with the guest token and public parameters only: list type, rank, sub-type, tag, counts, the
   previous official cursor, ids taken from earlier official answers, and (only with `Search` on) the typed keyword.
5. **File GETs** from the public file server by path (previews, creator icons, item files); no body.
6. Fixed headers (the Unity user agent, which also replaces Android's default user agent that would name the phone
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
and file GETs G1-G3 only, with no row for any write) on its final bytes; every game-session frame passes `KbeGate`
(while the connection is held it accepts only the bare tick, at most once per 15 s; anything else is refused before the
socket). The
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
| `seen.bin` | official ids seen in official answers (ids only, capped), so later reads only use ids that came from the official side |
| `cache/` | previews, creator icons and item files, 200 MiB by default (`CacheMiB`, 16-1024), oldest unused dropped first; a changed item checksum or version refreshes the entry |
| `ended.json` | written once the official side is gone after the shutdown (below) |

Logs only ever say `guest: present` / `guest: created` and `token: present (n chars)`; never the random id, the token,
the account name, the game-session addresses or the guest's entity id.

## Switching it off

Any one of these stops all live traffic at once and closes the held game-session connection (the gallery is then the
local gallery, byte for byte as without the feature):

- the status page (`http://127.0.0.1:15030/cnr/status` on the phone): **Switch the live workshop off** / **Switch it back
  on** (writes or deletes the internal marker);
- the marker file `cnr_no_live_workshop` in the app's files folder, or in `Android/data/com.joydo.minestrikenew/files/`
  (reachable with some file managers); the HTTPS bridge in libcnrboot checks it too, before every request;
- `online.json` → `LiveWorkshop.Enabled: false`. Other settings there: `Search` (default false), `CreatorIcons`
  (default true), `CacheMiB` (default 200), `Shadows` (official custom-mode maps, default true).

The status-page switch and the pauses close the connection immediately; the marker file and `online.json` within about
15 s (the next check). Automatic pauses: after 3 failures in a row live pauses for 10 minutes; a rate-limit or
duplicate-request answer pauses it for at least 5 minutes. The status page shows the state, the last outcome, the cache
size, the guest/token presence (never their values), the game session (`game session: open 3 min 12 s (ticks 12, acks
12, last ack 4 s ago; idle 35 s of 120)` or `game session: closed 2 min ago (Idle, open 6 min 40 s)`) and the logins
(`guest logins: this run 2 of 8, last 24 h 3 of 16, next allowed now`). Builds without the HTTPS bridge (an older loader, the desktop server) simply have no
live feature.

## After the shutdown

- From **16 January 2027** (device clock), the first failure of the "unreachable" kind (DNS, connect, TLS, router error,
  maintenance) writes `ended.json` and live stays off for good. Deleting that file allows one new attempt.
- From **1 February 2027** (the official certificate's expiry) nothing is sent at all, whatever the files say: an
  abandoned domain could later serve something else.
- Copies already made stay; the gallery is the local gallery.

## Open points and risks

- **GB1, answered by the first device run:** the token kept working after the connection was closed, but only for a
  while (accepted about 11-12 s after the close, refused 55 s after it), and the old code then wrongly reported "refused
  on its first read" and switched live off for the run, so the gallery went empty ("it stops displaying any creations
  after a while"). Most likely the official server ends the guest's game session soon after its connection closes and
  the token dies with it. Decision 5 (keep the connection open while browsing) addresses it; the refusal handling no
  longer switches live off on a single refusal. Expected; to be confirmed on a device (checklist items 7, 9, 19-23).
- **New risk:** the official server might end a guest that only ticks (the stock client in the hall also sends a
  once-a-minute timer call, which the guest never sends). It would show as `game session closed: EOF` or `Kicked` and,
  when repeated, `SESSION_DROPPED_REPEAT`; the cost is bounded by the login limits.
- The phone's monotonic clock stops while the phone sleeps; after a long sleep the connection is usually gone and shows
  as a server-ended close (I).
- **Two constants for the player to confirm** (embLIVE2): 30 minutes in the workshop scene without any request closes
  the session (`WorkshopSceneIdleCap`), and 60 s after a close before the next login (`ReloginSettle`, estimated from
  two device logs: the old session answered reads 12 s after a close and was being released at 30 s).
- **LU1:** may the typed search keyword be sent? Default off.
- The guest login being accepted at all, risk-control locks, and rate limits on the official side (all I).
- The Greetings channel must be found in the installed game (checklist item 6).
- JNI from NativeAOT threads, TLS on old CA stores or inspecting networks, and the client's own timeouts on lists and
  copies (all expected to be fine; device soak and timings in the checklist).
- Mobile data use: bounded by the cache and the switches.

## Device checklist (Samsung S22)

Every item without a Result: **expected; to be confirmed on a device.** Logs to send: `adb logcat` (`CNRBOOT` lines) and
`cnr-data/logs/cnr-*.log` (`[live]` lines). Do not send `workshop-live/` (it holds the guest and its token).

| # | Check | How to see it | Result |
| --- | --- | --- | --- |
| 1 | Game start with the new build: the bridge is handed over and nothing live happens yet; the game's own login is as fast as before | logcat `CNRBOOT https: transport handed to libcnrsrv`; server log `live official workshop ready (nothing is sent until the gallery is opened)`; no `https:` request lines until the workshop is opened | |
| 2 | `android.permission.INTERNET` in the manifest | answered from the delivered split (present) | done |
| 3 | Status page **Check the HTTPS bridge** | result `E_IO as expected (the platform refuses plain http)`; logcat names `java.net.UnknownServiceException`; the bridge-echo line lists the request properties (User-Agent = the Unity constant, no Dalvik/model string, X-Unity-Version, Accept-Encoding identity, no Cookie) | |
| 4 | First workshop open: router and guest | server log `router OK`, `guest: created`, `[L1] ... first-launch shape`, `guest login OK; token: present (n chars); memory only`, then `game session held open for the workshop: only the stock keep-alive`; the random id and the token appear nowhere in logcat or the external log mirror | |
| 5 | The first tab shows own shares, then official items, within about 6 s (or on the next tab switch); scrolling pages through several official pages; official-only boards are filled | on screen | |
| 6 | The Greetings channel is found in the installed game | no `NO_BUSINESS_ID` line in the server log | |
| 7 | The game-session connection stays open while browsing and closes about 2 minutes after leaving the workshop | `adb shell ss -tn`: one connection to the baseapp while browsing, none 2-3 min after; server log `game session closed: Idle after ...` | done: held 825 s, closed `Idle` 120 s after leaving the workshop (server log; `ss` not checked) — STATUS.md, embLIVE3 device result |
| 8 | Selection window (30 per page): scroll; pages of 30 keep coming | on screen | |
| 9 | Official lists keep working for 10+ minutes of browsing: no `token refused` line; `game session: tick N sent ...; ack N ms` lines every 16 s. Restart the game: a new login on the first workshop open (no stored token) | server log; status page `guest logins: this run 1 of 8` after the restart | 10-minute part done: open 602 s, 37 ticks and 37 acks, 69 official reads, no 401 (STATUS.md, embLIVE2 device result); the restart part is open |
| 10 | A board whose length is a multiple of 12 ends cleanly, with no repeated first page | on screen | |
| 11 | Previews and creator icons load; a second visit loads from the cache (no new `https:` lines); airplane mode mid-browse: tiles fall back, the gallery stays usable, no hang, no crash | on screen, logcat | |
| 12 | "Use" an official weapon, skin, map, armor, map prefab and suit: they appear in own files, work in game, and keep working in airplane mode and after deleting `workshop-live/cache/`; only file GETs (and a by-id read when the item was not cached) are logged for the copy, never an official copy call | on screen, server log | |
| 13 | Opening the store's custom-works list may make the first live call (expected) | server log | |
| 14 | Join a room on an official custom-mode map twice, the second time in airplane mode: the map loads both times | on screen | |
| 15 | Open an official creator's page: their works are listed; no sign-in prompt | on screen | |
| 16 | Rate, follow, recommend, report an official item: all local, no outbound line. Soak: 15 min of fast scrolling, no crash, memory stable | server log, logcat | |
| 17 | Status page **Switch the live workshop off** (or the marker file): the gallery is the local gallery and there are zero outbound connections; **Switch it back on** restores it | status page, `adb shell ss -tn` or a firewall app | |
| 18 | After 16 January 2027: the first failed attempt writes `ended.json`; later opens are local-only at once | server log `the official workshop is gone` | |
| 19 | Leave the workshop for 3 minutes, come back: lists work again after one new login | server log `game session closed: Idle`, then a new `[L1]` and `guest login OK` | |
| 20 | Status page **Switch the live workshop off** while browsing: the connection closes within a second | server log `game session closed: LiveOff`; no baseapp connection in `adb shell ss -tn` | |
| 21 | Send the app to the background for 3 minutes from a workshop scene | server log `game session closed: Idle (no workshop use for 120 s; the app is in the background ...)` about 2 minutes after leaving (or `Stalled` if Android froze the app; then the next list logs in at once, no `SETTLE`); logcat `CNRBOOT trace: hooked clientapp::OnApplicationPause`; coming back within a minute keeps the session open | |
| 22 | If a `token refused` line appears, send the whole `[live]` block: it carries the class, the token's age and the tick / ack counts, which decide whether the token is tied to the session (H1) or has a fixed lifetime (H2) | server log | |
| 23 | A 30-minute browse: `guest logins: this run 1 of 8` on the status page; no `SESSION_DROPPED_REPEAT` | status page, server log | |
| 24 | Scroll the Hot board, the recommendations, a tag list and the selection window for several pages; open previews and press download on untagged official items | no `NullReferenceException` in `UGCItemInfo.InitUGCData`, `UGCPreviewWindow.ShowDetailPanel`, `OnDownloadBtnClicked` or `CallRemoteServiceAsCoroutine` in logcat; tiles keep their pictures; the download goes the normal (free) way, never a coupon dialog | no-NRE part done: no client NullReferenceException (STATUS.md, embLIVE3 device result); pictures and the free download path are open |
| 25 | Share one of your own creations (untagged and tagged), then find it in the gallery, open it, follow its author | on screen; no exception in logcat | |
| 26 | At start: the loader hands over the scene signal | logcat `CNRBOOT game state: libcnrsrv takes scene changes (workshop presence)` | |
| 27 | Stay in the workshop for 10 minutes editing your own files without opening a list | no `game session closed: Idle` while inside; status page `in the workshop for ...`; after going back to the lobby, `game session closed: Idle ... left the workshop 120 s ago` about 2 minutes later | |
| 28 | Leave the workshop and come back within a minute | server log `SETTLE: ...` (no login), the lists you saw are shown; about 60 s after the close one login with `re-login N s after the previous game session closed (Idle) -> OK` | |
| 29 | If `KBE_SESSION_STILL_HELD code 8` appears: send the `[live]` block (the `re-login N s after ...` lines pin how long the official server keeps a closed session) | server log; live stays on, no breaker count | |
| 30 | `a guest login is needed but not permitted now` appears at most once per reason every 15 s | server log | |
