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

## PC dev loop: patch, install, run the server on the computer (phone on USB with USB debugging on)

The standalone `cnr-server` runs the same `GameServer` as the phone build; the phone reaches it through `adb reverse`.
The build the player installs carries the server inside the app instead (next section).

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

## Embedded build

What the phone runs: `libcnrsrv.so` (the server, NativeAOT `linux-bionic-arm64`) and `libcnrboot.so` (the C loader),
both in the arm64 config split. Nothing below puts game data into the repo: the generated files are git-ignored and
the libraries go to the player privately.

1. **Generated inputs** (git-ignored, from your own copy; each generator keeps an existing output when it cannot read):
   - `CNR_BAKED=<extractor output> CNR_XAPK=<your copy> scripts/build.sh build` runs `tools/gen_baked_tables.py`
     (client-baked online tables), `tools/gen_armor_types.py` and `tools/gen_weapon_grades.py` (armor-type and
     weapon-grade fallback snapshots; UnityPy). Without them the features use their documented fallbacks.
   - `scripts/build.sh research` (or `tools/research/cnr-research svcmap` then `endpoints`) writes
     `build/research/endpoints.json`, which `Cnr.Services` embeds when it exists (`-p:CnrEndpointsJson=<path>`
     overrides the location). Without it the embedded server falls back to the naming rules.
2. **NativeAOT publish** with the Android NDK (r27c). The .NET 10 SDK does not resolve the bionic ILCompiler packs by
   itself, so two small files outside the repo supply them (they hold no game data):

   `ilchost.props` (adds the host ILCompiler for the restore):

   ```xml
   <Project>
     <ItemGroup Condition="'$(PublishAot)' == 'true'">
       <PackageReference Include="runtime.linux-x64.Microsoft.DotNet.ILCompiler" Version="10.0.15" />
     </ItemGroup>
   </Project>
   ```

   `nuget.aot.config` (package sources for the bionic runtime pack):

   ```xml
   <?xml version="1.0" encoding="utf-8"?>
   <configuration>
     <packageSources>
       <add key="nuget" value="https://api.nuget.org/v3/index.json" />
       <add key="dotnet10" value="https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet10/nuget/v3/index.json" />
       <add key="dotnet-experimental" value="https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet-experimental/nuget/v3/index.json" />
     </packageSources>
   </configuration>
   ```

   ```bash
   NDK=/path/to/android-ndk-r27c; BIN=$NDK/toolchains/llvm/prebuilt/linux-x86_64/bin
   SYSROOT=$NDK/toolchains/llvm/prebuilt/linux-x86_64/sysroot
   BIONIC=~/.nuget/packages/microsoft.netcore.app.runtime.nativeaot.linux-bionic-arm64/10.0.15/runtimes/linux-bionic-arm64
   HOSTILC=~/.nuget/packages/runtime.linux-x64.microsoft.dotnet.ilcompiler/10.0.15
   P=hosts/embedded/Cnr.Embedded.csproj
   dotnet restore $P -r linux-bionic-arm64 -p:PublishAot=true \
     -p:CustomBeforeMicrosoftCommonProps=/path/to/ilchost.props --configfile /path/to/nuget.aot.config
   dotnet publish $P -c Release -r linux-bionic-arm64 -p:PublishAot=true --no-restore \
     -p:CustomBeforeMicrosoftCommonProps=/path/to/ilchost.props --configfile /path/to/nuget.aot.config \
     -p:IlcHostPackagePath=$HOSTILC -p:IlcFrameworkPath=$BIONIC/lib/ -p:IlcFrameworkNativePath=$BIONIC/native/ \
     -p:SysRoot=$SYSROOT -p:CppCompilerAndLinker=$BIN/aarch64-linux-android24-clang \
     -p:ObjCopyName=$BIN/llvm-objcopy -p:LinkerFlavor=lld
   cp hosts/embedded/bin/Release/net10.0/linux-bionic-arm64/publish/Cnr.Embedded.so out/libcnrsrv.so
   patchelf --set-soname libcnrsrv.so out/libcnrsrv.so
   ```

   The library exports `cnr_start`, `cnr_stop`, `cnr_set_native_transport` and `cnr_game_state`
   (`llvm-objdump -T`). Background: [design/embedded-server.md](design/embedded-server.md).
3. **Loader**: `CNR_NDK=/path/to/android-ndk-r27c hosts/embedded/native/build-boot.sh <outdir>` runs every host
   self-test, the JNI glue test and builds `<outdir>/libcnrboot.so`. Without `CNR_NDK` it runs the host self-tests
   only (`scripts/build.sh build` does that).
4. **Packaging is manual and outside the repo for now**: both libraries go into the arm64 config split next to
   `libmain.so` (stored), `libmain.so` gets a `DT_NEEDED` entry for `libcnrboot.so`, then `zipalign -f -p 4` and
   `apksigner` (v1/v2/v3) with the same key as the base (`~/.config/CNR/`). The patcher does not do this step.

## Logs

- Server: `cnr-data/logs/cnr-<date>-<time>.log` (one per start), and `http://127.0.0.1:15030/cnr/status`.
- **Diagnostics switch (every device test run needs it on).** A player build logs quietly by default: the loader
  installs only its functional hooks and leaves the Unity logger off after boot, so stock `Debug.LogError` lines and
  managed exception stacks do not reach the log. For a test run (and for any bug report), open the status page in the
  phone's browser (`http://127.0.0.1:15030/cnr/status`), press **Switch diagnostics on**, then fully restart the game:
  the server writes `files/cnr_diag`, and the loader reads it once at its next start (log line
  `switches: diagnostics ON`). The same page switches it off again. With adb you can also create or delete the empty
  file `files/cnr_diag` yourself.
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
