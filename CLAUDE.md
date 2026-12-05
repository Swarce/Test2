# Notes for AI agents

Read [docs/BRIEF.md](docs/BRIEF.md) first: it holds the goal and the ground rules, which always apply.
In short:

- No game files in the repo, ever (APK, libraries, assemblies, decompiled code, data, keys, rebuilt schemas).
  Tests that need the game read the local copy through `CNR_XAPK`, `CNR_FF_LATE`, `CNR_PROTOS` and skip
  without them.
- The player patches their own copy; we never ship a patched game.
- The signing key lives outside the repo (`~/.config/CNR/`); `deliver/` is git-ignored.
- No real payments, no tracking; analytics/ads/crash endpoints are accepted and dropped.
- Never claim something works before a device log shows it: write "expected; to be confirmed on a device".
- Real user data only from logs the user sends; synthetic data everywhere else.

Process: one build at a time (`BuildInfo.Build`, branch `wip/bNN`, "Build NN" in `docs/STATUS.md`, one PR
using `.github/pull_request_template.md`). Research, design, implement, two independent reviews
(correctness/equivalence, behaviour/risk), fix findings. `scripts/build.sh` is the single entry point.
Code rules are in [docs/MODULES.md](docs/MODULES.md).
