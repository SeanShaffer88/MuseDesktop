using System.Windows.Threading;
using MuseDesktop.Core;
using Forms = System.Windows.Forms;

namespace MuseDesktop;

public sealed partial class TrayController : IDisposable
{
    // ───────────────────────── app lock (S7 #64) ─────────────────────────

    /// <summary>
    /// Push the lock state in (the main window owns it): while locked
    /// the tooltip goes plain, the attention badge/suffix clear, and
    /// the menu gates itself on open. Downloads already in flight are
    /// untouched — the lock gates surfaces, not the engine.
    /// </summary>
    public void SetLocked(bool locked)
    {
        _locked = locked;
        if (locked)
        {
            _attention = AttentionSignal.None;
            RefreshIcon();
        }
        ApplyText();
    }

    /// <summary>Re-read the lock delegates and gate the menu (runs on every menu open, after the rebuilds it overrides).</summary>
    private void RefreshLockState()
    {
        var locked = _isLocked?.Invoke() ?? false;
        if (locked != _locked)
            SetLocked(locked);
        if (_lockItem is not null)
            _lockItem.Visible = (_lockConfigured?.Invoke() ?? false) && !locked;
        // While locked: nothing that names content or opens a surface
        // stays enabled. "Open Muse" remains — the main window
        // answers it with the lock screen. Exit always remains. The
        // switch item's enabled state is the switch rebuild's business
        // except while locked, where it is forced off.
        if (_newWindowItem is not null) _newWindowItem.Enabled = !locked;
        if (_dictateItem is not null) _dictateItem.Enabled = !locked;
        if (_quickAskItem is not null)
        {
            _quickAskItem.Enabled = !locked;
            _quickAskItem.Visible = _quickAskEnabled?.Invoke() ?? true;
        }
        if (_reloadItem is not null) _reloadItem.Enabled = !locked;
        if (_downloadsItem is not null) _downloadsItem.Enabled = !locked;
        if (_settingsItem is not null) _settingsItem.Enabled = !locked;
        if (locked && _switchItem is not null) _switchItem.Enabled = false;
        if (locked && _workspacesItem is not null) _workspacesItem.Enabled = false;
    }

