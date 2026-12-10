# Workshop archive: step 1, the probe

The official Cops N Robbers servers close on **16 January 2027**. After that, the public workshop (the weapons,
skins, maps, armors and other creations players shared) is gone. The plan is a **one-time, read-only copy of the
public workshop on your PC**, made before the shutdown, which the patched game can later show offline.

This page covers **step 1 only: the probe**. It takes a few seconds and finds out whether the official server lets
anyone read the workshop lists without logging in. Everything else depends on that answer, so please **run it now**
and send the result back (see [What to send back](#what-to-send-back)). The full archive run comes in a later release
of the tool; it can only be built once we know the probe's answer.

Expected; to be confirmed by your probe result. Nobody on the project can run the probe for you: the official port
is blocked from our build machines.

## What the probe does

It sends **at most two requests**, in this order, and stops at the first problem:

1. `POST https://cnrfps-ga.jdgames.us:15030/router/ServerCheck` — the same "which servers are there?" question
   the game asks when it starts. The body holds two constants only: the platform `GOOGLEPLAY` and the game version
   `v18.6.0` (21 bytes). The answer names the workshop service (`FRONTEND`) and the file server (`S3`).
2. `POST {FRONTEND}/api/ugc/GetShareFileRank` — the first page of the **Weapon / Hot** list, 12 items, exactly as
   the game's workshop tab asks for it, but **with no login token at all**.

Nothing else: the probe downloads no file (no preview picture, no creation). Whether downloads from `S3` work is
expected (they need no login in the game; expected; to be confirmed) and is tested by the full archive run.
The router address is fixed in the tool; there is no option to change it.

Run `--dry-run` first if you want to see every request, header and body byte before anything is sent.

### What it never sends

- no login, no account, no guest account, no game session, no token, no password;
- no device id, Android id, PC name, user name, language or region;
- nothing from your game, your save or your phone (the tool never reads them);
- no write of any kind: no upload, copy, download counter, rating, view, follow, recommendation, report, vote or
  search keyword.

This is enforced in the code, not only promised: every request passes one **send gate** that checks the final
bytes against a short allow list (host from the router answer only, method and path, the exact message type,
token absent, every field within bounds, every id taken from an earlier official answer). The tool has no login or
upload code to begin with, and tests check that none of the 47 kinds of workshop write can be sent in any form.

What cannot be avoided: like any visit to a website, the official server (and Amazon, which hosts it) sees your
PC's public IP address, and your DNS resolver sees the server names.

## How to run it

You need a network where **outgoing port 15030 is open**. Home networks and phone hotspots usually are;
office, school and some public Wi-Fi networks often block it.

### With the ready-made program (no .NET needed)

There is one zip per system: `workshop-archive-win-x64.zip` (Windows on Intel/AMD), `workshop-archive-linux-x64.zip`
(Linux on Intel/AMD) and `workshop-archive-osx-arm64.zip` (Macs with an Apple chip, M1 or later). Each holds a single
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

**macOS:** the program is not notarized, so macOS blocks it when it comes from a download. Clear the download mark
once, then run it:

```bash
xattr -d com.apple.quarantine cnr-workshop-archive
chmod +x cnr-workshop-archive
./cnr-workshop-archive probe --dry-run       # optional: show what would be sent
./cnr-workshop-archive probe
```

The program is the same code as in the repository (`scripts/build.sh publish-workshop-archive`), built as one
self-contained file. It installs nothing, reads nothing from your game, save or phone, and writes only into its
output folder.

### From the repository (with .NET 10)

You need **.NET 10** (the same requirement as for patching; see [PLAYER-SETUP.md](PLAYER-SETUP.md)) and this
repository.

**Linux or macOS** (from the repository folder):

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
| `--router-language <1-13>` | only if a probe said ROUTER_FAILED with `Param_Error`: also send this language number (1 = English) in the router check |
| `--reprobe` | probe again within 24 hours of a REJECTED or ACCEPTED_EMPTY result (the tool waits 24 hours by default, so nobody hammers the server by accident) |

There is deliberately no option to skip certificate checks: if a company or school proxy breaks the encrypted
connection, the result is UNREACHABLE.

If your PC uses a proxy (the system proxy setting), the tool uses it too. It still looks up the official server
names itself first and refuses to send if a name points into a private network; if your PC cannot look up names
without the proxy, the result is UNREACHABLE.

## The results

| result | exit code | meaning | what to do |
| --- | --- | --- | --- |
| ACCEPTED | 0 | the workshop answered a list without any login | send `probe-decision.json`; the full archive should be possible (expected) |
| ACCEPTED_EMPTY | 15 | accepted without a token, but no usable item came back | send `probe-decision.json` |
| REJECTED_AUTH | 10 | the server wants a login session for listing. The tool will not log in; nothing else was sent | send `probe-decision.json`; any further step needs your explicit decision |
| REJECTED_OTHER | 14 | refused, or an unexpected answer | send `probe-decision.json` |
| ROUTER_FAILED | 11 | the router answer could not be used | try again later; send `probe-decision.json` if it repeats |
| MAINTENANCE | 13 | the servers report maintenance | try again later |
| UNREACHABLE | 12 | no answer at all (port 15030 blocked, DNS, TLS, timeout) | try a home network or a phone hotspot |

Other exit codes: 2 a mistyped option, 3 refused before sending anything (the 24-hour rule, or the date guard
below), 4 an internal error caught by the send gate (nothing was sent; please report it), 30 cancelled with Ctrl-C.

From 17 January 2027 the tool warns that the servers have closed. From **1 February 2027** it refuses to send
anything: the official certificate expires then, and the address could later belong to someone else.

## What to send back

Send **only `workshop-work/probe-decision.json`** to the project (attach it to an issue or a message).

It holds **no personal data**: no IP address, no PC or user name, no account and no token. It contains the tool
version, the time, the router's answer code, the server group names and the official FRONTEND and S3 addresses,
for each request its URL, size, a hash of the tool's own constant body and the HTTP status, the decision, how many
items the list held and which fields the items carried. If a request failed, only the kind of failure is written
(for example `Dns` or `Connect`), never the error text, which could name your proxy or network; the full text is
shown on the screen only.

**Keep the other files to yourself**: `router_reply.bin` and `probe_reply.bin` are raw answers of the official
server. They are only for you; the project does not want or host
them, and they must not be committed anywhere.

## Timeline

- **Now:** run the probe (seconds) and send `probe-decision.json`.
- **Then:** if the result is ACCEPTED, a later release adds the full archive run (it can take a day or more; start
  it as early as possible, by 2 January 2027 at the latest).
- **16 January 2027:** the official servers close.
- **1 February 2027:** the tool refuses to run.
