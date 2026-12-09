using System.Text.Json;

namespace MuseDesktop.Core;

/// <summary>
/// Everything the app persists about itself. Versioned JSON; unknown fields
/// are ignored and missing fields fall back to defaults, so a settings file
/// written by an older or newer build still loads.
/// </summary>
public sealed class AppSettings
{
    public int SchemaVersion { get; set; } = 1;

    // Window placement (physical pixels, restored via WPF RestoreBounds semantics).
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public double WindowWidth { get; set; } = 1280;
    public double WindowHeight { get; set; } = 860;
    public bool WindowMaximized { get; set; }

    /// <summary>Keep the window above other windows (v0.5.0, S1 #5). Off by default.</summary>
    public bool AlwaysOnTop { get; set; }

    /// <summary>
    /// Window placement per profile (v0.5.0, S1 #8). The legacy global
    /// Window* fields above remain the fallback/default-profile source and
    /// are migrated into this map for the default profile on first load;
    /// the shell reads/writes the active profile's placement from here.
    /// </summary>
    public Dictionary<string, WindowPlacement> WindowPlacementByProfile { get; set; } = new();

    /// <summary>The active profile's placement, or the legacy global placement when none is stored.</summary>
    public WindowPlacement ActivePlacement
    {
        get
        {
            if (WindowPlacementByProfile.TryGetValue(ActiveProfileId, out var p) && p is not null)
                return p;
            return new WindowPlacement
            {
                Left = WindowLeft,
                Top = WindowTop,
                Width = WindowWidth,
                Height = WindowHeight,
                Maximized = WindowMaximized,
            };
        }
    }

    /// <summary>Store the active profile's placement (and mirror it to the legacy global fields for downgrade compat).</summary>
    public void SetActivePlacement(WindowPlacement placement)
    {
        WindowPlacementByProfile[ActiveProfileId] = placement;
        WindowLeft = placement.Left;
        WindowTop = placement.Top;
        WindowWidth = placement.Width;
        WindowHeight = placement.Height;
        WindowMaximized = placement.Maximized;
    }

    public double ZoomFactor { get; set; } = 1.0;

    /// <summary>When true, closing the window hides to the tray instead of exiting. Default since v0.1.3 (SEAN's direction after field verification); existing installs keep their saved value.</summary>
    public bool CloseToTray { get; set; } = true;

    /// <summary>Start with Windows (HKCU Run). Off by default; user opt-in only.</summary>
    public bool StartWithWindows { get; set; }

    // Downloads (v0.2.0).
    /// <summary>Folder downloads land in. Null/empty = the Windows Downloads folder.</summary>
    public string? DownloadsFolder { get; set; }

    /// <summary>Ask where to save each download (Save-As dialog per file).</summary>
    public bool AskWhereToSave { get; set; }

    /// <summary>Show a tray balloon when a download completes while the window is hidden (S2 #18). Off by default — no nagging, no sound.</summary>
    public bool NotifyWhenDownloadCompletes { get; set; }

    /// <summary>How many entries the download history keeps: 50, 200, or 1000 (S2 #16). Sanitized to one of those.</summary>
    public int DownloadHistoryCap { get; set; } = DownloadHistoryStore.MaxEntries;

    /// <summary>What to do when a download's target file already exists (S2 #21).</summary>
    public DownloadCollisionPolicy CollisionPolicy { get; set; } = DownloadCollisionPolicy.AutoRename;

    // Downloads round 2 (v1.4.0, R4 #131–#140).
    /// <summary>Sort each finished download into a subfolder as it completes (R4 #131). Off by default — moving files automatically is opt-in; the Downloads window's manual Sort (with preview + undo) always works.</summary>
    public bool AutoSortDownloads { get; set; }

    /// <summary>Fall back to the built-in file-type folders when no custom sort rule matches (R4 #131). On by default.</summary>
    public bool DownloadSortUseCategories { get; set; } = true;

    /// <summary>The user's sort rules (R4 #131), tried in order before the category rules. Sanitized by DownloadSortPlanner.</summary>
    public List<DownloadSortRule> DownloadSortRules { get; set; } = new();

    /// <summary>Aggregate bandwidth limit in KB/s (R4 #132); 0 = no limit. Enforced by the governor (pause/resume), since WebView2 has no throttle — see KNOWN_LIMITATIONS.</summary>
    public int DownloadBandwidthLimitKBps { get; set; }

    /// <summary>Hold known-large downloads during the download quiet hours (R4 #132). A separate schedule from the notification quiet hours.</summary>
    public bool DownloadQuietHoursEnabled { get; set; }

    /// <summary>Download quiet-hours start, minutes after local midnight (default 09:00). Sanitized to 0–1439.</summary>
    public int DownloadQuietStartMinutes { get; set; } = 9 * 60;

    /// <summary>Download quiet-hours end, minutes after local midnight (default 17:00). Sanitized to 0–1439.</summary>
    public int DownloadQuietEndMinutes { get; set; } = 17 * 60;

    /// <summary>Files at or above this many MB wait out the download quiet hours (R4 #132); 0 = every download waits. Sanitized to 0–102400.</summary>
    public int DownloadQuietLargeFileMB { get; set; } = 100;

    /// <summary>Warn before downloading a file that name+size-matches a completed history entry (R4 #133). On by default.</summary>
    public bool DownloadDuplicateGuard { get; set; } = true;

    /// <summary>Where archived downloads go (R4 #138); null = an "Archive" folder inside each downloads folder.</summary>
    public string? DownloadArchiveFolder { get; set; }

    /// <summary>Sort sends completed downloads older than this many days to the archive instead (R4 #138 hook into #131); 0 = archiving is manual only. Sanitized to 0–3650.</summary>
    public int DownloadArchiveAfterDays { get; set; }

    // Focus & productivity (v1.5.0, R5 #141–#150). All local-only:
    // the timers count minutes on this PC, the schedules name palette
    // actions, and nothing here is ever sent anywhere.
    /// <summary>Start the focus timer automatically when focus mode turns on (R5 #141). Off by default — focus mode alone stays the quiet feature it has always been.</summary>
    public bool FocusTimerAutoStart { get; set; }

    /// <summary>Focus-block length in minutes (R5 #141). Sanitized to 1–240.</summary>
    public int FocusTimerMinutes { get; set; } = 25;

