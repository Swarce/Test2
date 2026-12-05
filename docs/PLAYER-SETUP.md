# Player setup

> Build 01 is a developer test: the game does not reach the lobby yet. This guide grows with each build.

## What you need

- Your phone with Cops N Robbers 18.6.0 installed from Google Play, and USB debugging enabled.
- A computer with `adb` (Android platform-tools), a JDK 17+ (for `keytool`) and Android build-tools
  (`apksigner`), and .NET 10 to build the tools (later releases ship ready-made tools).

## 1. Copy your game from the phone

```bash
mkdir game && cd game
for p in $(adb shell pm path com.joydo.minestrikenew | sed 's/package://'); do adb pull "$p"; done
```

You get `base.apk` and `split_config.arm64_v8a.apk` (maybe more `split_config.*.apk`; keep them all).

## 2. Copy the extra content pack (`ff_late`)

Google Play downloads part of the game after install (an "asset pack" named `ff_late`). It is stored with
the app's files in `assetpacks/ff_late/1362/1362/`. Copy that whole `ff_late` folder to the computer with
a backup tool or file manager that can reach it. Open the game once on Wi-Fi first, so the download is
complete.

## 3. Patch

```bash
cnr-patch --input game --ff-late ff_late
```

The first run creates your signing key in `~/.config/CNR/`. **Back up that folder**: every future build must
be signed with the same key to install over the current one and keep your progress.

## 4. Install

Uninstall the Play version first (the patched app is signed with your key, so Android will not install it
over the Play one). This deletes the app's local data.

```bash
adb install-multiple deliver/cnr-b01-*.apk
```
