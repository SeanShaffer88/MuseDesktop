# Quality

MuseDesktop's standing quality record. Each row names a check, where it runs, and its current state.

| Check | Where it runs | State |
| --- | --- | --- |
| Binary hardening | CI, every run: `scripts/Test-PeHardening.ps1` reads the published exe's PE header | HIGH_ENTROPY_VA, DYNAMIC_BASE (ASLR), NX_COMPAT (DEP), and GUARD_CF (CFG) all on (DllCharacteristics 0xC160) — CI-measured |
| Crash artifact | CI, every run: the published exe runs with `--crash-test` after the smoke step | The step requires a nonzero exit and a new scrubbed `Unhandled:` line in `run.log`; no separate crash file or dump exists |
