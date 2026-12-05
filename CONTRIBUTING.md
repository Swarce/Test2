# Contributing

1. Read [docs/BRIEF.md](docs/BRIEF.md) (ground rules) and [docs/MODULES.md](docs/MODULES.md) (code rules).
2. Work happens per build: branch `wip/bNN`, bump `BuildInfo.Build`, add a "Build NN" section to
   [docs/STATUS.md](docs/STATUS.md), open one PR with the template.
3. Every change: research note or design note first if behaviour is new, then code, then tests.
   `scripts/build.sh all` must pass with and without the `CNR_*` game variables.
4. Two independent reviews per build: one for correctness and equivalence with the client's expectations,
   one for behaviour and risk (what can break on a player's phone, data loss, privacy).
5. Never commit game files or anything derived from them (rebuilt protos, endpoint tables, dumps). The
   `.gitignore` covers the usual names; check `git status` before committing anyway.
6. Logs from real devices may contain personal data. Quote only what is needed, and never commit them.