    /// <summary>
    /// Rebuild the Downloads submenu (S4 #32): open the manager, then
    /// the newest completed downloads (click = open the file). Failed
    /// records aren't offered — there may be no file to open.
    /// </summary>
    private void RebuildDownloadsMenu()
    {
        if (_downloadsItem is null)
            return;
        try
        {
            foreach (Forms.ToolStripItem old in _downloadsItem.DropDownItems)
                old.Dispose();
            _downloadsItem.DropDownItems.Clear();

            if (_locked)
            {
                // File names are content — behind the lock they don't
                // appear even in a disabled submenu's items.
                _downloadsItem.DropDownItems.Add(
                    new Forms.ToolStripMenuItem(Strings.Get("tray.locked")) { Enabled = false });
                return;
            }

            _downloadsItem.DropDownItems.Add(Strings.Get("tray.open_downloads_window"), null,
                (_, _) => _dispatcher.Invoke(_openDownloads));

            var recent = _recentDownloads()
                .Where(r => r.State == DownloadRecordState.Completed)
                .Take(5)
                .ToList();
            if (recent.Count == 0)
            {
                _downloadsItem.DropDownItems.Add(new Forms.ToolStripMenuItem(Strings.Get("tray.no_downloads_yet")) { Enabled = false });
                return;
            }
            _downloadsItem.DropDownItems.Add(new Forms.ToolStripSeparator());
            foreach (var record in recent)
            {
                var path = record.FullPath;
                var item = new Forms.ToolStripMenuItem(record.FileName)
                {
                    ToolTipText = path,
                };
                item.Click += (_, _) => _dispatcher.Invoke(() => _openDownloadFile(path));
                _downloadsItem.DropDownItems.Add(item);
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"Tray downloads menu failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Rebuild the Switch-profile submenu (S3 #25): one item per profile,
    /// the active one checked and disabled, a real color swatch as the
    /// item image where the profile has an accent color. The switch
    /// itself is the main window's restart flow, via the delegate.
    /// </summary>
    private void RebuildSwitchMenu()
    {
        if (_switchItem is null)
            return;
        try
        {
            foreach (Forms.ToolStripItem old in _switchItem.DropDownItems)
            {
                old.Image?.Dispose();
                old.Dispose();
            }
            _switchItem.DropDownItems.Clear();

            // R3: archived profiles are hidden (#130), labels carry
            // the avatar glyph when there is one (#121), and groups
            // gather their members under a heading (#127).
            var profiles = Profiles.Visible(_profiles());
            var activeId = _activeProfileId();
            _switchItem.Enabled = profiles.Count > 1;
            var placed = new HashSet<string>();
            if (_profileGroups is not null)
            {
                foreach (var group in _profileGroups())
                {
                    var members = profiles.Where(p => p.GroupId == group.Id).ToList();
                    if (members.Count == 0)
                        continue;
                    var header = new Forms.ToolStripMenuItem(group.Name);
                    foreach (var member in members)
                    {
                        header.DropDownItems.Add(BuildSwitchItem(member, activeId));
                        placed.Add(member.Id);
                    }
                    _switchItem.DropDownItems.Add(header);
                }
            }
            foreach (var p in profiles)
            {
                if (placed.Contains(p.Id))
                    continue;
                _switchItem.DropDownItems.Add(BuildSwitchItem(p, activeId));
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"Tray switch-profile menu failed: {ex.Message}");
        }
    }

    /// <summary>One switchable profile row for the tray menu (R3 label: glyph-or-dot; the color rides as the swatch image).</summary>
    private Forms.ToolStripMenuItem BuildSwitchItem(AccountProfile p, string activeId)
    {
        var id = p.Id;
        var item = new Forms.ToolStripMenuItem(Profiles.DisplayLabel(p))
        {
            Checked = id == activeId,
            Enabled = id != activeId,
        };
        if (ProfileColors.HexFor(p.DisplayColor) is { } hex)
            item.Image = ColorSwatch(hex);
        item.Click += (_, _) => _dispatcher.Invoke(() => _switchProfile(id));
        return item;
    }

    /// <summary>
    /// Rebuild the Workspaces submenu (R2 #115): one item per saved
    /// workspace, labeled with its glyph (#119), the active one
    /// checked, and the workspace's accent shown as a swatch when it
    /// has one. With no workspaces the item disables itself with the
    /// reason — the tray never offers an empty promise.
    /// </summary>
    private void RebuildWorkspacesMenu()
    {
        if (_workspacesItem is null || _workspaces is null || _applyWorkspace is null)
            return;
        try
        {
            foreach (Forms.ToolStripItem old in _workspacesItem.DropDownItems)
            {
                old.Image?.Dispose();
                old.Dispose();
            }
            _workspacesItem.DropDownItems.Clear();

            var workspaces = _workspaces();
            var activeId = _activeWorkspaceId?.Invoke();
            _workspacesItem.Enabled = workspaces.Count > 0;
            if (workspaces.Count == 0)
            {
                _workspacesItem.DropDownItems.Add(
                    new Forms.ToolStripMenuItem(Strings.Get("tray.no_workspaces_saved_yet")) { Enabled = false });
                return;
            }
            foreach (var ws in workspaces)
            {
                var id = ws.Id;
                var item = new Forms.ToolStripMenuItem(WorkspaceGlyphs.MenuLabel(ws))
                {
                    Checked = id == activeId,
                };
                if (ProfileColors.HexFor(ws.AccentColor) is { } hex)
                    item.Image = ColorSwatch(hex);
                item.Click += (_, _) => _dispatcher.Invoke(() => _applyWorkspace(id));
                _workspacesItem.DropDownItems.Add(item);
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"Tray workspaces menu failed: {ex.Message}");
        }
    }

    private void RefreshStatusItem()
    {
        if (_statusItem is null)
            return;
        _statusItem.Text = _locked
            ? Strings.Get("tray.status_locked")
            : SuspendLineLocalized();
    }

    /// <summary>
    /// The suspend status line in the active language (R7 #161): the
    /// localized twin of Core's TrayStatusText.SuspendLine — same
    /// branches, same inputs; R7Tests pin the catalog templates
    /// against the Core composer's output.
    /// </summary>
    private string SuspendLineLocalized()
    {
        if (_suspended)
            return Strings.Get("tray.webview_suspended");
        if (!_suspendEnabled())
            return Strings.Get("tray.webview_suspend_off");
        var timeout = _suspendTimeout();
        if (timeout == SuspendTimeout.Never)
            return Strings.Get("tray.webview_stays_awake");
        return _hidden
            ? Strings.Format("tray.webview_suspends_after", SuspendLabelLocalized(timeout))
            : Strings.Get("tray.webview_awake");
    }

    private static string SuspendLabelLocalized(SuspendTimeout timeout) => timeout switch
    {
        SuspendTimeout.OneMinute => Strings.Get("tray.suspend.1min"),
        SuspendTimeout.FiveMinutes => Strings.Get("tray.suspend.5min"),
        SuspendTimeout.FifteenMinutes => Strings.Get("tray.suspend.15min"),
        _ => Strings.Get("tray.suspend.never"),
    };

    private static System.Drawing.Bitmap ColorSwatch(string hex)
    {
        var bmp = new System.Drawing.Bitmap(12, 12);
        using var g = System.Drawing.Graphics.FromImage(bmp);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using var brush = new System.Drawing.SolidBrush(System.Drawing.ColorTranslator.FromHtml(hex));
        g.FillEllipse(brush, 1, 1, 10, 10);
        return bmp;
    }
}