    /// <summary>Suggested break length in minutes (R5 #141). Sanitized to 1–120.</summary>
    public int FocusBreakMinutes { get; set; } = 5;

    /// <summary>Show the gentle break reminder when a focus block ends (R5 #141): a tray balloon + status line, never a dialog. On by default; quiet hours still gate it.</summary>
    public bool FocusBreakReminders { get; set; } = true;

    /// <summary>Session-timer work length in minutes (R5 #142). Sanitized to 1–240.</summary>
    public int SessionWorkMinutes { get; set; } = 25;

    /// <summary>Session-timer short-break length in minutes (R5 #142). Sanitized to 1–120.</summary>
    public int SessionBreakMinutes { get; set; } = 5;

    /// <summary>Session-timer long-break length in minutes (R5 #142). Sanitized to 1–240.</summary>
    public int SessionLongBreakMinutes { get; set; } = 15;

    /// <summary>Work blocks before a long break (R5 #142). Sanitized to 1–12.</summary>
    public int SessionCyclesBeforeLongBreak { get; set; } = 4;

    /// <summary>The quick-note global hotkey (R5 #148): a second RegisterHotKey beside the show/hide one, resolved by QuickNoteHotkey under the same rules plus never-equal-to-show/hide. Off by default — a system-wide key is opt-in; the menu and palette capture always works.</summary>
    public bool QuickNoteHotkeyEnabled { get; set; }

    /// <summary>The quick-note hotkey's gesture text (R5 #148); null = the Ctrl+Alt+N default. Repaired like the show/hide gesture when unusable.</summary>
    public string? QuickNoteHotkeyGesture { get; set; }

    /// <summary>Scheduled commands (R5 #147): palette actions run at startup / daily / once, while the app runs only. Sanitized by CommandScheduler — a rule naming no real action drops.</summary>
    public List<ScheduledCommand> CommandSchedules { get; set; } = new();

    /// <summary>Composer drafts autosave (R5B #204): keep each conversation's unsent text (per profile, in drafts.json) and offer it back when the user returns. On by default; off stops both saving and restoring — drafts already saved stay on disk until they age out of the store's cap or the file is deleted. Draft text itself never enters settings — only this switch does.</summary>
    public bool DraftsAutosaveEnabled { get; set; } = true;

    /// <summary>Draft meter + tidy paste (v2.1.0): the status bar shows the current draft's rough size, and a long paste into the composer offers to wrap it as a quoted block. On by default; off hides the meter and silences the offer. Independent of <see cref="DraftsAutosaveEnabled"/> — this switch governs only the measuring and the offering, never the keeping of drafts.</summary>
    public bool DraftMeterEnabled { get; set; } = true;

    /// <summary>Follow-up chips (v2.1.0): after a long answer finishes, the page shows one small row of one-click follow-ups above the composer (Summarize, Give an example, …); choosing one drops its request into the composer, unsent. On by default; off means the page script is told not to offer the row at all. Independent of <see cref="DraftMeterEnabled"/> — the answer is only ever measured on the page, and a click reports only the chip's id.</summary>
    public bool FollowUpChipsEnabled { get; set; } = true;

    /// <summary>Quick-attach strip (v2.1.0, Concept B): a slim strip in the shell above the message box holding recent files from Downloads and Pictures\Screenshots (plus a pasted image when the clipboard holds one); clicking a chip — or dragging it onto the page — attaches the file to the open conversation through the page's own upload. On by default; off (the strip's ✕, the ⋯ menu item, or the Settings switch — one setting, three doors) hides the strip entirely. The strip reads file names and metadata only, never contents, and remembers nothing.</summary>
    public bool QuickAttachStripEnabled { get; set; } = true;
    public bool QuickAttachIncludeScreenshots { get; set; } = true;
    public int QuickAttachMaxFiles { get; set; } = RecentFiles.MaxEntries;

    /// <summary>Quick ask: a small Muse window docked at the screen's bottom-right corner for one quick question, on the active profile, always starting a fresh conversation. On by default; this ONE switch governs every door (the fixed Ctrl+Shift+Space global hotkey, the ⋯ menu, the tray menu, the command palette) — off retires the hotkey registration and hides the menu items. The popup itself keeps no state: nothing about it is persisted, and its placement is re-docked at every summon.</summary>
    public bool QuickAskEnabled { get; set; } = true;

    /// <summary>Retry failed downloads automatically (R4 #139): network/server reasons only, bounded attempts, backing off. On by default.</summary>
    public bool DownloadAutoRetryEnabled { get; set; } = true;

    /// <summary>How many automatic retries a failed download gets (R4 #139). Sanitized to 1–5.</summary>
    public int DownloadAutoRetryMaxAttempts { get; set; } = DownloadRetryPolicy.DefaultMaxAttempts;

    /// <summary>
    /// The folder this launch's downloads land in (S2 #20): the active
    /// profile's override wins over the shared <see cref="DownloadsFolder"/>;
    /// null means the system Downloads folder (WebView2's default).
    /// </summary>
    public string? EffectiveDownloadsFolder() =>
        DownloadFolderResolver.Resolve(
            Profiles.FirstOrDefault(p => p.Id == ActiveProfileId)?.DownloadsFolder,
            DownloadsFolder);

    // Updates (v0.2.0).
    /// <summary>Check GitHub Releases for a newer version once per launch. On by default; the check is silent on failure (offline-first).</summary>
    public bool CheckForUpdates { get; set; } = true;

    // Update delivery (v0.13.0, S9 #81/#82/#83/#84/#88).
    /// <summary>Which releases the checker may offer (S9 #88): Stable (default) or Stable + pre-releases (opt-in, warned in Settings). Undefined values sanitize to Stable.</summary>
    public UpdateChannel UpdateChannel { get; set; } = UpdateChannel.Stable;

    /// <summary>How often the automatic check runs (S9 #83): every launch (the historical behavior), daily, weekly, or manual-only. The manual ⋯-menu check always works.</summary>
    public UpdateCheckFrequency UpdateCheckFrequency { get; set; } = UpdateCheckFrequency.EveryLaunch;

    /// <summary>When the last automatic or manual check actually ran (S9 #83) — the frequency gate's input. State, not a preference: reset does not touch it.</summary>
    public DateTimeOffset? LastUpdateCheckUtc { get; set; }

