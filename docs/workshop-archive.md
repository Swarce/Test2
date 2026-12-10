# Workshop probe tool (PC)

`cnr-workshop-archive` is a small, read-only PC tool for the official Cops N Robbers workshop. It has three commands:
`probe` (no login at all), and the optional guest pre-flight `login` / `guest-check`.

> **The official workshop is now shown live on the phone.** The probe answered REJECTED_AUTH (listing needs a login),
> and you decided: one throwaway **guest** login like a fresh install's guest start (never your Google account, never
> your account, never your phone's real device id: a random id, one guest per install), the workshop shown **live on
> the phone** by the patched game's own built-in server until the shutdown on 16 January 2027, and strictly read-only
> beyond that login. The **PC archive (crawl, pack, import) is dropped** and will not be built. How the live workshop
> behaves, what it sends and stores, and how to switch it off: [design/workshop-live.md](design/workshop-live.md).
> Expected; to be confirmed on a device.

You do not need this tool for the live workshop. It stays for the record (`probe`) and as an optional way to try the
very same guest-login code on a PC first (`login`, `guest-check`).

Nobody on the project can run it for you: the official ports are blocked from our build machines.

## What the probe does

It sends **at most two requests**, in this order, and stops at the first problem:

1. `POST https://cnrfps-ga.jdgames.us:15030/router/ServerCheck` — the same "which servers are there?" question
   the game asks when it starts. The body is byte for byte what a fresh install of the game sends, four constants
   only: language `1` (English), platform `GOOGLEPLAY`, game version `v18.6.0` and terms version `v0.0.0` (31 bytes). The answer names the workshop service (`FRONTEND`) and the file server (`S3`).
2. `POST {FRONTEND}/api/ugc/GetShareFileRank` — the first page of the **Weapon / Hot** list, 12 items, exactly as
   the game's workshop tab asks for it, but **with no login token at all**.

Nothing else: the probe downloads no file (no preview picture, no creation). The router address is fixed in the
tool; there is no option to change it.

Run `--dry-run` first if you want to see every request, header and body byte before anything is sent.

### What the probe never sends

- no login, no account, no guest account, no game session, no token, no password;
- no device id, Android id, PC name, user name, language or region;
- nothing from your game, your save or your phone (the tool never reads them);
- no write of any kind: no upload, copy, download counter, rating, view, follow, recommendation, report, vote or
  search keyword.

This is enforced in the code, not only promised: every request passes one **send gate** that checks the final
bytes against a short allow list (host from the router answer only, method and path, the exact message type,
token absent, every field within bounds, every id taken from an earlier official answer). The probe has no login
step, the tool has no upload code to begin with, and tests check that none of the 47 kinds of workshop write can be
sent in any form.

What cannot be avoided: like any visit to a website, the official server (and Amazon, which hosts it) sees your
PC's public IP address, and your DNS resolver sees the server names.

## How to run it

You need a network where **outgoing port 15030 is open**. Home networks and phone hotspots usually are;
office, school and some public Wi-Fi networks often block it.

### With the ready-made program (no .NET needed)

There is one zip per system: `workshop-archive-win-x64.zip` (Windows on Intel/AMD) and `workshop-archive-linux-x64.zip`
(Linux on Intel/AMD). Only Windows and Linux are provided. Each holds a single
program file, `cnr-workshop-archive` (`cnr-workshop-archive.exe` on Windows), and this page. Unzip it into an empty
folder and open a terminal in that folder.

**Windows** (PowerShell or Command Prompt):

```powershell
.\cnr-workshop-archive.exe probe --dry-run   # optional: show what would be sent
.\cnr-workshop-archive.exe probe
```

Windows may warn that the program is from an unknown publisher (it is not signed): choose "More info", then "Run
anyway".

**Linux:**

```bash
chmod +x cnr-workshop-archive                # only if unzipping lost the permission
./cnr-workshop-archive probe --dry-run       # optional: show what would be sent
./cnr-workshop-archive probe
```

The program is the same code as in the repository (`scripts/build.sh publish-workshop-archive`), built as one
self-contained file. It installs nothing, reads nothing from your game, save or phone, and writes only into its
output folder.

### From the repository (with .NET 10)

You need **.NET 10** (the same requirement as for patching; see [PLAYER-SETUP.md](PLAYER-SETUP.md)) and this
repository.

**Linux** (from the repository folder):

```bash
scripts/build.sh workshop-archive probe --dry-run   # optional: show what would be sent
scripts/build.sh workshop-archive probe
```

**Windows** (PowerShell, from the repository folder):

```powershell
dotnet run --project tools\workshop-archive\Cnr.WorkshopArchive -c Release -- probe --dry-run
dotnet run --project tools\workshop-archive\Cnr.WorkshopArchive -c Release -- probe
```

(In Git Bash on Windows, the Linux commands work too.)

The result goes into the folder `workshop-work` (change it with `--out <folder>`). The last lines of the output
say what happened in plain words.

### Options

