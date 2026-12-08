using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Windows.Threading;
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;
using TextChangedEventArgs = System.Windows.Controls.TextChangedEventArgs;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using Grid = System.Windows.Controls.Grid;
using ScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using MuseDesktop.Core;

namespace MuseDesktop;

public partial class MainWindow : Window
{
    // ─────────────────── S11: hotkey, intents, dictate, drop ───────────────────

    /// <summary>
    /// One press of the global hotkey (S11 #96). Core's DecideToggle
    /// owns the matrix (lock > modal > foreground toggle); this only
    /// reads the live state and runs the outcome. "Bring forward" and
    /// "show" are both ShowFromTray — it activates without ever
    /// hiding, which is exactly what the modal case requires.
    /// </summary>
    private void OnGlobalHotkeyPressed()
    {
        var modalOpen = System.Windows.Application.Current.Windows.OfType<Window>()
            .Any(w => w != this && w is not LockWindow && w.IsVisible);
        var foreground = _hotkeyManager?.IsWindowForeground ?? false;
        switch (GlobalHotkey.DecideToggle(_isLocked, modalOpen, IsVisible, foreground))
        {
            case HotkeyToggleAction.ShowLockScreen:
                PresentLockWindow();
                break;
            case HotkeyToggleAction.HideToTray:
                _log.Info("Global hotkey: hiding MuseDesktop to the tray");
                HideToTray(showBalloon: false);
                break;
            case HotkeyToggleAction.BringForwardOnly:
            case HotkeyToggleAction.ShowWindow:
                ShowFromTray();
                break;
        }
    }

    /// <summary>
    /// Apply a launch intent (S11 #99/#100) — the one entry every
    /// outside ask funnels through: a second launch's CLI or link
    /// (via App's wake handler) and this launch's own leftover intent.
    /// While locked, Core's rule queues it (last wins) and the lock
    /// screen is the only answer; OnAppUnlocked applies what queued.
    /// The one exception is exit-for-update (R7D), which Core's rule
    /// applies immediately even while locked — see ApplyLaunchIntentNow.
    /// </summary>
    public void ApplyLaunchIntent(LaunchIntent intent)
    {
        if (LaunchIntentRouting.Decide(intent, _isLocked) == IntentDisposition.QueueBehindLock)
        {
            _pendingIntents.Offer(intent);
            _log.Info($"Launch intent queued behind the app lock: {DescribeIntent(intent)}");
            PresentLockWindow();
            return;
        }
        ApplyLaunchIntentNow(intent);
    }

    private static string DescribeIntent(LaunchIntent intent) =>
        intent.Kind == LaunchIntentKind.SwitchProfile
            ? $"switch profile '{intent.ProfileId}'"
            : intent.Kind.ToString();

    private void ApplyLaunchIntentNow(LaunchIntent intent)
    {
        switch (intent.Kind)
        {
            case LaunchIntentKind.ExitForUpdate:
                // R7D: the installer is waiting to replace this build
                // and will reopen the app when it finishes. Close
                // cleanly through the ordinary exit path — no window
                // is shown for this (the app may be hidden in the
                // tray; the wake reaches here either way), no prompt:
                // the user already accepted this update. Routing
                // (Core) applies this intent immediately, even behind
                // the app lock — exiting reveals nothing, and the
                // lock re-engages at the next launch as after any exit.
                _log.Info("Closing for update — the installer will reopen MuseDesktop");
                ExitApp();
                break;
            case LaunchIntentKind.ShowWindow:
                ShowFromTray();
                break;
            case LaunchIntentKind.GoHome:
                ShowFromTray();
                OnHome(this, new RoutedEventArgs());
                break;
            case LaunchIntentKind.OpenSettings:
                OpenSettingsWindow();
                break;
            case LaunchIntentKind.OpenDownloads:
                OpenDownloadsFromTray();
                break;
            case LaunchIntentKind.OpenCommandPalette:
                ShowFromTray();
                OpenPalette();
                break;
            case LaunchIntentKind.ShowHelp:
                ShowFromTray();
                OnHelp(this, new RoutedEventArgs());
                break;
            case LaunchIntentKind.QuickDictate:
                QuickDictate();
                break;
            case LaunchIntentKind.SwitchProfile:
                if (intent.ProfileId is null || intent.ProfileId == _settings.ActiveProfileId)
                {
                    ShowFromTray();
                }
                else if (_settings.Profiles.All(p => p.Id != intent.ProfileId))
                {
                    // Validated upstream (cold start / link parse), but
                    // a profile can be removed between the two — never
                    // crash on a stale id, just show the window.
                    _log.Warn($"Launch intent named unknown profile '{intent.ProfileId}' — showing the window instead");
                    ShowFromTray();
                }
                else
                {
                    ShowFromTray();
                    SwitchToProfileFromMenu(intent.ProfileId);
                }
                break;
        }
    }