    /// <summary>Update reminders are snoozed until this moment (S9 #83), set from the update window (tomorrow / next week). Null = not snoozed.</summary>
    public DateTimeOffset? UpdateSnoozedUntilUtc { get; set; }

    /// <summary>The newest app version this settings file has accounted for (S9 #82): the What's New window shows once when a launch's version differs from it. Null = fresh install.</summary>
    public string? LastSeenVersion { get; set; }

    /// <summary>Show the What's New window on the first launch of a new version (S9 #82). On by default; the window's own "don't show again" turns it off.</summary>
    public bool ShowWhatsNew { get; set; } = true;

    /// <summary>The installer the updater currently keeps (S9 #84): version + file name in the updates folder's "current" slot — the NEXT update rotates it into the rollback slot. Null until the in-app updater has downloaded a version.</summary>
    public PreviousInstallerInfo? KeptInstaller { get; set; }

    /// <summary>The rollback offer (S9 #84): the previous version's installer, kept in the updates folder's "previous" slot. Exactly one is kept; only versions installed through the in-app updater ever appear here.</summary>
    public PreviousInstallerInfo? PreviousInstaller { get; set; }

    // Resources (v0.2.0).
    /// <summary>Suspend the WebView2 renderer after the window has been hidden in the tray for a while, to free memory/CPU. On by default.</summary>
    public bool SuspendWhenInTray { get; set; } = true;

    // Tray, notifications & presence (v0.8.0, S4).
    /// <summary>
    /// Start-in-tray for background (autostart-style) launches (S4 #40):
    /// separate from StartWithWindows itself. On (default, and the
    /// behavior autostart launches have always had): a --background
    /// launch lands in the tray. Off: it shows the window like a manual
    /// launch. Manual launches always show the window either way.
    /// </summary>
    public bool StartMinimizedToTray { get; set; } = true;

    /// <summary>How long hidden-in-tray before the web view suspends (S4 #34); replaces the fixed 5 minutes. Sanitized to a defined option.</summary>
    public SuspendTimeout TraySuspendTimeout { get; set; } = SuspendTimeout.FiveMinutes;

    /// <summary>Single-click the tray icon reopens the window instead of double-click (S4 #36). Off by default — double-click is the long-standing behavior.</summary>
    public bool TraySingleClickRestore { get; set; }

    /// <summary>Flash the taskbar button when Muse asks for attention while the window is hidden (S4 #39). Off by default.</summary>
    public bool FlashTaskbarOnAttention { get; set; }

    /// <summary>Beep (and flash the taskbar button) when the page shows an approval card while this window isn't the active one (R7C). On by default — the feature exists because SEAN asked to hear it. The watcher is observe-only: it can never answer the card.</summary>
    public bool ApprovalBeepEnabled { get; set; } = true;

    /// <summary>Which included sound the approval beep plays (SEAN, 2026-12-08): a name from <see cref="ApprovalSounds"/>, default Bell. Sanitized to a listed name — an unknown stored value resolves to the default, so the beep can never point at a file the app did not ship.</summary>
    public string ApprovalSoundName { get; set; } = ApprovalSounds.DefaultName;

    /// <summary>Show a Windows toast notification when the page shows an approval card and the approval policy fires an alert (R8, via the vendored NotifyKit). The toast rides the same policy verdict as the beep — either channel can be on without the other. On by default. Display-only like the beep: the watcher is observe-only and a toast can never answer the card.</summary>
    public bool ApprovalToastEnabled { get; set; } = true;

    /// <summary>In-app quiet hours (S4 #38): while on and inside the window, MuseDesktop's own balloons/flash stay quiet (and say so in the log).</summary>
    public bool QuietHoursEnabled { get; set; }

    /// <summary>Quiet-hours start, minutes after local midnight (default 22:00). Sanitized to 0–1439.</summary>
    public int QuietHoursStartMinutes { get; set; } = 22 * 60;

    /// <summary>Quiet-hours end, minutes after local midnight (default 07:00; may be earlier than the start — the window wraps midnight).</summary>
    public int QuietHoursEndMinutes { get; set; } = 7 * 60;

    // Appearance & personalization (v0.9.0, S5).
    /// <summary>Shell theme (S5 #43): Dark (the family identity), Light, or FollowSystem. Shell chrome only — the Muse page is never restyled. Undefined values sanitize to Dark.</summary>
    public ThemeMode Theme { get; set; } = ThemeMode.Dark;

    /// <summary>Shell accent color key from <see cref="AccentPalette"/> (S5 #44); sanitized to a palette key, default Red. Profile colors are a separate feature.</summary>
    public string AccentColor { get; set; } = AccentPalette.DefaultKey;

    /// <summary>Shell UI text scale (S5 #46): 1.0, 1.25, or 1.5 (sanitized to the nearest offered factor). Independent of page zoom.</summary>
    public double ShellFontScale { get; set; } = 1.0;

    /// <summary>Toolbar button order (S5 #45): every known item id in display order. Sanitized by ToolbarLayout.</summary>
    public List<string> ToolbarOrder { get; set; } = ToolbarLayout.DefaultOrder();

    /// <summary>Toolbar items the user hid (S5 #45). Sanitized by ToolbarLayout (Back can never be hidden).</summary>
    public List<string> ToolbarHidden { get; set; } = new();

    // Appearance round 2 (v1.7.0, R6 #151–#160). All global: these
    // describe the shell's own face, not one profile's page.
    /// <summary>Backdrop material preference (R6 #151): Auto (Mica when the PC can), None, Mica, or Acrylic. The effective material is BackdropPolicy's call — this is only the wish.</summary>
    public BackdropPreference Backdrop { get; set; } = BackdropPreference.Auto;

    /// <summary>Title bar tinted with the active profile's color (R6 #152). High Contrast and reduced transparency outrank it (TitleBarTint + the shell's capability checks).</summary>
    public bool TitleBarProfileTint { get; set; } = true;

    /// <summary>Shell chrome density (R6 #153): Comfortable (the long-standing spacing) or Compact. Independent of ShellFontScale.</summary>
    public ShellDensity Density { get; set; } = ShellDensity.Comfortable;

