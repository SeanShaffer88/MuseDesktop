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
    // ───────────────────────── R2: workspaces & sessions ─────────────────────────

    /// <summary>The workspace the section is editing (the combo's selection).</summary>
    private Workspace? SelectedWorkspace => WorkspaceCombo.SelectedItem as Workspace;
    /// <summary>Rebuild the workspace list (R2 #120), keeping the selection by id — the profiles combo's pattern.</summary>
    private void RefreshWorkspaceCombo(string? selectId)
    {
        WorkspaceCombo.ItemsSource = null;
        WorkspaceCombo.ItemsSource = _working.Workspaces;
        WorkspaceCombo.DisplayMemberPath = nameof(Workspace.Name);
        WorkspaceCombo.SelectedItem = _working.Workspaces.FirstOrDefault(w => w.Id == selectId)
                                      ?? _working.Workspaces.FirstOrDefault();
        UpdateWorkspaceControls();
    }
    /// <summary>Fill the section's controls from the selected workspace (guarded, like the profile controls).</summary>
    private void UpdateWorkspaceControls()
    {
        var selected = SelectedWorkspace;
        _syncingWorkspaceControls = true;
        WorkspaceNameText.Text = selected?.Name ?? "";
        WorkspaceNameText.IsEnabled = selected is not null;
        var glyphIndex = selected?.Glyph is { } glyph ? _glyphKeys.IndexOf(glyph) : 0;
        WorkspaceGlyphCombo.SelectedIndex = glyphIndex >= 0 ? glyphIndex : 0;
        WorkspaceGlyphCombo.IsEnabled = selected is not null;
        var accentIndex = selected?.AccentColor is { } accent ? _colorKeys.IndexOf(accent) : 0;
        WorkspaceAccentCombo.SelectedIndex = accentIndex >= 0 ? accentIndex : 0;
        WorkspaceAccentCombo.IsEnabled = selected is not null;
        WorkspaceStartupCheck.IsChecked = selected is not null && _working.StartupWorkspaceId == selected.Id;
        WorkspaceStartupCheck.IsEnabled = selected is not null;
        _syncingWorkspaceControls = false;
        WorkspaceApplyButton.IsEnabled = selected is not null && _applyWorkspace is not null;
        WorkspaceDuplicateButton.IsEnabled = selected is not null
                                             && _working.Workspaces.Count < Workspaces.MaxWorkspaces;
        WorkspaceDeleteButton.IsEnabled = selected is not null;
        WorkspaceNote.Text = selected is null
            ? Strings.Get("set.workspaces_none")
            : DescribeWorkspace(selected);
    }
    /// <summary>The facts line for a workspace: its windows and their profiles, and when it last ran.</summary>
    private string DescribeWorkspace(Workspace ws)
    {
        var profiles = ws.Windows
            .Select(w => _working.Profiles.FirstOrDefault(p => p.Id == w.ProfileId)?.Name ?? w.ProfileId)
            .Distinct()
            .ToList();
        var text = Strings.Format("set.ws_windows", ws.Windows.Count)
                   + (profiles.Count > 0 ? Strings.Format("set.ws_profile", string.Join(", ", profiles)) : "");
        if (ws.LastAppliedUtc is { } applied)
            text += Strings.Format("set.ws_last_applied", applied.LocalDateTime);
        if (_working.StartupWorkspaceId == ws.Id)
            text += Strings.Get("set.ws_opens_at_launch");
        return text;
    }
    private void OnWorkspaceSelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) =>
        UpdateWorkspaceControls();
    private void OnWorkspaceNameLostFocus(object sender, RoutedEventArgs e)
    {
        var selected = SelectedWorkspace;
        if (selected is null)
            return;
        var name = WorkspaceNameText.Text.Trim();
        if (name.Length == 0)
        {
            WorkspaceNameText.Text = selected.Name;
            return;
        }
        if (name.Length > 40)
            name = name[..40];
        if (name != selected.Name)
        {
            selected.Name = name;
            _log.Info($"Workspace {selected.Id} renamed to '{name}'");
            RefreshWorkspaceCombo(selected.Id);
        }
    }
    private void OnWorkspaceGlyphChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_syncingWorkspaceControls || SelectedWorkspace is not { } selected)
            return;
        var index = WorkspaceGlyphCombo.SelectedIndex;
        selected.Glyph = index >= 0 && index < _glyphKeys.Count ? _glyphKeys[index] : null;
    }
    private void OnWorkspaceAccentChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_syncingWorkspaceControls || SelectedWorkspace is not { } selected)
            return;
        var index = WorkspaceAccentCombo.SelectedIndex;
        selected.AccentColor = index >= 0 && index < _colorKeys.Count ? _colorKeys[index] : null;
    }
    private void OnWorkspaceStartupChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingWorkspaceControls || SelectedWorkspace is not { } selected)
            return;
        if (WorkspaceStartupCheck.IsChecked == true)
            _working.StartupWorkspaceId = selected.Id;
        else if (_working.StartupWorkspaceId == selected.Id)
            _working.StartupWorkspaceId = null;
        UpdateWorkspaceControls();
    }
    private void OnDuplicateWorkspace(object sender, RoutedEventArgs e)
    {
        if (SelectedWorkspace is not { } selected)
            return;
        var copy = Workspaces.Duplicate(selected, _working);
        _working.Workspaces.Add(copy);
        _log.Info($"Workspace duplicated: '{selected.Name}' → '{copy.Name}'");
        RefreshWorkspaceCombo(copy.Id);
    }
    /// <summary>
    /// Delete a workspace (R2 #120) with the profiles' deferred-safety
    /// shape: the removal happens on the working clone only — Cancel
    /// in this window undoes it, OK makes it stick — and nothing else
    /// is touched (no window closes, no folder exists to delete). A
    /// startup pointer at the deleted workspace clears here so the
    /// section never shows a choice that names nothing.
    /// </summary>
    private void OnDeleteWorkspace(object sender, RoutedEventArgs e)
    {
        if (SelectedWorkspace is not { } selected)
            return;
        _working.Workspaces.Remove(selected);
        if (_working.StartupWorkspaceId == selected.Id)
            _working.StartupWorkspaceId = null;
        if (_working.ActiveWorkspaceId == selected.Id)
            _working.ActiveWorkspaceId = null;
        _log.Info($"Workspace deleted: '{selected.Name}' (applies on OK)");
        RefreshWorkspaceCombo(_working.Workspaces.FirstOrDefault()?.Id);
    }
    /// <summary>Apply the selected workspace now (R2 #120): harvest first (so the apply sees the section's own edits), hand the clone to the main window like the profile switch does, and close with OK so the adoption there runs on the same values.</summary>
    private void OnApplyWorkspace(object sender, RoutedEventArgs e)
    {
        if (SelectedWorkspace is not { } selected || _applyWorkspace is null)
            return;
        HarvestControls();
        _applyWorkspace(_working, selected.Id);
        DialogResult = true;
    }
}
