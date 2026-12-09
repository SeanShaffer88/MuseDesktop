using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using Microsoft.Win32;
using MuseDesktop.Core;

namespace MuseDesktop;

/// <summary>
/// App entry: single-instance enforcement, settings load, diagnostics,
/// then the main window. A second launch never opens a second window —
/// it signals the running instance to come to the front instead.
/// </summary>
public partial class App : System.Windows.Application
{
    private const string MutexName = @"Local\MuseDesktop.SingleInstance";
    private const string ShowEventName = @"Local\MuseDesktop.ShowWindow";

    private Mutex? _mutex;
    private EventWaitHandle? _showEvent;
    private MainWindow? _window;
    private bool _machineQuery;

    public AppSettings Settings { get; private set; } = new();
    public DiagnosticLog Log { get; private set; } = new(AppPaths.LogPath);

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Answer script queries before loading settings, taking the instance
        // lock, logging, or creating any view.
        var versionText = typeof(App).Assembly.GetName().Version?.ToString(3) ?? "?";
        if (MachineQuery.Run(e.Args, versionText, Console.Out) is { } result)
        {
            _machineQuery = true;
            Shutdown(result);
            return;
        }

        // The command-line surface (S3 #23, S4 #33; completed by
        // S11 #100): --background, --smoke-test, --crash-test, --update-check-test, --update-download-test, --first-run-test, --profile <id>,
        // --settings, --home, --downloads, --dictate, --safe-mode and
        // musedesktop:// links; anything unknown is tolerated, never
        // fatal.
        var options = CommandLine.Parse(e.Args);

        // R7 #161: even the pre-instance answers below speak the
        // user's language — a read-only settings peek purely to pick
        // the catalog language (the real load happens further down,
        // unchanged; Load's corrupt-file preservation is timestamped
        // and best-effort, so the peek is safe).
        try { Strings.Initialize(SettingsStore.Load(AppPaths.SettingsPath)); }
        catch { /* English is the fallback — language never breaks startup */ }

