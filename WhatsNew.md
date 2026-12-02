# What's new

The release notes MuseDesktop shows on the first launch of a new version (S9 #82). This file is generated from CHANGELOG.md's current-version section at release time (see RELEASE_CHECKLIST.md) — do not edit it by hand; a test pins it to the changelog so the two can't drift.

## [2.5.3] - 2026-12-02

Installer-only release: the app is unchanged from 2.5.2. The setup is re-packed with CrimsonInstall v0.7.1, which fixes three installer bugs:

* **Installer options work now.** The scope radios and checkboxes never held a checked state, so the installer showed no marks and silently ignored the choices at install time. Choices now register and show bold marks.
* **The installer shows the MuseDesktop icon** in its title bar and the taskbar (the packed icon was previously hidden from Windows by a resource-ordering bug in the packager).
* **Welcome screen cleaned up.** The tagline sits under the program name in smaller text and wraps instead of running off the edge; the version is on its own line; the license link is gone and the button is now called **Read License**; the crimson accent is darker.

## [2.5.2] - 2026-12-01

### Changed

- **The Setup installer is now built with CrimsonInstall instead of NSIS.** `packaging/build-setup.ps1` packs the .NET publish folder onto the CrimsonInstall v0.6.0 stub using `packaging/installer.toml`; the release and CI workflows call it in place of makensis. Release asset names are unchanged (`MuseDesktop-Setup-vX.Y.Z-x64.exe`, the portable zip, `SHA256SUMS.txt`), so the in-app updater finds the same files as before. `installer/MuseDesktop.nsi` stays in the repo, superseded.
- Still a per-user install with no admin prompt: program in `%LOCALAPPDATA%\Programs\MuseDesktop` (folder choice offered), Apps & Features entry, Start Menu shortcut, and the same Windows 11 floor (build 22000). One default flips: the Desktop shortcut is now ticked by default in the installer (the NSIS installer offered it unticked and remembered the choice); untick it in the installer if you don't want it.
- **Uninstall still keeps your settings and sign-in data** — CrimsonInstall never deletes the data folders, which live outside the install folder. The difference from the NSIS installer: there is no longer an "also delete data" prompt. Uninstall always keeps the data; to remove it, delete `%APPDATA%\MuseDesktop` and the profile folders under `%LOCALAPPDATA%\MuseDesktop` by hand.
- Differences from the NSIS installer, stated plainly:
  - **No seamless-update handshake.** The CrimsonInstall installer does not close a running MuseDesktop, does not relaunch it after an update, and does not understand the NSIS `/S` silent switch the in-app updater passes. Until the updater is taught the new installer's ways, an in-app update opens the setup window with MuseDesktop still running — close MuseDesktop before continuing the install, and reopen it yourself afterwards. (No app code changed in this switch.)
  - `musedesktop://` links are no longer registered by the installer. The Settings → Behavior toggle registers the scheme for the current copy, as it already did for portable installs.
  - The install-time wipe of passwords saved by versions before v1.8.8 is gone with NSIS; the app's own startup sweep still removes those files on every launch.
- Unverified: the new installer's install/upgrade/uninstall behaviour on a real Windows PC, and the rewired CI/release packaging steps, until each has run once. The pack itself is proven against the v2.5.1 portable zip payload (see `packaging/proof/`).

## [2.5.1] - 2026-11-28

### Added

- Local AI and scripts can now see which commands are available and preview a launch without opening the app.
- Open the command palette directly from a shortcut or terminal.

## [2.5.0] — 2026-11-11

### Added
- Default-off, per-profile auto-accept for recognized one-time Approval cards in main tabs, Dual, Quick Ask, Compare and secondary windows. Explicit risk confirmation; excludes permanent permission choices, forms, ambiguous/hidden/covered cards and browser/Windows prompts. Rechecks native consent and unlocked desktop for every attempt; imports, profile copies and preference reset do not grant automation authority. No new dependencies. See `docs/AUTO_APPROVALS.md`.

### Usage and verification
- Enable under Settings → Profiles for the selected profile, confirm the consequential-action warning, then Apply/Save. All recognized one-time operation types are eligible, not a read-only allowlist. Already-dispatched actions cannot be undone by disabling the option.
- The feature passed Windows CI: Release build with zero warnings/errors, all 1,725 Core tests, 48 source-derived approval DOM cases, existing Dual DOM fixtures, native Settings/prompt/main/Dual smoke, SBOM and x64 installer compilation. Release packaging reruns the full gates.
- Partially verified: live signed-in Muse markup, manual assistive-technology use and secure-desktop transition timing remain unverified. Unknown cards stay manual; a click dispatch is not proof of server-side acceptance. Windows 11 x64 only; existing releases remain unchanged.

## [2.4.0] — 2026-11-11

### Twenty cross-program improvements

1. Reject credential-bearing navigation URLs and unsafe blob origins.
2. Require the exact Muse HTTPS origin for automatic permissions.
3. Keep opaque URL payloads and local file paths out of diagnostic logs.
4. Limit encrypted export plaintext to 32 MiB and clear temporary key/plain-byte buffers; preserve escaped Base64 compatibility.
5. Skip malformed release records and drafts without losing valid updates.
6. Refuse conflicting duplicate checksum entries.
7. Discover recent attachments off-thread with cancellation and lock/close guards.
8. Retain only the newest requested attachment files during scanning.
9. Accept friendly shortcut names, digits and plus-key notation.
10. Recover scheduled update checks after backward clock corrections.
11. Reset stale download-speed baselines after clock or byte-counter changes.
12. Correct locale-specific byte formatting and invalid/overflowing speeds.
13. Show localized hours and days for long download estimates.
14. Add resizable text prompts, character counts/limits and Ctrl+Enter saving.
15. Marshal announcements safely to the UI thread and tolerate shutdown races.
16. Restore dialog focus reliably, including exception paths.
17. Search pins, history and downloads without typing accents; include download notes.
18. Choose 4/8/12 recent attachment files and optionally exclude Screenshots.
19. Accept CSS #RGB accent shorthand while preserving contrast enforcement.
20. Keep nested or mismatched Markdown code fences silent during read-aloud.

### Verification and compatibility

- Added 37 regression cases and expanded native Settings/prompt smoke checks. The enhancement pass passed all 1,706 tests and Windows CI; every release reruns the full suite and native startup checks.
- Windows 11 x64 only. No new dependencies or package-version changes beyond the app/Core release version. Full keyboard-only/Narrator, high-contrast and mixed-DPI desktop verification remains manual.
- See CROSS_PROGRAM_ENHANCEMENTS.md for the architecture, file map, rationale and verification limits. The previously published v2.3.0 tag and assets remain unchanged.
