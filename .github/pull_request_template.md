## Summary

<!-- What this build changes, in plain language. Link the "Build NN" section of docs/STATUS.md. -->

## Testing

<!-- Commands run (scripts/build.sh all, with/without CNR_* variables), results, and device results.
     Anything not yet seen on a device is "expected; to be confirmed on a device". -->

## Impact

<!-- What a player notices; install-over and save compatibility; risks and how they are contained. -->

## Checklist

- [ ] `BuildInfo.Build` bumped and branch is `wip/bNN`
- [ ] "Build NN" section in docs/STATUS.md, with a device checklist
- [ ] No game files or derived data (APK, libs, assemblies, decompiled code, dumps, rebuilt protos, keys) in the diff
- [ ] Tests pass without game files; real-game tests pass with `CNR_*` set
- [ ] Two independent reviews done (correctness/equivalence; behaviour/risk) and findings fixed
- [ ] Docs updated (protocol, research notes, design notes)
- [ ] No claim of "works" without a device log