    /// <summary>Shell layout (2026-11-01, SEAN's confirmed mockups B + C): Standard (toolbar + full status bar), CompactFocus (slim 30px toolbar, status bar replaced by a floating status pill, page gains the height) or LeftRail (56px navigation rail on the left, 30px title strip, full status bar). Shell chrome only — the Muse page is never restyled. Independent of Density: Compact Focus and Left Rail pin their own strip height whatever the density. The DEFAULT is CompactFocus (2.0.0: SEAN's pick for new installs) — it only ever applies when no value was saved; a persisted value always wins, and Sanitized repairs an undefined value to that same default.</summary>
    public ShellLayout ShellLayout { get; set; } = ShellLayout.CompactFocus;

    /// <summary>Tray icon painting style (R6 #155).</summary>
    public TrayIconStyle TrayIconStyle { get; set; } = TrayIconStyle.Color;

    /// <summary>Tray attention overlay style (R6 #155): numbered badge, plain dot, or none.</summary>
    public TrayOverlayStyle TrayCountOverlay { get; set; } = TrayOverlayStyle.NumberBadge;

    /// <summary>A custom accent color as "#RRGGBB" (R6 #158), or null for the preset in AccentColor. Sanitized by CustomAccent; derived variants pass the same contrast guard as the presets.</summary>
    public string? CustomAccent { get; set; }

    /// <summary>Theme schedule light-start, minutes after local midnight (R6 #159; default 07:00). Only speaks when Theme is FollowSchedule.</summary>
    public int ThemeLightStartMinutes { get; set; } = ThemeScheduleMath.DefaultLightStartMinutes;

    /// <summary>Theme schedule dark-start, minutes after local midnight (R6 #159; default 19:00; may be earlier than the light start — the light window wraps midnight).</summary>
    public int ThemeDarkStartMinutes { get; set; } = ThemeScheduleMath.DefaultDarkStartMinutes;

    // Settings-window memory (v0.9.0, S5 #48).
    /// <summary>The Settings section last in view (a SettingsSearch section id), so Settings reopens where it was left. Sanitized to a known id or null.</summary>
    public string? SettingsLastSection { get; set; }

    /// <summary>Settings window width in pixels (S5 #48). Sanitized to a sane range; 860px gives the section rail and settings cards room to breathe.</summary>
    public double SettingsWindowWidth { get; set; } = 860;

    /// <summary>Settings window height in pixels (S5 #48); 0 = the window's default height. Sanitized to 0 or a sane range.</summary>
    public double SettingsWindowHeight { get; set; }

    /// <summary>
    /// The first-run setup wizard has been completed or skipped (S5 #50).
    /// False only on a genuinely fresh settings file — Reset-all-settings
    /// restores it to false with the other preferences (see SettingsReset).
    /// </summary>
    public bool FirstRunCompleted { get; set; }

    // Accessibility, keyboard & focus (v0.10.0, S6).
    /// <summary>
    /// Remapped shortcut gestures (S6 #53): action id → canonical
    /// gesture text ("Ctrl+Shift+D") for the remappable actions in
    /// <see cref="ShortcutCatalog"/>. Empty = all defaults. Sanitized by
    /// <see cref="ShortcutBindings.SanitizeOverrides"/>.
    /// </summary>
    public Dictionary<string, string> ShortcutOverrides { get; set; } = new();

    /// <summary>Reduce motion (S6 #55): follow the Windows animation preference, always reduce, or never. Undefined values sanitize to FollowSystem.</summary>
    public ReduceMotionSetting ReduceMotion { get; set; } = ReduceMotionSetting.FollowSystem;

    /// <summary>Extended zoom range (S6 #57): 25%–500% instead of 50%–200%, for low-vision users. Off by default.</summary>
    public bool ExtendedZoomRange { get; set; }

    // Language & announcements (v1.8.0, R7 #161–#170).
    /// <summary>
    /// The shell language (R7 #162): a language code from the catalog
    /// ("es-ES") or an imported pack, or null for "follow Windows"
    /// (the default — the system culture resolves against the
    /// available languages at launch). A code naming nothing available
    /// resolves to English at launch and is left as stored; Sanitized
    /// only drops values that aren't plausible codes at all.
    /// </summary>
    public string? UiLanguage { get; set; }

    /// <summary>
    /// The announcement center's per-type switches (R7 #169): kind id
    /// → enabled, holding only the OFF exceptions (see
    /// <see cref="AnnouncementSwitches"/>). Empty = every type speaks,
    /// the S6 behavior.
    /// </summary>
    public Dictionary<string, bool> AnnouncementKindEnabled { get; set; } = new();

    /// <summary>
    /// Shell text spacing (R7 #170): the line-spacing scale for the
    /// app's own windows — 1.0 (Standard), 1.25 (Relaxed), or 1.5
    /// (Wide). Sanitized by <see cref="ShellTextSpacing"/> to the
    /// nearest offered value.
    /// </summary>
    public double ShellTextSpacingScale { get; set; } = 1.0;


    // Privacy & security (v0.11.0, S7).
    /// <summary>
    /// Was: let Muse (and its sign-in pages) save passwords in WebView2
    /// and offer them back (S7 #68 — a user choice, defaulting on).
    /// Since v1.8.8 (R7F, the owner's decision) passwords are NEVER
    /// saved in the app: the property remains in the file only so
    /// settings written by older versions still load, and
    /// <see cref="Sanitized"/> forces it to false on every load — a
    /// stored true is never honored, the Settings toggle is gone, and
    /// the shell applies WebView2's password autosave as OFF
    /// unconditionally. Passwords older versions did save are wiped
    /// by the installer and by the startup sweep
    /// (<see cref="SavedPasswordSweep"/>); sign-in cookies are never
    /// touched by any of it.
    /// </summary>
    public bool PasswordAutosaveEnabled { get; set; }

    /// <summary>
    /// Let WebView2 remember and refill ordinary form fields (S7 #68).
    /// The toggle stays, but the DEFAULT changed in v1.8.8 (R7F):
    /// fresh installs start with autofill off; a value a user already
    /// stored is an explicit choice and is respected exactly as stored.
    /// </summary>
    public bool GeneralAutofillEnabled { get; set; }

    // App lock (v0.11.0, S7 #64). The credential itself is NEVER stored —
    // only the AppLock record: a random salt + PBKDF2 hash + iteration
    // count. Off by default; IsLockActive also requires a valid record,
    // and Sanitized() repairs an enabled-but-recordless state to off,
    // so a damaged settings file can never lock the user out.
    /// <summary>App lock on/off (S7 #64). Only meaningful with a valid credential record — see <see cref="AppLock"/>.</summary>
    public bool AppLockEnabled { get; set; }