    // ─────────────────── v0.5.0 Slice 1 (items 1–12) ───────────────────

    // #1 Find in page — CoreWebView2.Find (pinned SDK 1.0.4258.31).
    /// <summary>
    /// Run a remappable action (S6 #53): if the pressed gesture matches
    /// an action's effective gesture (the user's override or the
    /// default), run it and report handled. Settings writes overrides
    /// in Core's canonical text and effective gestures are parsed back,
    /// so this is a plain equality check per action.
    /// </summary>
    private bool TryRemappedShortcut(Key key, ModifierKeys modifiers)
    {
        if ((modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) == 0)
            return false;
        var gesture = new ShortcutGesture(ToGestureModifiers(modifiers), key.ToString());
        foreach (var action in ShortcutCatalog.Remappable)
        {
            if (!ShortcutBindings.EffectiveGesture(action.Id, _settings.ShortcutOverrides).Equals(gesture))
                continue;
            switch (action.Id)
            {
                case ShortcutCatalog.SettingsId: OnSettings(this, new RoutedEventArgs()); break;
                case ShortcutCatalog.DownloadsId: OnDownloads(this, new RoutedEventArgs()); break;
                case ShortcutCatalog.HomeId: OnHome(this, new RoutedEventArgs()); break;
                default: break;
            }
            return true;
        }
        return false;
    }

    private static GestureModifiers ToGestureModifiers(ModifierKeys modifiers)
    {
        var result = GestureModifiers.None;
        if (modifiers.HasFlag(ModifierKeys.Control)) result |= GestureModifiers.Control;
        if (modifiers.HasFlag(ModifierKeys.Alt)) result |= GestureModifiers.Alt;
        if (modifiers.HasFlag(ModifierKeys.Shift)) result |= GestureModifiers.Shift;
        return result;
    }

    /// <summary>The quick-note hotkey press (R5 #148): bring the app forward and open the capture — while locked, the lock screen is the only answer, exactly like the show/hide hotkey.</summary>
    private void OnQuickNoteHotkeyPressed()
    {
        if (_isLocked)
        {
            PresentLockWindow();
            return;
        }
        ShowQuickNote();
    }

    /// <summary>The quick-ask hotkey press: the same door as the menu — while locked, the lock screen is the only answer, exactly like the other global hotkeys.</summary>
    private void OnQuickAskHotkeyPressed() => OpenQuickAsk();

    // ───────────────────────── keyboard & full screen ─────────────────────────