        if (!WindowsSupport.IsSupported(OperatingSystem.IsWindows(), Environment.OSVersion.Version,
                RuntimeInformation.OSArchitecture.ToString(), RuntimeInformation.ProcessArchitecture.ToString()))
        {
            System.Windows.MessageBox.Show(Strings.Get("platform.windows11_x64"),
                "MuseDesktop", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        // S11 #100: --help / --version are information, not actions —
        // answered by THIS process, before single-instance, so asking
        // never wakes (or waits behind the lock of) a running instance.
        if (options.ShowVersion)
        {
            var version = typeof(App).Assembly.GetName().Version;
            System.Windows.MessageBox.Show(
                Strings.Format("app.version.body", version?.ToString(3) ?? "?"),
                "MuseDesktop", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }
        if (options.ShowHelp)
        {
            var version = typeof(App).Assembly.GetName().Version;
            System.Windows.MessageBox.Show(
                Strings.Format("app.usage.text", version?.ToString(3) ?? "?"),
                Strings.Get("app.help.caption"), MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        // S8 #72/#73: safe mode is the --safe-mode flag, or Shift held
        // at launch (a rescue for a mouse-only recovery) — the flag is
        // the contract, Shift the convenience. The startup clock
        // starts here, before anything else can be measured.
        var startupClock = new StartupClock();
        var safeMode = options.SafeMode;
        try
        {
            if (System.Windows.Input.Keyboard.Modifiers.HasFlag(System.Windows.Input.ModifierKeys.Shift))
                safeMode = true;
        }
        catch { /* keyboard state unavailable — the flag carries it */ }

        // Smoke-test mode (used by CI): construct the real main window —
        // which runs its XAML — then exit. v0.1.0 compiled and passed every
        // test yet crashed on first launch because nothing ever built the
        // window; this mode makes CI prove the window constructs.
        if (options.SmokeTest)
        {
            RunSmokeTest(startupClock);
            return;
        }

        // Update-check test mode (used by CI): run ONE update check
        // headless — no window, no prompt — and exit. The launch
        // check cannot serve as the proof: it fires from the main
        // window's Loaded handler as fire-and-forget, and a portable
        // copy's offer ends in a modal prompt, which a headless run
        // can neither show nor wait for. This mode runs the same
        // check and the same Core offer decision on a straight line.
        if (options.UpdateCheckTest)
        {
            RunUpdateCheckTest();
            return;
        }

        // Update-download test mode (used by CI): run ONE update
        // check, download the offered installer, and verify its hash
        // headless — no window, no prompt — then exit BEFORE any
        // install. The window flow cannot serve as the proof: the
        // download there ends at an Install button a headless run
        // must never press. This mode runs the same UpdateService
        // calls on a straight line and stops where the user's click
        // begins.
        if (options.UpdateDownloadTest)
        {
            RunUpdateDownloadTest();
            return;
        }

        // First-run test mode (used by CI): run the first-run path
        // headless — no window, no wizard — and exit. The wizard is
        // a modal window a headless run can neither show nor click,
        // and the real launch reads the trigger only after the main
        // window stands; this mode runs the same trigger decision
        // and the same completion code on a straight line.
        if (options.FirstRunTest)
        {
            RunFirstRunTest();
            return;
        }

        _mutex = new Mutex(initiallyOwned: true, MutexName, out var isFirst);
        if (!isFirst)
        {
            // S11 #99/#100: hand the running instance this launch's
            // INTENT before waking it — the pending-intent file is the
            // message, the event below only the knock, and writing
            // first is the ordering that makes the hand-off reliable.
            // Without an actionable flag the intent is "show the
            // window", the behavior second launches have always had.
            try
            {
                PendingIntentStore.Save(AppPaths.PendingIntentPath, SecondLaunchIntent(options));
            }
            catch { /* the wake still applies — a plain show */ }
            // Wake the running instance and exit quietly.
            try
            {
                if (EventWaitHandle.TryOpenExisting(ShowEventName, out var existing))
                {
                    existing.Set();
                    existing.Dispose();
                }
            }
            catch { /* the running instance will simply keep its window */ }
            Shutdown();
            return;
        }

        // R7D: --exit-for-update with NO running instance (the
        // installer raced a quit, or a stray script): this process IS
        // the first instance, and there is nothing to close — exit
        // quietly rather than start the app the installer is about
        // to replace. The mutex above was created by this process and
        // is released in OnExit, so the installer's wait for the
        // mutex to disappear completes at once.
        if (options.ExitForUpdate)
        {
            Log.Info("--exit-for-update: no running instance to close — exiting");
            Shutdown();
            return;
        }

        var settingsFileExisted = File.Exists(AppPaths.SettingsPath);
        Settings = SettingsStore.Load(AppPaths.SettingsPath);
        // Upgrade vs first run (S5 #50): a settings file written by a
        // pre-v0.9.0 build (schema < 2, no firstRunCompleted in it)
        // belongs to an existing user — that is an upgrade, not a
        // first run, and the wizard must not nag them. A file with
        // schema 2 and the flag false is a genuine first run (or a
        // post-reset state, which deliberately re-offers the wizard).
        if (settingsFileExisted && Settings.SchemaVersion < 2 && !Settings.FirstRunCompleted)
            Settings.FirstRunCompleted = true;
        Settings.SchemaVersion = Math.Max(Settings.SchemaVersion, 2);
        // Shell language (R7 #161/#162/#166): resolve the catalog
        // language from the real settings (the peek above may have
        // run on defaults), and give every window the language's
        // reading direction as it loads — one class handler, so
        // right-to-left readiness covers windows added later too.
        Strings.Initialize(Settings);
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                if (sender is Window window)
                    window.FlowDirection = Strings.Current.IsRightToLeft
                        ? System.Windows.FlowDirection.RightToLeft
                        : System.Windows.FlowDirection.LeftToRight;
            }));
        // Shell theme (v0.9.0, S5 #43): apply before any window exists,
        // and keep following Windows while the app runs when the mode
        // says so.
        ThemeManager.Apply(Settings);
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        if (AppPaths.IsPortable)
            Log.Info($"Portable mode (S5 #49): settings live in {AppPaths.RootDir}");
        // First run (S5 #50): the setup wizard shows once — a first run
        // never starts hidden, the wizard needs a visible owner.
        var firstRun = !Settings.FirstRunCompleted;
        // Start-in-tray (S4 #40) is its own toggle, separate from
        // Start-with-Windows: it decides only what a background
        // (autostart-style) launch does. --settings wins over a hidden
        // start — a Settings window needs a visible owner.
        var startHidden = !options.OpenSettings && !firstRun
                          && LaunchVisibility.ShouldStartHidden(options.Background, Settings.StartMinimizedToTray);
        Log.Info($"MuseDesktop {typeof(App).Assembly.GetName().Version} starting" +
                 (options.Background ? (startHidden ? " (background, in tray)" : " (background)") : "") +
                 (safeMode ? " [SAFE MODE]" : ""));

        // musedesktop:// link (S11 #99): parsed against this launch's
        // real profile list, before the lock gate — a link gets no
        // shortcut past the lock. A profile route joins the --profile
        // flow below (persist-as-active, like a per-profile shortcut);
        // the other routes apply as an intent once the window is up. A
        // refusal is logged (scheme/host/path only) and the launch
        // proceeds as a plain one — a bad link never stops the app
        // from opening.
        LaunchIntent? protocolIntent = null;
        string? protocolProfileId = null;
        if (options.ProtocolUri is not null)
        {
            var parsed = LaunchIntent.ParseProtocolUri(
                options.ProtocolUri, Settings.Profiles.Select(p => p.Id).ToArray());
            if (parsed.Intent is not null)
            {
                protocolIntent = parsed.Intent;
                if (parsed.Note is not null)
                    Log.Info($"musedesktop:// link: {parsed.Note}");
                if (parsed.Intent.Kind == LaunchIntentKind.SwitchProfile)
                    protocolProfileId = parsed.Intent.ProfileId;
            }
            else
            {
                Log.Warn($"musedesktop:// link refused: {parsed.Refusal} " +
                         $"({LaunchIntent.DescribeForLog(options.ProtocolUri)})");
            }
        }
        // Protocol registration (S11 #99): the installer registered
        // the scheme at install time; this keeps the registration in
        // line with the Settings toggle (and is the only registration
        // a portable copy ever gets).
        ProtocolRegistration.Sync(Settings, Log);

        // App lock (S7 #64). A broken lock record was already repaired
        // by Sanitized on load (fail-open, never a lockout) — say so.
        if (Settings.AppLockWasRepaired)
            Log.Warn("App lock was turned off: its stored password record was missing or damaged. " +
                     "Set a new app password in Settings → Privacy & security to turn it back on.");
        // The startup gate: for a launch that will SHOW a window, the
        // lock screen runs before the main window exists — WebView2 is
        // never created, so no page can render or navigate before
        // unlock, and cancelling the gate exits the app (no locked
        // zombie). A hidden tray launch skips the modal — showing a
        // password prompt for an autostart launch would be a rude
        // surprise — and the main window starts locked instead: it
        // defers WebView2 entirely and its lock screen appears when
        // the window is first requested from the tray.
        var mainWindowStartsLocked = false;
        if (AppLock.IsLockActive(Settings) && !startHidden)
        {
            if (!AppLock.TryGetRecord(Settings, out var gateRecord) || gateRecord is null
                || !ShowStartupLockGate(gateRecord))
            {
                Log.Info("App lock: startup cancelled at the lock screen — exiting");
                Shutdown();
                return;
            }
            Log.Info("App lock: unlocked at startup");
        }
        else if (AppLock.IsLockActive(Settings))
        {
            mainWindowStartsLocked = true;
            Log.Info("App lock is on — starting locked in the tray (unlock on first show)");
        }

        // --profile <id> (S3 #23): a per-profile shortcut lands in that
        // profile's session. Like a Settings switch, the choice is
        // persisted as the active profile (that's what the existing
        // switch flow does — the last-used profile is what plain launches
        // reopen). An unknown id falls back to the saved active profile.
        // A musedesktop://profile/<id> link (S11 #99) arrives here too,
        // already validated against the profile list above.
        var launchProfileId = options.ProfileId ?? protocolProfileId;
        if (launchProfileId is not null)
        {
            var (launchId, fellBack) = Profiles.ResolveLaunchProfile(Settings, launchProfileId);
            if (fellBack)
                Log.Info($"Launch profile '{launchProfileId}' names no profile; using '{launchId}'");
            Settings.ActiveProfileId = launchId;
        }

        // Stamp the launched profile as last used (S3 #27). Persisted by
        // the main window's settings saves; harmless if lost in a crash.
        var activeProfile = Settings.Profiles.FirstOrDefault(p => p.Id == Settings.ActiveProfileId);
        if (activeProfile is not null)
            activeProfile.LastUsedUtc = DateTimeOffset.UtcNow;

        // R3 #129: count this launch in the local-only usage tallies.
        // Best-effort by design — a tally failure never blocks a launch.
        try
        {
            var usage = ProfileUsageStore.Load(AppPaths.ProfileUsagePath);
            usage.RecordLaunch(Settings.ActiveProfileId, DateTimeOffset.UtcNow);
            ProfileUsageStore.Save(AppPaths.ProfileUsagePath, usage);
        }
        catch (Exception ex) { Log.Warn($"Profile usage tally failed: {ex.Message}"); }

        // R5 #150: the same launch in the weekly stats (per-week
        // buckets for the dashboard + digest). Equally best-effort,
        // equally local.
        try
        {
            var weekly = WeeklyStatsStore.Load(AppPaths.WeeklyStatsPath);
            weekly.RecordLaunch(Settings.ActiveProfileId, DateTimeOffset.UtcNow);
            WeeklyStatsStore.Save(AppPaths.WeeklyStatsPath, weekly);
        }
        catch (Exception ex) { Log.Warn($"Weekly stats tally failed: {ex.Message}"); }

        // R3 #122: the LAUNCH profile's own PIN, gated after the
        // global app lock above (the global credential is always asked
        // first). A visible launch gets the profile gate now, as its
        // own modal; a hidden launch defers it to the main window's
        // first real show (the hidden-start contract: no window pops
        // at sign-in).
        AppLockRecord? pendingProfileLock = null;
        if (activeProfile is not null
            && ProfileLock.IsLockActive(activeProfile)
            && ProfileLock.TryGetRecord(activeProfile, out var profileRecord)
            && profileRecord is not null)
        {
            if (!startHidden)
            {
                if (!ShowStartupLockGate(profileRecord))
                {
                    Log.Info("Profile PIN: startup cancelled at the profile lock screen — exiting");
                    Shutdown();
                    return;
                }
                Log.Info("Profile PIN: unlocked at startup");
            }
            else
            {
                pendingProfileLock = profileRecord;
                Log.Info("Profile PIN is on for the launch profile — starting in the tray (PIN asked on first show)");
            }
        }

        RunPendingProfileFolderDeletions();
        // R7F (v1.8.8): the saved-password sweep — passwords a
        // pre-v1.8.8 version let WebView2 save are deleted from every
        // profile's WebView2 folder, before any WebView2 environment
        // exists. Running it here (not only in the installer) covers
        // portable-zip copies, which never run an installer. The
        // sweep's file set names only the two stored-password files —
        // cookies are never in it, so sign-ins survive. Counts only
        // are logged, and only when something happened.
        try
        {
            var sweep = SavedPasswordSweep.Run(AppPaths.ProfilesDataRoot);
            if (sweep.Deleted > 0)
                Log.Info($"Startup password sweep removed {sweep.Deleted} saved-password file(s) left by an older version — MuseDesktop never saves passwords now. Sign-in cookies were not touched.");
            if (sweep.Failed > 0)
                Log.Warn($"Startup password sweep couldn't remove {sweep.Failed} saved-password file(s) (likely in use); the sweep runs again at the next launch.");
        }
        catch (Exception ex) { Log.Warn($"Startup password sweep failed: {ex.Message}"); }
        // S8 #75: the startup cache-cap pass — capped profiles over
        // their cap get their allowlisted caches trimmed, and the
        // cleanup is stamped so Settings can show it happened (never
        // silent). Runs before any WebView2 environment exists.
        try
        {
            if (CacheCleanupRunner.RunAllProfiles(Settings, Log))
                SettingsStore.Save(AppPaths.SettingsPath, Settings);
        }
        catch (Exception ex) { Log.Warn($"Startup cache cleanup failed: {ex.Message}"); }
        // S8 #79: the once-a-day automatic backup also runs here, so
        // a launch-only session still leaves a fresh backup behind.
        BackupService.MaybeAutoBackup(Log);

        DispatcherUnhandledException += (_, args) =>
        {
            // Full exception (type, inner exceptions, stack) — v0.1.0 logged
            // only Message and the inner cause of its startup crash was lost.
            Log.Error($"Unhandled: {args.Exception}");
            if (options.CrashTest)
            {
                // The crash proof must end as a real process failure. It
                // leaves the exception unhandled after the normal log
                // write, and it never blocks on the recovery prompt.
                args.Handled = false;
                return;
            }
            args.Handled = true;
            System.Windows.MessageBox.Show(
                Strings.Format("app.unhandled_error", AppPaths.LogPath),
                "MuseDesktop", MessageBoxButton.OK, MessageBoxImage.Warning);
        };

        if (options.CrashTest)
        {
            // Throw on the dispatcher, where the handler above owns the
            // crash path. A direct throw here would bypass that handler.
            Dispatcher.BeginInvoke(new Action(() =>
            {
                throw new InvalidOperationException(
                    "Crash test: deliberate unhandled exception.");
            }));
            return;
        }

        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        var listener = new Thread(WaitForShowSignal) { IsBackground = true, Name = "ShowSignal" };
        listener.Start();

        Autostart.Sync(Settings.StartWithWindows);

        try
        {
            _window = new MainWindow(Settings, Log, mainWindowStartsLocked, safeMode, startupClock);
        }
        catch (Exception ex)
        {
            Log.Error($"Main window creation failed: {ex}");
            System.Windows.MessageBox.Show(
                Strings.Format("app.main_window_failed", AppPaths.LogPath),
                "MuseDesktop", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }
        MainWindow = _window;
        // R3 #122: hand the deferred profile PIN to the window (its
        // first real show presents it, after any global unlock).
        if (pendingProfileLock is not null)
            _window.RequireProfileUnlock(pendingProfileLock);
        if (startHidden)
            _window.StartHidden();
        else
            _window.Show();
        if (options.OpenSettings)
        {
            // Jump List Settings task (S4 #33): the window is up; open
            // Settings once the dispatcher settles.
            var window = _window;
            Dispatcher.BeginInvoke(new Action(() => window.OpenSettingsWindow()));
        }
        // S11 #99/#100: the rest of this launch's intent applies now
        // the window is up, through the same ApplyLaunchIntent a
        // second launch uses — including its lock rule. One
        // exception: a launch that started HIDDEN in the tray only
        // queues its intent — popping the lock screen or a window at
        // sign-in is exactly what a background launch promises not
        // to do (S7); the intent applies at the first real show.
        // --settings ran above and --profile before the window
        // existed, so neither re-applies here.
        var coldIntent = protocolIntent ?? LaunchIntent.FromCommandLine(options);
        if (coldIntent.Kind is LaunchIntentKind.GoHome or LaunchIntentKind.OpenDownloads
                or LaunchIntentKind.QuickDictate or LaunchIntentKind.ShowHelp or LaunchIntentKind.OpenCommandPalette
            || (coldIntent.Kind == LaunchIntentKind.OpenSettings && !options.OpenSettings))
        {
            var window = _window;
            if (startHidden)
                window.QueueLaunchIntent(coldIntent);
            else
                Dispatcher.BeginInvoke(new Action(() => window.ApplyLaunchIntent(coldIntent)));
        }
        if (firstRun)
        {
            var window = _window;
            Dispatcher.BeginInvoke(new Action(() => RunFirstRunWizard(window)));
        }
        else if (!mainWindowStartsLocked)
        {
            // S9 #82: What's New shows once on the first launch of a
            // new version. A locked window skips it this launch (the
            // version stays unrecorded, so it shows after unlock on a
            // later launch) — release notes never precede the password.
            var window = _window;
            Dispatcher.BeginInvoke(new Action(() => MaybeShowWhatsNew(window)));
        }
    }

    /// <summary>
    /// What's New (S9 #82): Core decides from the last-seen version;
    /// this shows the running version's CHANGELOG section from the
    /// WhatsNew.md content file shipped beside the exe, then records
    /// the version as seen — including when the notes are missing, so
    /// a packaging slip can't nag every launch.
    /// </summary>
    private void MaybeShowWhatsNew(MainWindow owner)
    {
        try
        {
            var current = typeof(App).Assembly.GetName().Version?.ToString(3);
            if (current is null)
                return;
            var decision = WhatsNew.Decide(Settings.LastSeenVersion, current, Settings.ShowWhatsNew);
            if (decision == WhatsNewDecision.Skip)
                return;
            if (decision == WhatsNewDecision.Show)
            {
                var notesPath = Path.Combine(AppContext.BaseDirectory, "WhatsNew.md");
                var body = File.Exists(notesPath)
                    ? WhatsNew.ExtractSection(File.ReadAllText(notesPath), current)
                    : null;
                if (body is not null)
                {
                    var dialog = new WhatsNewWindow(current, body) { Owner = owner };
                    ShellTextScaling.Apply(dialog, Settings.ShellFontScale);
                    FocusReturn.ShowDialog(dialog);
                    if (dialog.NeverShowAgain)
                        Settings.ShowWhatsNew = false;
                    Log.Info($"What's New shown for v{current}");
                }
                else
                {
                    Log.Warn($"What's New: no section for v{current} in WhatsNew.md — nothing shown");
                }
            }
            Settings.LastSeenVersion = current;
            try { SettingsStore.Save(AppPaths.SettingsPath, Settings); }
            catch (Exception ex) { Log.Warn($"Saving the What's New seen-version failed: {ex.Message}"); }
        }
        catch (Exception ex)
        {
            Log.Warn($"What's New failed: {ex.Message}");
        }
    }

    /// <summary>
    /// A second launch's intent (S11 #99/#100), computed in the
    /// launching process: a musedesktop:// link validates against the
    /// SAVED profile list (a read-only load — the file the running
    /// instance owns isn't touched); a refused link still wakes the
    /// window, because the user clicked something and silence plus a
    /// log line they can't see would be worse than the app appearing.
    /// --safe-mode on a running instance is noted and dropped: safe
    /// mode describes how a process starts.
    /// </summary>
    private LaunchIntent SecondLaunchIntent(CommandLineOptions options)
    {
        // R7D: an exit-for-update launch carries exactly one ask —
        // it outranks any link or flag that rode along (the installer
        // passes the flag alone; anything else beside it is noise).
        if (options.ExitForUpdate)
            return new LaunchIntent(LaunchIntentKind.ExitForUpdate);
        if (options.ProtocolUri is not null)
        {
            var saved = SettingsStore.Load(AppPaths.SettingsPath);
            var parsed = LaunchIntent.ParseProtocolUri(
                options.ProtocolUri, saved.Profiles.Select(p => p.Id).ToArray());
            if (parsed.Intent is not null)
            {
                if (parsed.Note is not null)
                    Log.Info($"musedesktop:// link: {parsed.Note}");
                return parsed.Intent;
            }
            Log.Warn($"musedesktop:// link refused: {parsed.Refusal} " +
                     $"({LaunchIntent.DescribeForLog(options.ProtocolUri)})");
            return LaunchIntent.ShowWindow;
        }
        if (options.SafeMode)
            Log.Info("--safe-mode ignored: MuseDesktop is already running (safe mode is launch-time only)");
        return LaunchIntent.FromCommandLine(options);
    }

    /// <summary>
    /// The startup lock gate (S7 #64): a modal lock screen with no
    /// owner and no main window behind it. True only when the user
    /// unlocked; closing it (or its "Exit MuseDesktop" button)
    /// returns false and the caller shuts down.
    /// </summary>
    private bool ShowStartupLockGate(AppLockRecord record)
    {
        var gate = new LockWindow(record, new AppLockThrottle(), exitOnClose: true);
        ShellTextScaling.Apply(gate, Settings.ShellFontScale);
        FocusReturn.ShowDialog(gate);
        return gate.Unlocked;
    }

    /// <summary>
    /// OS preference changes re-resolve the shell palette (S5 #43 made
    /// this Follow-Windows-only; S6 #51 widened it): a High Contrast
    /// toggle must also repaint the shell even in Dark/Light mode, and
    /// re-applying is cheap and idempotent, so every preference change
    /// simply re-applies.
    /// </summary>
    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        Dispatcher.BeginInvoke(new Action(() => ThemeManager.Apply(Settings)));
    }

    /// <summary>
    /// The first-run setup wizard (S5 #50), shown once per settings
    /// file. It edits a clone; Save adopts the four choices, and ANY
    /// exit (Save, Skip, or the X) records completion so the wizard
    /// never nags twice. Adoption writes the live settings object the
    /// main window already holds, then persists.
    /// </summary>
    private void RunFirstRunWizard(MainWindow owner)
    {
        var target = Settings.Clone();
        var wizard = new SetupWizardWindow(target, markCompletedOnSkip: false) { Owner = owner };
        var saved = FocusReturn.ShowDialog(wizard) == true;
        if (saved)
        {
            Settings.CloseToTray = target.CloseToTray;
            Settings.StartWithWindows = target.StartWithWindows;
            Settings.DownloadsFolder = target.DownloadsFolder;
            Settings.CheckForUpdates = target.CheckForUpdates;
        }
        CompleteFirstRun();
        Log.Info(saved ? "First-run setup wizard completed" : "First-run setup wizard skipped");
    }

    /// <summary>
    /// The first-run completion: the acts every exit from the wizard
    /// runs, and the only acts the headless first-run test mode
    /// performs. Record the flag on the live settings, sync autostart
    /// to the (possibly just-adopted) choice, and persist. A save
    /// failure is a warning, never a startup failure — the wizard
    /// must not nag twice, and the flag rides the next save.
    /// </summary>
    private void CompleteFirstRun()
    {
        Settings.FirstRunCompleted = true;
        Autostart.Sync(Settings.StartWithWindows);
        try { SettingsStore.Save(AppPaths.SettingsPath, Settings); }
        catch (Exception ex) { Log.Warn($"Saving settings after the first-run wizard failed: {ex.Message}"); }
    }

    /// <summary>
    /// The headless first run behind --first-run-test: the real
    /// startup's trigger decision and completion, without the window
    /// or the wizard. The mode loads settings exactly as startup
    /// does — the pre-v0.9.0 upgrade guard and the schema stamp
    /// included — then reads the same trigger (!FirstRunCompleted).
    /// One run.log line per step, so a CI proof can read the path
    /// back from the log alone: an open profile logs that the path
    /// fires, runs CompleteFirstRun (the code the wizard's exit
    /// runs), and reads the saved file back; a completed profile
    /// logs that the path does not fire.
    /// Exit 0 = a definite end state (completed now, or already
    /// completed). Exit 1 = the completion did not stand on disk —
    /// the read-back line names what stands instead.
    /// </summary>
    private void RunFirstRunTest()
    {
        var settingsFileExisted = File.Exists(AppPaths.SettingsPath);
        Settings = SettingsStore.Load(AppPaths.SettingsPath);
        // The same two acts the real launch performs before it reads
        // the trigger (see OnStartup): a pre-v0.9.0 file belongs to
        // an upgrader, not a first run; the schema stamp is the
        // backstop for the migration chain's in-memory lift.
        if (settingsFileExisted && Settings.SchemaVersion < 2 && !Settings.FirstRunCompleted)
            Settings.FirstRunCompleted = true;
        Settings.SchemaVersion = Math.Max(Settings.SchemaVersion, 2);

        if (Settings.FirstRunCompleted)
        {
            Log.Info("First-run test: firstRunCompleted stands true — the first-run path does not fire.");
            Shutdown(0);
            return;
        }

        Log.Info(settingsFileExisted
            ? "First-run test: the settings file stands with firstRunCompleted false — the first-run path fires."
            : "First-run test: no settings file stands — the first-run path fires.");
        CompleteFirstRun();

        // Read the saved file back: the completion counts only if
        // the flag and the current schema stand on disk.
        var saved = SettingsStore.Load(AppPaths.SettingsPath);
        if (File.Exists(AppPaths.SettingsPath) && saved.FirstRunCompleted
            && saved.SchemaVersion == SettingsStore.CurrentSchemaVersion)
        {
            Log.Info($"First-run test: completion stands on disk — the settings file reads schema {saved.SchemaVersion} with firstRunCompleted true.");
            Shutdown(0);
        }
        else
        {
            Log.Warn($"First-run test: the completion did not stand on disk (file exists: {File.Exists(AppPaths.SettingsPath)}, schema {saved.SchemaVersion}, firstRunCompleted {saved.FirstRunCompleted}).");
            Shutdown(1);
        }
    }

    /// <summary>
    /// Deferred profile-folder deletion (S3 #28): profiles removed while
    /// their folder couldn't be deleted (it belonged to the then-running
    /// profile, or the delete failed) are retried here — after the single-
    /// instance check, before the main window creates any WebView2
    /// environment, and never for the profile this launch is using.
    /// Successes leave the list; failures stay queued for next launch.
    /// </summary>
    private void RunPendingProfileFolderDeletions()
    {
        if (Settings.PendingProfileFolderDeletions.Count == 0)
            return;
        var changed = false;
        foreach (var id in Settings.PendingProfileFolderDeletions.ToList())
        {
            if (id == Settings.ActiveProfileId)
                continue; // never delete the folder this launch is about to use
            try
            {
                var dir = AppPaths.ProfileDir(id);
                if (Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
                Settings.PendingProfileFolderDeletions.Remove(id);
                changed = true;
                Log.Info($"Deleted data folder of previously removed profile {id}");
            }
            catch (Exception ex)
            {
                Log.Warn($"Deferred deletion of profile {id} folder failed (will retry next launch): {ex.Message}");
            }
        }
        if (changed)
        {
            try { SettingsStore.Save(AppPaths.SettingsPath, Settings); }
            catch (Exception ex) { Log.Warn($"Saving settings after deferred deletions failed: {ex.Message}"); }
        }
    }

    private async void RunSmokeTest(StartupClock startupClock)
    {
        Settings = SettingsStore.Load(AppPaths.SettingsPath);

        // One overall deadline for the whole run. The per-phase caps
        // can add up past the workflow step cap. The dialog phase has
        // no cap at all. The timer runs on a pool thread, so it fires
        // even when the UI thread is the stuck part. The handler
        // writes the phase name to run.log first, so a stall names
        // its phase before the run ends.
        var deadline = new SmokeDeadline();
        using var deadlineTimer = new System.Threading.Timer(
            _ => OnSmokeDeadlineReached(deadline), null,
            SmokeDeadline.Limit, Timeout.InfiniteTimeSpan);
        void Finish(int exitCode)
        {
            deadline.Finish();
            Shutdown(exitCode);
        }

        MainWindow window;
        try
        {
            window = new MainWindow(Settings, Log, startupClock: startupClock);
        }
        catch (Exception ex)
        {
            Log.Error($"SMOKE-TEST FAILED (window construction): {ex}");
            Finish(1);
            return;
        }

        Log.Info("SMOKE-TEST: main window constructed");
        try
        {
            deadline.EnterPhase(SmokePhases.WebViewWait);
            window.Show();
            var ready = await window.WaitForWebViewReadyAsync(TimeSpan.FromSeconds(45));
            if (ready)
            {
                deadline.EnterPhase(SmokePhases.DualChecks);
                if (!await window.SmokeDualModeAsync(TimeSpan.FromSeconds(45)))
                {
                    Log.Error("SMOKE-TEST FAILED: Dual controls or WebView2 initialization");
                    Finish(1);
                    return;
                }
                Log.Info("SMOKE-TEST OK: main and Dual WebView2 initialized; live pane moves and native privacy cover checked");
                window.RecordSmokeLaunchMeasurement();
                deadline.EnterPhase(SmokePhases.PromptAndAttachmentDialogs);
                SmokePromptAndAttachmentOptions(window);
                window.Close();
                Finish(0);
            }
            else
            {
                Log.Error("SMOKE-TEST FAILED: WebView2 did not initialize within 45s");
                Finish(1);
            }
        }
        catch (Exception ex)
        {
            Log.Error($"SMOKE-TEST FAILED: {ex}");
            Finish(1);
        }
    }

    /// <summary>
    /// The headless update check behind --update-check-test: one
    /// check, the outcome written to run.log, then exit. A portable
    /// copy's offer is Core's PortableUpdateOffer — the decision the
    /// launch prompt shows — and the log line names the offered
    /// package file (never a URL, never the Setup installer), so a
    /// CI proof can read the decision back from the log alone.
    /// Exit 0 = the check reached a definite answer (an offer, or
    /// up to date). Exit 1 = the check itself gave no answer
    /// (offline, rate limit, bad data) — the log lines name which.
    /// </summary>
    private async void RunUpdateCheckTest()
    {
        Settings = SettingsStore.Load(AppPaths.SettingsPath);
        var version = typeof(App).Assembly.GetName().Version ?? new Version(0, 0, 0);
        var outcome = await UpdateService.CheckAsync(version, Settings.UpdateChannel, Log);
        switch (outcome.Kind)
        {
            case UpdateOutcomeKind.Available when AppPaths.IsPortable:
                var offer = outcome.Release is null ? null : PortableUpdateOffer.Create(outcome.Release);
                if (offer is null)
                {
                    Log.Warn("Update check test: an update is available, but its portable offer could not be built.");
                    Shutdown(1);
                    return;
                }
                Log.Info(offer.IsPackageDownload
                    ? $"Update check test: portable update offered — v{offer.Version}, package {UpdateAssets.PortableInstallerAssetName(offer.Version)}"
                    : $"Update check test: portable update offered — v{offer.Version}, release page (that release carries no portable package)");
                Shutdown(0);
                break;
            case UpdateOutcomeKind.Available:
                Log.Info($"Update check test: update available — {outcome.Tag}; this copy is installed, so the Setup path stands.");
                Shutdown(0);
                break;
            case UpdateOutcomeKind.UpToDate:
                Log.Info("Update check test: up to date — no offer.");
                Shutdown(0);
                break;
            default:
                Log.Warn($"Update check test: the check gave no answer ({outcome.Kind}).");
                Shutdown(1);
                break;
        }
    }

    /// <summary>Progress sink for the headless download test: the download's percent/ETA text has nowhere to go, and the step lines in run.log are the record.</summary>
    private sealed class NullProgress : IProgress<string>
    {
        public void Report(string value) { }
    }

    /// <summary>
    /// The headless update download behind --update-download-test:
    /// one check, one download, one hash verify — the installed path
    /// the update window drives — then exit BEFORE any install. The
    /// mode writes one run.log line per step (check, download,
    /// verify), each naming the installer file, so a CI proof can
    /// read every step back from the log alone. The verify step is
    /// the service's own: the downloaded bytes must match the
    /// release's SHA256SUMS.txt or the file is deleted, never left
    /// launchable. A portable copy never reaches the download — the
    /// Setup installer is installed-only (PortableUpdatePolicy), so
    /// the mode refuses and exits.
    /// Exit 0 = an update was found and its installer stands in the
    /// updates folder, hash-verified. Exit 1 = a step gave no such
    /// answer (portable copy, no update, offline, rate limit, sums
    /// missing, hash mismatch, download failed) — the log lines name
    /// which step and why.
    /// </summary>
    private async void RunUpdateDownloadTest()
    {
        Settings = SettingsStore.Load(AppPaths.SettingsPath);
        if (AppPaths.IsPortable)
        {
            Log.Warn("Update download test: this copy is portable — the Setup download is installed-only, so no step ran.");
            Shutdown(1);
            return;
        }
        var version = typeof(App).Assembly.GetName().Version ?? new Version(0, 0, 0);
        var outcome = await UpdateService.CheckAsync(version, Settings.UpdateChannel, Log);
        if (outcome.Kind != UpdateOutcomeKind.Available || outcome.Release is null)
        {
            Log.Warn($"Update download test: check — no download to verify ({outcome.Kind}).");
            Shutdown(1);
            return;
        }
        Log.Info($"Update download test: check — {outcome.Tag} is available (running {version.ToString(3)})");
        var installer = UpdateAssets.PickInstaller(outcome.Release, UpdateService.ArchToken);
        if (installer is null)
        {
            Log.Warn($"Update download test: download — release {outcome.Tag} has no installer for {UpdateService.ArchToken}.");
            Shutdown(1);
            return;
        }
        Log.Info($"Update download test: download — {installer.Name} into the updates folder");
        var result = await UpdateService.DownloadAndVerifyAsync(
            outcome.Release, AppPaths.UpdatesDir, Log, new NullProgress());
        if (result.Outcome != UpdateDownloadOutcome.Verified)
        {
            Log.Warn($"Update download test: verify — {installer.Name} did not verify ({result.Outcome}).");
            Shutdown(1);
            return;
        }
        Log.Info($"Update download test: verify — {installer.Name} matches the release SHA256SUMS.txt; no install ran");
        Shutdown(0);
    }

    private void OnSmokeDeadlineReached(SmokeDeadline deadline)
    {
        // This runs on the timer thread, not the UI thread. The log
        // write is safe here: DiagnosticLog locks on write. The phase
        // name lands in run.log even when the UI thread never runs
        // again. Shutdown belongs on the UI thread, so it is posted.
        if (deadline.IsFinished || !deadline.Expired)
            return;
        Log.Error($"SMOKE-TEST FAILED: overall deadline of {SmokeDeadline.LimitSeconds} seconds reached in phase '{deadline.Phase}'");
        Dispatcher.BeginInvoke(new Action(() => Shutdown(1)));
    }

    /// <summary>
    /// Show one smoke window without a modal dialog, run its
    /// checks on this call stack, then close the window. Three
    /// earlier designs ran the checks from a dispatcher callback
    /// inside a modal ShowDialog, and each callback could starve
    /// on the hosted runner: a ContextIdle post waits for an idle
    /// queue the busy main window never gives, ContentRendered
    /// waits for a display composition the runner never does, and
    /// a dispatcher timer waits for the modal frame to pump it.
    /// A non-modal Show returns at once. UpdateLayout completes
    /// the layout on this thread. The checks then run in order,
    /// and no callback, render pass, or nested pump can stall
    /// the phase. See DECISIONS.md.
    /// </summary>
    private void ShowSmokeWindow(Window window, Action checks)
    {
        window.Show();
        window.UpdateLayout();
        try { checks(); }
        finally { window.Close(); }
    }

    private void SmokePromptAndAttachmentOptions(MainWindow owner)
    {
        Log.Info("SMOKE-TEST: prompt and attachment options");
        var working = Settings.Clone();
        working.SettingsLastSection = SettingsSearch.ProfilesId;
        var approvalProfile = working.Profiles.First(p => p.Id == working.ActiveProfileId);
        approvalProfile.AutoAcceptApprovalCards = true; // Working copy only; never apply during smoke.
        var settings = new SettingsWindow(working, Log, null, (_, _) => { }) { Owner = owner };
        Log.Info("SMOKE-TEST: settings window opening");
        ShowSmokeWindow(settings, () =>
        {
            Log.Info("SMOKE-TEST: settings window checks");
            var host = (System.Windows.Controls.StackPanel)settings.FindName("QuickAttachOptionsHost");
            var screenshot = host.Children.OfType<System.Windows.Controls.CheckBox>().Single();
            if (!screenshot.IsVisible) throw new InvalidOperationException("Attachment controls are not visible.");
            screenshot.IsChecked = false;
            screenshot.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            host.Children.OfType<System.Windows.Controls.ComboBox>().Single().SelectedItem = 4;
            if (working.QuickAttachIncludeScreenshots || working.QuickAttachMaxFiles != 4)
                throw new InvalidOperationException("Attachment preferences did not update the working settings.");
            var approvalHost = (System.Windows.Controls.StackPanel)settings.FindName("AutoApprovalOptionsHost");
            var approval = approvalHost.Children.OfType<System.Windows.Controls.CheckBox>().Single();
            if (!approval.IsVisible || approval.IsChecked != true ||
                string.IsNullOrWhiteSpace(System.Windows.Automation.AutomationProperties.GetName(approval)) ||
                string.IsNullOrWhiteSpace(System.Windows.Automation.AutomationProperties.GetHelpText(approval)))
                throw new InvalidOperationException("Approval opt-in binding or accessible description failed.");
            approval.IsChecked = false;
            approval.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            if (approvalProfile.AutoAcceptApprovalCards)
                throw new InvalidOperationException("Disabling approval automation did not update the working profile.");
        });

        var prompt = new TextPromptWindow(Strings.Get("text_input"), Strings.Get("text_input"), "123456",
            multiline: true, maxLength: 5) { Owner = owner };
        Log.Info("SMOKE-TEST: prompt window opening");
        var accepted = false;
        ShowSmokeWindow(prompt, () =>
        {
            Log.Info("SMOKE-TEST: prompt window checks");
            var input = (System.Windows.Controls.TextBox)prompt.FindName("InputText");
            var save = (System.Windows.Controls.Button)prompt.FindName("OkButton");
            var count = (System.Windows.Controls.TextBlock)prompt.FindName("CharacterCount");
            if (input.MaxLength != 5 || string.IsNullOrEmpty(count.Text) || input.Text != "123456")
                throw new InvalidOperationException("Prompt limits/count silently changed existing text.");
            save.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            if (!prompt.IsVisible)
                throw new InvalidOperationException("Over-limit prompt was accepted.");
            input.Text = "12345";
            // The valid click cannot run here: OnOk would set
            // DialogResult, and that throws on a non-modal window.
            // TryAccept is the same decision OnOk makes, minus the
            // dialog result. The over-limit click above already
            // proved the button reaches that decision.
            accepted = prompt.TryAccept();
        });
        if (!accepted) throw new InvalidOperationException("Valid bounded prompt was not accepted.");
        Log.Info("SMOKE-TEST OK: attachment preferences and bounded multiline prompt verified");
    }

    private void WaitForShowSignal()
    {
        while (_showEvent is not null)
        {
            try
            {
                _showEvent.WaitOne();
                Dispatcher.Invoke(() =>
                {
                    // S11 #99/#100: the wake carries the launching
                    // process's intent (written before it knocked).
                    // No file (a wake from before this feature, or a
                    // failed write) is the plain "show the window".
                    var intent = PendingIntentStore.Take(AppPaths.PendingIntentPath)
                                 ?? LaunchIntent.ShowWindow;
                    _window?.ApplyLaunchIntent(intent);
                });
            }
            catch (ObjectDisposedException) { return; }
            catch (ThreadInterruptedException) { return; }
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_machineQuery)
        {
            base.OnExit(e);
            return;
        }

        try
        {
            Log.Info("MuseDesktop exiting");
            _showEvent?.Dispose();
            _mutex?.ReleaseMutex();
            _mutex?.Dispose();
        }
        catch { /* shutdown must not hang on cleanup */ }
        base.OnExit(e);
    }
}
