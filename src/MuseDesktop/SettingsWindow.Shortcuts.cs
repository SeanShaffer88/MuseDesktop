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
    private void RebuildShortcutRows()
    {
        ShortcutRows.Children.Clear();
        foreach (var action in ShortcutCatalog.Remappable)
        {
            var gesture = ShortcutBindings.EffectiveGesture(action.Id, _working.ShortcutOverrides);
            var hasOverride = _working.ShortcutOverrides.ContainsKey(action.Id);
            var row = new System.Windows.Controls.StackPanel
            {
                Orientation = System.Windows.Controls.Orientation.Horizontal,
                Margin = new Thickness(0, 3, 0, 3),
            };
            row.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = Strings.Get("shortcut." + action.Id),
                Width = 170,
                VerticalAlignment = VerticalAlignment.Center,
            });
            var keyButton = new System.Windows.Controls.Button
            {
                Content = gesture.DisplayText(),
                Width = 150,
                Tag = action.Id,
                ToolTip = Strings.Format("ui.click_then_press_keys_for", Strings.Get("shortcut." + action.Id)),
            };
            keyButton.Click += OnCaptureShortcut;
            row.Children.Add(keyButton);
            var reset = new System.Windows.Controls.Button
            {
                Content = Strings.Get("ui.reset"),
                Width = 64,
                Margin = new Thickness(8, 0, 0, 0),
                IsEnabled = hasOverride,
                Tag = action.Id,
                ToolTip = Strings.Format("ui.put_shortcut_back_to", Strings.Get("shortcut." + action.Id), action.DisplayGestures),
            };
            reset.Click += OnResetShortcut;
            row.Children.Add(reset);
            ShortcutRows.Children.Add(row);
        }
    }
    private void OnCaptureShortcut(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button button || button.Tag is not string actionId)
            return;
        _capturingActionId = actionId;
        button.Content = Strings.Get("ui.press_keys_esc_cancels");
        ShortcutStatus.Text = "";
        button.Focus();
    }
    /// <summary>
    /// Window-level capture: while a shortcut button is armed, the next
    /// real key press becomes that action's gesture (Esc cancels, Tab
    /// just leaves capture so keyboard users are never trapped).
    /// Modifier-only presses are ignored — a gesture needs a real key.
    /// The S11 global-hotkey capture rides the same preamble; only the
    /// validation/application at the end differs (Core's GlobalHotkey
    /// instead of ShortcutBindings).
    /// </summary>
    private void OnSettingsPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (_capturingActionId is null && !_capturingGlobalHotkey && !_capturingQuickNoteHotkey)
            return;
        var key = e.Key == System.Windows.Input.Key.System ? e.SystemKey : e.Key;
        if (key == System.Windows.Input.Key.Tab)
        {
            CancelCapture();
            return; // not handled — focus moves on as usual
        }
        e.Handled = true;
        if (key == System.Windows.Input.Key.Escape)
        {
            CancelCapture();
            return;
        }
        if (key is System.Windows.Input.Key.LeftCtrl or System.Windows.Input.Key.RightCtrl
            or System.Windows.Input.Key.LeftAlt or System.Windows.Input.Key.RightAlt
            or System.Windows.Input.Key.LeftShift or System.Windows.Input.Key.RightShift
            or System.Windows.Input.Key.LWin or System.Windows.Input.Key.RWin
            or System.Windows.Input.Key.System)
            return; // wait for the real key
        var keyboard = System.Windows.Input.Keyboard.Modifiers;
        var mods = GestureModifiers.None;
        if (keyboard.HasFlag(System.Windows.Input.ModifierKeys.Control)) mods |= GestureModifiers.Control;
        if (keyboard.HasFlag(System.Windows.Input.ModifierKeys.Alt)) mods |= GestureModifiers.Alt;
        if (keyboard.HasFlag(System.Windows.Input.ModifierKeys.Shift)) mods |= GestureModifiers.Shift;
        var gesture = new ShortcutGesture(mods, key.ToString());

        if (_capturingGlobalHotkey)
        {
            _capturingGlobalHotkey = false;
            var okGlobal = GlobalHotkey.TrySetGesture(_working.ShortcutOverrides, gesture, out var globalError);
            if (okGlobal)
                _working.GlobalHotkeyGesture = gesture.Format();
            RefreshGlobalHotkeyControls(okGlobal
                ? Strings.Format("set.hotkey_now", gesture.DisplayText())
                : globalError ?? "");
            return;
        }

        if (_capturingQuickNoteHotkey)
        {
            _capturingQuickNoteHotkey = false;
            var okNote = QuickNoteHotkey.TrySetGesture(
                _working.ShortcutOverrides, _working.GlobalHotkeyGesture, gesture, out var noteError);
            if (okNote)
                _working.QuickNoteHotkeyGesture = gesture.Format();
            RefreshQuickNoteHotkeyControls(okNote
                ? Strings.Format("set.hotkey_note_now", gesture.DisplayText())
                : noteError ?? "");
            return;
        }

        var actionId = _capturingActionId!;
        var ok = ShortcutBindings.TrySet(
            _working.ShortcutOverrides, actionId, gesture,
            out var updated, out var error);
        // S11 composition rule: an in-app key may not take the global
        // hotkey's combination — RegisterHotKey would consume it
        // system-wide and the in-app binding would never fire.
        if (ok && gesture == EffectiveGlobalGesture())
        {
            ok = false;
            error = Strings.Format("set.hotkey_clash_global", gesture.DisplayText());
        }
        // R5: the same rule for the quick-note hotkey, while it's on.
        if (ok && _working.QuickNoteHotkeyEnabled && gesture == EffectiveQuickNoteGesture())
        {
            ok = false;
            error = Strings.Format("set.hotkey_clash_note", gesture.DisplayText());
        }
        if (ok)
            _working.ShortcutOverrides = updated;
        _capturingActionId = null;
        RebuildShortcutRows();
        ShortcutStatus.Text = ok
            ? Strings.Format("set.hotkey_action_now", ShortcutCatalog.Find(actionId)?.Name, ShortcutBindings.EffectiveGesture(actionId, _working.ShortcutOverrides).DisplayText())
            : error ?? "";
    }
    private void CancelCapture()
    {
        _capturingActionId = null;
        _capturingGlobalHotkey = false;
        _capturingQuickNoteHotkey = false;
        RebuildShortcutRows();
        RefreshGlobalHotkeyControls();
        RefreshQuickNoteHotkeyControls();
    }
    /// <summary>The working settings' effective global gesture: the stored one, or Core's default.</summary>
    private ShortcutGesture EffectiveGlobalGesture() =>
        _working.GlobalHotkeyGesture is { } text && ShortcutGesture.TryParse(text, out var parsed)
            ? parsed
            : GlobalHotkey.DefaultGesture;
    private void RefreshGlobalHotkeyControls(string? statusOverride = null)
    {
        GlobalHotkeyCheck.IsChecked = _working.GlobalHotkeyEnabled;
        GlobalHotkeyButton.Content = EffectiveGlobalGesture().DisplayText();
        GlobalHotkeyStatus.Text = statusOverride ?? _globalHotkeyStatus?.Invoke() ?? "";
    }
    private void OnCaptureGlobalHotkey(object sender, RoutedEventArgs e)
    {
        _capturingGlobalHotkey = true;
        GlobalHotkeyButton.Content = Strings.Get("ui.press_keys_esc_cancels");
        GlobalHotkeyStatus.Text = "";
        GlobalHotkeyButton.Focus();
    }
    private void OnResetGlobalHotkey(object sender, RoutedEventArgs e)
    {
        _working.GlobalHotkeyGesture = null;
        RefreshGlobalHotkeyControls(
            Strings.Format("set.hotkey_back", GlobalHotkey.DefaultGesture.DisplayText()));
    }
    /// <summary>The working settings' effective quick-note gesture: the stored one, or Core's default.</summary>
    private ShortcutGesture EffectiveQuickNoteGesture() =>
        _working.QuickNoteHotkeyGesture is { } text && ShortcutGesture.TryParse(text, out var parsed)
            ? parsed
            : QuickNoteHotkey.DefaultGesture;
    private void RefreshQuickNoteHotkeyControls(string? statusOverride = null)
    {
        QuickNoteHotkeyCheck.IsChecked = _working.QuickNoteHotkeyEnabled;
        QuickNoteHotkeyButton.Content = EffectiveQuickNoteGesture().DisplayText();
        QuickNoteHotkeyStatus.Text = statusOverride ?? _quickNoteHotkeyStatus?.Invoke() ?? "";
    }
    private void OnCaptureQuickNoteHotkey(object sender, RoutedEventArgs e)
    {
        _capturingQuickNoteHotkey = true;
        QuickNoteHotkeyButton.Content = Strings.Get("ui.press_keys_esc_cancels");
        QuickNoteHotkeyStatus.Text = "";
        QuickNoteHotkeyButton.Focus();
    }
    private void OnResetQuickNoteHotkey(object sender, RoutedEventArgs e)
    {
        _working.QuickNoteHotkeyGesture = null;
        RefreshQuickNoteHotkeyControls(
            Strings.Format("set.hotkey_note_back", QuickNoteHotkey.DefaultGesture.DisplayText()));
    }
    private void OnResetShortcut(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: string actionId })
        {
            _working.ShortcutOverrides = ShortcutBindings.Without(_working.ShortcutOverrides, actionId);
            ShortcutStatus.Text = "";
            RebuildShortcutRows();
        }
    }
    private void OnResetAllShortcuts(object sender, RoutedEventArgs e)
    {
        _working.ShortcutOverrides.Clear();
        ShortcutStatus.Text = Strings.Get("ui.all_shortcuts_are_back_to_their_defaults");
        RebuildShortcutRows();
    }
    private void OnOpenShortcutsList(object sender, RoutedEventArgs e)
    {
        var dialog = new ShortcutsWindow(_working) { Owner = this };
        FocusReturn.ShowDialog(dialog);
    }
}
