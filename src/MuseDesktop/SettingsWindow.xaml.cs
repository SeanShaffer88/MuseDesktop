using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Data;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using MuseDesktop.Core;

namespace MuseDesktop;

/// <summary>Profile accent color key → brush for the profile list dot (S3 #24); "no color" paints transparent.
/// Media types are fully qualified: the WinForms global usings make the short names ambiguous with System.Drawing.</summary>
public sealed class ProfileColorBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string key && ProfileColors.HexFor(key) is { } hex
            ? new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex))
            : System.Windows.Media.Brushes.Transparent;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// Edits a CLONE of the app settings (see AppSettings.Clone): OK adopts the
/// clone, Cancel discards it. The live actions live in the Privacy &amp;
/// security section (S7): clear-data, permissions, and site data run
/// against the WebView2 profiles through the main window's
/// <see cref="WebPrivacyGateway"/> — they act on profile data, not on
/// settings, so they take effect immediately and Cancel can't undo them
/// (each one confirms first and says exactly what it will do).
/// </summary>
public partial class SettingsWindow : Window
{
    private readonly AppSettings _working;
    private readonly DiagnosticLog _log;
    private readonly WebPrivacyGateway? _privacy;
    private readonly Action<AppSettings, string> _switchProfile;
    private readonly Func<string>? _notificationTest;
    private readonly Func<string>? _globalHotkeyStatus;
    private readonly Action<AppSettings, string>? _applyWorkspace;
    private readonly Func<string>? _quickNoteHotkeyStatus;
    private readonly Func<string>? _quickAskHotkeyStatus;
    private readonly Action? _openWeeklyDigest;
    private readonly Action? _openStatsDashboard;
    private readonly Func<int>? _activeDownloadCount;
    /// <summary>Local records validated and staged by a full-backup import; written only by OK.</summary>
    public LocalDataBackupContents? PendingLocalDataRestore { get; private set; }
    /// <summary>Workspace glyph choices (R2 #119), parallel to WorkspaceGlyphCombo's items: null ("No icon") then the palette keys.</summary>
    private readonly List<string?> _glyphKeys = new();
    /// <summary>True while workspace controls are being filled from the working settings (their change handlers must not write back).</summary>
    private bool _syncingWorkspaceControls;
    public SettingsWindow(AppSettings working, DiagnosticLog log, WebPrivacyGateway? privacy,
        Action<AppSettings, string> switchProfile, Func<string>? notificationTest = null,
        Func<string>? globalHotkeyStatus = null,
        Action<AppSettings, string>? applyWorkspace = null,
        Func<string>? quickNoteHotkeyStatus = null,
        Func<string>? quickAskHotkeyStatus = null,
        Action? openWeeklyDigest = null,
        Action? openStatsDashboard = null,
        Func<int>? activeDownloadCount = null)
    {
        _working = working;
        _log = log;
        _privacy = privacy;
        _switchProfile = switchProfile;
        _notificationTest = notificationTest;
        _globalHotkeyStatus = globalHotkeyStatus;
        _applyWorkspace = applyWorkspace;
        _quickNoteHotkeyStatus = quickNoteHotkeyStatus;
        _quickAskHotkeyStatus = quickAskHotkeyStatus;
        _openWeeklyDigest = openWeeklyDigest;
        _openStatsDashboard = openStatsDashboard;
        _activeDownloadCount = activeDownloadCount;
        InitializeComponent();
        SetupAutoApprovalOption();

        // S5 #48: reopen at the remembered size; the last section is
        // restored on Loaded (once layout exists to scroll).
        Width = _working.SettingsWindowWidth;
        if (_working.SettingsWindowHeight > 0)
            Height = _working.SettingsWindowHeight;
        SourceInitialized += (_, _) => ThemeManager.ApplyTitleBar(this);
        Loaded += OnSettingsLoaded;

        // The section registry (S5 #41/#48): id ↔ container ↔ header,
        // in layout order — shared by search and the scroll tracker.
        // R7E: the container is the section's CARD (the border the
        // window shows/hides per page and per search); the section
        // panel inside it is untouched.
        _sections = new (string, System.Windows.Controls.Border, System.Windows.Controls.TextBlock)[]
        {
            (SettingsSearch.BehaviorId, CardBehavior, HeaderBehavior),
            (SettingsSearch.TrayId, CardTray, HeaderTray),
            (SettingsSearch.ProfilesId, CardProfiles, HeaderProfiles),
            (SettingsSearch.WorkspacesId, CardWorkspaces, HeaderWorkspaces),
            (SettingsSearch.AppearanceId, CardAppearance, HeaderAppearance),
            (SettingsSearch.ZoomId, CardZoom, HeaderZoom),
            (SettingsSearch.AccessibilityId, CardAccessibility, HeaderAccessibility),
            (SettingsSearch.LanguageId, CardLanguage, HeaderLanguage),
            (SettingsSearch.DownloadsId, CardDownloads, HeaderDownloads),
            (SettingsSearch.DataId, CardData, HeaderData),
            (SettingsSearch.FocusId, CardFocus, HeaderFocus),
            (SettingsSearch.PrivacyId, CardPrivacy, HeaderPrivacy),
        };

        // R7E: the rail's pages, from the Core catalog — each entry's
        // title is resolved once, here, in the window's language
        // (this window is rebuilt per open, like every shell window).
        foreach (var page in SettingsPages.Pages)
            _navItems.Add(new SettingsNavItem(page, Strings.Get(page.NavTitleKey)));
        NavList.ItemsSource = _navItems;

        // S6 #57: the zoom lists come from the step table for the
        // working extended-range choice; the toggle rebuilds them.
        RebuildZoomCombos();
        // S6 #53: key capture for the shortcut editor runs at window
        // level (tunneling), active only while a capture is armed.
        PreviewKeyDown += OnSettingsPreviewKeyDown;

        // S5 (#43/#44/#46): theme choices in ThemeMode order, accent
        // keys parallel to AccentCombo's items, text-scale factors.
        ThemeCombo.Items.Add(Strings.Get("ui.dark"));
        ThemeCombo.Items.Add(Strings.Get("ui.light"));
        ThemeCombo.Items.Add(Strings.Get("ui.follow_windows"));
        // R6 #159: appended last — the older indices are the stored
        // ThemeMode values and must never shift.
        ThemeCombo.Items.Add(Strings.Get("ui.follow_schedule"));
        // R6 appearance round 2: the enum-ordered choice lists.
        BackdropCombo.Items.Add(Strings.Get("ui.automatic_mica"));
        BackdropCombo.Items.Add(Strings.Get("ui.none_solid"));
        BackdropCombo.Items.Add(Strings.Get("ui.mica"));
        BackdropCombo.Items.Add(Strings.Get("ui.acrylic"));
        DensityCombo.Items.Add(Strings.Get("ui.comfortable"));
        DensityCombo.Items.Add(Strings.Get("ui.compact"));
        LayoutCombo.Items.Add(Strings.Get("ui.standard"));
        LayoutCombo.Items.Add(Strings.Get("ui.compact_focus"));
        LayoutCombo.Items.Add(Strings.Get("ui.left_rail"));
        TrayStyleCombo.Items.Add(Strings.Get("ui.color"));
        TrayStyleCombo.Items.Add(Strings.Get("ui.monochrome"));
        TrayStyleCombo.Items.Add(Strings.Get("ui.profile_colored"));
        TrayOverlayCombo.Items.Add(Strings.Get("ui.number_badge"));
        TrayOverlayCombo.Items.Add(Strings.Get("ui.dot"));
        TrayOverlayCombo.Items.Add(Strings.Get("ui.none"));
        CustomAccentText.TextChanged += (_, _) => RefreshCustomAccentSwatch();
        foreach (var (key, _, _) in AccentPalette.Palette)
        {
            _accentKeys.Add(key);
            AccentCombo.Items.Add(key);
        }
        foreach (var factor in ShellTextScale.Allowed)
            TextScaleCombo.Items.Add(ShellTextScale.FormatPercent(factor));

        // S3 #24: accent-color choices — "None" then the fixed palette.
        _colorKeys.Add(null);
        ProfileColorCombo.Items.Add(Strings.Get("ui.none"));
        foreach (var (key, _) in ProfileColors.Palette)
        {
            _colorKeys.Add(key);
            ProfileColorCombo.Items.Add(key);
        }

        // R2 #119/#115: workspace glyph + accent choices — the glyph
        // list shows its symbol beside the key; the accent list is the
        // profile palette under a "use the app accent" first entry,
        // parallel to _colorKeys (null then the palette keys).
        _glyphKeys.Add(null);
        WorkspaceGlyphCombo.Items.Add(Strings.Get("ui.no_icon"));
        foreach (var (key, symbol) in WorkspaceGlyphs.Palette)
        {
            _glyphKeys.Add(key);
            WorkspaceGlyphCombo.Items.Add($"{symbol} {key}");
        }
        WorkspaceAccentCombo.Items.Add(Strings.Get("ui.use_app_accent"));
        foreach (var (key, _) in ProfileColors.Palette)
            WorkspaceAccentCombo.Items.Add(key);

        // R3 #121/#128: the profile avatar choices are the same glyph
        // palette (shown as "symbol key", like the workspace list), and
        // the template choices are the three built-in starters.
        _avatarGlyphKeys.Add(null);
        ProfileGlyphCombo.Items.Add(Strings.Get("ui.no_icon"));
        foreach (var (key, symbol) in WorkspaceGlyphs.Palette)
        {
            _avatarGlyphKeys.Add(key);
            ProfileGlyphCombo.Items.Add($"{symbol} {key}");
        }
        foreach (var template in ProfileTemplates.All)
        {
            _templateKeys.Add(template.Key);
            ProfileTemplateCombo.Items.Add($"{template.Name} — {template.Description}");
        }
        if (ProfileTemplateCombo.Items.Count > 0)
            ProfileTemplateCombo.SelectedIndex = 0;

        // S2 (#16/#21): collision-policy and history-cap choices.
        CollisionPolicyCombo.Items.Add(Strings.Get("ui.save_as_a_new_name"));
        CollisionPolicyCombo.Items.Add(Strings.Get("ui.ask_where_to_save"));
        foreach (var cap in DownloadHistoryStore.AllowedCaps)
            HistoryCapCombo.Items.Add(cap.ToString());

        // R4 (#139): the auto-retry attempt choices, 1–5.
        for (var attempts = DownloadRetryPolicy.MinMaxAttempts;
             attempts <= DownloadRetryPolicy.MaxMaxAttempts; attempts++)
            RetryAttemptsCombo.Items.Add(attempts.ToString());

        // S8 #75: the per-profile data-cap choices (Off / 500 MB /
        // 1 GB / 2 GB), parallel to ProfileDataCaps.Allowed.
        foreach (var cap in ProfileDataCaps.Allowed)
            ProfileDataCapCombo.Items.Add(ProfileDataCaps.Label(cap));

        // R5B (#205): the reading-comfort choices, parallel to the
        // value tables below.
        foreach (var v in ChatTextScaleChoices)
            ChatTextScaleCombo.Items.Add($"{v}%");
        foreach (var v in ReadingColumnChoices)
            ReadingColumnCombo.Items.Add(v == 0 ? Strings.Get("ui.page_default") : $"{v} px");
        foreach (var v in LineSpacingChoices)
            LineSpacingCombo.Items.Add(v == 0 ? Strings.Get("ui.page_default") : $"{v}%");

        // S7 #61: the clear-data choices, titled by Core's plan model
        // so the UI and the confirm dialog always agree.
        foreach (var choice in ClearChoices)
            ClearChoiceCombo.Items.Add(Strings.Get(ClearChoiceKey(choice)));
        ClearScopeCombo.Items.Add(Strings.Get("ui.this_profile_only"));
        ClearScopeCombo.Items.Add(Strings.Get("ui.all_profiles"));
        ClearChoiceCombo.SelectedIndex = 2; // All site data — the pre-v0.11.0 behavior, one click away
        ClearScopeCombo.SelectedIndex = 0;

        // S4 (#34/#38): suspend-timeout and quiet-hours choices. The
        // quiet-hours combos offer whole hours only — minute precision
        // would be settings-file-only precision theatre.
        foreach (var option in SuspendTimeoutChoices)
            SuspendTimeoutCombo.Items.Add(Strings.Get(option.Label));
        // Approval sound choices (2026-12-08): Core's included
        // sounds, in list order, parallel to ApprovalSoundCombo's items.
        foreach (var sound in ApprovalSounds.All)
            ApprovalSoundCombo.Items.Add(Strings.Get(sound.LabelKey));
        // S9 (#83/#88): update frequency + channel choices.
        foreach (var option in UpdateFrequencyChoices)
            UpdateFrequencyCombo.Items.Add(Strings.Get(option.Label));
        foreach (var option in UpdateChannelChoices)
            UpdateChannelCombo.Items.Add(Strings.Get(option.Label));
        for (var hour = 0; hour < 24; hour++)
        {
            QuietStartCombo.Items.Add($"{hour:00}:00");
            QuietEndCombo.Items.Add($"{hour:00}:00");
        }

        LoadControls();
    }
    /// <summary>Clear-data choices in display order (S7 #61), parallel to ClearChoiceCombo's items.</summary>
    private static readonly ClearDataChoice[] ClearChoices =
    {
        ClearDataChoice.Cookies, ClearDataChoice.Cache, ClearDataChoice.AllSiteData,
    };
    /// <summary>Suspend-timeout choices in display order (S4 #34), parallel to SuspendTimeoutCombo's items.</summary>
    private static readonly (SuspendTimeout Value, string Label)[] SuspendTimeoutChoices =
    {
        (SuspendTimeout.OneMinute, "settings.suspend.1minute"),
        (SuspendTimeout.FiveMinutes, "settings.suspend.5minutes"),
        (SuspendTimeout.FifteenMinutes, "settings.suspend.15minutes"),
        (SuspendTimeout.Never, "settings.suspend.never"),
    };
    /// <summary>Update check-frequency choices in display order (S9 #83), parallel to UpdateFrequencyCombo's items.</summary>
    private static readonly (UpdateCheckFrequency Value, string Label)[] UpdateFrequencyChoices =
    {
        (UpdateCheckFrequency.EveryLaunch, "settings.update_freq.every_launch"),
        (UpdateCheckFrequency.Daily, "settings.update_freq.daily"),
        (UpdateCheckFrequency.Weekly, "settings.update_freq.weekly"),
        (UpdateCheckFrequency.ManualOnly, "settings.update_freq.manual"),
    };
    /// <summary>Update channel choices in display order (S9 #88), parallel to UpdateChannelCombo's items.</summary>
    private static readonly (UpdateChannel Value, string Label)[] UpdateChannelChoices =
    {
        (UpdateChannel.Stable, "settings.update_channel.stable"),
        (UpdateChannel.IncludePrereleases, "settings.update_channel.prereleases"),
    };
    /// <summary>Chat text-scale choices in percent (R5B #205), parallel to ChatTextScaleCombo's items.</summary>
    private static readonly int[] ChatTextScaleChoices = { 50, 60, 70, 80, 90, 100, 110, 125, 150, 175, 200 };
    /// <summary>Reading-column choices in pixels (R5B #205; 0 = page default), parallel to ReadingColumnCombo's items.</summary>
    private static readonly int[] ReadingColumnChoices = { 0, 560, 640, 720, 800, 960, 1200, 1600 };
    /// <summary>Line-spacing choices in percent (R5B #205; 0 = page default), parallel to LineSpacingCombo's items.</summary>
    private static readonly int[] LineSpacingChoices = { 0, 100, 110, 125, 140, 160, 180, 200 };
    /// <summary>(Re)fill every control from the working settings — at open and after an import.</summary>
    private void LoadControls()
    {
        // R5B #204: the drafts switch (write-through; the handler is
        // the harvest for this one).
        DraftsAutosaveCheck.IsChecked = _working.DraftsAutosaveEnabled;
        // v2.1.0: the draft meter switch, beside the drafts one.
        DraftMeterCheck.IsChecked = _working.DraftMeterEnabled;
        // v2.1.0: the follow-up chips switch, under the meter one.
        FollowUpChipsCheck.IsChecked = _working.FollowUpChipsEnabled;
        // v2.1.0: the quick-attach strip switch, under the chips one.
        QuickAttachStripCheck.IsChecked = _working.QuickAttachStripEnabled;
        SetupQuickAttachOptions();
        // Quick ask: the feature switch (in the Keyboard &
        // accessibility card), with the live registration status
        // the main window's manager reports, like the other hotkeys.
        QuickAskCheck.IsChecked = _working.QuickAskEnabled;
        QuickAskStatus.Text = _quickAskHotkeyStatus?.Invoke() ?? "";
        StartWithWindowsCheck.IsChecked = _working.StartWithWindows;
        StartMinimizedCheck.IsChecked = _working.StartMinimizedToTray;
        CloseToTrayCheck.IsChecked = _working.CloseToTray;
        SuspendInTrayCheck.IsChecked = _working.SuspendWhenInTray;
        var timeoutIndex = Array.FindIndex(SuspendTimeoutChoices, c => c.Value == _working.TraySuspendTimeout);
        SuspendTimeoutCombo.SelectedIndex = timeoutIndex >= 0 ? timeoutIndex : 1;
        TraySingleClickCheck.IsChecked = _working.TraySingleClickRestore;
        FlashOnAttentionCheck.IsChecked = _working.FlashTaskbarOnAttention;
        ApprovalBeepCheck.IsChecked = _working.ApprovalBeepEnabled;
        ApprovalSoundCombo.SelectedIndex = ApprovalSounds.IndexOfName(_working.ApprovalSoundName);
        ApprovalToastCheck.IsChecked = _working.ApprovalToastEnabled;
        QuietHoursCheck.IsChecked = _working.QuietHoursEnabled;
        QuietStartCombo.SelectedIndex = Math.Clamp(_working.QuietHoursStartMinutes / 60, 0, 23);
        QuietEndCombo.SelectedIndex = Math.Clamp(_working.QuietHoursEndMinutes / 60, 0, 23);
        CheckUpdatesCheck.IsChecked = _working.CheckForUpdates;
        // S9: update frequency/channel, What's New opt-out, snooze state.
        var freqIndex = Array.FindIndex(UpdateFrequencyChoices, c => c.Value == _working.UpdateCheckFrequency);
        UpdateFrequencyCombo.SelectedIndex = freqIndex >= 0 ? freqIndex : 0;
        var channelIndex = Array.FindIndex(UpdateChannelChoices, c => c.Value == _working.UpdateChannel);
        UpdateChannelCombo.SelectedIndex = channelIndex >= 0 ? channelIndex : 0;
        ShowWhatsNewCheck.IsChecked = _working.ShowWhatsNew;
        RefreshUpdateSnoozeNote();
        AskWhereToSaveCheck.IsChecked = _working.AskWhereToSave;
        NotifyDownloadCompleteCheck.IsChecked = _working.NotifyWhenDownloadCompletes;
        CollisionPolicyCombo.SelectedIndex = _working.CollisionPolicy == DownloadCollisionPolicy.AskWhereToSave ? 1 : 0;
        HistoryCapCombo.SelectedItem = DownloadHistoryStore.SanitizeCap(_working.DownloadHistoryCap).ToString();
        DownloadsFolderText.Text = _working.DownloadsFolder ?? "";

        // R4: downloads round 2 controls.
        AutoSortDownloadsCheck.IsChecked = _working.AutoSortDownloads;
        SortCategoriesCheck.IsChecked = _working.DownloadSortUseCategories;
        SortRulesText.Text = DownloadSortRule.FormatLines(_working.DownloadSortRules);
        SortRulesNote.Text = "";
        BandwidthLimitText.Text = _working.DownloadBandwidthLimitKBps.ToString();
        DownloadQuietCheck.IsChecked = _working.DownloadQuietHoursEnabled;
        DownloadQuietStartText.Text = TimeOfDayText.Format(_working.DownloadQuietStartMinutes);
        DownloadQuietEndText.Text = TimeOfDayText.Format(_working.DownloadQuietEndMinutes);
        DownloadQuietLargeText.Text = _working.DownloadQuietLargeFileMB.ToString();
        DuplicateGuardCheck.IsChecked = _working.DownloadDuplicateGuard;
        AutoRetryCheck.IsChecked = _working.DownloadAutoRetryEnabled;
        RetryAttemptsCombo.SelectedItem =
            DownloadRetryPolicy.SanitizeMaxAttempts(_working.DownloadAutoRetryMaxAttempts).ToString();
        ArchiveFolderText.Text = _working.DownloadArchiveFolder ?? "";
        ArchiveDaysText.Text = _working.DownloadArchiveAfterDays.ToString();
        var activeProfile = _working.Profiles.FirstOrDefault(p => p.Id == _working.ActiveProfileId);
        ProfileQuotaText.Text = activeProfile is null
            ? "0"
            : (activeProfile.DownloadQuotaBytes / (1024d * 1024d)).ToString("0.##");

        // S6: extended zoom range (its handler rebuilds the step lists
        // when it changes), reduce motion, the shortcut editor rows.
        ExtendedZoomCheck.IsChecked = _working.ExtendedZoomRange;
        RebuildZoomCombos();
        ReduceMotionCombo.SelectedIndex = (int)_working.ReduceMotion;
        RebuildShortcutRows();

        // R7: language picker, announcement switches, text spacing.
        PopulateLanguageControls();

        // S11: the global hotkey editor (#96 — its status line reports
        // the LIVE registration, which the main window owns) and the
        // musedesktop:// links toggle (#99 — its status line reads the
        // actual registration, not the clone).
        RefreshGlobalHotkeyControls();
        ProtocolLinksCheck.IsChecked = _working.RegisterProtocolLinks;
        ProtocolStatus.Text = ProtocolRegistration.StatusText(_working);

        // R5: focus & productivity — timer shapes as plain numbers,
        // the quick-note hotkey editor (same capture pattern as S11),
        // and the scheduled-command list.
        FocusTimerAutoStartCheck.IsChecked = _working.FocusTimerAutoStart;
        FocusTimerMinutesText.Text = _working.FocusTimerMinutes.ToString();
        FocusBreakMinutesText.Text = _working.FocusBreakMinutes.ToString();
        FocusBreakRemindersCheck.IsChecked = _working.FocusBreakReminders;
        SessionWorkMinutesText.Text = _working.SessionWorkMinutes.ToString();
        SessionBreakMinutesText.Text = _working.SessionBreakMinutes.ToString();
        SessionLongBreakMinutesText.Text = _working.SessionLongBreakMinutes.ToString();
        SessionCyclesText.Text = _working.SessionCyclesBeforeLongBreak.ToString();
        RefreshQuickNoteHotkeyControls();
        RebuildScheduleRows();

        var current = ZoomMath.FormatPercent(_working.ZoomFactor);
        ZoomCombo.SelectedItem = ZoomCombo.Items.Contains(current) ? current : "100%";

        // S5: appearance controls + the toolbar editor + the data note.
        ThemeCombo.SelectedIndex = (int)_working.Theme;
        var accentIndex = _accentKeys.IndexOf(_working.AccentColor);
        AccentCombo.SelectedIndex = accentIndex >= 0 ? accentIndex : 0;
        TextScaleCombo.SelectedItem = ShellTextScale.FormatPercent(_working.ShellFontScale);
        // R6: appearance round 2 controls.
        ThemeLightFromText.Text = Core.ThemeScheduleMath.FormatMinutes(_working.ThemeLightStartMinutes);
        ThemeDarkFromText.Text = Core.ThemeScheduleMath.FormatMinutes(_working.ThemeDarkStartMinutes);
        CustomAccentCheck.IsChecked = _working.CustomAccent is not null;
        CustomAccentText.Text = _working.CustomAccent?.TrimStart('#') ?? "";
        RefreshCustomAccentSwatch();
        BackdropCombo.SelectedIndex = (int)_working.Backdrop;
        TitleBarTintCheck.IsChecked = _working.TitleBarProfileTint;
        DensityCombo.SelectedIndex = (int)_working.Density;
        LayoutCombo.SelectedIndex = (int)_working.ShellLayout;
        TrayStyleCombo.SelectedIndex = (int)_working.TrayIconStyle;
        TrayOverlayCombo.SelectedIndex = (int)_working.TrayCountOverlay;
        // R7B: the token ring's estimated limit (sanitized on the way
        // in, so the box always shows the effective value).
        RebuildToolbarEditor();
        PortableNote.Text = AppPaths.IsPortable
            ? Strings.Format("set.portable_on", AppPaths.RootDir)
            : Strings.Format("set.portable_off", AppPaths.RootDir);

        RefreshProfileCombo(_working.ActiveProfileId);

        // R2: workspaces & sessions — the management list plus the
        // auto-save opt-in (#118; harvested like the other plain
        // checkboxes, the workspace fields write through like the
        // profile fields do).
        AutoSaveSessionCheck.IsChecked = _working.AutoSaveSession;
        RefreshWorkspaceCombo(_working.ActiveWorkspaceId);

        // S7: privacy section state — the autofill toggle (#68; the
        // password toggle is gone since R7F — passwords are never
        // saved, so there is nothing to load), the clear-data plan
        // note (#61), the app lock (#64), the privacy report (#67),
        // and the two live reads (#62/#63, fire-and-forget: they
        // fill their rows when WebView2 answers).
        GeneralAutofillCheck.IsChecked = _working.GeneralAutofillEnabled;
        UpdateClearPlanNote();
        RefreshLockUi();
        RefreshPrivacyReport();
        _ = RefreshPermissionsAsync();
        _ = RefreshSiteDataAsync();
        RefreshBackupRows(); // S8 #79: the rotating-backup list

        // S5 #46: the Settings window's own text follows the scale
        // (re-applied after every LoadControls — the design sizes are
        // remembered, so this never compounds).
        ShellTextScaling.Apply(this, _working.ShellFontScale);
        // R7E: the rail's 208 DIP is a design width like the font
        // sizes above — it scales with the same factor, recomputed
        // from the design value every time, so it never compounds.
        RailColumn.Width = new GridLength(208 * _working.ShellFontScale);
    }
    /// <summary>Play the sound the picker currently shows (2026-12-08), so the choice can be heard before OK saves it. A missing or bad file logs one line and stays silent, exactly like the alert itself.</summary>
    private void OnApprovalSoundPreviewClick(object sender, RoutedEventArgs e)
    {
        var index = ApprovalSoundCombo.SelectedIndex;
        var name = index >= 0 && index < ApprovalSounds.All.Count
            ? ApprovalSounds.All[index].Name
            : _working.ApprovalSoundName;
        ApprovalSoundPlayer.Play(name, message => _log.Warn(message));
    }