    private void OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape && FindBar.Visibility == Visibility.Visible)
        {
            CloseFindBar();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.F8)
        {
            SetFocusMode(!_focusMode);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && _focusMode)
        {
            SetFocusMode(false);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.F11)
        {
            SetFullScreen(!_isFullScreen);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && _isFullScreen)
        {
            SetFullScreen(false);
            e.Handled = true;
            return;
        }
        // S6 #52/#53: normalized key (Alt-held keys arrive as Key.System
        // with the real key in SystemKey) and the remappable actions.
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var modifiers = Keyboard.Modifiers;
        // R1 #101: Ctrl+K opens the command palette. A fixed binding,
        // deliberately not in the remappable catalog — K is the
        // convention for this surface, and Core's conflict rules keep
        // every remappable gesture clear of it in the other direction.
        if (key == Key.K && modifiers == ModifierKeys.Control)
        {
            OpenPalette();
            e.Handled = true;
            return;
        }
        if (key == Key.T && modifiers == ModifierKeys.Control)
        {
            OnNewTab(this, new RoutedEventArgs());
            e.Handled = true;
            return;
        }
        if (key == Key.W && modifiers == ModifierKeys.Control)
        {
            CloseTab(_activeTab);
            e.Handled = true;
            return;
        }
        if (key == Key.Tab
            && (modifiers == ModifierKeys.Control
                || modifiers == (ModifierKeys.Control | ModifierKeys.Shift)))
        {
            SelectAdjacentTab(modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1);
            e.Handled = true;
            return;
        }
        // "?" alone opens the shortcuts list too — but never while the
        // user is typing (in the page or in a shell text box).
        if (key == Key.OemQuestion && modifiers == ModifierKeys.Shift
            && !Browser.IsKeyboardFocusWithin
            && Keyboard.FocusedElement is not System.Windows.Controls.TextBox)
        {
            OnShortcuts(this, e);
            e.Handled = true;
            return;
        }
        // Remappable actions dispatch on their EFFECTIVE gesture before
        // the fixed bindings. Core guarantees an override can never
        // equal a fixed gesture, so this cannot shadow a built-in; and
        // every effective gesture carries Ctrl or Alt, so plain typing
        // in the find box can't trigger one.
        if (TryRemappedShortcut(key, modifiers))
        {
            e.Handled = true;
            return;
        }
        // R1 #105: go-to-profile chords (Ctrl+Shift+1..9), in-app
        // only. Checked AFTER the remappable actions on purpose: a
        // user who deliberately remapped an action onto a chord
        // gesture keeps their binding, and the chord steps aside.
        if (modifiers == (ModifierKeys.Control | ModifierKeys.Shift)
            && ProfileChords.TryIndex(
                new ShortcutGesture(ToGestureModifiers(modifiers), key.ToString()), out var chordIndex)
            && ProfileChords.ProfileIdAt(Profiles.Visible(_settings.Profiles), chordIndex) is { } chordProfileId)
        {
            if (chordProfileId != _settings.ActiveProfileId)
                SwitchToProfileFromMenu(chordProfileId);
            e.Handled = true;
            return;
        }
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            switch (e.Key)
            {
                case Key.R: OnReload(this, e); e.Handled = true; break;
                case Key.F: ShowFindBar(); e.Handled = true; break;
                case Key.P: OnPrint(this, e); e.Handled = true; break;
                case Key.T when Keyboard.Modifiers.HasFlag(ModifierKeys.Shift):
                    OnRestoreClosedPage(this, e); e.Handled = true; break;
                case Key.OemQuestion: OnShortcuts(this, e); e.Handled = true; break;
                case Key.OemPlus or Key.Add: OnZoomIn(this, e); e.Handled = true; break;
                case Key.OemMinus or Key.Subtract: OnZoomOut(this, e); e.Handled = true; break;
                case Key.D0 or Key.NumPad0:
                    if (_webReady) Browser.ZoomFactor = 1.0;
                    e.Handled = true; break;
            }
        }
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt))
        {
            if (e.Key == Key.Left) { OnBack(this, e); e.Handled = true; }
            if (e.Key == Key.Right) { OnForward(this, e); e.Handled = true; }
        }
        if (e.Key == Key.F5) { OnReload(this, e); e.Handled = true; }
    }
}