    /// <summary>App-lock credential salt, base64 (16 bytes). Null = no credential set.</summary>
    public string? AppLockSalt { get; set; }

    /// <summary>App-lock credential PBKDF2-HMAC-SHA256 hash, base64 (32 bytes). Null = no credential set.</summary>
    public string? AppLockHash { get; set; }

    /// <summary>App-lock PBKDF2 iteration count stored with the record (0 = no credential).</summary>
    public int AppLockIterations { get; set; }

    /// <summary>Lock when the window hides to the tray (S7 #64). Default ON per the item's "lock on hide/start"; only the at-startup lock is unconditional.</summary>
    public bool AppLockOnTrayHide { get; set; } = true;

    /// <summary>
    /// Set by <see cref="Sanitized"/> when it had to disable a broken
    /// app-lock record (enabled but missing/malformed), so the shell
    /// can log the repair. Not persisted (JsonIgnore) — it's a
    /// diagnostic about THIS load, not a setting.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool AppLockWasRepaired { get; set; }

    // Launching & links (v1.0.0, S11 #96/#99).
    /// <summary>
    /// The global show/hide hotkey is on (S11 #96): RegisterHotKey
    /// with <see cref="GlobalHotkeyGesture"/> (or the Ctrl+Alt+M
    /// default) toggles MuseDesktop from any app. On by default —
    /// it is the resident-companion feature; a registration failure
    /// (another app owns the combination) is reported in Settings and
    /// the log, never fatal.
    /// </summary>
    public bool GlobalHotkeyEnabled { get; set; } = true;

    /// <summary>
    /// The global hotkey's gesture in canonical text (S11 #96), or
    /// null for the default (Ctrl+Alt+M). Sanitized: unparseable or
    /// modifier-less values fall back to null — a global key without
    /// Ctrl/Alt would capture a plain key in every app. Collision
    /// with the in-app bindings is resolved (by blocking) in
    /// <see cref="GlobalHotkey.Resolve"/>, not here, because the
    /// in-app side can change independently.
    /// </summary>
    public string? GlobalHotkeyGesture { get; set; }

    /// <summary>
    /// Keep <c>musedesktop://</c> links registered to this app
    /// (S11 #99): the installer registers them; the app syncs the
    /// HKCU registration to this toggle at startup — registering when
    /// missing, removing only its OWN registration when off, and never
    /// touching a registration that points at a different program.
    /// </summary>
    public bool RegisterProtocolLinks { get; set; } = true;

    // Account profiles (v0.3.0).
    /// <summary>Sign-in profiles; each has its own WebView2 data folder. Always contains at least the default profile (see Profiles.EnsureValid).</summary>
    public List<AccountProfile> Profiles { get; set; } = new() { new AccountProfile() };

    /// <summary>The profile this launch uses. Switching profiles restarts the app with the other folder.</summary>
    public string ActiveProfileId { get; set; } = global::MuseDesktop.Core.Profiles.DefaultId;

    /// <summary>
    /// Removed profiles whose data folders could not be deleted at
    /// removal time (S3 #28) — the folder belonged to the running profile
    /// or the delete failed. Startup retries these deletions before any
    /// WebView2 environment exists. Sanitized by Profiles.SanitizePendingDeletions.
    /// </summary>
    public List<string> PendingProfileFolderDeletions { get; set; } = new();

    // Workspaces & sessions (v1.2.0, R2 #111–#120). Workspaces store
    // app ROUTES only (see AppRoute) — never full page URLs — and ride
    // the settings file, so plain and encrypted export/import carry
    // them with everything else (#116); the payload versions with
    // this file's SchemaVersion, and Sanitized repairs it like the
    // profile list.
    /// <summary>Saved workspaces (#111): named layouts of (profile, placement, app route) windows.</summary>
    public List<Workspace> Workspaces { get; set; } = new();

    /// <summary>The workspace applied at launch instead of the single default window (#113), or null for none. Repaired by Workspaces.EnsureValid when it names nothing.</summary>
    public string? StartupWorkspaceId { get; set; }

    /// <summary>The workspace most recently applied or saved (#115) — drives the tray/palette "current" mark and the accent override. Session-adjacent state: Settings edits a clone and OK does not adopt it back.</summary>
    public string? ActiveWorkspaceId { get; set; }

    /// <summary>
    /// A workspace to apply once at the next launch (#112): set when
    /// applying a workspace first requires a profile switch (which
    /// restarts the app); the new process applies it, then clears it.
    /// State, not a preference — like <see cref="ActiveWorkspaceId"/>,
    /// a Settings clone never adopts it.
    /// </summary>
    public string? PendingWorkspaceApplyId { get; set; }

    /// <summary>Auto-save session (#118): restore the windows left open at exit (app routes only). Off by default — the windows you left are yours to reopen until you opt in.</summary>
    public bool AutoSaveSession { get; set; }

    // Profiles round 2 (v1.3.0, R3 #121–#130). Groups and schedule
    // rules live here beside the profile list they organize; the
    // per-profile pieces (avatar, group membership, archive flag, PIN
    // record) live on AccountProfile itself. Per-profile PIN records
    // ride settings export/import like the app lock's record does
    // (they are salted hashes, not credentials), but they NEVER ride a
    // single-profile bundle, a clone, or Copy settings — see
    // ProfileBundle and Profiles.Clone.

    /// <summary>Named profile groups (R3 #127): organization for the switchers. Repaired by ProfileGroups.EnsureValid.</summary>
    public List<ProfileGroup> ProfileGroups { get; set; } = new();

    /// <summary>Time-of-day profile switch rules (R3 #123): at most one rule per profile. Repaired by ProfileSchedule.Sanitize.</summary>
    public List<ProfileSwitchRule> ProfileSwitchRules { get; set; } = new();

    /// <summary>Scheduled switching style (R3 #123): false = ask first (the default — a dialog proposes the switch and the user decides); true = switch automatically when a rule's window starts.</summary>
    public bool ProfileScheduleAutoSwitch { get; set; }

    /// <summary>
    /// The manual-override hold (R3 #123): the profile the user last
    /// chose by hand (or kept by declining a suggestion), which the
    /// schedule must not override until <see cref="ScheduleHoldUntilUtc"/>.
    /// Session state, like the S9 records — a Settings clone never
    /// adopts it. Repaired by ProfileSchedule.Sanitize.
    /// </summary>
    public string? ScheduleHoldProfileId { get; set; }