    /// <summary>Read the plain controls back into the working settings (OK and Export share this).</summary>
    private void HarvestControls()
    {
        _working.StartWithWindows = StartWithWindowsCheck.IsChecked == true;
        _working.StartMinimizedToTray = StartMinimizedCheck.IsChecked == true;
        _working.CloseToTray = CloseToTrayCheck.IsChecked == true;
        _working.SuspendWhenInTray = SuspendInTrayCheck.IsChecked == true;
        if (SuspendTimeoutCombo.SelectedIndex >= 0 && SuspendTimeoutCombo.SelectedIndex < SuspendTimeoutChoices.Length)
            _working.TraySuspendTimeout = SuspendTimeoutChoices[SuspendTimeoutCombo.SelectedIndex].Value;
        _working.TraySingleClickRestore = TraySingleClickCheck.IsChecked == true;
        _working.FlashTaskbarOnAttention = FlashOnAttentionCheck.IsChecked == true;
        _working.ApprovalBeepEnabled = ApprovalBeepCheck.IsChecked == true;
        if (ApprovalSoundCombo.SelectedIndex >= 0 && ApprovalSoundCombo.SelectedIndex < ApprovalSounds.All.Count)
            _working.ApprovalSoundName = ApprovalSounds.All[ApprovalSoundCombo.SelectedIndex].Name;
        _working.ApprovalToastEnabled = ApprovalToastCheck.IsChecked == true;
        _working.QuietHoursEnabled = QuietHoursCheck.IsChecked == true;
        if (QuietStartCombo.SelectedIndex >= 0)
            _working.QuietHoursStartMinutes = QuietStartCombo.SelectedIndex * 60;
        if (QuietEndCombo.SelectedIndex >= 0)
            _working.QuietHoursEndMinutes = QuietEndCombo.SelectedIndex * 60;
        _working.CheckForUpdates = CheckUpdatesCheck.IsChecked == true;
        _working.AutoSaveSession = AutoSaveSessionCheck.IsChecked == true;
        // S9: frequency + channel + What's New (the snooze itself is
        // written by its own button / the update window, not harvested).
        if (UpdateFrequencyCombo.SelectedIndex >= 0 && UpdateFrequencyCombo.SelectedIndex < UpdateFrequencyChoices.Length)
            _working.UpdateCheckFrequency = UpdateFrequencyChoices[UpdateFrequencyCombo.SelectedIndex].Value;
        if (UpdateChannelCombo.SelectedIndex >= 0 && UpdateChannelCombo.SelectedIndex < UpdateChannelChoices.Length)
            _working.UpdateChannel = UpdateChannelChoices[UpdateChannelCombo.SelectedIndex].Value;
        _working.ShowWhatsNew = ShowWhatsNewCheck.IsChecked == true;
        // S11: links toggle (the hotkey's enabled box is harvested
        // with its editor below; its gesture is write-through in the
        // capture handler, like the shortcut overrides).
        _working.RegisterProtocolLinks = ProtocolLinksCheck.IsChecked == true;
        _working.GlobalHotkeyEnabled = GlobalHotkeyCheck.IsChecked == true;
        // R5: focus & productivity harvest — lenient like the R4
        // fields: a junk number keeps the previous (sanitized) value.
        // The schedules list edits the working list in place (its
        // Add/Edit/Remove handlers), so there is nothing to harvest;
        // the quick-note gesture is write-through in its capture
        // handler, like the show/hide gesture.
        _working.FocusTimerAutoStart = FocusTimerAutoStartCheck.IsChecked == true;
        if (int.TryParse(FocusTimerMinutesText.Text, out var focusMinutes))
            _working.FocusTimerMinutes = focusMinutes;
        if (int.TryParse(FocusBreakMinutesText.Text, out var focusBreak))
            _working.FocusBreakMinutes = focusBreak;
        _working.FocusBreakReminders = FocusBreakRemindersCheck.IsChecked == true;
        if (int.TryParse(SessionWorkMinutesText.Text, out var workMinutes))
            _working.SessionWorkMinutes = workMinutes;
        if (int.TryParse(SessionBreakMinutesText.Text, out var breakMinutes))
            _working.SessionBreakMinutes = breakMinutes;
        if (int.TryParse(SessionLongBreakMinutesText.Text, out var longBreakMinutes))
            _working.SessionLongBreakMinutes = longBreakMinutes;
        if (int.TryParse(SessionCyclesText.Text, out var cycles))
            _working.SessionCyclesBeforeLongBreak = cycles;
        _working.QuickNoteHotkeyEnabled = QuickNoteHotkeyCheck.IsChecked == true;
        _working.AskWhereToSave = AskWhereToSaveCheck.IsChecked == true;
        _working.NotifyWhenDownloadCompletes = NotifyDownloadCompleteCheck.IsChecked == true;
        _working.CollisionPolicy = CollisionPolicyCombo.SelectedIndex == 1
            ? DownloadCollisionPolicy.AskWhereToSave
            : DownloadCollisionPolicy.AutoRename;
        if (HistoryCapCombo.SelectedItem is string capText && int.TryParse(capText, out var cap))
            _working.DownloadHistoryCap = cap;
        _working.DownloadsFolder = string.IsNullOrWhiteSpace(DownloadsFolderText.Text)
            ? null
            : DownloadsFolderText.Text.Trim();
        // R4: downloads round 2 harvest. Every field parses leniently —
        // a junk value keeps the previous (sanitized) one, never a crash.
        _working.AutoSortDownloads = AutoSortDownloadsCheck.IsChecked == true;
        _working.DownloadSortUseCategories = SortCategoriesCheck.IsChecked == true;
        _working.DownloadSortRules = DownloadSortRule.ParseLines(SortRulesText.Text, out var ruleErrors);
        SortRulesNote.Text = ruleErrors.Count > 0 ? Strings.Format("set.sort_rule_problem", ruleErrors[0]) : "";
        if (int.TryParse(BandwidthLimitText.Text, out var kbps))
            _working.DownloadBandwidthLimitKBps = kbps;
        _working.DownloadQuietHoursEnabled = DownloadQuietCheck.IsChecked == true;
        if (TimeOfDayText.TryParseMinutes(DownloadQuietStartText.Text, out var quietStart))
            _working.DownloadQuietStartMinutes = quietStart;
        if (TimeOfDayText.TryParseMinutes(DownloadQuietEndText.Text, out var quietEnd))
            _working.DownloadQuietEndMinutes = quietEnd;
        if (int.TryParse(DownloadQuietLargeText.Text, out var largeMb))
            _working.DownloadQuietLargeFileMB = largeMb;
        _working.DownloadDuplicateGuard = DuplicateGuardCheck.IsChecked == true;
        _working.DownloadAutoRetryEnabled = AutoRetryCheck.IsChecked == true;
        if (RetryAttemptsCombo.SelectedItem is string attemptsText && int.TryParse(attemptsText, out var attempts))
            _working.DownloadAutoRetryMaxAttempts = attempts;
        _working.DownloadArchiveFolder = string.IsNullOrWhiteSpace(ArchiveFolderText.Text)
            ? null
            : ArchiveFolderText.Text.Trim();
        if (int.TryParse(ArchiveDaysText.Text, out var archiveDays))
            _working.DownloadArchiveAfterDays = archiveDays;
        var quotaProfile = _working.Profiles.FirstOrDefault(p => p.Id == _working.ActiveProfileId);
        if (quotaProfile is not null &&
            double.TryParse(ProfileQuotaText.Text, out var quotaMb) && quotaMb >= 0)
            quotaProfile.DownloadQuotaBytes = (long)(quotaMb * 1024 * 1024);
        if (ZoomCombo.SelectedItem is string pct &&
            int.TryParse(pct.TrimEnd('%'), out var value))
        {
            _working.ZoomFactor = value / 100.0;
        }
        // S6: reduce motion + extended zoom (shortcut overrides are
        // write-through in the editor handlers, like the toolbar).
        _working.ExtendedZoomRange = ExtendedZoomCheck.IsChecked == true;
        _working.ReduceMotion = ReduceMotionCombo.SelectedIndex switch
        {
            1 => ReduceMotionSetting.On,
            2 => ReduceMotionSetting.Off,
            _ => ReduceMotionSetting.FollowSystem,
        };
        // R7: language (the combo's parallel code list; index 0 =
        // follow Windows), the four announcement switches (folded
        // into the OFF-exceptions map), and the spacing scale.
        if (LanguageCombo.SelectedIndex >= 0 && LanguageCombo.SelectedIndex < _languageCodes.Count)
            _working.UiLanguage = _languageCodes[LanguageCombo.SelectedIndex];
        var switches = AnnouncementSwitches.With(_working.AnnouncementKindEnabled,
            AnnouncementKind.Downloads, AnnouncementDownloadsCheck.IsChecked == true);
        switches = AnnouncementSwitches.With(switches,
            AnnouncementKind.Updates, AnnouncementUpdatesCheck.IsChecked == true);
        switches = AnnouncementSwitches.With(switches,
            AnnouncementKind.Timers, AnnouncementTimersCheck.IsChecked == true);
        switches = AnnouncementSwitches.With(switches,
            AnnouncementKind.Focus, AnnouncementFocusCheck.IsChecked == true);
        _working.AnnouncementKindEnabled = switches;
        if (TextSpacingCombo.SelectedIndex >= 0 && TextSpacingCombo.SelectedIndex < ShellTextSpacing.Options.Count)
            _working.ShellTextSpacingScale = ShellTextSpacing.Options[TextSpacingCombo.SelectedIndex];
        // S5 appearance (the toolbar layout itself is write-through —
        // see the toolbar editor handlers).
        if (ThemeCombo.SelectedIndex >= 0 && ThemeCombo.SelectedIndex <= (int)Core.ThemeMode.FollowSchedule)
            _working.Theme = (Core.ThemeMode)ThemeCombo.SelectedIndex;
        // R6 appearance round 2. Times that don't parse keep the
        // working values (the fields re-populate with the kept times
        // next open) — a typo must not silently reset the schedule.
        if (Core.ThemeScheduleMath.TryParseTime(ThemeLightFromText.Text, out var lightFrom))
            _working.ThemeLightStartMinutes = lightFrom;
        if (Core.ThemeScheduleMath.TryParseTime(ThemeDarkFromText.Text, out var darkFrom))
            _working.ThemeDarkStartMinutes = darkFrom;
        _working.CustomAccent = CustomAccentCheck.IsChecked == true
            ? Core.CustomAccent.TryNormalize(CustomAccentText.Text)
            : null;
        if (BackdropCombo.SelectedIndex >= 0)
            _working.Backdrop = (Core.BackdropPreference)BackdropCombo.SelectedIndex;
        _working.TitleBarProfileTint = TitleBarTintCheck.IsChecked == true;
        if (DensityCombo.SelectedIndex >= 0)
            _working.Density = (Core.ShellDensity)DensityCombo.SelectedIndex;
        if (LayoutCombo.SelectedIndex >= 0)
            _working.ShellLayout = (Core.ShellLayout)LayoutCombo.SelectedIndex;
        if (TrayStyleCombo.SelectedIndex >= 0)
            _working.TrayIconStyle = (Core.TrayIconStyle)TrayStyleCombo.SelectedIndex;
        if (TrayOverlayCombo.SelectedIndex >= 0)
            _working.TrayCountOverlay = (Core.TrayOverlayStyle)TrayOverlayCombo.SelectedIndex;
        if (AccentCombo.SelectedIndex >= 0 && AccentCombo.SelectedIndex < _accentKeys.Count)
            _working.AccentColor = _accentKeys[AccentCombo.SelectedIndex];
        if (TextScaleCombo.SelectedItem is string scaleText &&
            int.TryParse(scaleText.TrimEnd('%'), out var scaleValue))
        {
            _working.ShellFontScale = scaleValue / 100.0;
        }
        // S7: the autofill toggle (#68) and the app lock's tray-hide
        // switch (#64). The lock's on/off comes from its checkbox too,
        // but the credential fields are write-through from the lock
        // dialogs — and the switch only counts with a record present
        // (AppLock.IsLockActive enforces the same rule everywhere).
        // Password autosave has no control to harvest since R7F —
        // the working copy's value is whatever Sanitized left (false).
        _working.GeneralAutofillEnabled = GeneralAutofillCheck.IsChecked == true;
        _working.AppLockEnabled = AppLockEnabledCheck.IsChecked == true && AppLock.HasValidRecord(_working);
        _working.AppLockOnTrayHide = AppLockTrayHideCheck.IsChecked == true;
        // S5 #48: remember where Settings was left (size + section).
        if (ActualWidth > 0)
            _working.SettingsWindowWidth = ActualWidth;
        if (ActualHeight > 0)
            _working.SettingsWindowHeight = ActualHeight;
        if (_currentSectionId is not null)
            _working.SettingsLastSection = _currentSectionId;
    }
    // ── S5 #47: start-page write-through, like the other per-profile controls ──
    private bool _syncingStartPage;
    // ── S3: color palette keys parallel to ProfileColorCombo items ──
    private readonly List<string?> _colorKeys = new();
    private readonly List<string?> _copyFromIds = new();
    private string? _copyFromId;
    private bool _syncingProfileControls;
    // ── R3: avatar glyph keys parallel to ProfileGlyphCombo items
    // (null = "No icon", then the workspace-glyph palette keys — the
    // same list the workspace section builds), group ids parallel to
    // ProfileGroupCombo items (null = "No group"), and template keys
    // parallel to ProfileTemplateCombo items. ──
    private readonly List<string?> _avatarGlyphKeys = new();
    private readonly List<string?> _groupIds = new();
    private readonly List<string> _templateKeys = new();
    // ── prompt snippets (R5B #206) ──────────────────────────────────
    // Snippets live in their OWN store (snippets.json), not in the
    // settings clone — so these edits are LIVE, like the Privacy
    // section's actions: they save as they're made and Cancel in
    // Settings does not undo them. The status line says so by
    // reporting each save as it happens.

