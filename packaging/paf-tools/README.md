# Shared PortableApps.com tooling — vendored, do not edit

These four files are the shared DevTools PAF tools, vendored without
edits from SeanShaffer88/DevTools at commit
`34ad1cc4a76d6bfb50ed1f525cd0e71ba8383ec6` (`portableapps/tools/`).
`packaging/build-paf.ps1` is a thin wrapper that hands them
MuseDesktop's tree and pins; the build itself runs here. A fix to
the shared tools lands in DevTools first and is re-vendored from a
new pinned commit — never patched in this folder (DevTools
portableapps docs/24, adoption step 1).

| File | SHA-256 |
|---|---|
| `build-paf.ps1` | `d3ee1653022f2072254ef6477a0ed9427295780bd8ad3bb08720529722de78a9` |
| `check-package.py` | `3586eb4e46f605cfc46851e7596308cd880bbba2e435427299d119e5ba5672c3` |
| `tools-manifest.json` | `3f3fad757bdd2995224bb324ded4c29323dbd961297c84f09d0d28fae6c0df81` |
| `paf-data.json` | `82eb8b475785080d8b4d00e2e6e9054a97289969dac74ba6ce5a2c5c7f092cc0` |

The manifest pins the tools every project builds with:
PortableApps.com Installer 3.9.26 (package SHA-256
`819cf1edd6203255804125849ef2444e431624c42d9d44daff2cb135ba3f26aa`)
and Launcher Generator 2.2.9. `packaging/crimsoninstall.json` holds
MuseDesktop's own download pins for the same tools; the shared
preflight checks the Installer pin against this manifest in release
mode, so the two records must agree.