    /// <summary>When the manual-override hold ends (R3 #123): the end of the window that was running when the user chose, or the start of the next window, whichever the hold was recorded against.</summary>
    public DateTimeOffset? ScheduleHoldUntilUtc { get; set; }

    /// <summary>Legacy shared last-page (pre-v0.3.1). Migrated into LastUrlByProfile for the default profile on load, then cleared.</summary>
    public string? LastUrl { get; set; }

    /// <summary>
    /// Last in-app page per profile (v0.3.1). Session restore is per
    /// profile on purpose: Muse chat URLs are account-scoped, so one
    /// profile must never reopen another profile's last page.
    /// </summary>
    public Dictionary<string, string> LastUrlByProfile { get; set; } = new();

    /// <summary>The active profile's last page, or null.</summary>
    public string? ActiveLastUrl =>
        LastUrlByProfile.TryGetValue(ActiveProfileId, out var url) ? url : null;

    /// <summary>Clamp/repair values that cannot be trusted (hand-edited or corrupt files).</summary>
    public AppSettings Sanitized()
    {
        WindowWidth = WindowWidth is >= 480 and <= 10000 ? WindowWidth : 1280;
        WindowHeight = WindowHeight is >= 320 and <= 10000 ? WindowHeight : 860;
        ZoomFactor = ZoomMath.Clamp(ZoomFactor, ExtendedZoomRange);
        global::MuseDesktop.Core.Profiles.EnsureValid(this, ExtendedZoomRange);
        // S6: shortcut overrides are repaired by the bindings model
        // (unknown ids, unparseable gestures, and conflicts all drop);
        // an undefined reduce-motion value means follow the system.
        ShortcutOverrides = ShortcutBindings.SanitizeOverrides(ShortcutOverrides);
        ShortcutOverrides ??= new Dictionary<string, string>();
        if (!Enum.IsDefined(ReduceMotion))
            ReduceMotion = ReduceMotionSetting.FollowSystem;
        // R7: the language must be a plausible code (a hand-edited
        // sentence is not a language — it reads as "follow Windows");
        // the announcement switches keep only known OFF entries; the
        // text-spacing scale clamps to the nearest offered step.
        if (UiLanguage is not null && !LanguageCatalog.IsPlausibleCode(UiLanguage))
            UiLanguage = null;
        AnnouncementKindEnabled = AnnouncementSwitches.Sanitize(AnnouncementKindEnabled);
        ApprovalSoundName = ApprovalSounds.Sanitize(ApprovalSoundName);
        ShellTextSpacingScale = ShellTextSpacing.Sanitize(ShellTextSpacingScale);
        // R7F (v1.8.8): passwords are never saved in the app — a
        // stored true from a version that still offered the toggle
        // is repaired to false here, on every load path (Load and
        // TryImport both come through Sanitized), so nothing
        // downstream can honor it.
        PasswordAutosaveEnabled = false;
        if (QuickAttachMaxFiles is not (4 or 8 or 12)) QuickAttachMaxFiles = RecentFiles.MaxEntries;
        // After the profile list is final: pending deletions must never
        // name a live profile (S3 #28).
        global::MuseDesktop.Core.Profiles.SanitizePendingDeletions(this);
        // R2 #111: workspace repairs run after the profile list is
        // final too — a workspace window naming a deleted profile
        // drops, and the startup/active pointers follow the list.
        global::MuseDesktop.Core.Workspaces.EnsureValid(this);
        // R3 #123/#127: group + schedule repairs run after the profile
        // and workspace repairs — group memberships pointing at
        // vanished groups clear, and rules naming vanished or
        // archived profiles drop.
        global::MuseDesktop.Core.ProfileGroups.EnsureValid(this);
        global::MuseDesktop.Core.ProfileSchedule.Sanitize(this);
        if (string.IsNullOrWhiteSpace(DownloadsFolder))
            DownloadsFolder = null;
        else
            DownloadsFolder = DownloadsFolder.Trim();
        DownloadHistoryCap = DownloadHistoryStore.SanitizeCap(DownloadHistoryCap);
        if (!Enum.IsDefined(CollisionPolicy))
            CollisionPolicy = DownloadCollisionPolicy.AutoRename;
        // R4: downloads round 2 repairs — rules drop to the usable set,
        // quiet-hours bounds must be real minutes-of-day (each falls
        // back to its own default), and every numeric knob clamps into
        // the range its UI offers.
        DownloadSortRules = DownloadSortPlanner.SanitizeRules(DownloadSortRules);
        if (!QuietHours.IsValidMinutes(DownloadQuietStartMinutes))
            DownloadQuietStartMinutes = 9 * 60;
        if (!QuietHours.IsValidMinutes(DownloadQuietEndMinutes))
            DownloadQuietEndMinutes = 17 * 60;
        DownloadBandwidthLimitKBps = Math.Clamp(DownloadBandwidthLimitKBps, 0, 10_000_000);
        DownloadQuietLargeFileMB = Math.Clamp(DownloadQuietLargeFileMB, 0, 102_400);
        DownloadArchiveAfterDays = Math.Clamp(DownloadArchiveAfterDays, 0, 3650);
        DownloadArchiveFolder = string.IsNullOrWhiteSpace(DownloadArchiveFolder)
            ? null
            : DownloadArchiveFolder.Trim();
        DownloadAutoRetryMaxAttempts = DownloadRetryPolicy.SanitizeMaxAttempts(DownloadAutoRetryMaxAttempts);
        // S4: the suspend timeout must be one of the offered options,
        // and quiet-hours bounds must be real minutes-of-day — a bad
        // pair resets BOTH to the defaults rather than muting oddly.
        if (!Enum.IsDefined(TraySuspendTimeout))
            TraySuspendTimeout = SuspendTimeout.FiveMinutes;
        if (!QuietHours.IsValidMinutes(QuietHoursStartMinutes) || !QuietHours.IsValidMinutes(QuietHoursEndMinutes))
        {
            QuietHoursStartMinutes = 22 * 60;
            QuietHoursEndMinutes = 7 * 60;
        }
        // S5: theme/accent/text-scale/toolbar repairs, in the same
        // spirit — a hand-edited file degrades to the default look,
        // never to an unusable one.
        if (!Enum.IsDefined(Theme))
            Theme = ThemeMode.Dark;
        AccentColor = AccentPalette.Sanitize(AccentColor);
        ShellFontScale = ShellTextScale.Sanitize(ShellFontScale);
        var (order, hidden) = ToolbarLayout.Sanitize(ToolbarOrder, ToolbarHidden);
        ToolbarOrder = order;
        ToolbarHidden = hidden;
        // R6: appearance-round-2 repairs — undefined enums fall back
        // to the default face; a malformed custom accent drops to
        // the preset (never an unreadable look); schedule times
        // repair per-field so one bad value keeps the other.
        if (!Enum.IsDefined(Backdrop))
            Backdrop = BackdropPreference.Auto;
        if (!Enum.IsDefined(Density))
            Density = ShellDensity.Comfortable;
        if (!Enum.IsDefined(ShellLayout))
            ShellLayout = ShellLayout.CompactFocus;
        if (!Enum.IsDefined(TrayIconStyle))
            TrayIconStyle = TrayIconStyle.Color;
        if (!Enum.IsDefined(TrayCountOverlay))
            TrayCountOverlay = TrayOverlayStyle.NumberBadge;
        // Fully qualified: the property above shadows the class here.
        CustomAccent = MuseDesktop.Core.CustomAccent.TryNormalize(CustomAccent);
        if (!QuietHours.IsValidMinutes(ThemeLightStartMinutes))
            ThemeLightStartMinutes = ThemeScheduleMath.DefaultLightStartMinutes;
        if (!QuietHours.IsValidMinutes(ThemeDarkStartMinutes))
            ThemeDarkStartMinutes = ThemeScheduleMath.DefaultDarkStartMinutes;
        // S5 #48: Settings-window memory — a known section id or
        // nothing; sizes clamped to what a real monitor could show.
        if (!SettingsSearch.IsKnownSection(SettingsLastSection))
            SettingsLastSection = null;
        // S9: update-delivery repairs — undefined channel/frequency
        // values fall back to the safe defaults (stable only, every
        // launch); malformed kept-installer records drop (a bad record
        // must never produce a rollback offer); a blank last-seen
        // version reads as "fresh install".
        if (!Enum.IsDefined(UpdateChannel))
            UpdateChannel = UpdateChannel.Stable;
        if (!Enum.IsDefined(UpdateCheckFrequency))
            UpdateCheckFrequency = UpdateCheckFrequency.EveryLaunch;
        if (KeptInstaller is { IsWellFormed: false })
            KeptInstaller = null;
        if (PreviousInstaller is { IsWellFormed: false })
            PreviousInstaller = null;
        if (string.IsNullOrWhiteSpace(LastSeenVersion))
            LastSeenVersion = null;
        else
            LastSeenVersion = LastSeenVersion.Trim();
        // S11 #96: the global-hotkey gesture must parse and carry
        // Ctrl or Alt — anything else reads as "the default" (null).
        if (GlobalHotkeyGesture is not null)
        {
            if (ShortcutGesture.TryParse(GlobalHotkeyGesture, out var parsed)
                && (parsed.Modifiers.HasFlag(GestureModifiers.Control)
                    || parsed.Modifiers.HasFlag(GestureModifiers.Alt)))
                GlobalHotkeyGesture = parsed.Format();
            else
                GlobalHotkeyGesture = null;
        }
        // R5 #141/#142/#147/#148: timer lengths clamp to the Core
        // bounds; the quick-note gesture repairs exactly like the
        // show/hide one (unusable = the default); schedules keep
        // only rules that name a real action, capped.
        FocusTimerMinutes = Math.Clamp(FocusTimerMinutes, FocusTimer.MinFocusMinutes, FocusTimer.MaxFocusMinutes);
        FocusBreakMinutes = Math.Clamp(FocusBreakMinutes, FocusTimer.MinBreakMinutes, FocusTimer.MaxBreakMinutes);
        var sessionConfig = new SessionTimerConfig(
            SessionWorkMinutes, SessionBreakMinutes, SessionLongBreakMinutes,
            SessionCyclesBeforeLongBreak).Sanitized();
        SessionWorkMinutes = sessionConfig.WorkMinutes;
        SessionBreakMinutes = sessionConfig.BreakMinutes;
        SessionLongBreakMinutes = sessionConfig.LongBreakMinutes;
        SessionCyclesBeforeLongBreak = sessionConfig.CyclesBeforeLongBreak;
        if (QuickNoteHotkeyGesture is not null)
        {
            if (ShortcutGesture.TryParse(QuickNoteHotkeyGesture, out var noteParsed)
                && (noteParsed.Modifiers.HasFlag(GestureModifiers.Control)
                    || noteParsed.Modifiers.HasFlag(GestureModifiers.Alt)))
                QuickNoteHotkeyGesture = noteParsed.Format();
            else
                QuickNoteHotkeyGesture = null;
        }
        CommandSchedules ??= new List<ScheduledCommand>();
        CommandSchedules = CommandSchedules
            .Select(r => CommandScheduler.Sanitize(r))
            .Where(r => r is not null)
            .Select(r => r!)
            .GroupBy(r => r.Id)
            .Select(g => g.First())
            .Take(CommandScheduler.MaxRules)
            .ToList();
        // S7 #64: an enabled app lock with a missing/malformed
        // credential record can never be satisfied — disable it
        // (fail-open) rather than lock the user out of their own app.
        // The shell logs the repair via AppLockWasRepaired.
        if (AppLockEnabled && !AppLock.HasValidRecord(this))
        {
            AppLockEnabled = false;
            AppLockSalt = null;
            AppLockHash = null;
            AppLockIterations = 0;
            AppLockWasRepaired = true;
        }
        SettingsWindowWidth = SettingsWindowWidth is >= 420 and <= 2000 ? SettingsWindowWidth : 860;
        SettingsWindowHeight = SettingsWindowHeight == 0 || SettingsWindowHeight is >= 400 and <= 2000
            ? SettingsWindowHeight
            : 0;
        LastUrlByProfile ??= new Dictionary<string, string>();
        // Migrate the pre-v0.3.1 shared last page into the default profile.
        if (LastUrl is not null)
        {
            if (IsRestorableUrl(LastUrl) && !LastUrlByProfile.ContainsKey(global::MuseDesktop.Core.Profiles.DefaultId))
                LastUrlByProfile[global::MuseDesktop.Core.Profiles.DefaultId] = LastUrl;
            LastUrl = null;
        }
        // Drop per-profile entries that are not restorable Muse pages.
        foreach (var key in LastUrlByProfile.Keys.ToList())
        {
            if (!IsRestorableUrl(LastUrlByProfile[key]))
                LastUrlByProfile.Remove(key);
        }
        // Per-profile window placement (v0.5.0, S1 #8): migrate the legacy
        // global placement into the default profile's entry on first load,
        // drop entries for profiles that no longer exist, and clamp sizes.
        WindowPlacementByProfile ??= new Dictionary<string, WindowPlacement>();
        if (!WindowPlacementByProfile.ContainsKey(global::MuseDesktop.Core.Profiles.DefaultId))
        {
            WindowPlacementByProfile[global::MuseDesktop.Core.Profiles.DefaultId] = new WindowPlacement
            {
                Left = WindowLeft,
                Top = WindowTop,
                Width = WindowWidth,
                Height = WindowHeight,
                Maximized = WindowMaximized,
            };
        }
        foreach (var key in WindowPlacementByProfile.Keys.ToList())
        {
            var p = WindowPlacementByProfile[key];
            if (p is null || Profiles.All(pr => pr.Id != key))
            {
                WindowPlacementByProfile.Remove(key);
                continue;
            }
            p.Width = p.Width is >= 480 and <= 10000 ? p.Width : 1280;
            p.Height = p.Height is >= 320 and <= 10000 ? p.Height : 860;
        }
        return this;
    }