    /// <summary>The snippet currently loaded in the editor, if any.</summary>
    private string? _selectedSnippetId;
    private static readonly DayOfWeek[] ScheduleDayOrder =
    {
        DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday,
        DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday,
    };
    // ───────────────────── R7: language, packs, announcements, spacing ─────────────────────

    /// <summary>Language codes parallel to LanguageCombo's items; index 0 is null — "follow Windows" (#162).</summary>
    private readonly List<string?> _languageCodes = new();
    // #64: the app lock — set/change/remove + the two switches. The
    // credential fields on the clone are write-through from these
    // dialogs (like the toolbar editor); OK adopts them, Cancel
    // discards them, exactly like every other setting here.
    private bool _syncingLockControls;
    private void OnOk(object sender, RoutedEventArgs e)
    {
        HarvestControls();
        if (PendingLocalDataRestore is { } backup)
        {
            if ((_activeDownloadCount?.Invoke() ?? 0) > 0)
            {
                LocalDataBackupNote.Text = Strings.Get("pr20.a_download_is_active_finish_or_cancel_all_downloads_before_applyi");
                return;
            }
            try
            {
                LocalDataBackup.RestoreStores(backup.Stores, _working.DownloadHistoryCap);
                PendingLocalDataRestore = null;
                _log.Info("Full local-data backup imported after Settings confirmation");
            }
            catch (Exception ex)
            {
                _log.Warn("Full local-data backup restore failed; local paths and private record content were not logged.");
                LocalDataBackupNote.Text = Strings.Format("pr20.the_backup_couldn_t_be_applied_0_the_previous_data_was_restored_w", ex.Message);
                return;
            }
        }
        DialogResult = true;
    }
    /// <summary>The action whose key is being captured right now (S6 #53), or null.</summary>
    private string? _capturingActionId;
    // ───────────────────────── S11: the global hotkey editor (#96) ─────────────────────────

