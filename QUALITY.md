# Quality

MuseDesktop's standing quality record. Each row names a check, where it runs, and its current state.

| Check | Where it runs | State |
| --- | --- | --- |
| Binary hardening | CI, every run: `scripts/Test-PeHardening.ps1` reads the published exe's PE header | HIGH_ENTROPY_VA, DYNAMIC_BASE (ASLR), NX_COMPAT (DEP), and GUARD_CF (CFG) all on (DllCharacteristics 0xC160) — CI-measured |
| Update loop | CI: `.github/workflows/update-loop-proof.yml` runs `scripts/Test-UpdateLoop.ps1` — install the current release, start it, then run a new Setup with the updater's arguments | close, install, and launch legs all pass — CI-proven (2026-12-09; run: https://github.com/SeanShaffer88/MuseDesktop/actions/runs/48348036598) |
| Portable upgrade | CI: `.github/workflows/portable-upgrade-proof.yml` runs `scripts/Test-PortableUpgrade.ps1` — take the current release portable by inert extraction, mark Data, lay the tree build over it by the installer.ini rule | extract, start, data, and replace legs all pass — CI-proven (2026-12-09; run: https://github.com/SeanShaffer88/MuseDesktop/actions/runs/48363155030) |
| Rollback | CI: `.github/workflows/rollback-proof.yml` runs `scripts/Test-Rollback.ps1` — both Setups built through the release path with the pinned CrimsonInstall v0.14.0 stub; install the current Setup, keep the prior Setup in the previous slot, then start the kept installer as Diagnostics starts it and answer its downgrade prompt | current, keep, guard, and restore legs all pass — CI-proven (2026-12-09; run: https://github.com/SeanShaffer88/MuseDesktop/actions/runs/48378146506) |
| Crash artifact | CI, every run: the published exe runs with `--crash-test` after the smoke step | The step requires a nonzero exit and a new scrubbed `Unhandled:` line in `run.log`; no separate crash file or dump exists |
| Launch baseline | CI: `.github/workflows/launch-baseline.yml` runs `scripts/Run-LaunchBaseline.ps1` — ten headless launches of the published app against one profile, summed by `tools/BaselineTool` | Startup median 2089 ms, working set median 167.4 MB, private memory median 68.3 MB over 10 launches — CI-measured (2026-12-09; run: https://github.com/SeanShaffer88/MuseDesktop/actions/runs/48385301980) |