    private static bool IsRestorableUrl(string? url) =>
        url is not null &&
        UrlPolicy.ClassifyNavigation(url) == LinkDisposition.InApp &&
        Uri.TryCreate(url, UriKind.Absolute, out var u) &&
        UrlPolicy.IsInAppHost(u.Host);

    /// <summary>
    /// The page to open at launch, per the active profile's start-page
    /// choice (v0.4.0 StartAtHome; v0.9.0 S5 #47 the 3-way mode incl. a
    /// validated custom Muse page). Resolution lives in
    /// <see cref="StartPagePolicy"/> so the fallback is unit-tested.
    /// </summary>
    public string StartupUrl => ResolveStartupUrl().Url;

    /// <summary>The launch page plus whether a custom start page failed validation and fell back to Home (the shell logs that case, redacted).</summary>
    public (string Url, bool CustomFellBack) ResolveStartupUrl()
    {
        var active = Profiles.FirstOrDefault(p => p.Id == ActiveProfileId);
        return StartPagePolicy.Resolve(active, ActiveLastUrl);
    }

    /// <summary>Deep copy (JSON round-trip) — the Settings window edits a clone so Cancel can discard cleanly.</summary>
    public AppSettings Clone() =>
        JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(this)) ?? new AppSettings();
}

/// <summary>One profile's remembered window placement (v0.5.0, S1 #8).</summary>
public sealed class WindowPlacement
{
    public double? Left { get; set; }
    public double? Top { get; set; }
    public double Width { get; set; } = 1280;
    public double Height { get; set; } = 860;
    public bool Maximized { get; set; }
}