    /// <summary>True while the global-hotkey button is armed for capture.</summary>
    private bool _capturingGlobalHotkey;
    // ───────────────────────── R5: the quick-note hotkey editor (#148) ─────────────────────────

    /// <summary>True while the quick-note hotkey button is armed for capture.</summary>
    private bool _capturingQuickNoteHotkey;
    // ───────────────────────── S5: search, memory, appearance, reset, wizard ─────────────────────────

    /// <summary>Section registry (S5 #41/#48), built in the constructor: (Core section id, card, header) in layout order.</summary>
    private readonly (string Id, System.Windows.Controls.Border Container, System.Windows.Controls.TextBlock Header)[] _sections = null!;
    /// <summary>The rail entries in rail order, built in the constructor from <see cref="SettingsPages.Pages"/>.</summary>
    private readonly List<SettingsNavItem> _navItems = new();
    /// <summary>The page the content pane is showing (a <see cref="SettingsPages"/> id).</summary>
    private string _currentPageId = SettingsPages.GeneralId;
    /// <summary>True while the rail's selection is being set from code (restore, search jump) — the change handler must not treat those as user picks.</summary>
    private bool _syncingNav;
    /// <summary>The section ids the active search matched (empty when not searching); card visibility reads this set.</summary>
    private HashSet<string> _matchIds = new();
    /// <summary>Accent keys parallel to AccentCombo's items (S5 #44).</summary>
    private readonly List<string> _accentKeys = new();
    /// <summary>The section currently at the top of the viewport (S5 #48), tracked by the scroll handler.</summary>
    private string? _currentSectionId;
}
