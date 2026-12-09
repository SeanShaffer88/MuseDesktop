# What's new

The release notes MuseDesktop shows on the first launch of a new version (S9 #82). This file is generated from CHANGELOG.md's current-version section at release time (see RELEASE_CHECKLIST.md) — do not edit it by hand; a test pins it to the changelog so the two can't drift.

## [2.6.10] - 2026-12-09

### Added

- **Approval troubleshooting runs a safe probe.** Diagnostics shows the current safety gates. It shows the recent automatic scan and dispatch. It runs a read-only test of the visible Muse page. The probe never clicks. The probe does not prove that Muse accepted the action. Live signed-in Muse markup remains unverified.

### Fixed

- **Rollback to an older version works now.** The installer asks before it installs an older version. The prompt names the installed version. The prompt names the installer version. The user can stop the install.
- **Settings files from older versions migrate now.** The app migrates the file on load. The app migrates the file on import. Shared settings stay in place. An upgraded profile does not run the first-run wizard again.

### Changed

- **The updater writes the sums file beside the downloaded installer.** The file name is `SHA256SUMS.txt`. The file stands in the updates folder. A user can check the installer hash by hand.
- **The More menu is grouped by intent now.** Navigate, View, Page, Tools, and Help replace the flat action list. Settings stays at the top level. Current actions and shortcuts remain.
- **Settings has a clearer hierarchy now.** The window is wider. Section headings are white. Short accent rules mark each section. Cards have more room.

## [2.6.9] - 2026-12-09

### Fixed

- **Settings import writes a backup copy first.** The import writes a copy of the current settings before it writes the new settings. A failed backup stops the import.
- **Settings import refuses a file from a newer app version.** The refusal is a plain message. The current settings stay whole.
- **The import result names a restart when one applies.** The result line tells the user when a restart is needed.

### Changed

- **CI proves the silent update loop end to end.** The running copy closes. The new Setup installs. The app opens again.
- **CI proves the crash path.** A forced crash writes the log line. The process ends with a failure code.

## [2.6.8] - 2026-12-09

### Changed

- **CI checks the hardening flags of the published program file now.** The check reads the program file after the publish step. The check tests four flags: ASLR, DEP, high-entropy address space, and control flow guard. The build fails if the file loses one flag. The app does not change in this version.

## [2.6.7] - 2026-12-09

### Changed

- **The Settings search finds a setting by its own text now.** The search reads the text of each setting row. The text stands in the window language. A section with one match hides its other rows. The search box has an accessible name now.

## [2.6.6] - 2026-12-08

### Fixed

- **The Setup installer closes a running copy before it updates.** The installer finds the copy that runs from the install folder. In the window, the installer asks first. A command-line install closes the copy with no ask. The install stops if a copy stays running.
- **An in-app update runs the installer in silent mode now.** The updater passed an NSIS flag to the installer. The installer does not know that flag. The installer exited at once, and the update did not run. The updater passes the installer's own silent install flags now. The installer closes the app, installs, and reopens the app.

### Changed

- **CI records the launch baseline numbers.** Each CI run starts the app one time. A tool reads the launch record from the log. The tool writes the baseline summary to the job report. The first numbers stand in the performance baseline doc. The numbers come from a CI runner. The numbers are not from a home PC.

## [2.6.5] - 2026-12-08

### Changed

- **The portable build uses the shared PortableApps build tools now.** One shared build script builds the portable package. The shared preflight checks run before the build. The shared read-back check runs after the build. The package keeps its name, its banner, and its icons. The Data keep rule stays in force.

### Fixed

- **Portable copies no longer write Jump List data to the host PC.** A portable run wrote the host Jump List file at each launch and at each profile change. The app skips the Jump List in portable mode now. Installed copies keep the Jump List.

## [2.6.4] - 2026-12-08

### Added

- **A sound plays when an approval card pops up.** A new setting turns the sound on or off. The setting is on by default. The app ships four sounds: Bell, Chime, Ding, and TwoTone. Pick a sound in Settings. A preview plays the pick. The sound plays one time for each new approval card.

## [2.6.3] - 2026-12-08

### Added

- **A tool reads the launch records back.** A new tool reads the launch records in run.log. The tool sums up the launches. It prints the summary block for the performance baseline doc. The doc still shows no numbers. The first real run on Windows fills the block.

### Changed

- **Two more code files live in small files now.** The Downloads window code and the tray code each live in a set of small files. Each file holds one area. The change moves code only. The app acts the same as before.

### Fixed

- **The startup smoke test cannot stall now.** The test no longer opens modal dialogs. The test runs its checks in a direct line. A busy test machine with no real display cannot hold the test open.

## [2.6.2] - 2026-12-08

### Added

- **The app measures each launch.** One time at each launch, the app records the startup time, the memory use, and the open tab count. The app writes the record to run.log. The Diagnostics report shows the record.

### Changed

- **The Settings window code lives in small files now.** One large file is now a set of small files. Each file holds one area of the window. The change moves code only. The app acts the same as before.

## [2.6.1] - 2026-12-08

### Fixed

- **The log now scrubs secrets.** Each log line passes through a secret scrubber before the app writes the line to run.log. The scrubber hides bearer tokens and authorization headers. It hides passwords, API keys, cookie values, and long token strings in key-value pairs and web addresses. It keeps normal text, file paths, and error messages as they are.
- **The Core tests find the repo root in a safe way.** The tests now pass with the test runner in the test folder. They also pass with the runner at its install path. The old way failed in the second case.
- **A page test time limit is higher.** The limit went from 1 second to 10 seconds. A slow test machine no longer fails the page tests on time alone.

### Changed

- **The log file has a new name.** The diagnostic log is now run.log. An old musedesktop.log file stays in place. The app does not delete it, move it, or merge it.
- **The main window code lives in small files now.** One 9,395-line file is now 28 files. Each file holds one area of the window. The change moves code only. The app acts the same as before.
- **The portable package build logs more and checks more.** The build writes the stock installer banner hash to the build log before it puts the MuseDesktop banner in place. The build check now also proves the built package holds the rule that keeps user data on upgrade, the program file, and the portable marker file.

## [2.6.0] - 2026-12-07

### Changed

- **The portable download is now a real PortableApps.com package.** The portable file is `MuseDesktopPortable_2.6.0.paf.exe`, replacing the portable zip. Run it, pick a folder, and MuseDesktop is set up there as a portable app — it also works with the PortableApps Platform. Installing a newer package over an old one keeps your data: the program folder is replaced, the `Data` folder is kept. The package runs through a real PortableApps.com Launcher: the `musedesktop://` registration and Start-with-Windows entries the app writes while running are removed when the portable copy exits, and the installer shows a MuseDesktop banner and icon instead of the generic PortableApps ones. A portable copy no longer creates a Start Menu shortcut on the PC (its toasts use the app's own channel instead).
- **Portable copies now carry your sign-in.** In portable mode the WebView2 sign-in profiles live in the portable data folder (the package's `Data` folder, or `data\profiles` beside the exe in a plain portable folder), next to the settings. Before this version the sign-in stayed in `%LOCALAPPDATA%` on the PC, so a portable copy did not travel signed in and left data behind. Nothing is moved automatically: a portable copy still starts fresh, and the installed data is untouched.
- **Portable copies check for updates, but never install them.** A portable copy now checks at launch like an installed one (same schedule and snooze settings). When a newer version exists, it prompts you to open the new portable installer's download in your browser — run it over your portable copy and your data is kept. The Setup program is never downloaded or run by a portable copy, and the rollback offer in Diagnostics is not shown there. Choosing "No" on the prompt snoozes the reminder until tomorrow. Installed copies update exactly as before.

### Verification

- The package build runs in CI on every change and again in the release workflow. Unverified until it has run on a real Windows PC: installing the package, upgrading over an existing portable copy with its data kept, and the portable copy leaving no files or registry keys behind on the PC (see KNOWN_LIMITATIONS.md).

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