/// <summary>
/// Loads and saves <see cref="AppSettings"/> as JSON.
/// Saves are atomic (write to a temp file, then replace) so a crash or
/// power loss mid-save cannot leave a torn file. A file that fails to
/// parse is preserved next to the original as <c>.corrupt-*</c> and
/// defaults are used — the user's data is never silently discarded.
/// </summary>
public static class SettingsStore
{
    /// <summary>
    /// The newest settings schema this build can read. Every load
    /// and import runs the migration chain (<see cref="SettingsMigrations"/>)
    /// before Sanitized: a schema 1 file (pre-v0.9.0) steps up to
    /// schema 2, and the next save writes schema 2 — the shell's
    /// startup stamp is now only a backstop. An import
    /// that names a HIGHER schema was written by a newer build whose
    /// fields this build cannot know — TryImport refuses it in plain
    /// words rather than silently dropping the parts it cannot read.
    /// </summary>
    public const int CurrentSchemaVersion = 2;

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static AppSettings Load(string path)
    {
        try
        {
            if (!File.Exists(path))
                return new AppSettings();
            var json = File.ReadAllText(path);
            var settings = JsonSerializer.Deserialize<AppSettings>(json, Options);
            return settings is null
                ? new AppSettings()
                : SettingsMigrations.Migrate(settings).Sanitized();
        }
        catch (Exception)
        {
            try
            {
                var backup = $"{path}.corrupt-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}";
                File.Copy(path, backup, overwrite: false);
            }
            catch
            {
                // Best effort only — returning defaults is the contract.
            }
            return new AppSettings();
        }
    }

    public static void Save(string path, AppSettings settings)
    {
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(settings, Options));
    }

    // Settings export / import (v0.4.0): the same JSON the app itself
    // writes, so a backup made by any build loads in any other. Import
    // runs the migration chain, then Sanitized, like every other
    // load — a hand-edited or damaged file can never produce an
    // invalid settings object.

    /// <summary>Serialize settings for the Settings window's Export button.</summary>
    public static string Export(AppSettings settings) =>
        JsonSerializer.Serialize(settings, Options);

    /// <summary>Parse an imported settings file. On failure, <paramref name="error"/> says why in plain words.</summary>
    public static bool TryImport(string json, out AppSettings? settings, out string? error)
    {
        settings = null;
        error = null;
        try
        {
            var parsed = JsonSerializer.Deserialize<AppSettings>(json, Options);
            if (parsed is null)
            {
                error = "That file doesn't contain MuseDesktop settings.";
                return false;
            }
            if (parsed.SchemaVersion > CurrentSchemaVersion)
            {
                error = $"That file was written by a newer version of MuseDesktop (settings format {parsed.SchemaVersion}). Update MuseDesktop first, then import it.";
                return false;
            }
            settings = SettingsMigrations.Migrate(parsed).Sanitized();
            // Imports must never silently grant unattended approval authority.
            foreach (var profile in settings.Profiles) profile.AutoAcceptApprovalCards = false;
            return true;
        }
        catch (Exception)
        {
            error = "That file couldn't be read as MuseDesktop settings (it may be damaged or from another app).";
            return false;
        }
    }
}
