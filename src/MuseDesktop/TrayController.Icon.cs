using System.Windows.Threading;
using MuseDesktop.Core;
using Forms = System.Windows.Forms;

namespace MuseDesktop;

public sealed partial class TrayController : IDisposable
{
    // ───────────────────────── icon composition (S4 #31/#37) ─────────────────────────

    /// <summary>Tray tooltip base text (the profile indicator when several profiles exist); the attention suffix is composed in.</summary>
    public void SetText(string text)
    {
        _baseText = text;
        ApplyText();
    }

    /// <summary>Repaint the icon after appearance settings changed (R6 #155) — the style delegates are read live at compose time, so a repaint is all a style change needs.</summary>
    public void RefreshAppearance() => RefreshIcon();

    /// <summary>The active profile's accent color (S4 #37): repaint the tray icon with its dot. Null key = no dot.</summary>
    public void SetProfileColor(string? colorKey)
    {
        var hex = ProfileColors.HexFor(colorKey);
        if (hex == _profileColorHex)
            return;
        _profileColorHex = hex;
        RefreshIcon();
    }

    /// <summary>
    /// The page's attention signal (S4 #31): repaint the tray icon with
    /// (or without) the badge and refresh the tooltip suffix. Driven by
    /// the main window's title watcher — the tray never invents state.
    /// </summary>
    public void SetAttention(AttentionSignal signal)
    {
        // S7 #64: while locked, attention never reaches the tray — no
        // unread-count suffix, no badge (the count is content).
        if (_locked)
            signal = AttentionSignal.None;
        if (signal == _attention)
            return;
        _attention = signal;
        RefreshIcon();
        ApplyText();
    }

    private void ApplyText()
    {
        if (_icon is null)
            return;
        var text = _locked
            ? Strings.Get("tray.tooltip_locked")
            : _baseText + TrayIconPlanner.TooltipSuffix(_attention)
              + (string.IsNullOrEmpty(_timerText) ? "" : $" · {_timerText}");
        // NotifyIcon text is capped at 127 characters; a long timer
        // line must never push the tooltip into an exception.
        _icon.Text = text.Length <= 127 ? text : text[..127];
    }

    /// <summary>
    /// The session/focus timer's tray line (R5 #141/#142): appended
    /// to the tooltip so the countdown is visible without opening the
    /// app. Null/empty clears it. Cheap to call every second — it
    /// no-ops when the text is unchanged.
    /// </summary>
    public void SetTimerText(string? text)
    {
        if (_timerText == text)
            return;
        _timerText = text;
        ApplyText();
    }

    private void RefreshIcon()
    {
        if (_icon is null || _baseIcon is null)
            return;
        try
        {
            // R6 #155: the composition generalizes the S4 plan — the
            // default delegates reproduce it exactly (Color style,
            // numbered badge, the profile dot in its own color).
            var composition = TrayIconPlanner.Compose(
                _trayIconStyle?.Invoke() ?? TrayIconStyle.Color,
                _trayOverlayStyle?.Invoke() ?? TrayOverlayStyle.NumberBadge,
                _profileColorHex, _attention);
            if (composition.IsPlainIcon)
            {
                _icon.Icon = _baseIcon;
                _composedIcon?.Dispose();
                _composedIcon = null;
                return;
            }
            var composed = TrayIconRenderer.Compose(_baseIcon, composition, _profileColorHex);
            var old = _composedIcon;
            _icon.Icon = composed;
            _composedIcon = composed;
            old?.Dispose();
        }
        catch (Exception ex)
        {
            _log.Warn($"Tray icon compose failed: {ex.Message}");
        }
    }
}