| option | what it does |
| --- | --- |
| `--dry-run` | print every request it would send; send nothing, write nothing |
| `--out <folder>` | output folder (default `workshop-work`) |
| `--router-language <1-13>` | send this language number instead of the default 1 (English) in the router check |
| `--reprobe` | probe again within 24 hours of a REJECTED or ACCEPTED_EMPTY result (the tool waits 24 hours by default, so nobody hammers the server by accident) |

There is deliberately no option to skip certificate checks: if a company or school proxy breaks the encrypted
connection, the result is UNREACHABLE.

If your PC uses a proxy (the system proxy setting), the tool uses it too. It still looks up the official server
names itself first and refuses to send if a name points into a private network; if your PC cannot look up names
without the proxy, the result is UNREACHABLE.

## The guest commands (optional pre-flight)

`login` and `guest-check` use the same shared code as the phone's live workshop (`server/Official` in the repository):

- `login`: the router check and, only when no valid reading pass is stored, **one** guest login: the account login
  (`POST {FRONTEND}/api/account/ReqLogin`, byte for byte the shape a fresh install sends, with a random 32-character id
  made by the tool as account name, password and device id) and the game-session handshake (TCP to the router's
  game-session server and the second server it names: hello, login, hello, loginBaseapp, at most one keep-alive tick
  each, nothing else), which hands out the reading pass. Both connections are closed at once.
- `guest-check`: the same, then **one** Weapon / Hot list page with the reading pass. It writes
  `guest-decision.json` (no personal data, no guest id, no token).

Rules enforced by the send gates (tests check every one): at most one login per run and at most **3 per 24 hours** per
folder; a stored reading pass is reused for up to 24 hours instead of logging in again; a lock or ban answer marks the
guest unusable and nothing is ever sent for it again; no other account method, no game-session call beyond the
handshake, and no write of any kind. The first run needs the game's public Greetings constant once (your own game file
with `--game-file`, or `CNR_XAPK`, or `--business-id`); `--dry-run` shows every byte with placeholders.

The guest lives in `<out>/guest/` (`guest.json`: the random id and generic device strings; `session.json`: the
reading pass). Neither is your data, but **do not post that folder**, and do not start a new folder to get a second
guest. Outgoing ports 15030, 15443 and 20013 (and the second game-session port) must be open. Expected; to be confirmed
by your run.

## The results

| result | exit code | meaning | what to do |
| --- | --- | --- | --- |
| ACCEPTED | 0 | the workshop answered a list without any login | send `probe-decision.json` |
| ACCEPTED_EMPTY | 15 | accepted without a token, but no usable item came back | send `probe-decision.json` |
| REJECTED_AUTH | 10 | the server wants a login session for listing. The tool will not log in; nothing else was sent | send `probe-decision.json`; any further step needs your explicit decision |
| REJECTED_OTHER | 14 | refused, or an unexpected answer | send `probe-decision.json` |
| ROUTER_FAILED | 11 | the router answer could not be used | try again later; send `probe-decision.json` if it repeats |
| MAINTENANCE | 13 | the servers report maintenance | try again later |
| UNREACHABLE | 12 | no answer at all (port 15030 blocked, DNS, TLS, timeout) | try a home network or a phone hotspot |

`login` / `guest-check` add: 0 OK, 16 GUEST_REFUSED or ACCOUNT_NAME_MISMATCH, 17 the game-session login failed
(KBE_*), 18 NO_TOKEN, 19 TOKEN_REJECTED, 20 GUEST_UNUSABLE, 21 LOGIN_BUDGET (the 3-per-24-hours rule), 22
SETUP_NEEDED (the Greetings constant is missing); 11-13 as above.

Other exit codes: 2 a mistyped option, 3 refused before sending anything (the 24-hour rule, or the date guard
below), 4 an internal error caught by the send gate (nothing was sent; please report it), 30 cancelled with Ctrl-C.

From 17 January 2027 the tool warns that the servers have closed. From **1 February 2027** it refuses to send
anything: the official certificate expires then, and the address could later belong to someone else.

## What to send back

If the project asks for a result, send **only the decision file** (attach it to an issue or a message):
`workshop-work/probe-decision.json` from `probe`, `workshop-work/guest-decision.json` from `guest-check`.

Neither holds **personal data** (and `guest-decision.json` holds no guest id and no token): no IP address, no PC or user name, no account and no token. `probe-decision.json` contains the tool
version, the time, the router's answer code, the server group names and the official FRONTEND and S3 addresses,
for each request its URL, size, a hash of the tool's own constant body and the HTTP status, the decision, how many
items the list held and which fields the items carried. If a request failed, only the kind of failure is written
(for example `Dns` or `Connect`), never the error text, which could name your proxy or network; the full text is
shown on the screen only.

**Keep the other files to yourself**: `router_reply.bin` and `probe_reply.bin` are raw answers of the official
server, and `guest/` holds the throwaway guest and its reading pass. They are only for you; the project does not want
or host them, and they must not be committed anywhere.

## Timeline

- **10 December 2026:** the probe answered REJECTED_AUTH; the PC archive was dropped in favour of the live workshop on
  the phone ([design/workshop-live.md](design/workshop-live.md)).
- **16 January 2027:** the official servers close.
- **1 February 2027:** the tool refuses to send anything.
