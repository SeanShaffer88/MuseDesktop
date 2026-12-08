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

public partial class SettingsWindow
{
    // ───────────────────────── profiles (v0.3.0) ─────────────────────────

    private AccountProfile? SelectedProfile =>
        ProfileCombo.SelectedItem is AccountProfile p ? p : null;
    private void RefreshProfileCombo(string selectId)
    {
        ProfileCombo.ItemsSource = null;
        ProfileCombo.ItemsSource = _working.Profiles;
        // No DisplayMemberPath here: the combo's ItemTemplate (color dot +
        // name, R3) already renders each profile, and WPF throws
        // InvalidOperationException when both are set — the v1.7.0 field
        // crash on opening Settings. Guarded by an R7 test.
        ProfileCombo.SelectedItem = _working.Profiles.FirstOrDefault(p => p.Id == selectId)
                                    ?? _working.Profiles.FirstOrDefault();
        RefreshCopyFromCombo();
        UpdateProfileButtons();
    }
    /// <summary>Rebuild the "copy settings from" choices (S3 #29), keeping the current pick by profile id.</summary>
    private void RefreshCopyFromCombo()
    {
        _copyFromIds.Clear();
        _copyFromIds.Add(null);
        var items = new List<string> { Strings.Get("set.dont_copy") };
        foreach (var p in _working.Profiles)
        {
            _copyFromIds.Add(p.Id);
            items.Add(p.Name);
        }
        CopyFromCombo.ItemsSource = items;
        var keep = _copyFromId is null ? 0 : _copyFromIds.IndexOf(_copyFromId);
        CopyFromCombo.SelectedIndex = keep >= 0 ? keep : 0;
    }
    private void OnCopyFromChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        var idx = CopyFromCombo.SelectedIndex;
        _copyFromId = idx >= 0 && idx < _copyFromIds.Count ? _copyFromIds[idx] : null;
    }
    private void UpdateProfileButtons()
    {
        var selected = SelectedProfile;
        SwitchProfileButton.IsEnabled = selected is not null && selected.Id != _working.ActiveProfileId;
        SyncAutoApprovalOption(selected);
        RemoveProfileButton.IsEnabled = selected is not null
                                         && selected.Id != _working.ActiveProfileId
                                         && _working.Profiles.Count > 1;
        CreateShortcutButton.IsEnabled = selected is not null;
        // S5 #47: the 3-way start-page choice (replaces the old
        // StartAtHome checkbox; EnsureValid keeps the bool in sync).
        _syncingStartPage = true;
        ProfileStartLastRadio.IsChecked = selected?.StartPage == StartPageMode.LastPage;
        ProfileStartHomeRadio.IsChecked = selected?.StartPage == StartPageMode.Home;
        ProfileStartCustomRadio.IsChecked = selected?.StartPage == StartPageMode.Custom;
        ProfileCustomUrlText.Text = selected?.CustomStartUrl ?? "";
        _syncingStartPage = false;
        ProfileStartLastRadio.IsEnabled = selected is not null;
        ProfileStartHomeRadio.IsEnabled = selected is not null;
        ProfileStartCustomRadio.IsEnabled = selected is not null;
        UpdateStartPageControls();
        // S2 #20: the selected profile's downloads-folder override.
        ProfileDownloadsFolderText.Text = selected?.DownloadsFolder ?? "";
        BrowseProfileFolderButton.IsEnabled = selected is not null;
        ClearProfileFolderButton.IsEnabled = selected is not null && !string.IsNullOrWhiteSpace(selected.DownloadsFolder);
        // S3 #24/#26/#27: name, color, per-profile zoom, data facts.
        _syncingProfileControls = true;
        ProfileNameText.Text = selected?.Name ?? "";
        ProfileNameText.IsEnabled = selected is not null;
        var colorIndex = selected?.DisplayColor is { } color ? _colorKeys.IndexOf(color) : 0;
        ProfileColorCombo.SelectedIndex = colorIndex >= 0 ? colorIndex : 0;
        ProfileColorCombo.IsEnabled = selected is not null;
        ProfileZoomCheck.IsChecked = selected?.ZoomFactor is not null;
        ProfileZoomCheck.IsEnabled = selected is not null;
        var zoomShown = selected?.ZoomFactor ?? _working.ZoomFactor;
        ProfileZoomCombo.SelectedItem = ZoomMath.FormatPercent(zoomShown);
        ProfileZoomCombo.IsEnabled = selected is not null && selected.ZoomFactor is not null;
        // S8 #75: the data cap rides the same sync guard.
        ProfileDataCapCombo.SelectedItem = ProfileDataCaps.Label(selected?.DataCapBytes ?? 0);
        ProfileDataCapCombo.IsEnabled = selected is not null;
        // R5B #201/#205: the conversation-view controls ride it too.
        // A stored value between steps (hand-edited file) selects
        // nothing — the value itself stays until a step is picked.
        ProfileScrollbarsCheck.IsChecked = selected?.ConversationScrollbars ?? true;
        ProfileScrollbarsCheck.IsEnabled = selected is not null;
        ChatTextScaleCombo.SelectedIndex = selected is null
            ? -1 : Array.IndexOf(ChatTextScaleChoices, selected.ChatTextScalePercent);
        ReadingColumnCombo.SelectedIndex = selected is null
            ? -1 : Array.IndexOf(ReadingColumnChoices, selected.ReadingColumnWidthPx);
        LineSpacingCombo.SelectedIndex = selected is null
            ? -1 : Array.IndexOf(LineSpacingChoices, selected.ChatLineSpacingPercent);
        ChatTextScaleCombo.IsEnabled = ReadingColumnCombo.IsEnabled
            = LineSpacingCombo.IsEnabled = selected is not null;
        _syncingProfileControls = false;
        ProfileDataText.Text = selected is null
            ? ""
            : ProfileDataInfo.Describe(AppPaths.ProfileDir(selected.Id), selected);
        ProfileCapNote.Text = selected is null ? "" : DescribeCap(selected);
        UpdateProfileRound2Controls(selected);
        // R5B #206: the snippet editor follows the selected profile.
        RefreshSnippetList();
    }
    /// <summary>The #75 cap line for the selected profile: the cap, the promise, and the last cleanup (never silent).</summary>
    private static string DescribeCap(AccountProfile profile)
    {
        var cleaned = profile.LastCacheCleanupUtc is { } utc
            ? Strings.Format("settings.cap_last_cleanup", utc.LocalDateTime,
                DownloadText.FormatBytes(profile.LastCacheCleanupFreedBytes))
            : "";
        return profile.DataCapBytes <= 0
            ? Strings.Get("settings.cap_none") + cleaned
            : Strings.Format("settings.cap_over", ProfileDataCaps.Label(profile.DataCapBytes)) + cleaned;
    }
    private void OnProfileDataCapChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_syncingProfileControls)
            return;
        var selected = SelectedProfile;
        var index = ProfileDataCapCombo.SelectedIndex;
        if (selected is null || index < 0 || index >= ProfileDataCaps.Allowed.Count)
            return;
        selected.DataCapBytes = ProfileDataCaps.Allowed[index];
        ProfileCapNote.Text = DescribeCap(selected);
        _log.Info($"Profile {selected.Id} data cap set to {ProfileDataCaps.Label(selected.DataCapBytes)}");
    }
    private void OnBrowseProfileDownloadsFolder(object sender, RoutedEventArgs e)
    {
        if (SelectedProfile is not { } selected)
            return;
        var dialog = new OpenFolderDialog
        {
            Title = Strings.Format("set.profile_downloads_title", selected.Name),
            InitialDirectory = Directory.Exists(ProfileDownloadsFolderText.Text)
                ? ProfileDownloadsFolderText.Text
                : AppPaths.DownloadsHint,
        };
        var invoker = FocusReturn.Capture();
        var chosen = dialog.ShowDialog(this) == true;
        FocusReturn.Restore(invoker);
        if (chosen)
        {
            selected.DownloadsFolder = dialog.FolderName;
            ProfileDownloadsFolderText.Text = dialog.FolderName;
            ClearProfileFolderButton.IsEnabled = true;
        }
    }
    private void OnClearProfileDownloadsFolder(object sender, RoutedEventArgs e)
    {
        if (SelectedProfile is not { } selected)
            return;
        selected.DownloadsFolder = null;
        ProfileDownloadsFolderText.Text = "";
        ClearProfileFolderButton.IsEnabled = false;
    }
    private void OnProfileStartModeChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingStartPage)
            return;
        if (SelectedProfile is not { } selected)
            return;
        selected.StartPage = ProfileStartCustomRadio.IsChecked == true
            ? StartPageMode.Custom
            : ProfileStartHomeRadio.IsChecked == true
                ? StartPageMode.Home
                : StartPageMode.LastPage;
        selected.StartAtHome = selected.StartPage == StartPageMode.Home;
        UpdateStartPageControls();
    }
    private void OnProfileCustomUrlLostFocus(object sender, RoutedEventArgs e)
    {
        if (SelectedProfile is not { } selected)
            return;
        var text = ProfileCustomUrlText.Text.Trim();
        selected.CustomStartUrl = text.Length == 0 ? null : text;
        UpdateStartPageControls();
    }
    /// <summary>The custom-URL box is editable only in Custom mode, and its note always says plainly whether the address will be used or will fall back to Home.</summary>
    private void UpdateStartPageControls()
    {
        var selected = SelectedProfile;
        ProfileCustomUrlText.IsEnabled = selected is not null && selected.StartPage == StartPageMode.Custom;
        ProfileCustomUrlNote.Text = selected is null || selected.StartPage != StartPageMode.Custom
            ? ""
            : StartPagePolicy.IsValidCustomUrl(selected.CustomStartUrl)
                ? Strings.Get("set.startpage_ok")
                : Strings.Get("set.startpage_bad");
    }
    /// <summary>Rename (S3 #24): write-through on focus loss, like the other per-profile controls.</summary>
    private void OnProfileNameLostFocus(object sender, RoutedEventArgs e)
    {
        if (SelectedProfile is not { } selected)
            return;
        var name = ProfileNameText.Text.Trim();
        if (name.Length == 0)
        {
            ProfileNameText.Text = selected.Name; // a profile always has a name
            return;
        }
        if (name.Length > 40)
            name = name[..40];
        if (name != selected.Name)
        {
            selected.Name = name;
            RefreshProfileCombo(selected.Id); // refresh the list label
        }
    }
    private void OnProfileColorChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_syncingProfileControls)
            return;
        if (SelectedProfile is { } selected)
        {
            var idx = ProfileColorCombo.SelectedIndex;
            selected.DisplayColor = idx >= 0 && idx < _colorKeys.Count ? _colorKeys[idx] : null;
            RefreshProfileCombo(selected.Id); // refresh the dot in the list
        }
    }
    private void OnProfileZoomChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingProfileControls)
            return;
        if (SelectedProfile is not { } selected)
            return;
        if (ProfileZoomCheck.IsChecked == true)
        {
            selected.ZoomFactor = ProfileZoomCombo.SelectedItem is string pct
                                  && int.TryParse(pct.TrimEnd('%'), out var value)
                ? value / 100.0
                : _working.ZoomFactor;
        }
        else
        {
            selected.ZoomFactor = null;
        }
        UpdateProfileButtons();
    }
    private void OnProfileZoomComboChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_syncingProfileControls)
            return;
        if (SelectedProfile is { } selected && selected.ZoomFactor is not null
            && ProfileZoomCombo.SelectedItem is string pct
            && int.TryParse(pct.TrimEnd('%'), out var value))
        {
            selected.ZoomFactor = value / 100.0;
        }
    }
    /// <summary>The conversation-view controls (R5B #201/#205): write-through to the selected profile, like the zoom controls; the page picks the values up when Settings closes with OK.</summary>
    private void OnProfileViewChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingProfileControls)
            return;
        if (SelectedProfile is not { } selected)
            return;
        selected.ConversationScrollbars = ProfileScrollbarsCheck.IsChecked == true;
        if (ChatTextScaleCombo.SelectedIndex >= 0 && ChatTextScaleCombo.SelectedIndex < ChatTextScaleChoices.Length)
            selected.ChatTextScalePercent = ChatTextScaleChoices[ChatTextScaleCombo.SelectedIndex];
        if (ReadingColumnCombo.SelectedIndex >= 0 && ReadingColumnCombo.SelectedIndex < ReadingColumnChoices.Length)
            selected.ReadingColumnWidthPx = ReadingColumnChoices[ReadingColumnCombo.SelectedIndex];
        if (LineSpacingCombo.SelectedIndex >= 0 && LineSpacingCombo.SelectedIndex < LineSpacingChoices.Length)
            selected.ChatLineSpacingPercent = LineSpacingChoices[LineSpacingCombo.SelectedIndex];
    }
    /// <summary>The drafts switch (R5B #204): write-through to the working settings — Cancel in Settings still discards it, like every preference here.</summary>
    private void OnDraftsAutosaveChanged(object sender, RoutedEventArgs e) =>
        _working.DraftsAutosaveEnabled = DraftsAutosaveCheck.IsChecked == true;
    /// <summary>The draft meter switch (v2.1.0): write-through like the drafts switch beside it. Independent of it — this one governs only the measuring and the tidy offer, never the keeping of drafts.</summary>
    private void OnDraftMeterChanged(object sender, RoutedEventArgs e) =>
        _working.DraftMeterEnabled = DraftMeterCheck.IsChecked == true;
    /// <summary>The follow-up chips switch (v2.1.0): write-through like the meter switch above it. Independent of it — this one governs only the chip bar the page offers after a long answer.</summary>
    private void OnFollowUpChipsChanged(object sender, RoutedEventArgs e) =>
        _working.FollowUpChipsEnabled = FollowUpChipsCheck.IsChecked == true;
    /// <summary>The quick-attach strip switch (v2.1.0): write-through like the switches above it. The same one setting the ⋯ menu item and the strip's own ✕ drive — three doors, one switch.</summary>
    private void OnQuickAttachStripChanged(object sender, RoutedEventArgs e) =>
        _working.QuickAttachStripEnabled = QuickAttachStripCheck.IsChecked == true;
    private void SetupQuickAttachOptions()
    {
        var screenshots = new System.Windows.Controls.CheckBox
        {
            Content = Strings.Get("ui.attach_screenshots"),
            IsChecked = _working.QuickAttachIncludeScreenshots,
            ToolTip = Strings.Get("ui.attach_screenshots"),
        };
        screenshots.Click += (_, _) => _working.QuickAttachIncludeScreenshots = screenshots.IsChecked == true;
        System.Windows.Input.KeyboardNavigation.SetTabIndex(screenshots, 0);
        QuickAttachOptionsHost.Children.Add(screenshots);
        var label = new System.Windows.Controls.TextBlock
        { Text = Strings.Get("ui.attach_limit"), Margin = new Thickness(0, 6, 0, 2) };
        QuickAttachOptionsHost.Children.Add(label);
        var limit = new System.Windows.Controls.ComboBox
        {
            Width = 90, HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
            ItemsSource = new[] { 4, 8, 12 }, SelectedItem = _working.QuickAttachMaxFiles,
            ToolTip = Strings.Get("ui.attach_limit"),
        };
        System.Windows.Automation.AutomationProperties.SetName(limit, Strings.Get("ui.attach_limit"));
        System.Windows.Input.KeyboardNavigation.SetTabIndex(limit, 1);
        limit.SelectionChanged += (_, _) =>
        { if (limit.SelectedItem is int count) _working.QuickAttachMaxFiles = count; };
        QuickAttachOptionsHost.Children.Add(limit);
    }
    /// <summary>The quick-ask switch: write-through like the switches above it. The same one setting the hotkey registration, the ⋯ item, the tray item, and the palette action all obey — off retires every door on OK.</summary>
    private void OnQuickAskChanged(object sender, RoutedEventArgs e) =>
        _working.QuickAskEnabled = QuickAskCheck.IsChecked == true;
    /// <summary>Per-profile desktop shortcut (S3 #23).</summary>
    private void OnCreateProfileShortcut(object sender, RoutedEventArgs e)
    {
        if (SelectedProfile is not { } selected)
            return;
        var error = ProfileShortcut.CreateOnDesktop(selected, _log);
        ProfileNote.Text = error ?? Strings.Format("set.shortcut_created", Profiles.ShortcutFileName(selected));
    }
    private void OnProfileSelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) =>
        UpdateProfileButtons();
    private void OnAddProfile(object sender, RoutedEventArgs e)
    {
        if (_working.Profiles.Count >= Profiles.MaxProfiles)
        {
            var capInvoker = FocusReturn.Capture();
            System.Windows.MessageBox.Show(this,
                Strings.Format("set.profiles_cap", Profiles.MaxProfiles),
                Strings.Get("set.profiles_caption"), MessageBoxButton.OK, MessageBoxImage.Information);
            FocusReturn.Restore(capInvoker);
            return;
        }
        // S3 #30: past the soft threshold, adding is a deliberate choice —
        // every profile keeps its own sign-in data on this PC.
        if (_working.Profiles.Count >= Profiles.SoftProfileWarningThreshold)
        {
            var warnInvoker = FocusReturn.Capture();
            var warn = System.Windows.MessageBox.Show(this,
                Strings.Format("set.profiles_warn", _working.Profiles.Count),
                Strings.Get("set.profiles_caption"), MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (warn != MessageBoxResult.Yes)
            {
                FocusReturn.Restore(warnInvoker);
                return;
            }
        }
        var name = string.IsNullOrWhiteSpace(NewProfileNameText.Text)
            ? Strings.Format("set.profile_default_name", _working.Profiles.Count + 1)
            : NewProfileNameText.Text.Trim();
        // S3 #29: optionally seed the new profile's SETTINGS from an
        // existing one — never its sign-in or session state.
        var source = _copyFromId is null
            ? null
            : _working.Profiles.FirstOrDefault(p => p.Id == _copyFromId);
        var profile = source is null
            ? new AccountProfile { Id = Profiles.NewId(), Name = name }
            : Profiles.CopySettingsFrom(source, Profiles.NewId(), name);
        _working.Profiles.Add(profile);
        NewProfileNameText.Text = "";
        RefreshProfileCombo(profile.Id);
    }
    private void OnRemoveProfile(object sender, RoutedEventArgs e)
    {
        var selected = SelectedProfile;
        if (selected is null || selected.Id == _working.ActiveProfileId)
            return;
        _working.Profiles.Remove(selected);
        RefreshProfileCombo(_working.ActiveProfileId);
    }
    private void OnSwitchProfile(object sender, RoutedEventArgs e)
    {
        var selected = SelectedProfile;
        if (selected is null || selected.Id == _working.ActiveProfileId)
            return;
        var invoker = FocusReturn.Capture();
        var activeDownloadCount = Math.Max(0, _activeDownloadCount?.Invoke() ?? 0);
        var downloadWarning = activeDownloadCount == 0
            ? ""
            : $" {activeDownloadCount} active download(s) will stop; check Downloads before retrying any partial file.";
        var confirm = System.Windows.MessageBox.Show(this,
            Strings.Format("pr20.switch_to_profile_0", selected.Name) +
            Strings.Get("pr20.musedesktop_restarts_now_with_that_profile_s_sign_in") + downloadWarning + " " +
            Strings.Get("pr20.any_other_unsaved_changes_in_this_window_are_discarded"),
            Strings.Get("msg.switch_profile"), MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
        {
            FocusReturn.Restore(invoker);
            return;
        }
        _switchProfile(_working, selected.Id);
        // The app is exiting for the restart; this window goes with it.
    }
    // ─────────────────── R3: profiles round 2 (#121–#130) ───────────────────

    /// <summary>The schedule day checkboxes in Mon..Sun order (their masks are ProfileSchedule.MaskFor).</summary>
    private System.Windows.Controls.CheckBox[] ScheduleDayChecks() => new[]
    {
        SchedMon, SchedTue, SchedWed, SchedThu, SchedFri, SchedSat, SchedSun,
    };
    /// <summary>
    /// Fill every R3 control from the selected profile + working
    /// settings (called at the end of UpdateProfileButtons). All writes
    /// run under the profile sync guard so the change handlers below
    /// never write back.
    /// </summary>
    private void UpdateProfileRound2Controls(AccountProfile? selected)
    {
        _syncingProfileControls = true;
        // #121 avatar.
        var glyphIndex = selected?.AvatarGlyph is { } glyph ? _avatarGlyphKeys.IndexOf(glyph) : 0;
        ProfileGlyphCombo.SelectedIndex = glyphIndex >= 0 ? glyphIndex : 0;
        ProfileGlyphCombo.IsEnabled = selected is not null;
        // #127 group membership + the group list itself.
        RefreshProfileGroupCombo(selected);
        // #130 archive: the profile in use can't be archived (its
        // checkbox is disabled; Core un-archives it as a fail-safe too).
        ProfileArchivedCheck.IsChecked = selected?.Archived == true;
        ProfileArchivedCheck.IsEnabled = selected is not null && selected.Id != _working.ActiveProfileId;
        // #122 PIN status.
        var hasPin = selected is not null && ProfileLock.HasValidRecord(selected);
        ProfilePinStatus.Text = selected is null ? ""
            : hasPin && selected.LockEnabled ? Strings.Get("set.pin_on")
            : hasPin ? Strings.Get("set.pin_set_off")
            : Strings.Get("set.pin_off");
        SetProfilePinButton.Content = hasPin ? Strings.Get("set.change_pin") : Strings.Get("set_pin");
        SetProfilePinButton.IsEnabled = selected is not null;
        RemoveProfilePinButton.IsEnabled = hasPin;
        // #123 schedule editor.
        var rule = selected is null ? null : ProfileSchedule.RuleFor(_working, selected.Id);
        ProfileScheduleCheck.IsChecked = rule is not null;
        ProfileScheduleCheck.IsEnabled = selected is not null;
        ProfileScheduleStartText.Text = ProfileSchedule.FormatMinutes(rule?.StartMinutes ?? 9 * 60);
        ProfileScheduleEndText.Text = ProfileSchedule.FormatMinutes(rule?.EndMinutes ?? 17 * 60);
        var checks = ScheduleDayChecks();
        // No rule yet: the day boxes pre-show Weekdays, matching the
        // 09:00–17:00 defaults above — ticking the schedule box then
        // creates that canonical rule in one click.
        var shownMask = rule?.DaysMask ?? ProfileSchedule.WeekdaysMask;
        for (var i = 0; i < checks.Length; i++)
            checks[i].IsChecked = (shownMask & ProfileSchedule.MaskFor(ScheduleDayOrder[i])) != 0;
        UpdateScheduleControlsEnabled(selected, rule is not null);
        ProfileScheduleText.Text = selected is null ? ""
            : rule is not null
                ? Strings.Format("set.schedule_line", ProfileSchedule.Describe(rule), selected.Archived ? Strings.Get("set.schedule_archived") : _working.ProfileScheduleAutoSwitch ? Strings.Get("set.schedule_auto") : Strings.Get("set.schedule_ask"))
                : Strings.Get("set.schedule_none");
        ScheduleAutoCheck.IsChecked = _working.ProfileScheduleAutoSwitch;
        _syncingProfileControls = false;
        // Health is a snapshot, not a live value: changing the
        // selection clears it rather than showing another profile's.
        ProfileHealthText.Text = "";
        RefreshProfileUsageText(selected);
        CloneProfileButton.IsEnabled = selected is not null;
        ExportProfileButton.IsEnabled = selected is not null;
    }
    /// <summary>Enable/disable the schedule time + day editors with the schedule switch.</summary>
    private void UpdateScheduleControlsEnabled(AccountProfile? selected, bool on)
    {
        var enabled = selected is not null && on;
        ProfileScheduleStartText.IsEnabled = enabled;
        ProfileScheduleEndText.IsEnabled = enabled;
        foreach (var check in ScheduleDayChecks())
            check.IsEnabled = enabled;
    }
    /// <summary>The #129 usage line for the selected profile plus the all-profiles total (counts read fresh from the local tally file).</summary>
    private void RefreshProfileUsageText(AccountProfile? selected)
    {
        var usage = ProfileUsageStore.Load(AppPaths.ProfileUsagePath);
        var report = ProfileUsageReport.Build(_working, usage);
        if (selected is null)
        {
            ProfileUsageText.Text = "";
            return;
        }
        var row = report.Rows.FirstOrDefault(r => r.ProfileId == selected.Id);
        var mine = row is null || row.Launches == 0
            ? Strings.Get("set.usage_never")
            : Strings.Format(row.Launches == 1 ? "set.usage_launch_one" : "set.usage_launch_many", row.Launches)
              + (row.LastUsedUtc is { } used ? Strings.Format("set.usage_last", used.ToLocalTime()) : "");
        ProfileUsageText.Text =
            Strings.Format("set.usage_line", selected.Name, mine, report.TotalLaunches) +
            Strings.Get("set.usage_note");
    }
    // #121: avatar glyph write-through.
    private void OnProfileGlyphChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_syncingProfileControls)
            return;
        if (SelectedProfile is { } selected)
        {
            var idx = ProfileGlyphCombo.SelectedIndex;
            selected.AvatarGlyph = idx >= 0 && idx < _avatarGlyphKeys.Count ? _avatarGlyphKeys[idx] : null;
        }
    }
    /// <summary>Rebuild the group combo (R3 #127): "No group" then the working group list, selecting the profile's group.</summary>
    private void RefreshProfileGroupCombo(AccountProfile? selected)
    {
        _groupIds.Clear();
        _groupIds.Add(null);
        var items = new List<string> { Strings.Get("set.no_group") };
        foreach (var g in _working.ProfileGroups)
        {
            _groupIds.Add(g.Id);
            items.Add(g.Name);
        }
        ProfileGroupCombo.ItemsSource = items;
        var index = selected?.GroupId is { } gid ? _groupIds.IndexOf(gid) : 0;
        ProfileGroupCombo.SelectedIndex = index >= 0 ? index : 0;
        ProfileGroupCombo.IsEnabled = selected is not null;
        DeleteGroupButton.IsEnabled = _working.ProfileGroups.Count > 0;
    }
    private void OnProfileGroupChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_syncingProfileControls)
            return;
        if (SelectedProfile is { } selected)
        {
            var idx = ProfileGroupCombo.SelectedIndex;
            selected.GroupId = idx >= 0 && idx < _groupIds.Count ? _groupIds[idx] : null;
        }
    }
    private void OnAddProfileGroup(object sender, RoutedEventArgs e)
    {
        var group = ProfileGroups.Add(_working, NewGroupText.Text);
        if (group is null)
        {
            ProfileNote.Text = Strings.Format("set.groups_cap", ProfileGroups.MaxGroups);
            return;
        }
        NewGroupText.Text = "";
        // Adding a group while a profile is selected files it straight in.
        if (SelectedProfile is { } selected)
            selected.GroupId = group.Id;
        _log.Info($"Profile group added: {group.Name}");
        UpdateProfileButtons();
    }
    private void OnDeleteProfileGroup(object sender, RoutedEventArgs e)
    {
        var idx = ProfileGroupCombo.SelectedIndex;
        var groupId = idx >= 0 && idx < _groupIds.Count ? _groupIds[idx] : null;
        var group = groupId is null ? null : _working.ProfileGroups.FirstOrDefault(g => g.Id == groupId);
        if (group is null)
        {
            ProfileNote.Text = Strings.Get("ui.pick_a_group_in_the_list_first_then");
            return;
        }
        var invoker = FocusReturn.Capture();
        var confirm = System.Windows.MessageBox.Show(this,
            Strings.Format("set.group_delete_body", group.Name),
            Strings.Get("set.group_delete_caption"), MessageBoxButton.YesNo, MessageBoxImage.Question);
        FocusReturn.Restore(invoker);
        if (confirm != MessageBoxResult.Yes)
            return;
        ProfileGroups.Remove(_working, group.Id);
        _log.Info($"Profile group deleted: {group.Name} (members ungrouped)");
        UpdateProfileButtons();
    }
    // #130: archive write-through.
    private void OnProfileArchivedChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingProfileControls)
            return;
        if (SelectedProfile is not { } selected)
            return;
        if (selected.Id == _working.ActiveProfileId)
        {
            ProfileArchivedCheck.IsChecked = false; // the profile in use can't hide
            return;
        }
        selected.Archived = ProfileArchivedCheck.IsChecked == true;
        _log.Info(selected.Archived
            ? $"Profile {selected.Id} archived (hidden from switchers, data kept)"
            : $"Profile {selected.Id} restored from archive");
        ProfileNote.Text = selected.Archived
            ? Strings.Format("set.profile_archived_note", selected.Name)
            : Strings.Format("set.profile_restored_note", selected.Name);
        UpdateProfileButtons();
    }
    // #122: profile PIN set/change/remove — the app lock's flow, one profile at a time.
    private void OnSetProfilePin(object sender, RoutedEventArgs e)
    {
        if (SelectedProfile is not { } selected)
            return;
        if (ProfileLock.TryGetRecord(selected, out var existing) && existing is not null)
        {
            var current = new PasswordPromptWindow(
                Strings.Format("set.pin_current_first", selected.Name), confirm: false) { Owner = this };
            if (FocusReturn.ShowDialog(current) != true)
                return;
            if (!ProfileLock.Verify(current.Password, selected))
            {
                ProfileNote.Text = Strings.Get("ui.that_s_not_this_profile_s_current_pin");
                return;
            }
        }
        var prompt = new PasswordPromptWindow(
            Strings.Format("set.pin_choose", selected.Name),
            confirm: true, AppLock.MinCredentialLength, AppLock.MaxCredentialLength) { Owner = this };
        if (FocusReturn.ShowDialog(prompt) != true)
            return;
        ProfileLock.SetCredential(selected, prompt.Password);
        ProfileNote.Text = Strings.Format("set.pin_set_note", selected.Name);
        _log.Info($"Profile PIN set for profile {selected.Id}");
        UpdateProfileButtons();
    }
    private void OnRemoveProfilePin(object sender, RoutedEventArgs e)
    {
        if (SelectedProfile is not { } selected)
            return;
        var current = new PasswordPromptWindow(
            Strings.Format("set.pin_remove_prompt", selected.Name), confirm: false) { Owner = this };
        if (FocusReturn.ShowDialog(current) != true)
            return;
        if (!ProfileLock.Verify(current.Password, selected))
        {
            ProfileNote.Text = Strings.Get("ui.that_s_not_this_profile_s_current_pin");
            return;
        }
        ProfileLock.RemoveCredential(selected);
        ProfileNote.Text = Strings.Format("set.pin_removed_note", selected.Name);
        _log.Info($"Profile PIN removed for profile {selected.Id}");
        UpdateProfileButtons();
    }
    // #123: schedule editor write-through (checkbox, times on focus loss, day ticks).
    private void OnProfileScheduleChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingProfileControls)
            return;
        if (SelectedProfile is not { } selected)
            return;
        if (ProfileScheduleCheck.IsChecked != true)
        {
            ProfileSchedule.RemoveRule(_working, selected.Id);
            _log.Info($"Profile schedule removed for profile {selected.Id}");
            UpdateProfileButtons();
            return;
        }
        var start = ProfileSchedule.ParseMinutes(ProfileScheduleStartText.Text);
        var end = ProfileSchedule.ParseMinutes(ProfileScheduleEndText.Text);
        var mask = 0;
        var checks = ScheduleDayChecks();
        for (var i = 0; i < checks.Length; i++)
            if (checks[i].IsChecked == true)
                mask |= ProfileSchedule.MaskFor(ScheduleDayOrder[i]);
        if (start is null || end is null)
        {
            ProfileScheduleText.Text = Strings.Get("ui.times_must_be_24_hour_clock_like_09_00");
            return;
        }
        if (start == end)
        {
            ProfileScheduleText.Text = Strings.Get("ui.the_start_and_end_times_are_the_same");
            return;
        }
        if (mask == 0)
        {
            ProfileScheduleText.Text = Strings.Get("ui.tick_at_least_one_day_the_schedule_wasn");
            return;
        }
        var rule = new ProfileSwitchRule
        {
            ProfileId = selected.Id,
            DaysMask = mask,
            StartMinutes = start.Value,
            EndMinutes = end.Value,
        };
        ProfileSchedule.SetRule(_working, rule);
        _log.Info($"Profile schedule set for profile {selected.Id}: {ProfileSchedule.Describe(rule)}");
        UpdateProfileButtons();
    }
    private void OnScheduleAutoChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingProfileControls)
            return;
        _working.ProfileScheduleAutoSwitch = ScheduleAutoCheck.IsChecked == true;
        UpdateProfileButtons();
    }
    // #124: clone the selected profile (settings + appearance; never sign-in data).
    private void OnCloneProfile(object sender, RoutedEventArgs e)
    {
        if (SelectedProfile is not { } selected)
            return;
        var clone = Profiles.Clone(_working, selected.Id);
        if (clone is null)
        {
            ProfileNote.Text = Strings.Format("set.profiles_cap_clone", Profiles.MaxProfiles);
            return;
        }
        _log.Info($"Profile {selected.Id} cloned to {clone.Id} (settings and appearance only)");
        RefreshProfileCombo(clone.Id);
        ProfileNote.Text = Strings.Format("set.profile_cloned", clone.Name);
    }
    // #128: create from a template (same disk warning as adding by hand past the soft threshold).
    private void OnAddFromTemplate(object sender, RoutedEventArgs e)
    {
        var idx = ProfileTemplateCombo.SelectedIndex;
        if (idx < 0 || idx >= _templateKeys.Count)
            return;
        if (_working.Profiles.Count >= Profiles.MaxProfiles)
        {
            ProfileNote.Text = Strings.Format("set.profiles_cap", Profiles.MaxProfiles);
            return;
        }
        if (_working.Profiles.Count >= Profiles.SoftProfileWarningThreshold)
        {
            var warnInvoker = FocusReturn.Capture();
            var warn = System.Windows.MessageBox.Show(this,
                Strings.Format("set.profiles_warn", _working.Profiles.Count),
                Strings.Get("set.profiles_caption"), MessageBoxButton.YesNo, MessageBoxImage.Question);
            FocusReturn.Restore(warnInvoker);
            if (warn != MessageBoxResult.Yes)
                return;
        }
        var created = ProfileTemplates.Create(_working, _templateKeys[idx]);
        if (created is null)
        {
            ProfileNote.Text = Strings.Get("ui.that_template_couldn_t_be_used");
            return;
        }
        _log.Info($"Profile created from the {_templateKeys[idx]} template: {created.Id}");
        RefreshProfileCombo(created.Id);
    }
    // #125: counts-only health snapshot (folder walk + cache plan + cookie count + backup catalog, all reduced to numbers by the providers).
    private async void OnRefreshProfileHealth(object sender, RoutedEventArgs e)
    {
        if (SelectedProfile is not { } selected)
            return;
        RefreshProfileHealthButton.IsEnabled = false;
        try
        {
            var dir = AppPaths.ProfileDir(selected.Id);
            var dataBytes = await Task.Run(() => ProfileDataInfo.MeasureFolderBytesCached(dir));
            long? cacheBytes = null;
            try
            {
                cacheBytes = CacheCleanup.BuildPlan(dir, 0).Candidates.Sum(c => c.Bytes);
            }
            catch (Exception) { /* the plan is best-effort — "couldn't be measured" is the honest line */ }
            int? cookieCount = null;
            if (_privacy is not null)
            {
                var summary = await _privacy.GetCookieSummaryAsync(selected.Id);
                cookieCount = summary?.Count;
            }
            var lastBackup = BackupRotation.Catalog(BackupService.ExistingNames())
                .FirstOrDefault(i => i.Kind == BackupRotation.SettingsKind)?.Stamp;
            var report = ProfileHealth.Build(selected,
                new ProfileHealthFacts(dataBytes, cacheBytes, cookieCount, lastBackup));
            ProfileHealthText.Text =
                string.Join("\n", report.Lines.Select(l => $"{l.Label}: {l.Value}"))
                + "\n" + Strings.Get("set.health_counts_note");
        }
        finally
        {
            RefreshProfileHealthButton.IsEnabled = true;
        }
    }
    // #129: delete the local tally file (all profiles at once — it is one small file by design).
    private void OnClearProfileUsage(object sender, RoutedEventArgs e)
    {
        var invoker = FocusReturn.Capture();
        var confirm = System.Windows.MessageBox.Show(this,
            Strings.Get("set.usage_clear_body"),
            Strings.Get("clear_usage_counts"), MessageBoxButton.YesNo, MessageBoxImage.Question);
        FocusReturn.Restore(invoker);
        if (confirm != MessageBoxResult.Yes)
            return;
        ProfileUsageStore.Clear(AppPaths.ProfileUsagePath);
        _log.Info("Profile usage counts cleared from Settings");
        UpdateProfileButtons();
    }
    // #126: export the selected profile as a bundle (settings + appearance only).
    private void OnExportProfile(object sender, RoutedEventArgs e)
    {
        if (SelectedProfile is not { } selected)
            return;
        HarvestControls();
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = $"musedesktop-profile-{selected.Name}.json",
            Filter = Strings.Get("dlg.filter_json"),
            Title = Strings.Get("ui.export_profile_bundle"),
        };
        var invoker = FocusReturn.Capture();
        var chosen = dialog.ShowDialog(this) == true;
        FocusReturn.Restore(invoker);
        if (!chosen)
            return;
        invoker = FocusReturn.Capture();
        var encrypt = System.Windows.MessageBox.Show(this,
            ProfileBundle.ContentsNote + Strings.Get("set.encrypt_bundle_ask"),
            Strings.Get("set.export_profile_caption"), MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        FocusReturn.Restore(invoker);
        if (encrypt == MessageBoxResult.Cancel)
            return;
        string? password = null;
        if (encrypt == MessageBoxResult.Yes)
        {
            var prompt = new PasswordPromptWindow(
                Strings.Get("set.bundle_password_choose"),
                confirm: true) { Owner = this };
            if (FocusReturn.ShowDialog(prompt) != true)
                return;
            password = prompt.Password;
        }
        try
        {
            File.WriteAllText(dialog.FileName, ProfileBundle.Export(selected, password));
            ProfileNote.Text = Strings.Format("set.bundle_saved", dialog.FileName, ProfileBundle.ContentsNote);
            _log.Info($"Profile bundle exported for profile {selected.Id} (encrypted: {password is not null})");
        }
        catch (Exception ex)
        {
            _log.Warn($"Profile bundle export failed: {ex.Message}");
            ProfileNote.Text = Strings.Format("set.file_write_failed", ex.Message);
        }
    }
    // #126: import a bundle as a NEW profile (never an overwrite, never sign-in data).
    private void OnImportProfile(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = Strings.Get("dlg.filter_json"),
            Title = Strings.Get("ui.import_profile_bundle"),
        };
        var invoker = FocusReturn.Capture();
        var chosen = dialog.ShowDialog(this) == true;
        FocusReturn.Restore(invoker);
        if (!chosen)
            return;
        string text;
        try
        {
            text = File.ReadAllText(dialog.FileName);
        }
        catch (Exception ex)
        {
            ProfileNote.Text = Strings.Format("set.file_read_failed", ex.Message);
            return;
        }
        string? password = null;
        if (ProfileBundle.NeedsPassword(text))
        {
            var prompt = new PasswordPromptWindow(
                Strings.Get("set.bundle_password_prompt"),
                confirm: false) { Owner = this };
            if (FocusReturn.ShowDialog(prompt) != true)
                return;
            password = prompt.Password;
        }
        if (!ProfileBundle.TryImport(text, password, out var imported, out var error) || imported is null)
        {
            ProfileNote.Text = error ?? Strings.Get("set.bundle_import_failed");
            return;
        }
        if (_working.Profiles.Count >= Profiles.MaxProfiles)
        {
            ProfileNote.Text = Strings.Format("set.profiles_cap_import", Profiles.MaxProfiles);
            return;
        }
        _working.Profiles.Add(imported);
        _log.Info($"Profile bundle imported as new profile {imported.Id} (settings and appearance only)");
        RefreshProfileCombo(imported.Id);
        ProfileNote.Text = Strings.Format("set.bundle_imported", imported.Name, ProfileBundle.ContentsNote);
    }
}
