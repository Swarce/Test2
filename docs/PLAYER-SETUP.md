# Player setup

> **Still a test setup.** The current builds run the server inside the game, so the phone needs no computer once
> installed; what works on a device is listed at the top of [STATUS.md](STATUS.md#current-state). One step is not
> in the repository's tools yet: adding the embedded server split (step 5) is done by hand. Following these steps
> replaces the Play version on your phone. Only do it if you are testing, or after you have done the backup and read
> the rollback section.

## What you need

- Your phone with Cops N Robbers 18.6.0 from Google Play, and USB debugging on.
- A computer with `adb` (Android platform-tools), a JDK 17+ (`keytool`), Android build-tools (`apksigner`)
  and .NET 10 to build the tools from this repository (`scripts/build.sh build`). Later releases will ship
  ready-made tools.

## 0. The official workshop (live until 16 January 2027)

Builds with the live workshop show the official public workshop (other players' shared weapons, skins, maps...) next
to your own shares while you browse, until the official servers close; anything you download becomes your own local
copy that keeps working afterwards. It uses one throwaway guest made by the patched game itself with a random id (never
your account or your phone's real id), only reads, and can be switched off on the status page. Details:
[design/workshop-live.md](design/workshop-live.md). Expected; to be confirmed on a device. The earlier PC probe tool
is described in [workshop-archive.md](workshop-archive.md); you do not need it.

## 1. Before you change anything

- If you still play online before 16 January 2027 and your account is a guest account, link it to Google or
  Facebook in the game first. Uninstalling the Play version deletes the app's local data, and a guest login
  may not come back.
- Keep the files from steps 2 and 3 safe: they are your copy of the game and your way back.

## 2. Copy your game from the phone

```bash
mkdir game && cd game
for p in $(adb shell pm path com.joydo.minestrikenew | sed 's/package://'); do adb pull "$p"; done
cd ..
```

You get `base.apk` and `split_config.arm64_v8a.apk` (maybe more `split_config.*.apk`; keep them all).

## 3. Copy the extra content pack (`ff_late`)

Google Play downloads part of the game after install: an asset pack named `ff_late` (53 files, about
93 MB), stored with the app's private files under `assetpacks/ff_late/1362/1362/`. Open the game once on
Wi-Fi first so the download is complete.

**Only needed when your base APK lacks the pack's bundles.** The patcher turns Play Asset Delivery off in every
base it makes (research note 05, "PAD off in every patched base") and checks whether every bundle the pack lists is
inside the APK: if so, its report says `asset packs: all … bundles … are already inside the APK` and no `ff_late` copy
is needed. If bundles are missing, it stops and asks for `--ff-late`; then a copy is needed, and **this has no
tested, documented method yet**: the folder is in app-private storage, which normal file managers and `adb backup`
cannot read on current Android versions; tools with root or elevated access can. A patched (re-signed) app never gets
this pack from Google Play.

## 4. Patch

```bash
CNR_XAPK=game CNR_FF_LATE=path/to/ff_late scripts/build.sh patch
```

`scripts/build.sh patch` asks for `CNR_FF_LATE`. Without a copy (step 3), build once and call the patcher directly:
`scripts/build.sh build && dotnet patcher/bin/Release/net10.0/cnr-patch.dll --input game --out deliver`.

The first run creates your signing key in `~/.config/CNR/`. **Back up that folder.** Every future build must
be signed with the same key to install over the current one and keep your progress. If an install ever fails
with `INSTALL_FAILED_UPDATE_INCOMPATIBLE`, the key is different: restore the folder and patch again. **Do not
uninstall to get around it**; that deletes the game's data.

## 5. Add the embedded server

The game needs the server inside the app: the arm64 config split must carry `libcnrsrv.so` and `libcnrboot.so`, with
`libmain.so` loading the loader. **This is a manual step outside the repository's tools for now** (how the libraries
are built and packed: [DEV-LOOP.md](DEV-LOOP.md#embedded-build)). The split must be signed with your key, like the
base from step 4.

## 6. Install (first time) and play

The patched app is signed with your key, so Android will not install it over the Play version. Uninstall the
Play version once (this deletes its local data), then install the patched base with the embedded split:

```bash
adb uninstall com.joydo.minestrikenew
adb install-multiple -r deliver/cnr-b01-base.apk path/to/embedded-config.arm64_v8a.apk
```

Then start the game on the phone; no computer is needed while playing. Saves and logs are in the app's files
(`cnr-data/`); see [DEV-LOOP.md](DEV-LOOP.md#logs) for the logs to collect. Later builds install the same way over
this one (`-r` keeps your data).

Developers can instead install the patcher's own split (`scripts/build.sh install`) and run the server on the
computer (`scripts/build.sh server`), as described in [DEV-LOOP.md](DEV-LOOP.md).

## Going back to the original

Uninstall the patched app, then reinstall your copy from step 2:

```bash
adb uninstall com.joydo.minestrikenew
adb install-multiple game/*.apk
```

The original then needs Google Play to deliver `ff_late` again, which works only while the game is still
listed.
