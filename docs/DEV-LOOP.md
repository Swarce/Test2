# Development loop

## Build and test

```bash
scripts/build.sh all
```

Real-game tests need your local files:

```bash
export CNR_XAPK=/path/to/game.xapk          # or a folder with base.apk + split_config.arm64_v8a.apk
export CNR_FF_LATE=/path/to/ff_late          # folder or zip copied from the phone
export CNR_PROTOS=build/research/protos/all.fds   # from: scripts/build.sh research
scripts/build.sh test
```

## Patch, install, run (phone on USB with USB debugging on)

```bash
scripts/build.sh patch      # writes deliver/cnr-b01-*.apk and the report
adb uninstall com.joydo.minestrikenew   # FIRST TIME ONLY, replacing the Play version (deletes its data)
scripts/build.sh install    # adb install-multiple + adb reverse for ports 15030 and 20013
scripts/build.sh server     # keep it running, then start the game on the phone
```

`adb reverse` lasts until the cable is unplugged or adb restarts; run `scripts/build.sh reverse` again
after that. With several devices attached, set `ANDROID_SERIAL`.

Never uninstall to fix a failed install. `INSTALL_FAILED_UPDATE_INCOMPATIBLE` means the APK was signed with
another key: restore `~/.config/CNR/` (or point `--key-dir` at it) and patch again.

## Logs

- Server: `cnr-data/logs/cnr-<date>-<time>.log` (one per start), and `http://127.0.0.1:15030/cnr/status`.
- Phone:

```bash
adb logcat -c && adb logcat -v time > cnr-data/logs/phone.log
```

Stop with Ctrl+C after the game stops progressing. Unity lines are tagged `Unity`; crashes `AndroidRuntime`
and `DEBUG`.

Send both files when reporting a device result. They can contain device ids; they are not committed.

## Research

```bash
python3 -m venv .venv && .venv/bin/pip install -r tools/research/requirements.txt
CNR_CPP2IL=/path/to/Cpp2IL.dll PYTHON=.venv/bin/python scripts/build.sh research
scripts/build.sh content    # endpoint table next to the server
```
